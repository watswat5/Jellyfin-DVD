using System.Globalization;
using DvdMenus.Convert.Analysis;
using DvdMenus.Core.Disc;
using DvdMenus.Core.Dvd;

namespace DvdMenus.Convert.Encoding;

/// <summary>An encoded part: one run of cells in its own Matroska file.</summary>
/// <param name="FirstPts">The input PTS (90 kHz) that ffmpeg took as time 0, as the feeder saw it.</param>
public sealed record PartResult(int Index, string File, long Bytes, TimeSpan Duration, TimeSpan StartTime, long FirstPts);

/// <summary>Everything one part encode needs.</summary>
/// <param name="Title">The title, with the tracks this encode keeps.</param>
/// <param name="OpenVobs">Opens the title VOB set (each part reads through its own reader).</param>
/// <param name="ProbeBytes">ffmpeg's probe window; 0 for the builder's default.</param>
/// <param name="AnalyzeMicroseconds">ffmpeg's analyse duration; 0 for the builder's default.</param>
/// <param name="FirstPts">The input PTS that will be time 0 of the part (see <see cref="PartEncoder.FirstPts"/>), for the keyframe times.</param>
public sealed record PartJob(
    PlannedTitle Title,
    int Index,
    EncoderSettings Settings,
    string Output,
    Func<TitleVobs> OpenVobs,
    long ProbeBytes = 0,
    long AnalyzeMicroseconds = 0,
    long? FirstPts = null);

/// <summary>
/// Runs ffmpeg for one continuous run of cells: <see cref="FfmpegCommandBuilder.Part"/> fed by
/// <see cref="VobFeeder"/>, with progress from <c>-progress pipe:2</c>.
/// </summary>
public static class PartEncoder
{
    /// <summary>The ffmpeg arguments of a part (also what --dry-run prints).</summary>
    public static List<string> Arguments(PartJob job, string output)
    {
        ArgumentNullException.ThrowIfNull(job);
        var run = job.Title.Runs[job.Index];
        return FfmpegCommandBuilder.Part(job.Title, run, job.Settings, output, TitleTimeMap.KeyframeTimes(run, job.FirstPts), job.ProbeBytes, job.AnalyzeMicroseconds);
    }

    /// <summary>
    /// The PTS ffmpeg will take as time 0 of a part: the feeder's <see cref="FeedResult.FirstPts"/> for
    /// the start of the run (a dry feed of its first sectors). ffmpeg's -force_key_frames times count
    /// from there, which can be a few frames before the run's first VOBU.
    /// </summary>
    public static long? FirstPts(PlannedTitle t, CellRun run, Func<TitleVobs> openVobs)
    {
        ArgumentNullException.ThrowIfNull(openVobs);
        const int Sectors = 2048;
        var ranges = new List<SectorRange>();
        int left = Sectors;
        foreach (var r in VobFeeder.RangesOf(run))
        {
            if (left <= 0)
            {
                break;
            }

            var cut = new SectorRange(r.First, Math.Min(r.Last, r.First + left - 1));
            ranges.Add(cut);
            left -= cut.Count;
        }

        using var vobs = openVobs();
        return VobFeeder.Feed(vobs.Read, ranges, Stream.Null, Options(t), CancellationToken.None).FirstPts;
    }

    /// <summary>
    /// Encodes the part to <see cref="PartJob.Output"/> (written as a temporary file, renamed when
    /// complete) and probes the result.
    /// </summary>
    /// <param name="progress">Seconds of the part encoded so far, and ffmpeg's speed.</param>
    /// <exception cref="FfmpegException">ffmpeg failed; the message has its last lines.</exception>
    public static async Task<PartResult> EncodeAsync(PartJob job, Action<double, double?>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        var t = job.Title;
        var run = t.Runs[job.Index];
        string temp = job.Output + ".partial.mkv";
        var args = Arguments(job, temp);
        var options = Options(t);

        FeedResult? fed = null;
        double? speed = null;
        await FfmpegProcess.RunAsync(
            job.Settings.FfmpegPath,
            args,
            stdin =>
            {
                using var vobs = job.OpenVobs();
                fed = VobFeeder.Feed(vobs.Read, VobFeeder.RangesOf(run), stdin, options, ct);
            },
            line =>
            {
                if (line.StartsWith("speed=", StringComparison.Ordinal)
                    && double.TryParse(line.AsSpan(6).TrimEnd('x'), NumberStyles.Float, CultureInfo.InvariantCulture, out double sp))
                {
                    speed = sp;
                }
                else if (line.StartsWith("out_time_us=", StringComparison.Ordinal)
                         && long.TryParse(line.AsSpan(12), NumberStyles.Integer, CultureInfo.InvariantCulture, out long us) && us > 0)
                {
                    progress?.Invoke(us / 1e6, speed);
                }
            },
            ct,
            $"ffmpeg ({t.FileName} part {job.Index + 1})").ConfigureAwait(false);

        var probe = await FfmpegProcess.ProbeAsync(job.Settings.FfmpegPath, temp, ct).ConfigureAwait(false);
        File.Move(temp, job.Output, overwrite: true);
        long firstPts = fed?.FirstPts ?? (run.Vobus.Count > 0 ? run.Vobus[0].StartPtm : 0);
        return new PartResult(job.Index, job.Output, new FileInfo(job.Output).Length, probe.Duration, probe.StartTime, firstPts);
    }

    private static FeedOptions Options(PlannedTitle t)
    {
        var kept = new HashSet<int>(t.Audio.Concat(t.Subtitles).Where(x => x.Keep).Select(x => x.StreamId));
        return new FeedOptions
        {
            Keep = (kind, key) => kind is PsBlockKind.Video or PsBlockKind.Nav || kept.Contains(key),
            InjectSubtitles = t.Subtitles.Where(s => s.Keep).Select(s => s.StreamId).ToList()
        };
    }
}
