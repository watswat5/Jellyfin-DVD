using System.Globalization;
using DvdMenus.Convert.Encoding;
using DvdMenus.Core.Disc;
using DvdMenus.Core.Disc.Ifo;

namespace DvdMenus.Convert.Output;

/// <summary>One check of a converted folder.</summary>
public sealed record VerifyCheck(string Name, bool Passed, string Detail);

/// <summary>The checks of a converted folder.</summary>
public sealed class VerifyResult
{
    /// <summary>Every check, in the order they ran.</summary>
    public List<VerifyCheck> Checks { get; } = [];

    /// <summary>True when every check passed.</summary>
    public bool Passed => Checks.All(c => c.Passed);

    internal void Add(string name, bool passed, string detail) => Checks.Add(new VerifyCheck(name, passed, detail));
}

/// <summary>
/// Checks a converted folder against its index.json and the IFOs it keeps, and with a source,
/// that the kept bytes are the source's. See CONVERT-DESIGN.md, "Verifier".
/// </summary>
public static class Verifier
{
    /// <summary>Largest allowed difference between a file's duration and its PGC's playback time.</summary>
    public static readonly TimeSpan DurationTolerance = TimeSpan.FromSeconds(1);

    /// <summary>Runs the checks. <paramref name="source"/> (an ISO or drive) adds the byte comparisons.</summary>
    public static async Task<VerifyResult> VerifyAsync(string outDir, string? source, string ffmpegPath, CancellationToken ct)
    {
        var r = new VerifyResult();
        ConvertedDisc index;
        try
        {
            index = ConvertedDisc.Load(outDir);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            r.Add("index.json", false, ex.Message);
            return r;
        }

        var problems = index.Validate();
        r.Add("index.json", problems.Count == 0, problems.Count == 0 ? $"{index.Titles.Count} titles, {index.Files.Count} files" : string.Join("; ", problems));

        string videoTs = Path.Combine(outDir, "VIDEO_TS");
        CheckKeptFiles(r, index, videoTs);
        var map = new SectorMap(index.Source.Sectors, index.Files.Select(f => new FileExtent(f.Name, f.FirstSector, f.Blocks)));
        long fsBytes = map.FilesystemSectors().LongCount() * SourceImage.SectorSize;
        var fsInfo = new FileInfo(Path.Combine(outDir, ConvertedDisc.FilesystemFile));
        r.Add("filesystem.bin", fsInfo.Exists && fsInfo.Length == fsBytes, fsInfo.Exists ? $"{fsInfo.Length} bytes, expected {fsBytes}" : "missing");

        // The IFOs the folder keeps.
        var titleSets = new Dictionary<int, VtsInfo>();
        try
        {
            var vmg = IfoReader.ReadVmg(File.ReadAllBytes(Path.Combine(videoTs, "VIDEO_TS.IFO")));
            for (int v = 1; v <= vmg.TitleSetCount; v++)
            {
                string path = Path.Combine(videoTs, $"VTS_{v:00}_0.IFO");
                if (File.Exists(path))
                {
                    titleSets[v] = IfoReader.ReadVts(v, File.ReadAllBytes(path));
                }
            }

            r.Add("IFOs", true, $"{vmg.TitleSetCount} title sets");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            r.Add("IFOs", false, ex.Message);
        }

        CheckNav(r, outDir, titleSets);

        foreach (var t in index.Titles.Where(t => t.Mode == TitleModes.Compressed).DistinctBy(t => t.File))
        {
            await CheckTitleAsync(r, outDir, t, titleSets, ffmpegPath, ct).ConfigureAwait(false);
        }

        CheckDiscId(r, "disc id (kept IFOs)", outDir, index.Source.DiscId);
        if (source is not null)
        {
            CheckDiscId(r, "disc id (source)", source, index.Source.DiscId);
            CheckAgainstSource(r, outDir, source, index, map, ct);
        }

        return r;
    }

    private static void CheckKeptFiles(VerifyResult r, ConvertedDisc index, string videoTs)
    {
        var bad = new List<string>();
        int count = 0;
        foreach (var f in index.Files.Where(f => f.Stored == StoredAs.File))
        {
            count++;
            var info = new FileInfo(Path.Combine(videoTs, f.Name));
            if (!info.Exists)
            {
                bad.Add($"{f.Name} missing");
            }
            else if (info.Length != (long)f.Blocks * SourceImage.SectorSize)
            {
                bad.Add($"{f.Name} is {info.Length} bytes, index says {f.Blocks} sectors");
            }
        }

        r.Add("kept files present", bad.Count == 0, bad.Count == 0 ? $"{count} files" : string.Join("; ", bad));
    }

