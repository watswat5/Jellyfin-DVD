using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace DvdMenus.Core.Streaming;

/// <summary>What one run encodes. Decided by the session when the run starts.</summary>
public sealed record RunSettings
{
    /// <summary>The single audio track forwarded (see <see cref="Dvd.PsBlock"/>), if any.</summary>
    public int? AudioKey { get; init; }

    /// <summary>The single subpicture (subtitle) stream forwarded and burned in, if any.</summary>
    public int? SubtitleKey { get; init; }

    /// <summary>Show only subtitles the disc marks as forced (subtitles are "off").</summary>
    public bool ForcedSubtitlesOnly { get; init; }

    /// <summary>The disc's 16 subtitle colours as comma-separated RRGGBB, when known.</summary>
    public string? Palette { get; init; }

    /// <summary>The run is a single still frame.</summary>
    public bool StillOnly { get; init; }

    /// <summary>
    /// Video (with subtitles) and audio reach ffmpeg through separate pipes, so the video can end
    /// while the audio carries on: menus and slideshows often show a few frames and then only
    /// music. The last picture is then held, paced by the audio. Runs without audio, and stills,
    /// use one pipe; their video sets the pace.
    /// </summary>
    public bool SplitVideo => AudioKey.HasValue && !StillOnly;
}

/// <summary>
/// One ffmpeg process: DVD program stream in on stdin, HLS segments out on disk.
/// A session uses many of these back to back, one per stretch of uniform content.
/// </summary>
public sealed class FfmpegRun : IDisposable
{
    private readonly Process _process;
    private readonly ILogger _log;
    private readonly PipeWriter _main;
    private readonly PipeWriter? _video;
    private readonly Native.VideoPipe? _videoPipe;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Queue<string> _lastErrors = new();

    private FfmpegRun(Process process, ILogger log, string prefix, int cc, RunSettings settings, Native.VideoPipe? videoPipe)
    {
        _process = process;
        _log = log;
        Prefix = prefix;
        Cc = cc;
        Settings = settings;
        _main = new PipeWriter($"ffmpeg {prefix} stdin", () => process.StandardInput.BaseStream);
        if (videoPipe is not null)
        {
            _videoPipe = videoPipe;
            _video = new PipeWriter($"ffmpeg {prefix} video", videoPipe.OpenWriter);
        }
    }

    public string Prefix { get; }

    public int Cc { get; }

    public RunSettings Settings { get; }

    public int? AudioKey => Settings.AudioKey;

    public int? SubtitleKey => Settings.SubtitleKey;

    /// <summary>True when ffmpeg ended by itself with an error (not when we killed it).</summary>
    public bool ExitedWithError { get; private set; }

    /// <summary>Milliseconds of content handed to ffmpeg so far, for pacing.</summary>
    public long ContentMs { get; set; }

    /// <summary>Time the session spent paused during this run; excluded from pacing.</summary>
    public long PausedMs { get; set; }

    public long ElapsedMs => _clock.ElapsedMilliseconds - PausedMs;

    public bool Failed { get; private set; }

    /// <summary>True once <see cref="EndVideo"/> was called: the picture is held from here on.</summary>
    public bool VideoEnded => _video?.Completed ?? false;

    /// <summary>True when video has been written in this run.</summary>
    public bool HasVideo { get; private set; }

    public static FfmpegRun Start(
        string ffmpegPath,
        string directory,
        string prefix,
        int cc,
        RunSettings settings,
        ILogger log)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            WorkingDirectory = directory,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = false,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        var videoPipe = settings.SplitVideo ? new Native.VideoPipe(directory, prefix) : null;

        foreach (var arg in BuildArguments(prefix, settings, videoPipe?.Path))
        {
            psi.ArgumentList.Add(arg);
        }

        var process = new Process { StartInfo = psi, EnableRaisingEvents = false };
        try
        {
            process.Start();
        }
        catch
        {
            videoPipe?.Dispose();
            process.Dispose();
            throw;
        }

