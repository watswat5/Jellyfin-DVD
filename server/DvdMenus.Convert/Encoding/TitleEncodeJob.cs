using System.Globalization;
using System.Text.RegularExpressions;
using DvdMenus.Convert.Analysis;
using DvdMenus.Convert.Pipeline;
using DvdMenus.Core.Disc;
using DvdMenus.Core.Disc.Ifo;
using DvdMenus.Core.Dvd;

namespace DvdMenus.Convert.Encoding;

/// <summary>A title's finished file and its index.json entry.</summary>
/// <param name="Title">The title as encoded (tracks that had to be dropped are marked not kept).</param>
/// <param name="File">The joined .mkv in the work folder, or null for an original title.</param>
public sealed record EncodedTitle(PlannedTitle Title, ConvertedTitle Entry, string? File, long Bytes, IReadOnlyList<string> Warnings);

/// <summary>Where a kept stream first appears in a run, and how often.</summary>
/// <param name="FirstOffset">Bytes fed before its first pack.</param>
public readonly record struct StreamPresence(long Packs, long FirstOffset, int FirstSector);

/// <summary>
/// Encodes one program chain into one .mkv: one part per cell run (<see cref="PartEncoder"/>),
/// chapters, the join (<see cref="PartConcatenator"/>), then the index.json entry from the parts'
/// real timings (<see cref="TitleTimeMap"/>). Finished parts and titles are recorded in the
/// <see cref="WorkState"/> and skipped on a rerun.
/// </summary>
public sealed class TitleEncodeJob
{
    /// <summary>The builder's default probe window, in bytes.</summary>
    public const long DefaultProbeBytes = 64L << 20;

    /// <summary>Extra bytes probed past the latest first pack of a kept stream.</summary>
    public const long ProbeMarginBytes = 16L << 20;

    /// <summary>The builder's default analyse duration, in seconds.</summary>
    public const double DefaultAnalyzeSeconds = 120;

    private static readonly Regex StreamIdInError = new(@"0:i:0x([0-9a-fA-F]{2})", RegexOptions.Compiled);

    private readonly EncoderSettings _settings;
    private readonly Func<int, TitleVobs> _openVobs;
    private readonly Func<int, int, Pgc> _pgc;
    private readonly string _workDir;
    private readonly WorkState? _state;
    private readonly ProgressReporter _progress;
    private readonly string _volumeTitle;

    /// <param name="openVobs">Opens the title VOB set of a VTS; called once per reader needed, from any thread.</param>
    /// <param name="pgc">The PGC of (vts, pgc number).</param>
    /// <param name="state">Where finished work is recorded; null only for <see cref="DryRun"/>.</param>
    /// <param name="volumeTitle">The file's title metadata (the volume id).</param>
    public TitleEncodeJob(
        EncoderSettings settings,
        Func<int, TitleVobs> openVobs,
        Func<int, int, Pgc> pgc,
        string workDir,
        WorkState? state,
        ProgressReporter progress,
        string volumeTitle)
    {
        _settings = settings;
        _openVobs = openVobs;
        _pgc = pgc;
        _workDir = workDir;
        _state = state;
        _progress = progress;
        _volumeTitle = volumeTitle;
    }

