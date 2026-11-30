using System.Diagnostics;
using System.Globalization;
using DvdMenus.Convert.Commands;
using DvdMenus.Convert.Pipeline;

namespace DvdMenus.Convert.Service;

/// <summary>What to compress, where to put it, and what to do afterwards.</summary>
public sealed record CompressionRequest
{
    /// <summary>Identifies the job (a library item id, say); one job per key at a time.</summary>
    public required string Key { get; init; }

    /// <summary>The title, for display.</summary>
    public required string Name { get; init; }

    /// <summary>The disc image to compress.</summary>
    public required string Source { get; init; }

    /// <summary>The converted folder to create. It is written as <c>Output.dvdmenus-partial</c> and renamed when checked.</summary>
    public required string Output { get; init; }

    /// <summary>The work folder (encoded parts); a later run with the same folder resumes.</summary>
    public required string WorkDirectory { get; init; }

    public required string FfmpegPath { get; init; }

    /// <summary>Extra <c>compress</c> options, e.g. <c>--codec h264 --crf 22</c>.</summary>
    public IReadOnlyList<string> ExtraArguments { get; init; } = [];

    /// <summary>Delete <see cref="Source"/> once the folder is checked and in place.</summary>
    public bool DeleteOriginal { get; init; }

    /// <summary>Runs after a successful job (a library scan, say). Its failure is a warning, not a failure.</summary>
    public Func<CancellationToken, Task>? AfterDone { get; init; }
}

public enum CompressionState
{
    Queued,
    Running,
    Done,
    Failed,
    Cancelled
}

/// <summary>A snapshot of a job, as the web page shows it.</summary>
public sealed record CompressionStatus
{
    public required string Key { get; init; }

    public required string Name { get; init; }

    public required string Output { get; init; }

    public CompressionState State { get; init; }

    /// <summary>What it is doing now, in words ("Encoding", "Checking the result").</summary>
    public string Stage { get; init; } = string.Empty;

    /// <summary>Share of the encoding done, 0-1.</summary>
    public double Fraction { get; init; }

    /// <summary>Estimated seconds left, once there is enough to go on.</summary>
    public double? SecondsLeft { get; init; }

    public double ElapsedSeconds { get; init; }

    public long SourceBytes { get; init; }

    /// <summary>Size of the finished folder.</summary>
    public long OutputBytes { get; init; }

    public bool DeleteOriginal { get; init; }

    public bool OriginalDeleted { get; init; }

    public string? Error { get; init; }

    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>
/// Compresses discs one at a time in the background, in the order asked, with the same code as
/// <c>dvdmenus-convert compress</c>. The output is written under a temporary name next to its
/// final place and renamed only once it has been checked, so a library scan never sees half a
/// folder. Cancelling, or a failure, keeps the work folder: asking again resumes.
/// </summary>
public sealed class CompressionQueue : IDisposable
{
    /// <summary>Suffix of a folder that is still being written.</summary>
    public const string PartialSuffix = ".dvdmenus-partial";

    /// <summary>How many finished jobs are remembered.</summary>
    private const int History = 20;

    private readonly object _lock = new();
    private readonly List<Job> _jobs = [];
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Action<string, Exception?>? _log;
    private Task? _worker;

    /// <param name="log">Optional: receives a line for each job that starts, ends or fails.</param>
    public CompressionQueue(Action<string, Exception?>? log = null)
    {
        _log = log;
    }

    /// <summary>All jobs: waiting and running first, then the most recent finished ones.</summary>
    public IReadOnlyList<CompressionStatus> Jobs
    {
        get
        {
            lock (_lock)
            {
                return _jobs.Select(j => j.Snapshot()).ToList();
            }
        }
    }

    /// <summary>The latest job for a key, if any.</summary>
    public CompressionStatus? Get(string key)
    {
        lock (_lock)
        {
            return _jobs.LastOrDefault(j => j.Request.Key == key)?.Snapshot();
        }
    }

    /// <summary>Adds a job; refused (InvalidOperationException) when the key already has one waiting or running.</summary>
    public CompressionStatus Enqueue(CompressionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(_stop.IsCancellationRequested, this);
        lock (_lock)
        {
            if (_jobs.Any(j => j.Request.Key == request.Key && j.State is CompressionState.Queued or CompressionState.Running))
            {
                throw new InvalidOperationException("This disc is being compressed already.");
            }

            if (_jobs.Any(j => string.Equals(j.Request.Output, request.Output, StringComparison.Ordinal) && j.State is CompressionState.Queued or CompressionState.Running))
            {
                throw new InvalidOperationException($"Another disc is being compressed into {request.Output}.");
            }

            _jobs.RemoveAll(j => j.Request.Key == request.Key);
            var job = new Job(request);
            _jobs.Add(job);
            _worker ??= Task.Run(WorkAsync);
            _signal.Release();
            return job.Snapshot();
        }
    }

