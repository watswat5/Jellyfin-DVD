using System.Globalization;
using System.Text.RegularExpressions;
using DvdMenus.Convert.Encoding;
using DvdMenus.Core.Disc;
using DvdMenus.Core.Dvd;

namespace DvdMenus.Convert.Analysis;

/// <summary>What ffmpeg's idet and showinfo saw in one sampled span.</summary>
/// <param name="Frames">Frames showinfo printed.</param>
/// <param name="RepeatFlagged">Frames whose duration is about 1.5 frames: the MPEG-2 repeat_first_field flag (soft telecine).</param>
public sealed record SpanStats(
    int Frames,
    int RepeatFlagged,
    int Tff,
    int Bff,
    int Progressive,
    int Undetermined,
    int RepeatedNeither,
    int RepeatedTop,
    int RepeatedBottom)
{
    /// <summary>Share of frames with the repeat flag.</summary>
    public double RepeatFlagShare => Frames == 0 ? 0 : (double)RepeatFlagged / Frames;

    /// <summary>Share of decided frames idet's multi-frame detection found interlaced.</summary>
    public double InterlacedShare => Tff + Bff + Progressive == 0 ? 0 : (double)(Tff + Bff) / (Tff + Bff + Progressive);

    /// <summary>Share of frames in which idet found a field repeated from the previous frame (hard 3:2 pulldown).</summary>
    public double RepeatedFieldShare => RepeatedNeither + RepeatedTop + RepeatedBottom == 0
        ? 0
        : (double)(RepeatedTop + RepeatedBottom) / (RepeatedNeither + RepeatedTop + RepeatedBottom);
}

/// <summary>One sampled span and what it was classified as.</summary>
public sealed record SpanResult(TimeSpan Start, TimeSpan Length, SpanStats Stats, ContentType Content);

/// <summary>
/// Decides per title whether the video is film (hard telecine), soft telecine, progressive or
/// interlaced, by sampling three spans through ffmpeg's <c>idet</c> and <c>showinfo</c> filters.
/// </summary>
public static class ContentTypeDetector
{
    /// <summary>Length of each sampled span.</summary>
    public static readonly TimeSpan SpanLength = TimeSpan.FromSeconds(20);

    /// <summary>Where the spans start, as fractions of the title.</summary>
    public static readonly double[] SpanPositions = [0.10, 0.50, 0.85];

    /// <summary>Titles shorter than this get one span from their start.</summary>
    public static readonly TimeSpan ShortTitle = TimeSpan.FromSeconds(60);

    /// <summary>Spans with fewer frames than this say nothing.</summary>
    public const int MinFrames = 10;

    /// <summary>Soft telecine: at least this share of frames carry the repeat flag (2 of 4 in 3:2 pulldown).</summary>
    public const double SoftTelecineMinRepeatFlags = 0.30;

    /// <summary>Below this share of repeat-flagged frames, the flags are noise (edits, stray frames).</summary>
    public const double MaxStrayRepeatFlags = 0.05;

    /// <summary>Soft telecine and progressive: at most this share of frames look interlaced.</summary>
    public const double ProgressiveMaxInterlaced = 0.15;

    /// <summary>Hard telecine: at least this share of frames repeat a field (2 of 5 in 3:2 pulldown).</summary>
    public const double FilmMinRepeatedFields = 0.15;

    /// <summary>Interlaced video: at least this share of frames look interlaced...</summary>
    public const double InterlacedMinShare = 0.30;

    /// <summary>...and at most this share repeat a field.</summary>
    public const double InterlacedMaxRepeatedFields = 0.05;

    private static readonly Regex MultiFrame = new(@"Multi frame detection:\s*TFF:\s*(\d+)\s*BFF:\s*(\d+)\s*Progressive:\s*(\d+)\s*Undetermined:\s*(\d+)", RegexOptions.Compiled);

    private static readonly Regex Repeated = new(@"Repeated Fields:\s*Neither:\s*(\d+)\s*Top:\s*(\d+)\s*Bottom:\s*(\d+)", RegexOptions.Compiled);

    private static readonly Regex ShowInfo = new(@"\bn:\s*\d+\s+pts:\s*-?\d+\s+pts_time:\S+\s+duration:\s*-?\d+\s+duration_time:([0-9.eE+-]+)", RegexOptions.Compiled);

    /// <summary>The ffmpeg arguments that analyse one span of video fed on stdin.</summary>
    public static List<string> Command() =>
    [
        "-hide_banner", "-nostats", "-loglevel", "info",
        "-fflags", "+genpts", "-probesize", "16M", "-analyzeduration", "30M",
        "-f", "mpeg", "-i", "pipe:0",
        "-map", "0:i:0x1e0", "-vf", "idet,showinfo=checksum=0", "-f", "null", "-"
    ];

    /// <summary>Samples a title and classifies it; returns the title's type and what each span showed.</summary>
    /// <param name="openVobs">Opens the title VOB set of the title's VTS (each call its own reader).</param>
    public static async Task<(ContentType Content, IReadOnlyList<SpanResult> Spans)> DetectAsync(
        PlannedTitle t,
        Func<TitleVobs> openVobs,
        string ffmpegPath,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(t);
        ArgumentNullException.ThrowIfNull(openVobs);
        var spans = new List<SpanResult>();
        foreach (var (start, length) in Spans(t.Duration))
        {
            var ranges = SpanRanges(t, start, length);
            if (ranges.Count == 0)
            {
                continue;
            }

            var lines = new List<string>();
            try
            {
                await FfmpegProcess.RunAsync(
                    ffmpegPath,
                    Command(),
                    stdin =>
                    {
                        using var vobs = openVobs();
                        VobFeeder.Feed(vobs.Read, ranges, stdin, new FeedOptions { Keep = (kind, _) => kind == PsBlockKind.Video }, ct);
                    },
                    line =>
                    {
                        lock (lines)
                        {
                            lines.Add(line);
                        }
                    },
                    ct,
                    "ffmpeg (idet)").ConfigureAwait(false);
            }
            catch (FfmpegException)
            {
                continue; // a span ffmpeg cannot read tells nothing; the others decide
            }

            var stats = Parse(lines);
            spans.Add(new SpanResult(start, length, stats, Classify(stats)));
        }

        return (Combine(spans.Select(s => s.Content)), spans);
    }