    /// <summary>Encodes a title (or, for an original title, only builds its entry).</summary>
    public async Task<EncodedTitle> RunAsync(PlannedTitle t, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(t);
        var pgc = _pgc(t.Vts, t.Pgc);
        if (t.Mode == TitleMode.Original)
        {
            return new EncodedTitle(t, TitleTimeMap.Original(t, pgc), null, 0, []);
        }

        var state = _state ?? throw new InvalidOperationException("A title job needs a work state.");
        string name = Path.GetFileNameWithoutExtension(t.FileName);
        if (state.FinishedTitle(t.FileName) is { } done)
        {
            _progress.Stage(name, "already encoded (resumed)");
            return new EncodedTitle(Rekeep(t, done.Entry), done.Entry, done.File, done.Bytes, done.Warnings);
        }

        string dir = Path.Combine(_workDir, name);
        Directory.CreateDirectory(dir);
        var warnings = new List<string>();

        _progress.Stage(name, "checking streams");
        var presence = await Task.Run(() => t.Runs.Select(r => ScanRun(t.Vts, r, ct)).ToList(), ct).ConfigureAwait(false);
        t = DropAbsentTracks(t, presence, warnings);
        foreach (var w in warnings)
        {
            _progress.Warning($"{name}: {w}");
        }

        List<PartResult> parts;
        while (true)
        {
            try
            {
                parts = await EncodePartsAsync(state, t, presence, dir, name, ct).ConfigureAwait(false);
                break;
            }
            catch (FfmpegException ex) when (t.Subtitles.Any(s => s.Keep) && LooksLikeSubtitleTrouble(ex))
            {
                var ids = ex.Tail.SelectMany(l => StreamIdInError.Matches(l)).Select(m => int.Parse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture))
                    .Where(id => id is >= 0x20 and <= 0x3F).ToHashSet();
                if (ids.Count == 0)
                {
                    ids = t.Subtitles.Where(s => s.Keep).Select(s => s.StreamId).ToHashSet();
                }

                string w = $"ffmpeg could not use subtitle stream(s) {string.Join(", ", ids.Select(i => $"0x{i:x2}"))}; encoded without them ({ex.Tail.LastOrDefault()})";
                warnings.Add(w);
                _progress.Warning($"{name}: {w}");
                t = t with { Subtitles = t.Subtitles.Select(s => ids.Contains(s.StreamId) ? s with { Keep = false } : s).ToList() };
            }
        }

        // Where each part lands in the joined file.
        var timings = new List<PartTiming>();
        long offset = 0;
        foreach (var p in parts)
        {
            timings.Add(new PartTiming(offset, p.FirstPts, (long)Math.Round(p.StartTime.TotalMilliseconds)));
            offset += (long)Math.Round(p.Duration.TotalMilliseconds);
        }

        var entry = TitleTimeMap.Compressed(t, pgc, timings);
        _progress.Stage(name, parts.Count > 1 ? $"joining {parts.Count} parts" : "adding chapters and labels");
        string chapters = Path.Combine(dir, "chapters.ffmeta");
        var total = TimeSpan.FromMilliseconds(offset);
        ChapterWriter.Write(entry.Chapters.Select(c => TimeSpan.FromMilliseconds(c)).ToList(), total, chapters);
        string output = Path.Combine(dir, t.FileName);
        await PartConcatenator.JoinAsync(_settings.FfmpegPath, parts, chapters, TrackLabeler.Label(t), _volumeTitle, output, ct).ConfigureAwait(false);

        long bytes = new FileInfo(output).Length;
        state.MarkTitleDone(new TitleRecord(t.FileName, output, bytes, entry, warnings));
        foreach (var p in parts)
        {
            File.Delete(p.File); // the joined file has it all; keeps the work folder small
        }