    /// <summary>Stops a waiting or running job (true), or forgets a finished one (also true).</summary>
    public bool Cancel(string key)
    {
        lock (_lock)
        {
            var job = _jobs.LastOrDefault(j => j.Request.Key == key);
            if (job is null)
            {
                return false;
            }

            if (job.State is CompressionState.Queued or CompressionState.Running)
            {
                job.Cancel.Cancel();
                if (job.State == CompressionState.Queued)
                {
                    job.Finish(CompressionState.Cancelled, null);
                }
            }
            else
            {
                _jobs.Remove(job);
            }

            return true;
        }
    }

    /// <summary>Waits until no job is waiting or running (for tests and shutdown).</summary>
    public async Task WhenIdleAsync(CancellationToken ct)
    {
        while (true)
        {
            lock (_lock)
            {
                if (!_jobs.Any(j => j.State is CompressionState.Queued or CompressionState.Running))
                {
                    return;
                }
            }

            await Task.Delay(200, ct).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        if (_stop.IsCancellationRequested)
        {
            return;
        }

        _stop.Cancel();
        lock (_lock)
        {
            foreach (var job in _jobs)
            {
                job.Cancel.Cancel();
            }
        }

        try
        {
            _worker?.Wait(TimeSpan.FromSeconds(10));
        }
        catch (AggregateException)
        {
            // the worker ends with the cancellation
        }

        _stop.Dispose();
        _signal.Dispose();
    }

    private async Task WorkAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await _signal.WaitAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            Job? job;
            lock (_lock)
            {
                job = _jobs.FirstOrDefault(j => j.State == CompressionState.Queued);
                job?.Start();
            }

            if (job is not null)
            {
                await RunAsync(job).ConfigureAwait(false);
                lock (_lock)
                {
                    var finished = _jobs.Where(j => j.State is not (CompressionState.Queued or CompressionState.Running)).ToList();
                    foreach (var old in finished.Take(Math.Max(0, finished.Count - History)))
                    {
                        _jobs.Remove(old);
                    }
                }
            }
        }
    }

