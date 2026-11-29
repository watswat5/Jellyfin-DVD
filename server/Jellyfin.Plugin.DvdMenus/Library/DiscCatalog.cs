using System.Collections.Concurrent;
using DvdMenus.Core.Disc;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.DvdMenus.Library;

/// <summary>
/// Disc identities of library items, cached by path and modification time, so a library scan
/// opens each disc once rather than every time.
/// </summary>
public sealed class DiscCatalog
{
    private readonly ConcurrentDictionary<string, (DateTime Stamp, DiscIdentity Identity)> _cache = new(StringComparer.Ordinal);

    /// <summary>True for a DVD image or a DVD folder (converted or not); Blu-ray images are not.</summary>
    public static bool IsDvd(BaseItem item)
    {
        if (item is not Video video || string.IsNullOrEmpty(video.Path))
        {
            return false;
        }

        return video.VideoType == VideoType.Dvd
            || (video.VideoType == VideoType.Iso && video.IsoType != IsoType.BluRay);
    }

    /// <summary>The path a DVD session opens for this item.</summary>
    public static string DiscPath(BaseItem item) => DiscIdentity.NormalisePath(item.Path);

    /// <summary>The identity of the item's disc; read from disk when the disc changed since last time.</summary>
    public DiscIdentity Identify(BaseItem item)
    {
        string path = DiscPath(item);
        DateTime stamp = Stamp(path);
        if (_cache.TryGetValue(path, out var cached) && cached.Stamp == stamp)
        {
            return cached.Identity;
        }

        var identity = DiscIdentity.Of(path);
        _cache[path] = (stamp, identity);
        return identity;
    }

    private static DateTime Stamp(string path)
    {
        if (File.Exists(path))
        {
            return File.GetLastWriteTimeUtc(path);
        }

        // A folder: its index (converted) or its VIDEO_TS.IFO decides.
        string index = Path.Combine(path, ConvertedDisc.IndexFile);
        if (File.Exists(index))
        {
            return File.GetLastWriteTimeUtc(index);
        }

        string ifo = Path.Combine(path, "VIDEO_TS", "VIDEO_TS.IFO");
        return File.Exists(ifo) ? File.GetLastWriteTimeUtc(ifo) : Directory.GetLastWriteTimeUtc(path);
    }
}
