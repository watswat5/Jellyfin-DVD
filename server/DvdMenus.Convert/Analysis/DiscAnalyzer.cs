using DvdMenus.Convert.Encoding;
using DvdMenus.Core.Disc;
using DvdMenus.Core.Disc.Ifo;
using DvdMenus.Core.Dvd;

namespace DvdMenus.Convert.Analysis;

/// <summary>
/// Builds a <see cref="CompressionPlan"/>: reads the IFOs, scans every title VOB set once with
/// <see cref="NavScanner"/>, and decides what becomes which output file. See CONVERT-DESIGN.md,
/// "Analysis".
/// </summary>
public static class DiscAnalyzer
{
    /// <summary>Rough AV1 video bitrate (bits/s) for SD DVD video at the default CRF.</summary>
    public const double Av1VideoBitsPerSecond = 1.2e6;

    /// <summary>Rough H.264 video bitrate (bits/s) for SD DVD video at the default CRF.</summary>
    public const double H264VideoBitsPerSecond = 2.2e6;

    /// <summary>Allowance for the files written besides the titles (filesystem.bin, index.json).</summary>
    private const long FixedOverheadBytes = 512 * 1024;

    /// <summary>Analyses an open disc.</summary>
    /// <param name="navPacks">Optional: for a title set number, a handler that receives each of its NAV packs during the scan.</param>
    /// <exception cref="DiscOpenException">The disc's video manager or title video cannot be read.</exception>
    public static CompressionPlan Analyse(
        DvdSource src,
        EncoderSettings settings,
        IProgress<double>? progress,
        CancellationToken ct,
        Func<int, NavPackHandler?>? navPacks = null)
    {
        VmgInfo vmg;
        try
        {
            vmg = IfoReader.ReadVmg(src.ReadInfoFile(0));
        }
        catch (InvalidDataException ex)
        {
            throw new DiscOpenException($"VIDEO_TS.IFO is damaged: {ex.Message}", ex);
        }

        var skipped = new List<SkippedPart>();
        var titleSets = new List<VtsInfo>();
        var sizes = new Dictionary<int, int>();
        long otherBytes = FixedOverheadBytes + (2L * src.ReadInfoFile(0).Length) + MenuBytes(src, 0);

        for (int vts = 1; vts <= vmg.TitleSetCount; vts++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                byte[] ifo = src.ReadInfoFile(vts);
                titleSets.Add(IfoReader.ReadVts(vts, ifo));
                otherBytes += (2L * ifo.Length) + MenuBytes(src, vts);
            }
            catch (Exception ex) when (ex is DiscOpenException or InvalidDataException)
            {
                skipped.Add(new SkippedPart(vts, 0, $"title set IFO unreadable: {ex.Message}"));
                continue;
            }

            try
            {
                using var vobs = src.OpenTitleVobs(vts);
                sizes[vts] = vobs.SizeBlocks;
            }
            catch (DiscOpenException ex)
            {
                sizes[vts] = 0;
                skipped.Add(new SkippedPart(vts, 0, ex.Message));
            }
        }

        // One pass over each title VOB set; progress is weighted by size.
        long total = Math.Max(1, sizes.Values.Sum(v => (long)v));
        long done = 0;
        var scans = new Dictionary<int, NavScanResult>();
        foreach (var info in titleSets)
        {
            int size = sizes.GetValueOrDefault(info.Number);
            if (size <= 0)
            {
                continue;
            }

            long before = done;
            var inner = progress is null ? null : new SyncProgress(f => progress.Report((before + (f * size)) / total));
            scans[info.Number] = NavScanner.Scan(src, info.Number, navPacks?.Invoke(info.Number), inner, ct);
            done += size;
            otherBytes += scans[info.Number].Vobus.Count * 2048L; // nav.bin
        }

