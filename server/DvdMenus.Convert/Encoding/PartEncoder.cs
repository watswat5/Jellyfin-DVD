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
public sealed record PartJob(
    PlannedTitle Title,
    int Index,
    EncoderSettings Settings,
    string Output,
    Func<TitleVobs> OpenVobs,
    long ProbeBytes = 0,
    long AnalyzeMicroseconds = 0);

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
        return FfmpegCommandBuilder.Part(job.Title, run, job.Settings, output, TitleTimeMap.KeyframeTimes(run), job.ProbeBytes, job.AnalyzeMicroseconds);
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
        var kept = new HashSet<int>(t.Audio.Concat(t.Subtitles).Where(x => x.Keep).Select(x => x.StreamId));
        var options = new FeedOptions
        {
            Keep = (kind, key) => kind is PsBlockKind.Video or PsBlockKind.Nav || kept.Contains(key),
            InjectSubtitles = t.Subtitles.Where(s => s.Keep).Select(s => s.StreamId).ToList()
        };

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
}
