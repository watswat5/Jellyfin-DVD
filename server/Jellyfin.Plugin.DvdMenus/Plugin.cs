using Jellyfin.Plugin.DvdMenus.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.DvdMenus;

/// <summary>Plays DVD images and folders with their original menus.</summary>
public class Plugin : BasePlugin<PluginConfiguration>
{
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "DVD Menus";

    public override Guid Id => Guid.Parse("830d8210-e35b-4a7d-be0f-a70ad562bd1d");

    public override string Description => "Play DVD images and VIDEO_TS folders with their original menus.";
}
