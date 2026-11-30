using DvdMenus.Convert.Service;
using DvdMenus.Core.Disc;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Resolvers;
using MediaBrowser.Model.IO;

namespace Jellyfin.Plugin.DvdMenus.Library;

/// <summary>
/// Keeps the compressed title files of a converted folder (its dvdmenus/ folder) out of the
/// library: they are parts of the disc, played through its menus, not films of their own. Also
/// hides a folder that is still being compressed into (<c>*.dvdmenus-partial</c>).
/// </summary>
public sealed class ConvertedFolderIgnoreRule : IResolverIgnoreRule
{
    private static readonly string Folder = Path.GetDirectoryName(ConvertedDisc.IndexFile)!; // "dvdmenus"

    public bool ShouldIgnore(FileSystemMetadata fileInfo, BaseItem? parent)
    {
        if (fileInfo.IsDirectory && fileInfo.FullName.EndsWith(CompressionQueue.PartialSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // The folder itself, or a file directly in it (it has no subfolders).
        string? dir = fileInfo.IsDirectory ? fileInfo.FullName : Path.GetDirectoryName(fileInfo.FullName);
        if (dir is null || !string.Equals(Path.GetFileName(dir), Folder, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string? disc = Path.GetDirectoryName(dir);
        return disc is not null && ConvertedDisc.IsConvertedFolder(disc);
    }
}