    private static void CheckNav(VerifyResult r, string outDir, Dictionary<int, VtsInfo> titleSets)
    {
        NavIndex nav;
        try
        {
            using var stream = File.OpenRead(Path.Combine(outDir, ConvertedDisc.NavFile));
            nav = NavIndex.Read(stream);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            r.Add("nav.bin", false, ex.Message);
            return;
        }

        foreach (var (number, vts) in titleSets.OrderBy(x => x.Key))
        {
            var sectors = nav.Sectors(number);
            var admap = vts.Vobus;
            bool same = sectors.Count == admap.Count && sectors.SequenceEqual(admap.OrderBy(x => x));
            string detail = $"VTS {number}: {sectors.Count} packs, VOBU_ADMAP {admap.Count}";
            if (!same && sectors.Count == admap.Count)
            {
                detail += " (same count, different sectors)";
            }

            r.Add($"nav.bin VTS {number}", same, detail);
        }
    }

    private static async Task CheckTitleAsync(VerifyResult r, string outDir, ConvertedTitle t, Dictionary<int, VtsInfo> titleSets, string ffmpegPath, CancellationToken ct)
    {
        string name = t.File ?? $"VTS {t.Vts} PGC {t.Pgc}";
        string path = Path.Combine(outDir, "dvdmenus", t.File ?? string.Empty);
        if (t.File is null || !File.Exists(path))
        {
            r.Add($"{name}", false, "file missing");
            return;
        }

        ProbeResult probe;
        try
        {
            probe = await FfmpegProcess.ProbeAsync(ffmpegPath, path, ct).ConfigureAwait(false);
        }
        catch (FfmpegException ex)
        {
            r.Add($"{name}", false, ex.Message);
            return;
        }

        var pgc = titleSets.TryGetValue(t.Vts, out var vts) && t.Pgc >= 1 && t.Pgc <= vts.TitlePgcs.Count ? vts.TitlePgcs[t.Pgc - 1] : null;
        if (pgc is null)
        {
            r.Add($"{name} duration", false, $"VTS {t.Vts} PGC {t.Pgc} is not in the IFOs");
        }
        else
        {
            bool still = pgc.Cells.Any(c => c.StillTime > 0);
            var expected = ClockTime(pgc.PlaybackTime, vts!.Video.Standard);
            var diff = (probe.Duration - expected).Duration();
            r.Add(
                $"{name} duration",
                still || diff <= DurationTolerance,
                string.Create(CultureInfo.InvariantCulture, $"{probe.Duration.TotalSeconds:0.000} s, PGC {pgc.PlaybackTime.TotalSeconds:0.000} s = {expected.TotalSeconds:0.000} s of clock time{(still ? " (still cells: not compared)" : string.Empty)}"));

            int programs = pgc.ProgramFirstCells.Count;
            bool chaptersOk = probe.Chapters.Count == t.Chapters.Count && t.Chapters.Count >= 1 && t.Chapters.Count <= Math.Max(1, programs);
            r.Add($"{name} chapters", chaptersOk, $"file {probe.Chapters.Count}, index {t.Chapters.Count}, PGC programs {programs}");
        }

        CheckStreams(r, name, probe, t);
    }

    /// <summary>
    /// An IFO playback time as clock time. NTSC times count frames at a nominal 30 per second, but
    /// they play at 30000/1001, so the real time is 0.1% longer (5761.5 s of Girl Happy's PGC are
    /// 5767.3 s of video). PAL times are exact.
    /// </summary>
    public static TimeSpan ClockTime(TimeSpan ifoTime, VideoStandard standard)
        => standard == VideoStandard.Ntsc ? TimeSpan.FromTicks(ifoTime.Ticks * 1001 / 1000) : ifoTime;

    private static void CheckStreams(VerifyResult r, string name, ProbeResult probe, ConvertedTitle t)
    {
        var problems = new List<string>();
        int video = probe.Streams.Count(s => s.Type == "video");
        if (video != 1)
        {
            problems.Add($"{video} video streams");
        }

        void Compare(string type, List<ConvertedTrack> expected)
        {
            var actual = probe.Streams.Where(s => s.Type == type).ToList();
            if (actual.Count != expected.Count)
            {
                problems.Add($"{actual.Count} {type} streams, index has {expected.Count}");
                return;
            }

            for (int i = 0; i < actual.Count; i++)
            {
                var a = actual[i];
                var e = expected[i];
                if ((a.Language ?? "und") != e.Lang || (a.Title ?? string.Empty) != e.Title || a.Default != e.Default || a.Forced != e.Forced)
                {
                    problems.Add($"{type} {i}: file {a.Language}/\"{a.Title}\"/default {a.Default}/forced {a.Forced}, index {e.Lang}/\"{e.Title}\"/default {e.Default}/forced {e.Forced}");
                }
            }
        }

        Compare("audio", t.Audio);
        Compare("subtitle", t.Subtitles);
        r.Add($"{name} streams", problems.Count == 0, problems.Count == 0 ? $"{t.Audio.Count} audio, {t.Subtitles.Count} subtitles, labels match" : string.Join("; ", problems));
    }

