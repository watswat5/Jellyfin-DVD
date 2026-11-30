using DvdMenus.Core.Disc;

namespace Jellyfin.Plugin.DvdMenus.Library;

/// <summary>
/// Converted disc folders as library items: Jellyfin knows one by its main film's file
/// (dvdmenus/vts01-pgc01.mkv, see <see cref="ConvertedFolderResolver"/>), the plugin by the folder.
/// </summary>
public static class ConvertedFolders
{
    private static readonly string Folder = Path.GetDirectoryName(ConvertedDisc.IndexFile)!; // "dvdmenus"

    /// <summary>The main film's file, the one the library item stands for; see <see cref="ConvertedDisc.MainTitleFile"/>.</summary>
    public static string? MainTitleFile(string folder) => ConvertedDisc.MainTitleFile(folder);

    /// <summary>The converted folder a title file belongs to, or null when the path is not one.</summary>
    public static string? FolderOf(string? path)
    {
        if (string.IsNullOrEmpty(path) || Path.GetDirectoryName(path) is not { } dir
            || !string.Equals(Path.GetFileName(dir), Folder, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string? folder = Path.GetDirectoryName(dir);
        return folder is not null && ConvertedDisc.IsConvertedFolder(folder) ? folder : null;
    }
}
