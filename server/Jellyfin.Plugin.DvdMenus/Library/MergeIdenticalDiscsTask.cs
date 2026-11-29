using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DvdMenus.Library;

/// <summary>
/// After every library scan: DVD items that are the same disc (same disc id), such as an ISO and
/// the compressed folder made from it, become versions of one title, as Jellyfin's own "merge
/// versions" does. The original disc is the primary version, so the title keeps its place and
/// metadata; the compressed copies hang off it.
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
            IsVirtualItem = false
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

        foreach (var group in groups.Values.Where(g => g.Count > 1))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await MergeAsync(group, cancellationToken).ConfigureAwait(false);
        }

        progress.Report(100);
    }

    private async Task MergeAsync(List<(Video Item, bool Compressed)> group, CancellationToken ct)
    {
        // Original first, then by path, so the choice is stable from scan to scan.
        var ordered = group
            .OrderBy(v => v.Compressed)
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
