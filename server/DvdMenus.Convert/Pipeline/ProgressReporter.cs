using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace DvdMenus.Convert.Pipeline;

/// <summary>
/// Progress of a compress run: one line per change of stage, a progress line per running title
/// at most every few seconds, and an overall line. With --json every line is a JSON object on
/// stdout instead (types "stage", "progress", "warning", "info", "done"). Thread-safe.
/// </summary>
public sealed class ProgressReporter
{
    /// <summary>Least time between two progress lines of the same title.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    private readonly object _lock = new();
    private readonly bool _json;
    private readonly TextWriter? _out;
    private readonly Action<ProgressEvent>? _listener;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Dictionary<string, TimeSpan> _lastProgress = [];
    private readonly Dictionary<string, double> _titleSeconds = [];
    private readonly Dictionary<string, double> _titleDone = [];
    private long _sourceBytes;
    private long _outputBytes;

    /// <summary>Creates a reporter writing to <paramref name="output"/> (stdout for JSON, stderr otherwise by default).</summary>
    public ProgressReporter(bool json, TextWriter? output = null)
    {
        _json = json;
        _out = output ?? (json ? Console.Out : Console.Error);
    }

    /// <summary>Creates a reporter that hands every line to <paramref name="listener"/> and writes nothing.</summary>
    public ProgressReporter(Action<ProgressEvent> listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        _listener = listener;
    }

    /// <summary>Warnings reported so far.</summary>
    public List<string> Warnings { get; } = [];

    /// <summary>Sets the totals the overall line is measured against.</summary>
    public void SetTotals(IReadOnlyDictionary<string, double> titleSeconds, long sourceBytes)
    {
        lock (_lock)
        {
            foreach (var (k, v) in titleSeconds)
            {
                _titleSeconds[k] = v;
            }

            _sourceBytes = sourceBytes;
        }
    }

    /// <summary>A title enters a stage ("detecting", "encoding part 2/3", "joining", "done", ...).</summary>
    public void Stage(string title, string stage)
    {
        Emit("stage", $"{title}: {stage}", new Dictionary<string, object?> { ["title"] = title, ["stage"] = stage });
    }

    /// <summary>Encoding progress of a title: seconds of its video done, and ffmpeg's speed.</summary>
    public void Progress(string title, double secondsDone, double? speed)
    {
        TimeSpan now = _clock.Elapsed;
        double total, fraction, overall;
        lock (_lock)
        {
            _titleDone[title] = secondsDone;
            if (_lastProgress.TryGetValue(title, out var last) && now - last < Interval)
            {
                return;
            }

            _lastProgress[title] = now;
            total = _titleSeconds.GetValueOrDefault(title);
            fraction = total > 0 ? Math.Clamp(secondsDone / total, 0, 1) : 0;
            double all = _titleSeconds.Values.Sum();
            overall = all > 0 ? Math.Clamp(_titleDone.Values.Sum() / all, 0, 1) : 0;
        }

        string eta = speed is > 0 && total > 0 ? $", {Time(TimeSpan.FromSeconds((total - secondsDone) / speed.Value))} left" : string.Empty;
        string speedText = speed is { } sp ? $", {sp.ToString("0.00", CultureInfo.InvariantCulture)}x" : string.Empty;
        Emit(
            "progress",
            $"{title}: {fraction * 100:0}%{speedText}{eta}  (all titles {overall * 100:0}%, {Time(_clock.Elapsed)} elapsed)",
            new Dictionary<string, object?>
            {
                ["title"] = title,
                ["fraction"] = Math.Round(fraction, 4),
                ["speed"] = speed,
                ["overall"] = Math.Round(overall, 4),
                ["elapsedSeconds"] = Math.Round(_clock.Elapsed.TotalSeconds, 1)
            });
    }

    /// <summary>A title's file is finished: adds its size to the overall line.</summary>
    public void TitleDone(string title, long bytes)
    {
        long output, source;
        lock (_lock)
        {
            _outputBytes += bytes;
            _titleDone[title] = _titleSeconds.GetValueOrDefault(title);
            output = _outputBytes;
            source = _sourceBytes;
        }

        Emit(
            "stage",
            $"{title}: done, {Mb(bytes)}  (output so far {Mb(output)} of a {Mb(source)} source)",
            new Dictionary<string, object?> { ["title"] = title, ["stage"] = "done", ["bytes"] = bytes, ["outputBytes"] = output, ["sourceBytes"] = source });
    }

    /// <summary>Something the user should know about that does not stop the run.</summary>
    public void Warning(string message)
    {
        lock (_lock)
        {
            Warnings.Add(message);
        }

        Emit("warning", "warning: " + message, new Dictionary<string, object?> { ["message"] = message });
    }

    /// <summary>A plain information line.</summary>
    public void Info(string message) => Emit("info", message, new Dictionary<string, object?> { ["message"] = message });

    /// <summary>The final summary, with any extra fields for --json.</summary>
    public void Done(string message, IReadOnlyDictionary<string, object?> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        Emit("done", message, new Dictionary<string, object?>(fields) { ["message"] = message });
    }

    private void Emit(string type, string text, Dictionary<string, object?> fields)
    {
        if (_listener is not null)
        {
            lock (_lock)
            {
                _listener(new ProgressEvent(type, text, fields));
            }

            return;
        }

        string line;
        if (_json)
        {
            var doc = new Dictionary<string, object?> { ["type"] = type };
            foreach (var (k, v) in fields)
            {
                doc[k] = v;
            }

            line = JsonSerializer.Serialize(doc);
        }
        else
        {
            line = text;
        }

        lock (_lock)
        {
            _out!.WriteLine(line);
            _out.Flush();
        }
    }

    private static string Mb(long bytes) => bytes >= 1e9
        ? (bytes / 1e9).ToString("0.00", CultureInfo.InvariantCulture) + " GB"
        : (bytes / 1e6).ToString("0.0", CultureInfo.InvariantCulture) + " MB";

    private static string Time(TimeSpan t) => t.ToString(t.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss", CultureInfo.InvariantCulture);
}

/// <summary>One line of progress: its type ("stage", "progress", "warning", "info", "done"), text and fields.</summary>
public sealed record ProgressEvent(string Type, string Text, IReadOnlyDictionary<string, object?> Fields);
