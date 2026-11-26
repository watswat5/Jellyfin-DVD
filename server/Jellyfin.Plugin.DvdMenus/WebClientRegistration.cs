using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DvdMenus;

/// <summary>
/// Jellyfin has no official way for a plugin to add a script to its web client. The widely
/// used "JavaScript Injector" plugin offers one, so when it is installed we register our
/// loader with it. Without it, see the README for the one-line manual alternative.
/// </summary>
public sealed class WebClientRegistration : IHostedService
{
    // Loads the real client from this plugin, so the injected snippet never needs updating.
    private const string Loader =
        "(function(){if(window.DvdMenus||document.getElementById('dvdmenus-loader'))return;" +
        "var s=document.createElement('script');s.id='dvdmenus-loader';" +
        "s.src=(window.ApiClient?ApiClient.getUrl('DvdMenus/web/dvdmenus.js'):'/DvdMenus/web/dvdmenus.js');" +
        "document.head.appendChild(s);})();";

    private readonly ILogger<WebClientRegistration> _log;

    public WebClientRegistration(ILogger<WebClientRegistration> log)
    {
        _log = log;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Other plugins finish loading during startup; try a few times in the background.
        _ = Task.Run(
            async () =>
            {
                for (int attempt = 0; attempt < 6 && !cancellationToken.IsCancellationRequested; attempt++)
                {
                    if (TryRegister())
                    {
                        return;
                    }

                    await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
                }

                _log.LogInformation(
                    "JavaScript Injector plugin not found. That is fine if the web client already loads the " +
                    "DVD Menus script (the project's Docker image does); otherwise see the DVD Menus README.");
            },
            cancellationToken);

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private bool TryRegister()
    {
        var plugin = Plugin.Instance;
        if (plugin is null || !plugin.Configuration.UseJavaScriptInjector)
        {
            return plugin is not null; // disabled on purpose: nothing more to do
        }

        try
        {
            Assembly? injector = AssemblyLoadContext.All
                .SelectMany(context => context.Assemblies)
                .FirstOrDefault(a => a.FullName?.Contains("Jellyfin.Plugin.JavaScriptInjector", StringComparison.Ordinal) ?? false);

            MethodInfo? register = injector?
                .GetType("Jellyfin.Plugin.JavaScriptInjector.PluginInterface")?
                .GetMethod("RegisterScript");
            if (register is null)
            {
                return false;
            }

            string payload = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["id"] = plugin.Id + "-loader",
                ["name"] = "DVD Menus",
                ["script"] = Loader,
                ["enabled"] = true,
                ["requiresAuthentication"] = true,
                ["pluginId"] = plugin.Id.ToString(),
                ["pluginName"] = plugin.Name,
                ["pluginVersion"] = plugin.Version.ToString()
            });

            // The injector's method takes a Newtonsoft JObject from its own load context;
            // build one through reflection rather than taking a dependency on Newtonsoft.
            Type payloadType = register.GetParameters()[0].ParameterType;
            MethodInfo? parse = payloadType.GetMethod("Parse", [typeof(string)]);
            object? argument = parse is not null ? parse.Invoke(null, [payload]) : payload;

            bool ok = register.Invoke(null, [argument]) is true;
            if (ok)
            {
                _log.LogInformation("Registered the DVD Menus web client with the JavaScript Injector plugin.");
            }

            return ok;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not register with the JavaScript Injector plugin.");
            return false;
        }
    }
}
