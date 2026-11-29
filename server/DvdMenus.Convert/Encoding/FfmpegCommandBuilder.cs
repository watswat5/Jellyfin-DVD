using System.Globalization;
using System.Text;
using DvdMenus.Convert.Analysis;
using DvdMenus.Core.Disc.Ifo;

namespace DvdMenus.Convert.Encoding;

/// <summary>Pure builders of ffmpeg and ffprobe argument lists. No process is started here.</summary>
public static class FfmpegCommandBuilder
{
    private const string VideoStreamId = "0x1e0";

    /// <summary>
    /// Arguments that encode one cell run, fed as an MPEG program stream on stdin, to a Matroska part.
    /// </summary>
    /// <param name="keyframeTimes">Times in the part (not the title) at which a keyframe is forced.</param>
    /// <param name="probeBytes">ffmpeg's probe window in bytes; 0 for the default 64M. Larger when a kept stream starts late in the run.</param>
    /// <param name="analyzeMicroseconds">ffmpeg's analyse duration; 0 for the default 120 s.</param>
    public static List<string> Part(
        PlannedTitle t,
        CellRun run,
        EncoderSettings s,
        string output,
        IReadOnlyList<TimeSpan> keyframeTimes,
        long probeBytes = 0,
        long analyzeMicroseconds = 0)
    {
        ArgumentNullException.ThrowIfNull(run);
        var a = new List<string>
        {
            "-hide_banner", "-nostats", "-loglevel", "warning", "-progress", "pipe:2", "-y",
            "-fflags", "+genpts",
            "-probesize", probeBytes > 0 ? probeBytes.ToString(CultureInfo.InvariantCulture) : "64M",
            "-analyzeduration", analyzeMicroseconds > 0 ? analyzeMicroseconds.ToString(CultureInfo.InvariantCulture) : "120M"
        };

        var subs = t.Subtitles.Where(x => x.Keep).ToList();
        string? palette = subs.Count > 0 && t.Palette is { Length: 16 } ? SubtitlePalette.ToFfmpeg(t.Palette) : null;
        if (palette is not null)
        {
            // Decoder option: how the dvdsub decoder turns palette indices into colours. It must appear
            // before -i, and ffmpeg only accepts it when the stream is found while probing.
            a.AddRange(["-palette", palette]);
        }

        a.AddRange(["-f", "mpeg", "-i", "pipe:0", "-map", $"0:i:{VideoStreamId}"]);

        var audio = t.Audio.Where(x => x.Keep).ToList();
        foreach (var track in audio)
        {
            a.AddRange(["-map", Id(track.StreamId)]);
        }

        foreach (var track in subs)
        {
            a.AddRange(["-map", Id(track.StreamId)]);
        }

        a.AddRange(["-vf", VideoFilter(t)]);

        if (s.Codec == Codec.Av1)
        {
            int grain = GrainStrength(t.Content, s.Grain);
            a.AddRange(["-c:v", "libsvtav1", "-preset", s.EffectivePreset, "-crf", Inv(s.EffectiveCrf),
                        "-pix_fmt", "yuv420p10le",
                        "-svtav1-params", $"tune=0:film-grain={grain}:film-grain-denoise={(grain > 0 ? 1 : 0)}"]);
        }
        else
        {
            a.AddRange(["-c:v", "libx264", "-preset", s.EffectivePreset, "-crf", Inv(s.EffectiveCrf),
                        "-tune", "film", "-pix_fmt", "yuv420p"]);
        }

        a.AddRange(["-g", "240"]);
        if (keyframeTimes.Count > 0)
        {
            a.AddRange(["-force_key_frames", string.Join(',', keyframeTimes.Select(k => k.TotalSeconds.ToString("0.000", CultureInfo.InvariantCulture)))]);
        }

        if (audio.Count > 0)
        {
            a.AddRange(["-c:a", "copy"]);
            for (int i = 0; i < audio.Count; i++)
            {
                if (audio[i].AudioInfo?.Format == AudioFormat.Lpcm || audio[i].StreamId is >= 0xA0 and <= 0xA7)
                {
                    a.AddRange([$"-c:a:{i}", "flac"]);
                }
            }
        }

        if (subs.Count > 0)
        {
            a.AddRange(["-c:s", "dvdsub"]);
            if (palette is not null)
            {
                // Encoder option: the palette the dvdsub encoder stores in the stream header (it would
                // otherwise write a built-in test palette, and map the bitmaps to that).
                a.AddRange(["-palette", palette]);
            }
        }

        a.AddRange(["-max_muxing_queue_size", "4096", "-f", "matroska", output]);
        return a;
    }

