using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace DvdMenus.Convert.Encoding;

/// <summary>ffmpeg ended with an error. The message holds the last lines it printed.</summary>
public sealed class FfmpegException : Exception
{
    /// <summary>Creates the exception.</summary>
    public FfmpegException(string message, int exitCode, IReadOnlyList<string> tail)
        : base(tail.Count > 0 ? $"{message} (exit {exitCode}):{Environment.NewLine}  {string.Join(Environment.NewLine + "  ", tail)}" : $"{message} (exit {exitCode})")
    {
        ExitCode = exitCode;
        Tail = tail;
    }

    /// <summary>ffmpeg's exit code.</summary>
    public int ExitCode { get; }

    /// <summary>The last lines of stderr (without -progress lines).</summary>
    public IReadOnlyList<string> Tail { get; }
}

/// <summary>What ffprobe says about a media file.</summary>
/// <param name="StartTime">format start_time.</param>
/// <param name="Duration">format duration.</param>
public sealed record ProbeResult(TimeSpan StartTime, TimeSpan Duration, IReadOnlyList<ProbedStream> Streams, IReadOnlyList<TimeSpan> Chapters);

/// <summary>One stream of a probed file.</summary>
/// <param name="Type">"video", "audio" or "subtitle".</param>
public sealed record ProbedStream(int Index, string Type, string Codec, string? Language, string? Title, bool Default, bool Forced);

/// <summary>Runs ffmpeg and ffprobe: stdin feeding, stderr tail, -progress parsing, kill on cancel.</summary>
public static class FfmpegProcess
{
    /// <summary>Lines of stderr kept for error messages.</summary>
    public const int TailLines = 20;