    private async Task RunAsync(Job job)
    {
        var r = job.Request;
        var ct = job.Cancel.Token;
        string partial = r.Output + PartialSuffix;
        var errors = new StringWriter(CultureInfo.InvariantCulture);
        _log?.Invoke($"compressing {r.Source} into {r.Output}", null);
        try
        {
            if (Directory.Exists(r.Output) || File.Exists(r.Output))
            {
                throw new InvalidOperationException($"{r.Output} exists already.");
            }

            if (Directory.Exists(partial))
            {
                Directory.Delete(partial, recursive: true); // left by an earlier run that stopped while writing
            }

            var source = new FileInfo(r.Source);
            job.SetSourceBytes(((source.ResolveLinkTarget(returnFinalTarget: true) as FileInfo) ?? source).Length);
            var args = new List<string> { r.Source, partial, "--ffmpeg", r.FfmpegPath, "--work", r.WorkDirectory };
            args.AddRange(r.ExtraArguments);
            var report = new ProgressReporter(job.OnProgress);
            int code = await CompressCommand.RunAsync(CommandLine.Parse(args), report, errors, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (code != Program.ExitOk)
            {
                throw new InvalidOperationException(ErrorText(errors, code));
            }

            job.SetStage("Moving it into the library");
            Directory.Move(partial, r.Output);
            MatchOwner(r.Output);
            job.OutputBytes = Directory.EnumerateFiles(r.Output, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);

            if (r.DeleteOriginal)
            {
                job.SetStage("Deleting the original");
                File.Delete(r.Source);
                job.OriginalDeleted = true;
            }

            if (r.AfterDone is not null)
            {
                job.SetStage("Scanning the library");
                try
                {
                    await r.AfterDone(_stop.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    job.Warn($"The library scan failed: {ex.Message}");
                }
            }

            job.Finish(CompressionState.Done, null);
            var done = job.Snapshot();
            _log?.Invoke($"compressed {r.Source} into {r.Output}{(done.Warnings.Count > 0 ? "; notes: " + string.Join("; ", done.Warnings) : string.Empty)}", null);
        }
        catch (OperationCanceledException)
        {
            job.Finish(CompressionState.Cancelled, null);
            _log?.Invoke($"compressing {r.Source} was stopped; the work folder is kept for a resume", null);
        }
        catch (Exception ex)
        {
            job.Finish(CompressionState.Failed, ex is CommandLineException ? "Invalid compress options: " + ex.Message : ex.Message);
            _log?.Invoke($"compressing {r.Source} failed: {ex.Message}", ex);
        }
    }

    /// <summary>The converter's error lines, without its "dvdmenus-convert: " prefix.</summary>
    private static string ErrorText(StringWriter errors, int code)
    {
        var lines = errors.ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.StartsWith("dvdmenus-convert: ", StringComparison.Ordinal) ? l["dvdmenus-convert: ".Length..] : l)
            .ToList();
        if (lines.Count > 0)
        {
            return string.Join(" ", lines);
        }

        return code == Program.ExitVerifyFailed ? "The compressed folder did not pass its check." : $"The converter stopped (exit code {code}).";
    }

    /// <summary>
    /// On Linux, gives the new folder the owner of the folder it is in: a server running as root
    /// (as in Docker) would otherwise leave files the library's owner cannot change.
    /// </summary>
    private static void MatchOwner(string folder)
    {
        string? parent = Path.GetDirectoryName(folder);
        if (!OperatingSystem.IsLinux() || parent is null)
        {
            return;
        }

        try
        {
            using var chown = Process.Start(new ProcessStartInfo("chown", ["-R", "--reference=" + parent, folder])
            {
                RedirectStandardError = true,
                UseShellExecute = false
            });
            chown?.WaitForExit(30_000);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // no chown: the files keep the server's owner
        }
    }

    private sealed class Job(CompressionRequest request)
    {
        private readonly object _lock = new();
        private readonly List<string> _warnings = [];
        private readonly Stopwatch _clock = new();
        private TimeSpan? _encodeStart;
        private string _stage = "Waiting for another disc to finish";
        private double _fraction;
        private double? _secondsLeft;
        private long _sourceBytes;
        private string? _error;

        public CompressionRequest Request { get; } = request;

        public CancellationTokenSource Cancel { get; } = new();

        public CompressionState State { get; private set; } = CompressionState.Queued;

        public long OutputBytes { get; set; }

        public void SetSourceBytes(long bytes)
        {
            lock (_lock)
            {
                _sourceBytes = bytes;
            }
        }

        public bool OriginalDeleted { get; set; }

        public void Start()
        {
            lock (_lock)
            {
                State = CompressionState.Running;
                _stage = "Starting";
                _clock.Start();
            }
        }

        public void SetStage(string stage)
        {
            lock (_lock)
            {
                _stage = stage;
                _secondsLeft = null;
            }
        }

        public void Warn(string message)
        {
            lock (_lock)
            {
                _warnings.Add(message);
            }
        }

        public void Finish(CompressionState state, string? error)
        {
            lock (_lock)
            {
                State = state;
                _error = error;
                _clock.Stop();
                _secondsLeft = null;
                _stage = state switch
                {
                    CompressionState.Done => "Done",
                    CompressionState.Cancelled => "Stopped",
                    _ => "Failed"
                };
                if (state == CompressionState.Done)
                {
                    _fraction = 1;
                }
            }
        }

        /// <summary>Turns the converter's progress lines into a stage, a fraction and a time left.</summary>
        public void OnProgress(ProgressEvent e)
        {
            lock (_lock)
            {
                switch (e.Type)
                {
                    case "info" when e.Text.StartsWith("analysing", StringComparison.Ordinal):
                        _stage = "Reading the disc";
                        break;
                    case "info" when e.Text.StartsWith("writing", StringComparison.Ordinal):
                        _stage = "Writing the folder";
                        _secondsLeft = null;
                        break;
                    case "info" when e.Text.StartsWith("checking", StringComparison.Ordinal):
                        _stage = "Checking the result";
                        _secondsLeft = null;
                        break;
                    case "stage" when e.Fields.GetValueOrDefault("stage") is "detecting content type":
                        _stage = "Looking at the video";
                        break;
                    case "progress" when e.Fields.GetValueOrDefault("overall") is double overall:
                        _encodeStart ??= _clock.Elapsed;
                        _stage = "Encoding";
                        _fraction = Math.Max(_fraction, overall);
                        double spent = (_clock.Elapsed - _encodeStart.Value).TotalSeconds;
                        _secondsLeft = _fraction >= 0.01 && spent > 30 ? spent * (1 - _fraction) / _fraction : null;
                        break;
                    case "warning" when e.Fields.GetValueOrDefault("message") is string message:
                        _warnings.Add(message);
                        break;
                }
            }
        }

        public CompressionStatus Snapshot()
        {
            lock (_lock)
            {
                return new CompressionStatus
                {
                    Key = Request.Key,
                    Name = Request.Name,
                    Output = Request.Output,
                    State = State,
                    Stage = _stage,
                    Fraction = Math.Round(_fraction, 4),
                    SecondsLeft = _secondsLeft is { } s ? Math.Round(s) : null,
                    ElapsedSeconds = Math.Round(_clock.Elapsed.TotalSeconds),
                    SourceBytes = _sourceBytes,
                    OutputBytes = OutputBytes,
                    DeleteOriginal = Request.DeleteOriginal,
                    OriginalDeleted = OriginalDeleted,
                    Error = _error,
                    Warnings = [.. _warnings]
                };
            }
        }
    }
}
