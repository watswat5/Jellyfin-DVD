using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace DvdMenus.Core.Streaming;

/// <summary>What ffprobe says about a compressed title's file.</summary>
/// <param name="VideoCodec">"av1", "h264", ...</param>
/// <param name="AudioCodecs">Codec of each audio stream, in file order.</param>
/// <param name="SubtitleCount">Subtitle streams in the file.</param>
/// <param name="StartMs">The file's start time (normally 0).</param>
/// <param name="DurationMs">The file's length.</param>
public sealed record MediaFileInfo(string VideoCodec, IReadOnlyList<string> AudioCodecs, int SubtitleCount, long StartMs, long DurationMs);

/// <summary>
/// Serves a compressed title's .mkv as HLS with fragmented MP4 segments, made on demand by one
/// ffmpeg process from a start time to the end of the file. Browsers cannot play Matroska; fMP4
/// carries AV1 and H.264 for hls.js. The video is copied, so this costs almost no CPU. Audio is
/// copied when browsers can play it (AAC, Opus, FLAC, MP3) and made AAC otherwise (AC-3, DTS).
/// <para>
/// DVD bitmap subtitles cannot go into fMP4. With a subtitle track chosen the video is instead
/// re-encoded with the subtitles drawn in (overlay, H.264 veryfast): slower, but it shows exactly
/// what they look like.
/// </para>
/// <para>
/// Copying starts on the key frame at or before the requested time and keeps the file's
/// timestamps; <see cref="OffsetMs"/> is the file time where the playlist (player time 0) starts.
/// Re-encoding starts exactly at the requested time.
/// </para>
/// One instance per start; the owner starts a new one (a new generation) to change the start,
/// the audio or the subtitles.
/// </summary>
public sealed class FileHls : IDisposable
{
    private static readonly ConcurrentDictionary<string, MediaFileInfo> ProbeCache = new(StringComparer.Ordinal);
    private static readonly HashSet<string> BrowserAudio = new(StringComparer.Ordinal) { "aac", "opus", "flac", "mp3" };

    private readonly Process _process;
    private readonly ILogger _log;
    private readonly string _directory;
    private readonly string _prefix;
    private readonly Queue<string> _lastErrors = new();
    private bool _disposed;
    private volatile bool _served;

    private FileHls(Process process, ILogger log, string directory, string prefix, long offsetMs, int generation)
    {
        _process = process;
        _log = log;
        _directory = directory;
        _prefix = prefix;
        OffsetMs = offsetMs;
        Generation = generation;
    }

    /// <summary>File time (ms) at player time 0.</summary>
    public long OffsetMs { get; }

    /// <summary>The owner's number for this stream; its files are named after it.</summary>
    public int Generation { get; }

    /// <summary>File name of the playlist, in the directory given to <see cref="Start"/>.</summary>
    public string PlaylistName => _prefix + ".m3u8";

    /// <summary>True once ffmpeg has ended (it reached the end of the file, or failed).</summary>
    public bool Exited
    {
        get
        {
            try
            {
                return _process.HasExited;
            }
            catch (InvalidOperationException)
            {
                return true;
            }
        }
    }

    /// <summary>Codecs and length of a file, from ffprobe (cached per path).</summary>
    public static MediaFileInfo Probe(string ffmpegPath, string file)
    {
        if (ProbeCache.TryGetValue(file, out var cached))
        {
            return cached;
        }

        string output = RunToEnd(FfprobePath(ffmpegPath), ["-v", "error", "-show_entries", "stream=codec_type,codec_name:format=start_time,duration", "-of", "json", file]);
        using var json = JsonDocument.Parse(output);
        string video = string.Empty;
        var audio = new List<string>();
        int subtitles = 0;
        foreach (var stream in json.RootElement.GetProperty("streams").EnumerateArray())
        {
            string type = stream.TryGetProperty("codec_type", out var t) ? t.GetString() ?? string.Empty : string.Empty;
            string codec = stream.TryGetProperty("codec_name", out var c) ? c.GetString() ?? string.Empty : string.Empty;
            switch (type)
            {
                case "video" when video.Length == 0:
                    video = codec;
                    break;
                case "audio":
                    audio.Add(codec);
                    break;
                case "subtitle":
                    subtitles++;
                    break;
            }
        }

        var format = json.RootElement.GetProperty("format");
        var info = new MediaFileInfo(video, audio, subtitles, Seconds(format, "start_time"), Seconds(format, "duration"));
        ProbeCache[file] = info;
        return info;
    }

