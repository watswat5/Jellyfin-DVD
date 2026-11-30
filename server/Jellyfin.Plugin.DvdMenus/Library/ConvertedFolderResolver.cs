using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Resolvers;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.DvdMenus.Library;

/// <summary>
/// Adds a converted (compressed) disc folder to the library as its main film's file rather than
/// as a DVD folder. Jellyfin on its own would treat the folder as a VIDEO_TS rip and try to play
/// its VOB files, which hold only the menus once compressed, so clients without the plugin (the
/// Android TV app, other apps with their own player) could not play it. As an ordinary video
/// file it plays everywhere, without menus, like an ISO does; the plugin still knows it as the
/// disc (see <see cref="ConvertedFolders"/>) and plays it with menus in the web client.
/// </summary>
public sealed class ConvertedFolderResolver : IItemResolver
{
    private readonly ILibraryManager _libraryManager;

    public ConvertedFolderResolver(ILibraryManager libraryManager)
    {
        _libraryManager = libraryManager;
    }

    /// <summary>Before Jellyfin's own resolvers, which would take the folder for a DVD rip.</summary>
    public ResolverPriority Priority => ResolverPriority.Plugin;

    public BaseItem? ResolvePath(ItemResolveArgs args)
    {
        if (!args.IsDirectory || args.Parent is null)
        {
            return null;
        }

        // Films and home videos; TV libraries are left to Jellyfin (episodes need their numbering).
        var collectionType = args.GetCollectionType();
        if (collectionType is not (null or CollectionType.movies or CollectionType.homevideos)
            || (collectionType is null && args.HasParent<Series>()))
        {
            return null;
        }

        // A folder whose main film was kept as MPEG-2 plays as a DVD folder already.
        if (ConvertedFolders.MainTitleFile(args.Path) is not { } file)
        {
            return null;
        }

        var parsed = _libraryManager.ParseName(Path.GetFileName(args.Path));
        Video video = collectionType == CollectionType.homevideos ? new Video() : new Movie();
        video.Path = file;
        video.VideoType = VideoType.VideoFile;
        video.Name = parsed.Name;
        video.ProductionYear = parsed.Year;
        video.IsInMixedFolder = false;
        return video;
    }
}
