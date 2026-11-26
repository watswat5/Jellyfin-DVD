namespace DvdMenus.Core.Dvd;

/// <summary>Host-supplied settings. The Jellyfin plugin fills these from its configuration.</summary>
public sealed class DvdSessionOptions
{
    public string FfmpegPath { get; set; } = "ffmpeg";

    /// <summary>Scratch space for HLS segments; one sub-directory per session.</summary>
    public string WorkDirectory { get; set; } = Path.Combine(Path.GetTempPath(), "dvdmenus");

    /// <summary>ISO 639-1 codes handed to the disc as the player's preferences.</summary>
    public string MenuLanguage { get; set; } = "en";

    public string AudioLanguage { get; set; } = "en";

    public int MaxSessions { get; set; } = 4;

    /// <summary>A session nobody polls for this long is closed.</summary>
    public int IdleTimeoutSeconds { get; set; } = 45;
}
