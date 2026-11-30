using System.Net;
using System.Reflection;
using DvdMenus.Core.Dvd;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DvdMenus.Convert.Viewer;

/// <summary>What the viewer was started on. Paths from the browser are never accepted.</summary>
/// <param name="Folder">The converted folder.</param>
/// <param name="Source">The original disc for comparison, if given.</param>
public sealed record ViewerOptions(string Folder, string? Source);

/// <summary>
/// The test viewer's web server: the DVD Menus protocol, the compressed titles' streams and the
/// viewer page, on 127.0.0.1 unless the caller names another address. Built like DvdMenus.DevServer.
/// </summary>
public static class ViewerHost
{
    /// <summary>Path of the page, relative to the server's root.</summary>
    public const string PagePath = "/DvdMenus/web/viewer.html";

    /// <summary>
    /// Builds the server. <paramref name="port"/> 0 picks a free port; the bound address is in
    /// the application's URLs once started.
    /// </summary>
    public static WebApplication Build(ViewerOptions viewer, int port, string ffmpeg, bool verbose)
        => Build(viewer, IPAddress.Loopback, port, ffmpeg, verbose);

    /// <summary>Builds the server, listening on <paramref name="host"/>.</summary>
    public static WebApplication Build(ViewerOptions viewer, IPAddress host, int port, string ffmpeg, bool verbose)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(k => k.Listen(host, port));
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(o => o.SingleLine = true);
        builder.Logging.SetMinimumLevel(verbose ? LogLevel.Debug : LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft", verbose ? LogLevel.Information : LogLevel.Warning);

        var options = new DvdSessionOptions
        {
            FfmpegPath = ffmpeg,
            WorkDirectory = Path.Combine(Path.GetTempPath(), "dvdmenus-viewer-" + Environment.ProcessId),
            MaxSessions = 4
        };

        builder.Services.AddSingleton(viewer);
        builder.Services.AddSingleton(sp => new DvdSessionManager(() => options, sp.GetRequiredService<ILoggerFactory>()));
        builder.Services.AddControllers()
            .AddApplicationPart(typeof(ViewerController).Assembly)
            .ConfigureApplicationPartManager(m => m.FeatureProviders.Add(new ViewerControllerProvider()));

        var app = builder.Build();
        app.MapControllers();
        app.MapGet("/", () => Results.Redirect(PagePath));
        app.Lifetime.ApplicationStopped.Register(() =>
        {
            try
            {
                if (Directory.Exists(options.WorkDirectory))
                {
                    Directory.Delete(options.WorkDirectory, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // left for the next run's sweep
            }
        });
        return app;
    }

    /// <summary>Adds the (internal) viewer controller to the ones ASP.NET finds by itself.</summary>
    private sealed class ViewerControllerProvider : ControllerFeatureProvider
    {
        protected override bool IsController(TypeInfo typeInfo) =>
            typeInfo.AsType() == typeof(ViewerController) || base.IsController(typeInfo);
    }
}
