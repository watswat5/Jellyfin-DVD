using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.DvdMenus.Configuration;

/// <summary>Stored by Jellyfin as XML in its plugin configuration folder.</summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Gets or sets the ISO 639-1 language the disc is asked to show its menus in.</summary>
    public string MenuLanguage { get; set; } = "en";

    /// <summary>Gets or sets the preferred audio (and subtitle) language reported to the disc.</summary>
    public string AudioLanguage { get; set; } = "en";

    /// <summary>Gets or sets how many discs can be played with menus at the same time.</summary>
    public int MaxSessions { get; set; } = 4;

    /// <summary>Gets or sets an ffmpeg to use instead of the one Jellyfin is configured with.</summary>
    public string FfmpegPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets extra options for compressing from the item page, as for
    /// <c>dvdmenus-convert compress</c> (for example <c>--codec h264 --crf 22</c>). Empty: AV1 defaults.
    /// </summary>
    public string CompressOptions { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether the web client script is registered with the
    /// "JavaScript Injector" plugin when that plugin is installed.
    /// </summary>
    public bool UseJavaScriptInjector { get; set; } = true;
}
