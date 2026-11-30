using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DvdMenus.Library;

/// <summary>
/// After every library scan: DVD items that are the same disc (same disc id), such as an ISO and
/// the compressed folder made from it, become versions of one title, as Jellyfin's own "merge
/// versions" does. A compressed copy that Jellyfin knows as a video file is the primary version:
/// it is the one apps without the plugin play by default, and the only one they play properly
/// (Jellyfin plays an ISO as one raw stream, a few minutes from the start of the disc). Otherwise
/// the original disc is the primary. The web client follows Jellyfin's Version picker, so it plays
/// the primary by default too; the original is one choice away.
/// </summary>
public sealed class MergeIdenticalDiscsTask : ILibraryPostScanTask
{
    private readonly ILibraryManager _libraryManager;
    private readonly DiscCatalog _catalog;
    private readonly ILogger<MergeIdenticalDiscsTask> _log;

    public MergeIdenticalDiscsTask(ILibraryManager libraryManager, DiscCatalog catalog, ILogger<MergeIdenticalDiscsTask> log)
    {
        _libraryManager = libraryManager;
        _catalog = catalog;
        _log = log;
    }

    public async Task Run(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var items = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Video],
            Recursive = true,
            IsVirtualItem = false,
            IncludeAlternateVersions = true // so a title merged earlier can change its primary version
        }).OfType<Video>().Where(DiscCatalog.IsDvd).ToList();

        var groups = new Dictionary<string, List<(Video Item, bool Compressed)>>(StringComparer.Ordinal);
        for (int i = 0; i < items.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress.Report(80.0 * i / Math.Max(1, items.Count));
            var identity = _catalog.Identify(items[i]);
            if (identity.DiscId is null)
            {
                continue;
            }

            if (!groups.TryGetValue(identity.DiscId, out var list))
            {
                groups[identity.DiscId] = list = [];
            }

            list.Add((items[i], identity.Compressed));
        }

        // Links to copies that are gone (deleted from disk) are dropped.
        foreach (var item in items.Where(i => i.LinkedAlternateVersions.Any(l => l.ItemId is Guid id && _libraryManager.GetItemById(id) is null)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            item.LinkedAlternateVersions = item.LinkedAlternateVersions.Where(l => l.ItemId is Guid id && _libraryManager.GetItemById(id) is not null).ToArray();
            await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
        }

        // A copy whose primary version is gone (the ISO was deleted after compressing) stands alone.
        foreach (var item in items.Where(i => i.PrimaryVersionId is Guid p && _libraryManager.GetItemById(p) is null))
        {
            cancellationToken.ThrowIfCancellationRequested();
            item.SetPrimaryVersionId(null);
            await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
            _log.LogInformation("DVD menus: {Path} no longer has a primary version; it stands alone", item.Path);
        }

        foreach (var group in groups.Values.Where(g => g.Count > 1))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await MergeAsync(group, cancellationToken).ConfigureAwait(false);
        }

        progress.Report(100);
    }

    private async Task MergeAsync(List<(Video Item, bool Compressed)> group, CancellationToken ct)
    {
        // A copy every client can play first, then the original, then by path, so the choice is
        // stable from scan to scan.
        var ordered = group
            .OrderBy(v => v.Item.VideoType == VideoType.VideoFile ? 0 : 1)
            .ThenBy(v => v.Compressed)
            .ThenBy(v => v.Item.Path, StringComparer.Ordinal)
            .Select(v => v.Item)
            .ToList();
        var primary = ordered[0];

        bool changed = false;
        var linked = primary.LinkedAlternateVersions.ToList();
        foreach (var alternate in ordered.Skip(1))
        {
            if (alternate.PrimaryVersionId != primary.Id
                || alternate.LinkedAlternateVersions.Length > 0)
            {
                alternate.SetPrimaryVersionId(primary.Id);
                alternate.LinkedAlternateVersions = [];
                await alternate.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false);
                changed = true;
            }

            if (!linked.Any(l => l.ItemId == alternate.Id))
            {
                linked.Add(LinkedChild.Create(alternate));
                changed = true;
            }
        }

        if (primary.PrimaryVersionId is not null)
        {
            primary.SetPrimaryVersionId(null);
            changed = true;
        }

        if (changed)
        {
            primary.LinkedAlternateVersions = [.. linked];
            await primary.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false);
            _log.LogInformation(
                "DVD menus: {Name} is one disc in {Count} copies; merged as versions of {Path}",
                primary.Name,
                ordered.Count,
                primary.Path);
        }
    }
}
