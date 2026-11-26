using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace DvdMenus.Core.Streaming;

/// <summary>
/// One ffmpeg process: DVD program stream in on stdin, HLS segments out on disk.
/// A session uses many of these back to back, one per stretch of uniform content.
/// </summary>
public sealed class FfmpegRun : IDisposable
{
    private readonly Process _process;
    private readonly ILogger _log;
    private readonly Stream _stdin;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Queue<string> _lastErrors = new();
    private bool _stdinClosed;

    private FfmpegRun(Process process, ILogger log, string prefix, int cc, int? audioKey)
    {
        _process = process;
        _log = log;
        _stdin = process.StandardInput.BaseStream;
        Prefix = prefix;
        Cc = cc;
        AudioKey = audioKey;
    }

    public string Prefix { get; }

    public int Cc { get; }

    /// <summary>The single audio track forwarded to this run (see <see cref="Dvd.PsBlock"/>), if any.</summary>
    public int? AudioKey { get; }

    /// <summary>Milliseconds of content handed to ffmpeg so far, for pacing.</summary>
    public long ContentMs { get; set; }

    /// <summary>Time the session spent paused during this run; excluded from pacing.</summary>
    public long PausedMs { get; set; }

    public long ElapsedMs => _clock.ElapsedMilliseconds - PausedMs;

    public bool Failed { get; private set; }

    public static FfmpegRun Start(
        string ffmpegPath,
        string directory,
        string prefix,
        int cc,
        int? audioKey,
        bool stillOnly,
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

        foreach (var arg in BuildArguments(prefix, audioKey.HasValue, stillOnly))
        {
            psi.ArgumentList.Add(arg);
        }

        var process = new Process { StartInfo = psi, EnableRaisingEvents = false };
        process.Start();

        var run = new FfmpegRun(process, log, prefix, cc, audioKey);
        process.ErrorDataReceived += run.OnStderr;
        process.BeginErrorReadLine();
        return run;
    }

    /// <summary>Writes one block. Returns false if ffmpeg has gone away.</summary>
    public bool Write(byte[] buffer, int count)
    {
        if (Failed || _stdinClosed)
        {
            return false;
        }

        try
        {
            _stdin.Write(buffer, 0, count);
            return true;
        }
        catch (IOException)
        {
            Fail();
            return false;
        }
        catch (ObjectDisposedException)
        {
            Fail();
            return false;
        }
    }

    /// <summary>Lets ffmpeg encode what it has and write its last segment.</summary>
    public void Finish()
    {
        CloseStdin();
        if (!_process.WaitForExit(10_000))
        {
            _log.LogWarning("ffmpeg run {Prefix} did not finish in time; killing it", Prefix);
            Kill();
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
    }

    public void Dispose()
    {
        Kill();
        _process.Dispose();
    }

    private static IEnumerable<string> BuildArguments(string prefix, bool hasAudio, bool stillOnly)
    {
        string[] input =
        [
            "-hide_banner", "-loglevel", "warning",
            "-fflags", "+genpts+discardcorrupt",
            "-probesize", "1500000", "-analyzeduration", "1500000",
            "-f", "mpeg", "-i", "pipe:0"
        ];

        foreach (var a in input)
        {
            yield return a;
        }

        if (!hasAudio)
        {
            // Every run carries an audio track, so players never see one appear or vanish.
            yield return "-f";
            yield return "lavfi";
            yield return "-i";
            yield return "anullsrc=r=48000:cl=stereo";
        }

        yield return "-map";
        yield return "0:v:0";
        yield return "-map";
        yield return hasAudio ? "0:a:0" : "1:a:0";

        // Deinterlace only flagged frames, then stretch anamorphic DVD pixels to square
        // ones. Nothing is cropped or padded, so button rectangles stay proportional.
        string filter = "yadif=mode=0:deint=1,scale=trunc(ih*dar/2)*2:ih,setsar=1";
        if (stillOnly)
        {
            // A still is a single frame; hold it long enough to make a playable segment.
            filter += ",tpad=stop_mode=clone:stop_duration=1";
        }

        string[] output =
        [
            "-vf", filter,
            "-c:v", "libx264", "-preset", "veryfast", "-tune", "zerolatency",
            "-crf", "20", "-pix_fmt", "yuv420p",
            "-force_key_frames", "expr:gte(t,n_forced*1)", "-sc_threshold", "0",
            "-c:a", "aac", "-b:a", "160k", "-ac", "2", "-ar", "48000"
        ];

        foreach (var a in output)
        {
            yield return a;
        }

        if (!hasAudio)
        {
            yield return "-shortest";
        }

        string[] hls =
        [
            "-f", "hls", "-hls_time", "1", "-hls_list_size", "0",
            "-hls_segment_type", "mpegts",
            "-hls_flags", "independent_segments+temp_file",
            "-hls_segment_filename", prefix + "_%05d.ts",
            prefix + ".m3u8"
        ];

        foreach (var a in hls)
        {
            yield return a;
        }
    }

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
        string tail;
        lock (_lastErrors)
        {
            tail = string.Join(" | ", _lastErrors);
        }

        _log.LogWarning("ffmpeg run {Prefix} stopped accepting data: {Tail}", Prefix, tail);
    }

    private void CloseStdin()
    {
        if (_stdinClosed)
        {
            return;
        }

        _stdinClosed = true;
        try
        {
            _stdin.Close();
        }
        catch (IOException)
        {
            // broken pipe: ffmpeg already exited
        }
    }
}