    /// <summary>The spans to sample for a title of this length: (start, length) in title time.</summary>
    public static List<(TimeSpan Start, TimeSpan Length)> Spans(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero)
        {
            return [];
        }

        if (duration < ShortTitle)
        {
            return [(TimeSpan.Zero, duration < SpanLength ? duration : SpanLength)];
        }

        return SpanPositions.Select(p => (duration * p, SpanLength)).ToList();
    }

    /// <summary>Parses the stderr lines of <see cref="Command"/>.</summary>
    public static SpanStats Parse(IEnumerable<string> lines)
    {
        int frames = 0, repeat = 0;
        int tff = 0, bff = 0, prog = 0, und = 0, neither = 0, top = 0, bottom = 0;
        var durations = new List<double>();
        foreach (var line in lines)
        {
            if (ShowInfo.Match(line) is { Success: true } si)
            {
                frames++;
                if (double.TryParse(si.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && d > 0)
                {
                    durations.Add(d);
                }

                continue;
            }

            if (MultiFrame.Match(line) is { Success: true } m)
            {
                tff = Int(m, 1);
                bff = Int(m, 2);
                prog = Int(m, 3);
                und = Int(m, 4);
            }
            else if (Repeated.Match(line) is { Success: true } r)
            {
                neither = Int(r, 1);
                top = Int(r, 2);
                bottom = Int(r, 3);
            }
        }

        if (durations.Count > 0)
        {
            // The plain frame duration is the shortest; a repeated field makes a frame 1.5 times as long.
            double frame = durations.Min();
            repeat = durations.Count(d => d > frame * 1.25);
        }

        return new SpanStats(frames, repeat, tff, bff, prog, und, neither, top, bottom);
    }

    /// <summary>Classifies one span; <see cref="ContentType.Unknown"/> when it has too few frames.</summary>
    public static ContentType Classify(SpanStats s)
    {
        ArgumentNullException.ThrowIfNull(s);
        if (s.Frames < MinFrames)
        {
            return ContentType.Unknown;
        }

        if (s.RepeatFlagShare >= SoftTelecineMinRepeatFlags)
        {
            return s.InterlacedShare <= ProgressiveMaxInterlaced ? ContentType.SoftTelecine : ContentType.Mixed;
        }

        if (s.RepeatFlagShare > MaxStrayRepeatFlags)
        {
            return ContentType.Mixed;
        }

        if (s.RepeatedFieldShare >= FilmMinRepeatedFields)
        {
            return ContentType.Film;
        }

        if (s.InterlacedShare >= InterlacedMinShare && s.RepeatedFieldShare <= InterlacedMaxRepeatedFields)
        {
            return ContentType.Interlaced;
        }

        return s.InterlacedShare <= ProgressiveMaxInterlaced ? ContentType.Progressive : ContentType.Mixed;
    }

    /// <summary>The title's type from its spans: their common type, or Mixed if they disagree.</summary>
    public static ContentType Combine(IEnumerable<ContentType> spans)
    {
        var known = spans.Where(c => c != ContentType.Unknown).Distinct().ToList();
        return known.Count switch
        {
            0 => ContentType.Unknown,
            1 => known[0],
            _ => ContentType.Mixed
        };
    }

    /// <summary>
    /// The sectors that hold title time [start, start + length), cut to whole VOBUs and to the run
    /// the start falls in (a span never crosses a timestamp jump).
    /// </summary>
    internal static List<SectorRange> SpanRanges(PlannedTitle t, TimeSpan start, TimeSpan length)
    {
        long runOffset = 0; // 90 kHz ticks of title time before this run
        foreach (var run in t.Runs)
        {
            if (run.Vobus.Count == 0)
            {
                continue;
            }

            uint first = run.Vobus[0].StartPtm;
            long runLength = (long)run.Vobus[^1].EndPtm - first;
            long from = (long)(start.TotalSeconds * 90000) - runOffset;
            if (from >= runLength && run != t.Runs[^1])
            {
                runOffset += Math.Max(0, runLength);
                continue;
            }

            from = Math.Clamp(from, 0, Math.Max(0, runLength - 1));
            long to = from + (long)(length.TotalSeconds * 90000);
            int i = 0;
            while (i + 1 < run.Vobus.Count && (long)run.Vobus[i + 1].StartPtm - first <= from)
            {
                i++;
            }

            int j = i;
            while (j < run.Vobus.Count && (long)run.Vobus[j].StartPtm - first < to)
            {
                j++;
            }

            int firstSector = run.Vobus[i].Sector;
            int lastSector = j < run.Vobus.Count ? run.Vobus[j].Sector - 1 : int.MaxValue;
            var ranges = new List<SectorRange>();
            foreach (var cell in run.Cells)
            {
                int a = Math.Max(cell.FirstSector, firstSector);
                int b = Math.Min(cell.LastSector, lastSector);
                if (a <= b)
                {
                    ranges.Add(new SectorRange(a, b));
                }
            }

            return ranges;
        }

        return [];
    }

    private static int Int(Match m, int group) => int.Parse(m.Groups[group].Value, CultureInfo.InvariantCulture);
}