    /// <summary>
    /// Starts ffmpeg on <paramref name="file"/> from <paramref name="startMs"/> with audio stream
    /// <paramref name="audioIndex"/> (0-based, -1 for none) and, if not null, subtitle stream
    /// <paramref name="subtitleIndex"/> (0-based) drawn into the picture. Files go to
    /// <paramref name="directory"/>, named after <paramref name="generation"/>.
    /// </summary>
    public static FileHls Start(string ffmpegPath, string file, string directory, int generation, long startMs, int audioIndex, int? subtitleIndex, ILogger log)
    {
        Directory.CreateDirectory(directory);
        var info = Probe(ffmpegPath, file);
        string prefix = $"g{generation:D3}";
        startMs = Math.Clamp(startMs, 0, Math.Max(0, info.DurationMs - 1000));
        if (audioIndex >= info.AudioCodecs.Count)
        {
            audioIndex = info.AudioCodecs.Count - 1;
        }

        bool burnIn = subtitleIndex is int s && s >= 0 && s < info.SubtitleCount;
        long offsetMs = burnIn ? startMs : CopyStartMs(ffmpegPath, file, startMs, audioIndex);

        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin", "-y" };
        if (startMs > 0)
        {
            args.AddRange(["-ss", Ms(startMs)]);
        }

        if (!burnIn)
        {
            // Keep the file's timestamps, and let audio start at the key frame as the copied
            // video does (an AAC re-encode would otherwise be trimmed to the exact time).
            args.AddRange(["-noaccurate_seek", "-copyts"]);
        }

        args.AddRange(["-i", file]);
        if (burnIn)
        {
            args.AddRange(["-filter_complex", $"[0:v:0][0:s:{subtitleIndex}]overlay=eof_action=pass[v]", "-map", "[v]"]);
            args.AddRange(["-c:v", "libx264", "-preset", "veryfast", "-crf", "20", "-pix_fmt", "yuv420p", "-g", "48"]);
        }
        else
        {
            args.AddRange(["-map", "0:v:0", "-c:v", "copy"]);
        }

        if (audioIndex >= 0)
        {
            args.AddRange(["-map", $"0:a:{audioIndex}"]);
            if (BrowserAudio.Contains(info.AudioCodecs[audioIndex]))
            {
                args.AddRange(["-c:a", "copy"]);
            }
            else
            {
                args.AddRange(["-c:a", "aac", "-b:a", "192k", "-ac", "2"]);
            }
        }

        args.AddRange([
            "-sn", "-dn",
            "-f", "hls",
            "-hls_segment_type", "fmp4",
            "-hls_time", "4",
            "-hls_list_size", "0",
            "-hls_playlist_type", "event",
            "-hls_flags", "temp_file",
            "-hls_fmp4_init_filename", prefix + "-init.mp4",
            "-hls_segment_filename", Path.Combine(directory, prefix + "-%05d.m4s"),
            Path.Combine(directory, prefix + ".m3u8")
        ]);

        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            WorkingDirectory = directory,
            RedirectStandardError = true,
            RedirectStandardInput = false,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        var process = new Process { StartInfo = psi };
        process.Start();
        var hls = new FileHls(process, log, directory, prefix, offsetMs, generation);
        process.ErrorDataReceived += hls.OnStderr;
        process.BeginErrorReadLine();
        log.LogDebug("FileHls {Prefix}: {File} from {Start} ms (playlist at {Offset} ms), audio {Audio}, subtitles {Subtitle}", prefix, file, startMs, offsetMs, audioIndex, subtitleIndex);
        return hls;
    }

    /// <summary>
    /// The playlist. The first request waits until it holds <see cref="FirstPlaylistMs"/> of
    /// segments or the whole file (at most about 15 s): hls.js reloads an unfinished playlist only
    /// every target duration, and with long key frame intervals (AV1) a short first playlist
    /// stalls playback. Null when there is none (ffmpeg failed).
    /// </summary>
    public async Task<string?> GetPlaylistAsync(CancellationToken cancellationToken)
    {
        string path = Path.Combine(_directory, PlaylistName);
        string? last = null;
        for (int i = 0; i < 150; i++)
        {
            if (File.Exists(path))
            {
                try
                {
                    string text = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
                    if (text.Contains("#EXTINF", StringComparison.Ordinal))
                    {
                        last = text;
                        if (_served || text.Contains("#EXT-X-ENDLIST", StringComparison.Ordinal) || PlaylistMs(text) >= FirstPlaylistMs || Exited)
                        {
                            _served = true;
                            return text;
                        }
                    }
                }
                catch (IOException)
                {
                    // being replaced; try again
                }
            }

            if (Exited && !File.Exists(path))
            {
                break;
            }

            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }

        _served |= last is not null;
        return last;
    }

    /// <summary>How much a first playlist should hold before it is served.</summary>
    public const long FirstPlaylistMs = 30_000;

