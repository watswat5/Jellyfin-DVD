using DvdMenus.Core.Dvd;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DvdMenus;

/// <summary>Hooks the plugin's services into Jellyfin's dependency injection.</summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton(sp =>
        {
            var paths = sp.GetRequiredService<IApplicationPaths>();
            var encoder = sp.GetRequiredService<IMediaEncoder>();

            // Read on every session start, so configuration changes apply without a restart.
            DvdSessionOptions Options()
            {
                var config = Plugin.Instance?.Configuration;
                return new DvdSessionOptions
                {
                    FfmpegPath = !string.IsNullOrWhiteSpace(config?.FfmpegPath) ? config.FfmpegPath : encoder.EncoderPath,
                    WorkDirectory = Path.Combine(paths.TempDirectory, "dvdmenus"),
                    MenuLanguage = config?.MenuLanguage ?? "en",
                    AudioLanguage = config?.AudioLanguage ?? "en",
                    MaxSessions = Math.Max(1, config?.MaxSessions ?? 4)
                };
            }

            return new DvdSessionManager(Options, sp.GetRequiredService<ILoggerFactory>());
        });

        serviceCollection.AddSingleton<Library.DiscCatalog>();
        serviceCollection.AddSingleton<Library.CompressionService>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<Library.CompressionService>());
        serviceCollection.AddHostedService<Library.RemovedCopyRescan>();
        serviceCollection.AddHostedService<WebClientRegistration>();
    }
}
