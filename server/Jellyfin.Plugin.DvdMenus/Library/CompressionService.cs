using DvdMenus.Convert.Service;
using DvdMenus.Core.Protocol;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DvdMenus.Library;

/// <summary>
/// Compresses a library title's ISO into a converted folder next to it, from the item page
/// (administrators only). One disc at a time; the folder appears in the library, as another
/// version of the title, once it has been checked. Optionally deletes the ISO afterwards.
/// </summary>
public sealed class CompressionService : IHostedService, IDisposable
{
    private readonly ILibraryManager _libraryManager;
    private readonly IMediaEncoder _encoder;
    private readonly IApplicationPaths _paths;
    private readonly CompressionQueue _queue;

    public CompressionService(ILibraryManager libraryManager, IMediaEncoder encoder, IApplicationPaths paths, ILogger<CompressionService> log)
    {
        _libraryManager = libraryManager;
        _encoder = encoder;
        _paths = paths;
        _queue = new CompressionQueue((message, ex) =>
        {
            if (ex is null)
            {
                log.LogInformation("DVD menus: {Message}", message);
            }
            else
            {
                log.LogWarning(ex, "DVD menus: {Message}", message);
            }
        });
    }

    /// <summary>What the item page offers for a title, given its DVD versions (primary first).</summary>
    public CompressOffer? Offer(IReadOnlyList<(Video Item, bool Compressed)> versions)
    {
        ArgumentNullException.ThrowIfNull(versions);
        var original = versions.FirstOrDefault(v => !v.Compressed && IsIsoFile(v.Item)).Item;
        if (original is null)
        {
            return null;
        }

        var job = _queue.Get(Key(original));
        bool active = job?.State is CompressionState.Queued or CompressionState.Running;
        if (versions.Any(v => v.Compressed) && !active && job?.State != CompressionState.Done)
        {
            return null; // compressed already, by hand or earlier
        }

        string folder = FolderName(original);
        string? reason = active ? null : Unavailable(original, folder);
        return new CompressOffer
        {
            ItemId = original.Id,
            Available = reason is null,
            Reason = reason,
            Folder = folder,
            Job = job is null ? null : Describe(job)
        };
    }

    /// <summary>Starts compressing (or queues) the item's ISO; InvalidOperationException says why not.</summary>
    public CompressJob Start(Video item, bool deleteOriginal)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!IsIsoFile(item))
        {
            throw new InvalidOperationException("Only an ISO file can be compressed from here.");
        }

        string folder = FolderName(item);
        if (Unavailable(item, folder) is { } reason)
        {
            throw new InvalidOperationException(reason);
        }

        var config = Plugin.Instance?.Configuration;
        string ffmpeg = !string.IsNullOrWhiteSpace(config?.FfmpegPath) ? config.FfmpegPath : _encoder.EncoderPath;
        string iso = item.Path;
        var status = _queue.Enqueue(new CompressionRequest
        {
            Key = Key(item),
            Name = item.Name,
            Source = iso,
            Output = Path.Combine(Path.GetDirectoryName(iso)!, folder),
            WorkDirectory = Path.Combine(_paths.CachePath, "dvdmenus-compress", item.Id.ToString("N")),
            FfmpegPath = ffmpeg,
            ExtraArguments = SplitOptions(config?.CompressOptions),
            DeleteOriginal = deleteOriginal,
            AfterDone = _ =>
            {
                _libraryManager.QueueLibraryScan();
                return Task.CompletedTask;
            }
        });
        return Describe(status);
    }

    public CompressJob? Get(Guid itemId) => _queue.Get(itemId.ToString("N")) is { } s ? Describe(s) : null;

    public IReadOnlyList<CompressJob> Jobs => _queue.Jobs.Select(Describe).ToList();

    public bool Cancel(Guid itemId) => _queue.Cancel(itemId.ToString("N"));

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _queue.Dispose();
        return Task.CompletedTask;
    }

    public void Dispose() => _queue.Dispose();

    /// <summary>"Girl Happy (1965)": the title as Jellyfin knows it, safe as a folder name.</summary>
    internal static string FolderName(BaseItem item)
    {
        string name = string.IsNullOrWhiteSpace(item.Name) ? Path.GetFileNameWithoutExtension(item.Path) : item.Name;
        if (item.ProductionYear is int year && !name.Contains($"({year})", StringComparison.Ordinal))
        {
            name += $" ({year})";
        }

        var invalid = Path.GetInvalidFileNameChars().Concat([':', '*', '?', '"', '<', '>', '|', '/', '\\']).ToHashSet();
        name = new string(name.Select(c => invalid.Contains(c) ? ' ' : c).ToArray()).Trim().TrimEnd('.');
        return string.IsNullOrEmpty(name) ? "DVD" : name;
    }

    private static string Key(BaseItem item) => item.Id.ToString("N");

    private static bool IsIsoFile(BaseItem item) =>
        item.Path is { } p && p.EndsWith(".iso", StringComparison.OrdinalIgnoreCase) && File.Exists(p);

    /// <summary>Why the ISO cannot be compressed into <paramref name="folder"/> now, or null.</summary>
    private static string? Unavailable(BaseItem item, string folder)
    {
        string dir = Path.GetDirectoryName(item.Path)!;
        if (Directory.Exists(Path.Combine(dir, folder)) || File.Exists(Path.Combine(dir, folder)))
        {
            return $"There is a folder named \"{folder}\" next to the disc already.";
        }

        if (!CanWrite(dir))
        {
            return "Jellyfin cannot write to the folder the disc is in. (In Docker, mount the media folder read-write.)";
        }

        return null;
    }

    private static bool CanWrite(string dir)
    {
        string probe = Path.Combine(dir, $".dvdmenus-write-test-{Guid.NewGuid():N}");
        try
        {
            using (File.Create(probe, 1, FileOptions.DeleteOnClose))
            {
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Splits "--codec h264 --crf 22" into arguments; double quotes group words.</summary>
    internal static List<string> SplitOptions(string? options)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(options))
        {
            return result;
        }

        var current = new System.Text.StringBuilder();
        bool quoted = false, any = false;
        foreach (char c in options)
        {
            if (c == '"')
            {
                quoted = !quoted;
                any = true;
            }
            else if (char.IsWhiteSpace(c) && !quoted)
            {
                if (any)
                {
                    result.Add(current.ToString());
                    current.Clear();
                    any = false;
                }
            }
            else
            {
                current.Append(c);
                any = true;
            }
        }

        if (any)
        {
            result.Add(current.ToString());
        }

        return result;
    }

    private static CompressJob Describe(CompressionStatus s) => new()
    {
        ItemId = Guid.TryParse(s.Key, out var id) ? id : Guid.Empty,
        Name = s.Name,
        State = s.State.ToString().ToLowerInvariant(),
        Stage = s.Stage,
        Fraction = s.Fraction,
        SecondsLeft = s.SecondsLeft,
        ElapsedSeconds = s.ElapsedSeconds,
        SourceBytes = s.SourceBytes,
        OutputBytes = s.OutputBytes,
        Folder = Path.GetFileName(s.Output),
        DeleteOriginal = s.DeleteOriginal,
        OriginalDeleted = s.OriginalDeleted,
        Error = s.Error,
        Warnings = s.Warnings
    };
}