    private static long PlaylistMs(string playlist)
    {
        double seconds = 0;
        foreach (var line in playlist.Split('\n'))
        {
            if (!line.StartsWith("#EXTINF:", StringComparison.Ordinal))
            {
                continue;
            }

            int comma = line.IndexOf(',');
            string value = comma > 8 ? line[8..comma] : line[8..];
            if (double.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
            {
                seconds += d;
            }
        }

        return (long)(seconds * 1000);
    }

    /// <summary>Full path of one of this stream's files, or null if the name is not one of them.</summary>
    public string? ResolveFile(string name)
    {
        if (!name.StartsWith(_prefix + "-", StringComparison.Ordinal) || name.Contains('/') || name.Contains('\\') || name.Contains("..", StringComparison.Ordinal))
        {
            return null;
        }

        string path = Path.Combine(_directory, name);
        return File.Exists(path) ? path : null;
    }

    /// <summary>The last lines ffmpeg wrote to stderr.</summary>
    public string LastErrors
    {
        get
        {
            lock (_lastErrors)
            {
                return string.Join('\n', _lastErrors);
            }
        }
    }

    /// <summary>Stops ffmpeg and deletes this stream's files.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(3000);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _log.LogDebug(ex, "FileHls {Prefix}: kill", _prefix);
        }

        _process.Dispose();
        try
        {
            foreach (var f in Directory.EnumerateFiles(_directory, _prefix + "*"))
            {
                File.Delete(f);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogDebug(ex, "FileHls {Prefix}: cleanup", _prefix);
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
            while (_lastErrors.Count > 20)
            {
                _lastErrors.Dequeue();
            }
        }

        _log.LogDebug("ffmpeg {Prefix}: {Line}", _prefix, e.Data);
    }

    /// <summary>
    /// Where copying from <paramref name="startMs"/> really starts: ffmpeg seeks to the key frame
    /// at or before it, and hls.js puts the earliest packet of the first segment at player time 0.
    /// Found by letting ffmpeg do the same seek and print the first packets' timestamps.
    /// </summary>
    private static long CopyStartMs(string ffmpegPath, string file, long startMs, int audioIndex)
    {
        if (startMs <= 0)
        {
            return 0;
        }

        // The same seek as Start (an input -t: an output limit would count from 0, not from the start).
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin", "-ss", Ms(startMs), "-t", "2", "-noaccurate_seek", "-copyts", "-i", file, "-map", "0:v:0" };
        if (audioIndex >= 0)
        {
            args.AddRange(["-map", $"0:a:{audioIndex}"]);
        }

        args.AddRange(["-c", "copy", "-f", "framecrc", "-"]);
        string output = RunToEnd(ffmpegPath, args);

        // "#tb 0: 1/1000" lines, then "stream, dts, pts, duration, size, crc" per packet.
        var timebase = new Dictionary<int, double>();
        long? earliest = null;
        foreach (var raw in output.Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith("#tb ", StringComparison.Ordinal))
            {
                var parts = line[4..].Split(':', 2);
                var fraction = parts[1].Trim().Split('/');
                timebase[int.Parse(parts[0], CultureInfo.InvariantCulture)] =
                    double.Parse(fraction[0], CultureInfo.InvariantCulture) / double.Parse(fraction[1], CultureInfo.InvariantCulture);
                continue;
            }

            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            var fields = line.Split(',');
            if (fields.Length < 3 || !int.TryParse(fields[0], out int stream) || !timebase.TryGetValue(stream, out double tb)
                || !long.TryParse(fields[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long pts))
            {
                continue;
            }

            long ms = (long)Math.Round(pts * tb * 1000);
            earliest = earliest is null ? ms : Math.Min(earliest.Value, ms);
        }

        return Math.Max(0, earliest ?? startMs);
    }

    private static string FfprobePath(string ffmpegPath)
    {
        string? dir = Path.GetDirectoryName(ffmpegPath);
        string name = Path.GetFileName(ffmpegPath).Replace("ffmpeg", "ffprobe", StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(dir))
        {
            return name;
        }

        string candidate = Path.Combine(dir, name);
        return File.Exists(candidate) ? candidate : "ffprobe";
    }

    private static string RunToEnd(string program, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = program,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {program}.");
        var stderr = process.StandardError.ReadToEndAsync();
        string stdout = process.StandardOutput.ReadToEnd();
        if (!process.WaitForExit(30_000))
        {
            process.Kill(entireProcessTree: true);
            throw new InvalidOperationException($"{program} did not finish.");
        }

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"{program} failed: {stderr.Result.Trim()}");
        }

        return stdout;
    }

    private static long Seconds(JsonElement element, string name)
        => element.TryGetProperty(name, out var v) && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double s)
            ? (long)Math.Round(s * 1000)
            : 0;

    private static string Ms(long ms) => (ms / 1000.0).ToString("0.000", CultureInfo.InvariantCulture);
}