        progress?.Report(1);
        return Build(src.DiscId, src.VolumeId, vmg, titleSets, scans, settings, skipped, otherBytes);
    }

    /// <summary>The planning step on its own: pure, so it can be tested without a disc.</summary>
    /// <param name="otherBytes">Bytes written besides the title files (IFOs, menus, nav.bin), for the estimate.</param>
    internal static CompressionPlan Build(
        byte[] discId,
        string? volumeId,
        VmgInfo vmg,
        IReadOnlyList<VtsInfo> titleSets,
        IReadOnlyDictionary<int, NavScanResult> scans,
        EncoderSettings settings,
        IReadOnlyList<SkippedPart> skippedBefore,
        long otherBytes)
    {
        var skipped = new List<SkippedPart>(skippedBefore);
        var titles = new List<PlannedTitle>();
        double estimate = otherBytes;

        foreach (var vts in titleSets)
        {
            if (!scans.TryGetValue(vts.Number, out var scan))
            {
                foreach (var pgc in vts.TitlePgcs.Where(p => p.Cells.Count > 0))
                {
                    skipped.Add(new SkippedPart(vts.Number, pgc.Number, "the title set has no readable title video"));
                }

                continue;
            }

            var rates = StreamRates(scan);
            var byKey = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var pgc in vts.TitlePgcs)
            {
                if (pgc.Cells.Count == 0)
                {
                    skipped.Add(new SkippedPart(vts.Number, pgc.Number, "no cells (commands only)"));
                    continue;
                }

                var cells = ChooseCells(pgc, out int otherAngleCells);
                if (otherAngleCells > 0)
                {
                    skipped.Add(new SkippedPart(vts.Number, pgc.Number, $"{otherAngleCells} cells of other angles (only the first angle is kept)"));
                }

                string key = string.Join(',', cells.Select(c => $"{c.Position.VobId}:{c.Position.CellId}"));
                if (byKey.TryGetValue(key, out int existing))
                {
                    var first = titles[existing];
                    titles[existing] = first with { AlsoPgcs = [.. first.AlsoPgcs, pgc.Number] };
                    continue;
                }

                var title = PlanTitle(vts, pgc, cells, scan, settings);
                byKey[key] = titles.Count;
                titles.Add(title);
                estimate += EstimateBytes(title, settings, rates);
            }
        }

        return new CompressionPlan(discId, volumeId, vmg, titleSets, titles, skipped, (long)estimate);
    }

    /// <summary>The cells of a PGC to encode: every cell outside angle blocks, and the first angle inside them.</summary>
    internal static List<ChosenCell> ChooseCells(Pgc pgc, out int otherAngleCells)
    {
        var chosen = new List<ChosenCell>(pgc.Cells.Count);
        otherAngleCells = 0;
        bool inBlock = false;
        for (int i = 0; i < pgc.Cells.Count; i++)
        {
            var cell = pgc.Cells[i];
            var position = i < pgc.CellPositions.Count ? pgc.CellPositions[i] : new CellPosition(0, 0);
            switch (cell.BlockMode)
            {
                case CellBlockMode.AngleFirst:
                    inBlock = true;
                    chosen.Add(new ChosenCell(i + 1, cell, position));
                    break;
                case CellBlockMode.AngleMiddle or CellBlockMode.AngleLast when inBlock:
                    otherAngleCells++;
                    inBlock = cell.BlockMode == CellBlockMode.AngleMiddle;
                    break;
                default:
                    inBlock = false;
                    chosen.Add(new ChosenCell(i + 1, cell, position));
                    break;
            }
        }

        return chosen;
    }

    /// <summary>Splits cells into runs wherever the PTM jumps between one cell's last VOBU and the next cell's first.</summary>
    internal static List<CellRun> SplitRuns(IReadOnlyList<ChosenCell> cells, IReadOnlyList<VobuTime> vobus)
    {
        var runs = new List<CellRun>();
        var numbers = new List<int>();
        var playback = new List<CellPlayback>();
        var runVobus = new List<VobuTime>();
        VobuTime? last = null;

        foreach (var cell in cells)
        {
            var cellVobus = VobusIn(vobus, cell.Playback.FirstSector, cell.Playback.LastSector);
            if (numbers.Count > 0 && last is { } prev && cellVobus.Count > 0
                && Math.Abs((long)cellVobus[0].StartPtm - prev.EndPtm) > DvdSession.MaxPtmGap)
            {
                runs.Add(new CellRun(numbers, playback, runVobus));
                numbers = [];
                playback = [];
                runVobus = [];
            }

            numbers.Add(cell.Number);
            playback.Add(cell.Playback);
            runVobus.AddRange(cellVobus);
            if (cellVobus.Count > 0)
            {
                last = cellVobus[^1];
            }
        }

        if (numbers.Count > 0)
        {
            runs.Add(new CellRun(numbers, playback, runVobus));
        }

        return runs;
    }

    /// <summary>Chapter start times from the program map, counted over the chosen cells.</summary>
    internal static List<TimeSpan> ChapterStarts(Pgc pgc, IReadOnlyList<ChosenCell> cells)
    {
        var starts = new List<TimeSpan>();
        var cellStart = new List<(int Number, TimeSpan Start)>(cells.Count);
        var t = TimeSpan.Zero;
        foreach (var cell in cells)
        {
            cellStart.Add((cell.Number, t));
            t += cell.Playback.PlaybackTime;
        }

        foreach (int firstCell in pgc.ProgramFirstCells)
        {
            // A program that starts on a skipped angle cell starts at the next chosen cell.
            var match = cellStart.FirstOrDefault(c => c.Number >= firstCell);
            if (match.Number == 0)
            {
                continue;
            }

            if (starts.Count == 0 || match.Start > starts[^1])
            {
                starts.Add(match.Start);
            }
        }

        if (starts.Count == 0 || starts[0] != TimeSpan.Zero)
        {
            starts.Insert(0, TimeSpan.Zero);
        }

        return starts;
    }

    private static PlannedTitle PlanTitle(VtsInfo vts, Pgc pgc, List<ChosenCell> cells, NavScanResult scan, EncoderSettings settings)
    {
        var runs = SplitRuns(cells, scan.Vobus);
        bool interactive = cells.Any(c => AnyIn(scan.ButtonSectors, c.Playback.FirstSector, c.Playback.LastSector));
        var duration = cells.Aggregate(TimeSpan.Zero, (sum, c) => sum + c.Playback.PlaybackTime);

        return new PlannedTitle(
            Vts: vts.Number,
            Pgc: pgc.Number,
            AlsoPgcs: [],
            FileName: $"vts{vts.Number:00}-pgc{pgc.Number:00}.mkv",
            Mode: interactive ? TitleMode.Original : TitleMode.Compressed,
            Content: ContentType.Unknown,
            Runs: runs,
            ChapterStarts: ChapterStarts(pgc, cells),
            Audio: AudioTracks(vts, pgc, scan, settings),
            Subtitles: SubtitleTracks(vts, pgc, scan, settings),
            Video: vts.Video,
            Palette: pgc.Palette,
            Duration: duration);
    }

    internal static List<PlannedTrack> AudioTracks(VtsInfo vts, Pgc pgc, NavScanResult scan, EncoderSettings settings)
    {
        var tracks = new List<PlannedTrack>();
        var seen = new HashSet<int>();
        for (int logical = 0; logical < pgc.AudioControl.Count; logical++)
        {
            if (pgc.AudioControl[logical] is not int physical)
            {
                continue;
            }

            var attrs = logical < vts.Audio.Count ? vts.Audio[logical] : new AudioAttributes(AudioFormat.Unknown, null, 0, 0, 48000);
            int streamId = attrs.Format switch
            {
                AudioFormat.Dts => 0x88 + physical,
                AudioFormat.Lpcm => 0xA0 + physical,
                AudioFormat.Mpeg1 or AudioFormat.Mpeg2Extended => 0xC0 + physical,
                _ => 0x80 + physical
            };

            if (!seen.Add(streamId))
            {
                continue;
            }

            bool present = scan.StreamIds.Contains(streamId);
            bool keep = present && attrs.Format != AudioFormat.Unknown && LanguageWanted(attrs.Language, settings);
            tracks.Add(new PlannedTrack(streamId, logical, LanguageCodes.ToIso6392(attrs.Language), attrs.Describe(), keep, false, false, attrs, null));
        }

        // A filter that matches no audio track would leave the video silent: keep the first one then.
        if (!tracks.Any(t => t.Keep) && tracks.FindIndex(t => scan.StreamIds.Contains(t.StreamId) && t.AudioInfo?.Format != AudioFormat.Unknown) is int i and >= 0)
        {
            tracks[i] = tracks[i] with { Keep = true };
        }

        int first = tracks.FindIndex(t => t.Keep);
        if (first >= 0)
        {
            tracks[first] = tracks[first] with { Default = true };
        }

        return tracks;
    }

    internal static List<PlannedTrack> SubtitleTracks(VtsInfo vts, Pgc pgc, NavScanResult scan, EncoderSettings settings)
    {
        var tracks = new List<PlannedTrack>();
        var seen = new HashSet<int>();
        for (int logical = 0; logical < pgc.SubpictureControl.Count; logical++)
        {
            if (pgc.SubpictureControl[logical] is not { } control)
            {
                continue;
            }

            int physical = vts.Video.Widescreen ? control.PhysicalWide : control.Physical4x3;
            int streamId = 0x20 + physical;
            if (!seen.Add(streamId))
            {
                continue;
            }

            var attrs = logical < vts.Subpictures.Count ? vts.Subpictures[logical] : new SubpictureAttributes(null, 0);
            var stats = scan.Subtitles.GetValueOrDefault(streamId);
            bool forcedByCommand = stats is { Units: > 0 } && stats.ForcedUnits == stats.Units;
            bool forced = attrs.CodeExtension == 9 || forcedByCommand;
            string title = forcedByCommand && attrs.CodeExtension != 9 ? attrs.Describe() + " (forced)" : attrs.Describe();
            bool keep = scan.StreamIds.Contains(streamId) && LanguageWanted(attrs.Language, settings);
            tracks.Add(new PlannedTrack(streamId, logical, LanguageCodes.ToIso6392(attrs.Language), title, keep, false, forced, null, attrs));
        }

        return tracks;
    }

    private static bool LanguageWanted(string? language, EncoderSettings settings)
        => settings.Languages is not { } wanted || (language is not null && wanted.Contains(language));

    /// <summary>Rough output size of one title: bitrate table for video, audio and subtitles copied at their source rate.</summary>
    private static double EstimateBytes(PlannedTitle title, EncoderSettings settings, IReadOnlyDictionary<int, double> rates)
    {
        if (title.Mode == TitleMode.Original)
        {
            return title.Runs.SelectMany(r => r.Cells).Sum(c => (c.LastSector - c.FirstSector + 1) * 2048.0);
        }

        double bits = settings.Codec == Codec.Av1 ? Av1VideoBitsPerSecond : H264VideoBitsPerSecond;
        foreach (var track in title.Audio.Concat(title.Subtitles).Where(t => t.Keep))
        {
            bits += rates.GetValueOrDefault(track.StreamId);
        }

        return title.Duration.TotalSeconds * bits / 8;
    }

    /// <summary>Average bitrate (bits/s) of every stream of a title set, from its pack counts and VOBU times.</summary>
    private static Dictionary<int, double> StreamRates(NavScanResult scan)
    {
        double seconds = scan.Vobus.Sum(v => v.EndPtm > v.StartPtm ? (v.EndPtm - v.StartPtm) / 90000.0 : 0);
        return seconds <= 0
            ? []
            : scan.PackCounts.ToDictionary(p => p.Key, p => p.Value * 2048.0 * 8 / seconds);
    }

    private static List<VobuTime> VobusIn(IReadOnlyList<VobuTime> vobus, int first, int last)
    {
        var result = new List<VobuTime>();
        for (int i = LowerBound(vobus, first); i < vobus.Count && vobus[i].Sector <= last; i++)
        {
            result.Add(vobus[i]);
        }

        return result;
    }

    private static int LowerBound(IReadOnlyList<VobuTime> vobus, int sector)
    {
        int lo = 0, hi = vobus.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (vobus[mid].Sector < sector)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }

    private static bool AnyIn(IReadOnlyList<int> sorted, int first, int last)
    {
        int lo = 0, hi = sorted.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (sorted[mid] < first)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo < sorted.Count && sorted[lo] <= last;
    }

    private static long MenuBytes(DvdSource src, int vts)
    {
        try
        {
            using var menu = src.OpenMenuVobs(vts);
            return menu.SizeBlocks * 2048L;
        }
        catch (DiscOpenException)
        {
            return 0; // no menu VOB
        }
    }

    /// <summary>A cell picked for encoding: its 1-based number in the PGC, playback and position info.</summary>
    internal readonly record struct ChosenCell(int Number, CellPlayback Playback, CellPosition Position);

    /// <summary>Reports on the calling thread (Progress&lt;T&gt; posts to the thread pool, which can reorder reports).</summary>
    private sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