    /// <summary>
    /// Runs <paramref name="exe"/> with <paramref name="args"/>. If <paramref name="feed"/> is given it
    /// gets the process's stdin on a worker thread and the stream is closed after it returns.
    /// <paramref name="onLine"/> sees every stderr line. Throws <see cref="FfmpegException"/> on a
    /// non-zero exit, <see cref="OperationCanceledException"/> after killing it on cancel.
    /// </summary>
    public static async Task<IReadOnlyList<string>> RunAsync(
        string exe,
        IReadOnlyList<string> args,
        Action<Stream>? feed,
        Action<string>? onLine,
        CancellationToken ct,
        string what = "ffmpeg")
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            RedirectStandardInput = feed is not null,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var process = new Process { StartInfo = psi };
        var tail = new Queue<string>();
        var stdout = new System.Text.StringBuilder();
        var stderrDone = new TaskCompletionSource();
        var stdoutDone = new TaskCompletionSource();
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null)
            {
                stderrDone.TrySetResult();
                return;
            }

            onLine?.Invoke(e.Data);
            if (e.Data.Length > 0 && !IsProgressLine(e.Data))
            {
                lock (tail)
                {
                    tail.Enqueue(e.Data);
                    while (tail.Count > TailLines)
                    {
                        tail.Dequeue();
                    }
                }
            }
        };
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null)
            {
                stdoutDone.TrySetResult();
                return;
            }

            lock (stdout)
            {
                stdout.AppendLine(e.Data);
            }
        };

        try
        {
            process.Start();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new FfmpegException($"{what} could not be started ({exe}): {ex.Message}", -1, []);
        }

        process.BeginErrorReadLine();
        process.BeginOutputReadLine();

        Exception? feedError = null;
        Task feeding = Task.CompletedTask;
        if (feed is not null)
        {
            var stdin = process.StandardInput.BaseStream;
            feeding = Task.Factory.StartNew(
                () =>
                {
                    try
                    {
                        feed(stdin);
                    }
                    catch (IOException ex)
                    {
                        feedError = ex; // usually ffmpeg exited early; its exit code says why
                    }
                    catch (OperationCanceledException)
                    {
                        // cancel: the process is killed below
                    }
                    catch (Exception ex)
                    {
                        feedError = ex;
                    }
                    finally
                    {
                        try
                        {
                            stdin.Dispose();
                        }
                        catch (IOException)
                        {
                            // broken pipe: ffmpeg already exited
                        }
                    }
                },
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }

        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            await feeding.ConfigureAwait(false);
            throw;
        }

        await feeding.ConfigureAwait(false);
        await Task.WhenAny(Task.WhenAll(stderrDone.Task, stdoutDone.Task), Task.Delay(5000, CancellationToken.None)).ConfigureAwait(false);
        List<string> lines;
        lock (tail)
        {
            lines = [.. tail];
        }

        if (process.ExitCode != 0)
        {
            throw new FfmpegException($"{what} failed", process.ExitCode, lines);
        }

        if (feedError is not null and not IOException)
        {
            throw new IOException($"feeding {what} failed: {feedError.Message}", feedError);
        }

        if (feedError is IOException io)
        {
            throw new IOException($"{what} stopped reading its input: {io.Message}", io);
        }

        lock (stdout)
        {
            return stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
    }

    /// <summary>ffprobe next to ffmpeg (same folder, "ffprobe" name), else on PATH.</summary>
    public static string ProbePath(string ffmpegPath)
    {
        string? dir = Path.GetDirectoryName(ffmpegPath);
        string name = OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe";
        if (!string.IsNullOrEmpty(dir))
        {
            string candidate = Path.Combine(dir, name);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return name;
    }

    /// <summary>Probes a file: start time, duration, streams with their tags, and chapters.</summary>
    public static async Task<ProbeResult> ProbeAsync(string ffmpegPath, string file, CancellationToken ct)
    {
        var args = new List<string>
        {
            "-v", "error",
            "-show_entries", "format=start_time,duration:stream=index,codec_name,codec_type:stream_tags=language,title:stream_disposition=default,forced:chapter=start_time",
            "-of", "json", file
        };
        var output = await RunAsync(ProbePath(ffmpegPath), args, null, null, ct, "ffprobe").ConfigureAwait(false);
        return ParseProbe(string.Join('\n', output));
    }

    /// <summary>Parses ffprobe's JSON output (see <see cref="ProbeAsync"/>).</summary>
    internal static ProbeResult ParseProbe(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        TimeSpan Seconds(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double s)
                ? TimeSpan.FromSeconds(s)
                : TimeSpan.Zero;

        var format = root.TryGetProperty("format", out var f) ? f : default;
        var streams = new List<ProbedStream>();
        if (root.TryGetProperty("streams", out var ss))
        {
            foreach (var s in ss.EnumerateArray())
            {
                string? Tag(string name) => s.TryGetProperty("tags", out var tags) && tags.TryGetProperty(name, out var v) ? v.GetString() : null;
                bool Disp(string name) => s.TryGetProperty("disposition", out var d) && d.TryGetProperty(name, out var v) && v.GetInt32() != 0;
                streams.Add(new ProbedStream(
                    s.GetProperty("index").GetInt32(),
                    s.TryGetProperty("codec_type", out var t) ? t.GetString() ?? string.Empty : string.Empty,
                    s.TryGetProperty("codec_name", out var c) ? c.GetString() ?? string.Empty : string.Empty,
                    Tag("language"),
                    Tag("title"),
                    Disp("default"),
                    Disp("forced")));
            }
        }

        var chapters = new List<TimeSpan>();
        if (root.TryGetProperty("chapters", out var cs))
        {
            chapters.AddRange(cs.EnumerateArray().Select(c => Seconds(c, "start_time")));
        }

        return new ProbeResult(
            format.ValueKind == JsonValueKind.Object ? Seconds(format, "start_time") : TimeSpan.Zero,
            format.ValueKind == JsonValueKind.Object ? Seconds(format, "duration") : TimeSpan.Zero,
            streams,
            chapters);
    }

    /// <summary>The first line of <c>ffmpeg -version</c>, or null if ffmpeg cannot be run.</summary>
    public static async Task<string?> VersionAsync(string ffmpegPath, CancellationToken ct)
    {
        try
        {
            var lines = await RunAsync(ffmpegPath, ["-hide_banner", "-version"], null, null, ct).ConfigureAwait(false);
            return lines.Count > 0 ? lines[0] : null;
        }
        catch (FfmpegException)
        {
            return null;
        }
    }

    /// <summary>The encoder names ffmpeg lists in <c>-encoders</c>.</summary>
    public static async Task<IReadOnlySet<string>> EncodersAsync(string ffmpegPath, CancellationToken ct)
    {
        var lines = await RunAsync(ffmpegPath, ["-hide_banner", "-encoders"], null, null, ct).ConfigureAwait(false);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && parts[0].Length == 6)
            {
                names.Add(parts[1]);
            }
        }

        return names;
    }

    /// <summary>True for the key=value lines of <c>-progress pipe:2</c>.</summary>
    internal static bool IsProgressLine(string line)
    {
        int eq = line.IndexOf('=');
        return eq > 0 && line.IndexOf(' ') is var sp && (sp < 0 || sp > eq) && line.AsSpan(0, eq).IndexOfAnyExcept("abcdefghijklmnopqrstuvwxyz_0123456789") < 0;
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(3000);
            }
        }
        catch (InvalidOperationException)
        {
            // already gone
        }
    }
}