    /// <summary>
    /// Arguments that join the parts listed in a concat-demuxer file into the final Matroska file, with
    /// chapters from <paramref name="chaptersFile"/> and the language, name and disposition of each stream.
    /// </summary>
    public static List<string> Concat(string listFile, string chaptersFile, IReadOnlyList<StreamLabel> labels, string title, string output)
    {
        var a = new List<string>
        {
            "-hide_banner", "-nostats", "-loglevel", "warning", "-y",
            "-f", "concat", "-safe", "0", "-i", listFile, "-i", chaptersFile,
            "-map", "0", "-map_metadata", "-1", "-map_chapters", "1", "-c", "copy"
        };

        foreach (var l in labels)
        {
            string sel = $"s:{l.Kind}:{l.OutputIndex}";
            a.AddRange(["-metadata:" + sel, "language=" + l.Language, "-metadata:" + sel, "title=" + l.Title]);
            string disposition = (l.Default, l.Forced) switch
            {
                (true, true) => "default+forced",
                (true, false) => "default",
                (false, true) => "forced",
                _ => "0"
            };
            a.AddRange([$"-disposition:{l.Kind}:{l.OutputIndex}", disposition]);
        }

        a.AddRange(["-metadata", "title=" + title, output]);
        return a;
    }

    /// <summary>Arguments for ffprobe to print start time, duration and the streams of a file as JSON.</summary>
    public static List<string> Probe(string path) =>
    [
        "-v", "error", "-show_entries", "format=start_time,duration:stream=index,codec_name,codec_type",
        "-of", "json", path
    ];

    /// <summary>The arguments as one shell command line, each quoted for a POSIX shell when needed.</summary>
    public static string ToShellString(IEnumerable<string> args) => string.Join(' ', args.Select(Quote));

    private static string Quote(string arg)
    {
        if (arg.Length > 0 && arg.All(c => char.IsAsciiLetterOrDigit(c) || "_@%+=:,./-".Contains(c)))
        {
            return arg;
        }

        var sb = new StringBuilder("'");
        foreach (char c in arg)
        {
            sb.Append(c == '\'' ? "'\\''" : c.ToString());
        }

        return sb.Append('\'').ToString();
    }

    private static string Id(int streamId) => $"0:i:0x{streamId:x}";

    private static string Inv(int n) => n.ToString(CultureInfo.InvariantCulture);

    private static int GrainStrength(ContentType content, GrainSetting g)
    {
        if (!g.Auto)
        {
            return g.Strength;
        }

        return content is ContentType.Film or ContentType.SoftTelecine or ContentType.Progressive ? 8 : 0;
    }

    private static string VideoFilter(PlannedTitle t)
    {
        bool pal = t.Video.Standard == VideoStandard.Pal;
        string? chain = t.Content switch
        {
            ContentType.Film => "fieldmatch=order=auto:combmatch=full,yadif=deint=interlaced" + (pal ? "" : ",decimate"),
            // The fps filter, not the -r output option: -r makes the first frame time 0 whatever its
            // timestamp, which puts the video up to a few frames ahead of the audio.
            ContentType.SoftTelecine => pal ? null : "fps=24000/1001",
            ContentType.Progressive => null,
            _ => "bwdif=mode=send_field:deint=all"
        };
        string dar = t.Video.Widescreen ? "setdar=16/9" : "setdar=4/3";
        return chain is null ? dar : chain + "," + dar;
    }
}
