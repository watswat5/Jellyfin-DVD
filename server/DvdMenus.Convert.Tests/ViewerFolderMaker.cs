using DvdMenus.Convert.Tests.Support;
using DvdMenus.Core.Disc;

namespace DvdMenus.Convert.Tests;

/// <summary>
/// Not a test: makes a converted folder with a few real compressed titles for the test viewer
/// (tools/viewer-test.js) before the converter can make whole ones. Runs only when
/// DVDMENUS_VIEWER_FOLDER names the folder to make:
/// <code>DVDMENUS_VIEWER_FOLDER=/tmp/wk dotnet test --filter ViewerFolderMaker</code>
/// It takes the Whitest Kids disc's menus and navigation (<see cref="ConvertedFolderBuilder"/>)
/// and encodes the intro (title set 3) and three short extras (7, 8 and 11) to H.264 with
/// <see cref="ConvertedTitles.EncodeTitle"/>. The episodes have no file.
/// </summary>
public class ViewerFolderMaker
{
    private static readonly string? Target = Environment.GetEnvironmentVariable("DVDMENUS_VIEWER_FOLDER");

    [ViewerFolderFact]
    public void MakeWhitestKidsViewerFolder()
    {
        string folder = Target!;
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }

        string iso = TestDiscs.WhitestKidsS1D1;
        ConvertedFolderBuilder.Build(iso, folder);
        var titles = new[] { 3, 8, 7, 11 }.Select(vts => ConvertedTitles.Describe(folder, vts, 1, $"vts{vts:D2}-pgc01.mkv")).ToArray();
        foreach (var title in titles)
        {
            bool subtitles = title.Vts != 3; // the intro has none
            title.Audio.Add(new ConvertedTrack { Id = "0x80", Lang = "eng", Title = "English (AC-3 2.0)", Default = true });
            if (subtitles)
            {
                title.Subtitles.Add(new ConvertedTrack { Id = "0x20", Lang = "eng", Title = "English" });
            }

            ConvertedTitles.EncodeTitle(iso, folder, title, Environment.GetEnvironmentVariable("DVDMENUS_FFMPEG") ?? "ffmpeg", subtitles);
        }

        ConvertedTitles.Add(folder, titles);
        Assert.Empty(ConvertedDisc.Load(folder).Validate());
    }

    /// <summary>Runs only when DVDMENUS_VIEWER_FOLDER is set and the disc is here.</summary>
    [AttributeUsage(AttributeTargets.Method)]
    private sealed class ViewerFolderFactAttribute : FactAttribute
    {
        public ViewerFolderFactAttribute()
        {
            if (string.IsNullOrEmpty(Target))
            {
                Skip = "Set DVDMENUS_VIEWER_FOLDER to make a viewer folder.";
            }
            else if (!TestDiscs.Has(TestDiscs.WhitestKidsS1D1))
            {
                Skip = $"{TestDiscs.WhitestKidsS1D1} is not on this machine.";
            }
        }
    }
}