    private static void CheckDiscId(VerifyResult r, string what, string path, string expected)
    {
        try
        {
            using var dvd = DvdSource.Open(path);
            string id = System.Convert.ToHexStringLower(dvd.DiscId);
            r.Add(what, id == expected, $"{id}, index {expected}");
        }
        catch (DiscOpenException ex)
        {
            r.Add(what, false, ex.Message);
        }
    }

    private static void CheckAgainstSource(VerifyResult r, string outDir, string source, ConvertedDisc index, SectorMap map, CancellationToken ct)
    {
        SourceImage image;
        try
        {
            image = SourceImage.Open(source);
        }
        catch (DiscOpenException ex)
        {
            r.Add("source", false, ex.Message);
            return;
        }

        using (image)
        {
            r.Add("source size", image.Map.TotalSectors == index.Source.Sectors, $"{image.Map.TotalSectors} sectors, index {index.Source.Sectors}");
            var kept = new KeptFileSource(image, () => DvdSource.Open(source));
            var bad = new List<string>();
            int count = 0;
            foreach (var f in index.Files.Where(f => f.Stored == StoredAs.File))
            {
                count++;
                string path = Path.Combine(outDir, "VIDEO_TS", f.Name);
                if (!File.Exists(path))
                {
                    bad.Add($"{f.Name} missing");
                    continue;
                }

                using var file = File.OpenRead(path);
                using var compare = new CompareStream(file);
                kept.Copy(new FileExtent(f.Name, f.FirstSector, f.Blocks), compare, ct);
                if (!compare.Equal || file.Position != file.Length)
                {
                    bad.Add($"{f.Name} differs{(compare.FirstDifference is long d ? $" at byte {d}" : string.Empty)}");
                }
            }

            r.Add("kept files match source", bad.Count == 0, bad.Count == 0 ? $"{count} files byte for byte" : string.Join("; ", bad));

            // filesystem.bin, sector by sector.
            int fsBad = 0, fsCount = 0;
            var a = new byte[SourceImage.SectorSize];
            var b = new byte[SourceImage.SectorSize];
            using (var fs = File.OpenRead(Path.Combine(outDir, ConvertedDisc.FilesystemFile)))
            {
                foreach (int lba in map.FilesystemSectors())
                {
                    fsCount++;
                    image.Read(lba, 1, a);
                    if (fs.Read(b) != b.Length || !a.AsSpan().SequenceEqual(b))
                    {
                        fsBad++;
                    }
                }
            }

            r.Add("filesystem.bin matches source", fsBad == 0, $"{fsCount} sectors, {fsBad} differ");

            if (image.ReadsVobsRaw)
            {
                CheckNavAgainstImage(r, outDir, image);
            }
        }
    }

    private static void CheckNavAgainstImage(VerifyResult r, string outDir, SourceImage image)
    {
        NavIndex nav;
        try
        {
            using var stream = File.OpenRead(Path.Combine(outDir, ConvertedDisc.NavFile));
            nav = NavIndex.Read(stream);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            return; // already reported
        }

        int bad = 0, total = 0;
        var a = new byte[SourceImage.SectorSize];
        var b = new byte[SourceImage.SectorSize];
        foreach (int vts in nav.TitleSets)
        {
            var set = image.Map.TitleVobSet(vts);
            if (set.Count == 0)
            {
                continue;
            }

            foreach (int sector in nav.Sectors(vts))
            {
                total++;
                nav.TryGet(vts, sector, a);
                image.Read(set[0].FirstSector + sector, 1, b);
                if (!a.AsSpan().SequenceEqual(b))
                {
                    bad++;
                }
            }
        }

        r.Add("nav.bin matches source", bad == 0, $"{total} packs, {bad} differ");
    }

    /// <summary>A write-only stream that compares what is written with another stream.</summary>
    private sealed class CompareStream(Stream expected) : Stream
    {
        private readonly byte[] _buffer = new byte[1 << 20];
        private long _position;

        public bool Equal { get; private set; } = true;

        public long? FirstDifference { get; private set; }

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => _position;

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            while (count > 0)
            {
                int n = Math.Min(count, _buffer.Length);
                int got = expected.ReadAtLeast(_buffer.AsSpan(0, n), n, throwOnEndOfStream: false);
                if (Equal && (got != n || !_buffer.AsSpan(0, n).SequenceEqual(buffer.AsSpan(offset, n))))
                {
                    Equal = false;
                    FirstDifference = _position;
                }

                _position += n;
                offset += n;
                count -= n;
            }
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