        var run = new FfmpegRun(process, log, prefix, cc, settings, videoPipe);
        process.ErrorDataReceived += run.OnStderr;
        process.BeginErrorReadLine();
        return run;
    }

    /// <summary>
    /// Queues one block for the input it belongs to. Returns false if ffmpeg has gone away.
    /// Video after <see cref="EndVideo"/> is dropped; the session starts a new run for it.
    /// </summary>
    public bool Write(byte[] buffer, int count)
    {
        if (Failed || _main.Failed || (_video?.Failed ?? false))
        {
            Fail();
            return false;
        }

        var kind = Dvd.PsBlock.Classify(buffer.AsSpan(0, count)).Kind;
        var target = _main;
        if (_video is not null && kind != Dvd.PsBlockKind.Audio)
        {
            if (_video.Completed)
            {
                return true;
            }

            target = _video;
        }

        if (!target.Write(buffer, count))
        {
            Fail();
            return false;
        }

        HasVideo |= kind == Dvd.PsBlockKind.Video;
        return true;
    }

    /// <summary>The disc stopped sending video: hold the last picture while the audio plays on.</summary>
    public void EndVideo()
    {
        _video?.Complete();
    }

    /// <summary>Lets ffmpeg encode what it has and write its last segment.</summary>
    public void Finish()
    {
        CloseStdin();
        if (!_process.WaitForExit(10_000))
        {
            _log.LogWarning("ffmpeg run {Prefix} did not finish in time; killing it", Prefix);
            Kill();
            return;
        }

        if (_process.ExitCode != 0)
        {
            ExitedWithError = true;
            _log.LogWarning("ffmpeg run {Prefix} exited with code {Code}: {Tail}", Prefix, _process.ExitCode, ErrorTail());
        }
    }

    /// <summary>Drops whatever is in flight. Used when the viewer jumped somewhere else.</summary>
    public void Kill()
    {
        CloseStdin();
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(3_000);
            }
        }
        catch (InvalidOperationException)
        {
            // already gone
        }

        ReleaseVideoWriter();
    }

    public void Dispose()
    {
        Kill();
        _process.Dispose();
        _videoPipe?.Dispose();
    }

    private static IEnumerable<string> BuildArguments(string prefix, RunSettings settings, string? videoPath)
    {
        if (videoPath is not null)
        {
            return BuildSplitArguments(prefix, settings, videoPath);
        }

        bool hasAudio = settings.AudioKey.HasValue;
        bool hasSubtitles = settings.SubtitleKey.HasValue;

        var args = new List<string>
        {
            "-hide_banner", "-loglevel", "warning",
            "-fflags", "+genpts+discardcorrupt",
            "-probesize", "1500000", "-analyzeduration", "1500000"
        };

        if (hasSubtitles)
        {
            // Options for the DVD subtitle decoder: the disc's colours, and whether to show
            // everything or only what the disc forces on screen.
            if (settings.Palette is not null)
            {
                args.AddRange(["-palette", settings.Palette]);
            }

            args.AddRange(["-forced_subs_only", settings.ForcedSubtitlesOnly ? "1" : "0"]);
        }

        args.AddRange(["-f", "mpeg", "-i", "pipe:0"]);

        if (!hasAudio)
        {
            // Every run carries an audio track, so players never see one appear or vanish.
            args.AddRange(["-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo"]);
        }

        // Deinterlace only flagged frames, draw subtitles on the original frame (they are
        // authored for it), then stretch anamorphic DVD pixels to square ones. Nothing is
        // cropped or padded, so button rectangles stay proportional.
        string filter = "[0:v:0]yadif=mode=0:deint=1[vd];";
        filter += hasSubtitles ? "[vd][0:s:0]overlay=eof_action=pass[vo];" : "[vd]null[vo];";
        filter += "[vo]scale=trunc(ih*dar/2)*2:ih,setsar=1";
        if (settings.StillOnly)
        {
            // A still is a single frame; hold it long enough to make a playable segment.
            filter += ",tpad=stop_mode=clone:stop_duration=1";
        }

        filter += "[v]";

        args.AddRange(
        [
            "-filter_complex", filter,
            "-map", "[v]",
            "-map", hasAudio ? "0:a:0" : "1:a:0"
        ]);
        args.AddRange(EncoderArguments);

        if (!hasAudio)
        {
            args.Add("-shortest");
        }

        args.AddRange(HlsArguments(prefix));
        return args;
    }

    private static List<string> BuildSplitArguments(string prefix, RunSettings settings, string videoPath)
    {
        string[] probe =
        [
            "-fflags", "+genpts+discardcorrupt",
            "-probesize", "1500000", "-analyzeduration", "1500000"
        ];

        var args = new List<string> { "-hide_banner", "-loglevel", "warning" };

        // Input 0: the audio track, on stdin.
        args.AddRange(probe);
        args.AddRange(["-f", "mpeg", "-i", "pipe:0"]);

        // Input 1: video and the subtitle stream, on the FIFO.
        args.AddRange(probe);
        bool hasSubtitles = settings.SubtitleKey.HasValue;
        if (hasSubtitles)
        {
            if (settings.Palette is not null)
            {
                args.AddRange(["-palette", settings.Palette]);
            }

            args.AddRange(["-forced_subs_only", settings.ForcedSubtitlesOnly ? "1" : "0"]);
        }

        args.AddRange(["-f", "mpeg", "-i", videoPath]);

        // The picture is processed as in a one-pipe run, then held: once the video input ends,
        // tpad repeats the last frame. A tiny, fully transparent clip drawn from the audio is laid
        // over it; the overlay only moves on as far as that clip has got, so held frames come at
        // the pace of the audio, and the run ends with the audio. The DVD picture stays the main
        // input, so frame size and aspect ratio are the disc's own.
        string filter =
            "[0:a:0]asplit[a][ac];" +
            "[ac]showwaves=s=16x16:rate=60,format=yuva420p,colorchannelmixer=aa=0[clock];" +
            "[1:v:0]yadif=mode=0:deint=1[vd];" +
            (hasSubtitles ? "[vd][1:s:0]overlay=eof_action=pass[vs];" : "[vd]null[vs];") +
            "[vs]tpad=stop_mode=clone:stop=-1[vh];" +
            "[vh][clock]overlay=eof_action=endall[vo];" +
            "[vo]scale=trunc(ih*dar/2)*2:ih,setsar=1[v]";

        args.AddRange(["-filter_complex", filter, "-map", "[v]", "-map", "[a]"]);
        args.AddRange(EncoderArguments);
        args.AddRange(HlsArguments(prefix));
        return args;
    }

    private static readonly string[] EncoderArguments =
    [
        "-c:v", "libx264", "-preset", "veryfast", "-tune", "zerolatency",
        "-crf", "20", "-pix_fmt", "yuv420p",
        "-force_key_frames", "expr:gte(t,n_forced*1)", "-sc_threshold", "0",
        "-c:a", "aac", "-b:a", "160k", "-ac", "2", "-ar", "48000"
    ];

    private static string[] HlsArguments(string prefix) =>
    [
        "-f", "hls", "-hls_time", "1", "-hls_list_size", "0",
        "-hls_segment_type", "mpegts",
        "-hls_flags", "independent_segments+temp_file",
        "-hls_segment_filename", prefix + "_%05d.ts",
        prefix + ".m3u8"
    ];

    private void OnStderr(object sender, DataReceivedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(e.Data))
        {
            return;
        }

        lock (_lastErrors)
        {
            _lastErrors.Enqueue(e.Data);
            while (_lastErrors.Count > 8)
            {
                _lastErrors.Dequeue();
            }
        }

        _log.LogDebug("ffmpeg {Prefix}: {Line}", Prefix, e.Data);
    }

    private void Fail()
    {
        if (Failed)
        {
            return;
        }

        Failed = true;
        _log.LogWarning("ffmpeg run {Prefix} stopped accepting data: {Tail}", Prefix, ErrorTail());
    }

    private string ErrorTail()
    {
        lock (_lastErrors)
        {
            return string.Join(" | ", _lastErrors);
        }
    }

    /// <summary>Ends both inputs once what is queued has been written.</summary>
    private void CloseStdin()
    {
        _video?.Complete();
        _main.Complete();
    }

    /// <summary>A video writer can be stuck opening the pipe if ffmpeg died before opening its end.</summary>
    private void ReleaseVideoWriter()
    {
        if (_video is null || _videoPipe is null || _video.Join(0))
        {
            return;
        }

        _videoPipe.ReleaseWaitingWriter();
        _video.Join(1_000);
    }
}