        return new EncodedTitle(t, entry, output, bytes, warnings);
    }

    /// <summary>The ffmpeg commands this title would run (for --dry-run), without stream checks.</summary>
    public IEnumerable<string> DryRun(PlannedTitle t)
    {
        ArgumentNullException.ThrowIfNull(t);
        if (t.Mode == TitleMode.Original)
        {
            yield return $"# {t.FileName}: kept as MPEG-2 (original), nothing to encode";
            yield break;
        }

        string dir = Path.Combine(_workDir, Path.GetFileNameWithoutExtension(t.FileName));
        for (int i = 0; i < t.Runs.Count; i++)
        {
            var job = new PartJob(t, i, _settings, Path.Combine(dir, $"part-{i:00}.mkv"), () => _openVobs(t.Vts),
                FirstPts: PartEncoder.FirstPts(t, t.Runs[i], () => _openVobs(t.Vts)));
            var range = VobFeeder.RangesOf(t.Runs[i]);
            yield return $"# {t.FileName} part {i + 1}/{t.Runs.Count}: cells {string.Join(',', t.Runs[i].CellNumbers)}, sectors {string.Join(' ', range.Select(r => $"{r.First}-{r.Last}"))} on stdin";
            yield return FfmpegCommandBuilder.ToShellString([_settings.FfmpegPath, .. PartEncoder.Arguments(job, job.Output)]);
        }

        var parts = Enumerable.Range(0, t.Runs.Count).Select(i => Path.Combine(dir, $"part-{i:00}.mkv")).ToList();
        yield return FfmpegCommandBuilder.ToShellString(
            [_settings.FfmpegPath, .. FfmpegCommandBuilder.Concat(Path.Combine(dir, "parts.txt"), Path.Combine(dir, "chapters.ffmeta"), TrackLabeler.Label(t), _volumeTitle, Path.Combine(dir, t.FileName))]);
    }

    /// <summary>
    /// Drops kept audio streams that are missing from some run (parts must have the same streams to
    /// be joined), and kept subtitle streams with no unit anywhere in the title. Subtitle streams
    /// missing from only some runs stay: the feeder writes an invisible unit at each part's start.
    /// </summary>
    internal static PlannedTitle DropAbsentTracks(PlannedTitle t, IReadOnlyList<IReadOnlyDictionary<int, StreamPresence>> presence, List<string> warnings)
    {
        var audio = t.Audio.Select(a =>
        {
            if (!a.Keep)
            {
                return a;
            }

            int missing = presence.Count(p => !p.TryGetValue(a.StreamId, out var s) || s.Packs == 0);
            if (missing == 0)
            {
                return a;
            }

            warnings.Add(missing == presence.Count
                ? $"audio stream 0x{a.StreamId:x2} ({a.Title}) has no packs in this title; dropped"
                : $"audio stream 0x{a.StreamId:x2} ({a.Title}) is missing from {missing} of {presence.Count} parts; dropped");
            return a with { Keep = false, Default = false };
        }).ToList();

        if (audio.Count > 0 && !audio.Any(a => a.Default && a.Keep) && audio.FindIndex(a => a.Keep) is int first and >= 0)
        {
            audio[first] = audio[first] with { Default = true };
        }

        var subtitles = t.Subtitles.Select(s =>
        {
            if (!s.Keep || presence.Any(p => p.TryGetValue(s.StreamId, out var x) && x.Packs > 0))
            {
                return s;
            }

            warnings.Add($"subtitle stream 0x{s.StreamId:x2} ({s.Title}) has no packs in this title; dropped");
            return s with { Keep = false };
        }).ToList();

        return t with { Audio = audio, Subtitles = subtitles };
    }

    /// <summary>The probe window for a run: large enough to reach the first pack of every kept audio stream.</summary>
    internal static (long Bytes, long Microseconds) ProbeWindow(PlannedTitle t, CellRun run, IReadOnlyDictionary<int, StreamPresence> presence)
    {
        long latest = 0;
        int latestSector = -1;
        foreach (var a in t.Audio.Where(a => a.Keep).Select(a => a.StreamId).Append(0xE0))
        {
            if (presence.TryGetValue(a, out var p) && p.Packs > 0 && p.FirstOffset > latest)
            {
                latest = p.FirstOffset;
                latestSector = p.FirstSector;
            }
        }

        if (latest + ProbeMarginBytes <= DefaultProbeBytes)
        {
            return (0, 0);
        }

        double seconds = 0;
        if (run.Vobus.Count > 0)
        {
            var v = run.Vobus.LastOrDefault(x => x.Sector <= latestSector);
            seconds = Math.Max(0, ((long)v.StartPtm - run.Vobus[0].StartPtm) / 90000.0);
        }

        long us = seconds + 30 > DefaultAnalyzeSeconds ? (long)((seconds + 30) * 1e6) : 0;
        return (latest + ProbeMarginBytes, us);
    }

    private static bool LooksLikeSubtitleTrouble(FfmpegException ex) =>
        ex.Tail.Any(l => l.Contains("0:i:0x2", StringComparison.Ordinal) || l.Contains("0:i:0x3", StringComparison.Ordinal)
                         || l.Contains("palette", StringComparison.OrdinalIgnoreCase) || l.Contains("dvd_subtitle", StringComparison.Ordinal)
                         || l.Contains("dvdsub", StringComparison.Ordinal));

    /// <summary>A resumed title: its tracks marked kept as the recorded entry has them.</summary>
    private static PlannedTitle Rekeep(PlannedTitle t, ConvertedTitle entry)
    {
        var audio = entry.Audio.Select(a => a.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var subs = entry.Subtitles.Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return t with
        {
            Audio = t.Audio.Select(a => a with { Keep = audio.Contains($"0x{a.StreamId:x2}") }).ToList(),
            Subtitles = t.Subtitles.Select(s => s with { Keep = subs.Contains($"0x{s.StreamId:x2}") }).ToList()
        };
    }

    private async Task<List<PartResult>> EncodePartsAsync(
        WorkState state,
        PlannedTitle t,
        IReadOnlyList<IReadOnlyDictionary<int, StreamPresence>> presence,
        string dir,
        string name,
        CancellationToken ct)
    {
        string tracks = string.Join('-', t.Audio.Concat(t.Subtitles).Where(x => x.Keep).Select(x => x.StreamId.ToString("x2", CultureInfo.InvariantCulture)));
        var parts = new List<PartResult>();
        double before = 0;
        for (int i = 0; i < t.Runs.Count; i++)
        {
            var run = t.Runs[i];
            string key = $"{t.FileName}/part-{i:00}/{t.Content}/{tracks}";
            string file = Path.Combine(dir, $"part-{i:00}.mkv");
            double runSeconds = run.Vobus.Count > 0 ? ((long)run.Vobus[^1].EndPtm - run.Vobus[0].StartPtm) / 90000.0 : 0;
            if (state.FinishedPart(key) is { } rec && rec.File == file)
            {
                parts.Add(new PartResult(i, file, rec.Bytes, TimeSpan.FromMilliseconds(rec.DurationMs), TimeSpan.FromMilliseconds(rec.StartTimeMs), rec.FirstPts));
                before += runSeconds;
                continue;
            }

            var (probe, analyze) = ProbeWindow(t, run, presence[i]);
            _progress.Stage(name, t.Runs.Count > 1 ? $"encoding part {i + 1}/{t.Runs.Count}" : "encoding");
            long? origin = await Task.Run(() => PartEncoder.FirstPts(t, run, () => _openVobs(t.Vts)), ct).ConfigureAwait(false);
            var job = new PartJob(t, i, _settings, file, () => _openVobs(t.Vts), probe, analyze, origin);
            double offset = before;
            var result = await PartEncoder.EncodeAsync(job, (s, speed) => _progress.Progress(name, offset + s, speed), ct).ConfigureAwait(false);
            state.MarkPartDone(new PartRecord(
                key,
                file,
                result.Bytes,
                (long)Math.Round(result.Duration.TotalMilliseconds),
                (long)Math.Round(result.StartTime.TotalMilliseconds),
                result.FirstPts));
            parts.Add(result);
            before += runSeconds;
        }

        return parts;
    }

    /// <summary>Per stream key: packs in the run and where the first one is, in bytes fed.</summary>
    private Dictionary<int, StreamPresence> ScanRun(int vts, CellRun run, CancellationToken ct)
    {
        var result = new Dictionary<int, StreamPresence>();
        using var vobs = _openVobs(vts);
        var buffer = new byte[VobFeeder.ChunkSectors * 2048];
        long offset = 0;
        foreach (var range in VobFeeder.RangesOf(run))
        {
            for (int sector = range.First; sector <= range.Last;)
            {
                ct.ThrowIfCancellationRequested();
                int got = vobs.Read(sector, Math.Min(VobFeeder.ChunkSectors, range.Last - sector + 1), buffer);
                if (got <= 0)
                {
                    throw new IOException($"VTS {vts}: the title VOBs end early at sector {sector}.");
                }

                for (int i = 0; i < got; i++)
                {
                    var (kind, key) = PsBlock.Classify(buffer.AsSpan(i * 2048, 2048));
                    if (kind is PsBlockKind.Video or PsBlockKind.Audio or PsBlockKind.Subpicture)
                    {
                        result[key] = result.TryGetValue(key, out var p)
                            ? p with { Packs = p.Packs + 1 }
                            : new StreamPresence(1, offset, sector + i);
                    }

                    offset += 2048;
                }

                sector += got;
            }
        }

        return result;
    }
}
