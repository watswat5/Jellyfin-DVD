using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DvdMenus.Library;

/// <summary>
/// When the primary version of a title disappears (its file was deleted), Jellyfin removes the
/// title's other versions with it, even though their files are still there: the other copy
/// would vanish from the library until the next scan. So when a DVD item is removed while its
/// files still exist, one more scan is queued, which adds the copy back as a title of its own.
/// </summary>
public sealed class RemovedCopyRescan : IHostedService
{
    private static readonly TimeSpan MinInterval = TimeSpan.FromMinutes(2);

    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<RemovedCopyRescan> _log;
    private readonly object _lock = new();
    private DateTime _lastQueued = DateTime.MinValue;

    public RemovedCopyRescan(ILibraryManager libraryManager, ILogger<RemovedCopyRescan> log)
    {
        _libraryManager = libraryManager;
        _log = log;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemRemoved += OnItemRemoved;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemRemoved -= OnItemRemoved;
        return Task.CompletedTask;
    }

    private void OnItemRemoved(object? sender, ItemChangeEventArgs e)
    {
        var item = e.Item;
        if (item is null || !DiscCatalog.IsDvd(item) || !(Directory.Exists(item.Path) || File.Exists(item.Path)))
        {
            return;
        }

        lock (_lock)
        {
            // At most one extra scan every couple of minutes, so this can never keep scans going.
            if (DateTime.UtcNow - _lastQueued < MinInterval)
            {
                return;
            }

            _lastQueued = DateTime.UtcNow;
        }

        _log.LogInformation("DVD menus: {Path} was removed from the library but is still on disk; scanning again to add it back", item.Path);
        _libraryManager.QueueLibraryScan();
    }
}
