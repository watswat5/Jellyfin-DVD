namespace DvdMenus.Convert.Tests;

/// <summary>
/// Real discs on the developer's machine, for tests that need one. No commercial disc data is
/// committed; tests that need these skip themselves when the file is missing. Override the folder
/// with DVDMENUS_TEST_DISCS.
/// </summary>
internal static class TestDiscs
{
    public static string Folder =>
        Environment.GetEnvironmentVariable("DVDMENUS_TEST_DISCS")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents", "jellyfin-dvd");

    /// <summary>Film, NTSC, one AC-3 track, a menu that holds a still picture over music.</summary>
    public static string GirlHappy => Path.Combine(Folder, "GIRL_HAPPY.iso");

    /// <summary>TV episodes, ten title sets, short extras.</summary>
    public static string WhitestKidsS1D1 => Path.Combine(Folder, "The Whitest Kids U Know - Season 1 Disc 1.iso");

    public static bool Has(string path) => File.Exists(path);
}
