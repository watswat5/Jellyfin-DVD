using System.Diagnostics;
using DvdMenus.Convert.Viewer;
using DvdMenus.Core.Disc;
using DvdMenus.Core.Dvd;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DvdMenus.Convert.Commands;

/// <summary>
/// view &lt;folder&gt; [--source &lt;iso&gt;] [--host addr] [--port n] [--ffmpeg path] [--no-browser] [--verbose]:
/// plays a converted folder with its menus in the browser, with a debug panel and a side by side
/// comparison with the original disc. Serves on 127.0.0.1 unless --host names another local
/// address (a Tailscale address, say, or 0.0.0.0 for every interface), until Ctrl+C.
/// </summary>
public static class ViewCommand
{
    /// <summary>Default port of the viewer.</summary>
    public const int DefaultPort = 8099;

    /// <summary>Runs the command and returns the process exit code.</summary>
    public static async Task<int> RunAsync(CommandLine options, CancellationToken ct)
    {
        string folder = Path.GetFullPath(options.Require(0, "converted folder"));
        string? source = options.Value("source") is { } s ? Path.GetFullPath(s) : null;
        int port = options.Int("port") ?? DefaultPort;
        string hostText = options.Value("host") ?? "127.0.0.1";
        if (!System.Net.IPAddress.TryParse(hostText, out var host))
        {
            Console.Error.WriteLine($"dvdmenus-convert: --host {hostText} is not an IP address");
            return Program.ExitUsage;
        }
        string ffmpeg = options.Value("ffmpeg") ?? Environment.GetEnvironmentVariable("DVDMENUS_FFMPEG")
            ?? (File.Exists("/usr/lib/jellyfin-ffmpeg/ffmpeg") ? "/usr/lib/jellyfin-ffmpeg/ffmpeg" : "ffmpeg");

        if (!ConvertedDisc.IsConvertedFolder(folder))
        {
            Console.Error.WriteLine($"dvdmenus-convert: {folder} is not a converted folder (no {ConvertedDisc.IndexFile})");
            return Program.ExitSourceUnreadable;
        }

        if (source is not null && !File.Exists(source) && !Directory.Exists(source))
        {
            Console.Error.WriteLine($"dvdmenus-convert: {source} not found");
            return Program.ExitSourceUnreadable;
        }

        if (DvdSessionManager.UnavailableReason is { } reason)
        {
            Console.Error.WriteLine($"dvdmenus-convert: {reason}");
            return Program.ExitSourceUnreadable;
        }

        var app = ViewerHost.Build(new ViewerOptions(folder, source), host, port, ffmpeg, options.Flag("verbose"));
        try
        {
            await app.StartAsync(ct);
        }
        catch (IOException ex)
        {
            Console.Error.WriteLine($"dvdmenus-convert: cannot listen on {hostText}:{port}: {ex.Message}");
            return Program.ExitUsage;
        }

        string address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses.FirstOrDefault()
            ?? $"http://{hostText}:{port}";
        string url = address.TrimEnd('/') + ViewerHost.PagePath;
        Console.WriteLine($"viewer: {url}");
        Console.WriteLine("Ctrl+C to stop.");
        if (!options.Flag("no-browser"))
        {
            OpenBrowser(url);
        }

        // Ctrl+C reaches the host's own console lifetime, which stops the app; ct covers the rest.
        try
        {
            await app.WaitForShutdownAsync(ct);
        }
        catch (OperationCanceledException)
        {
            await app.StopAsync(CancellationToken.None);
        }

        await app.DisposeAsync();
        return Program.ExitOk;
    }

    private static void OpenBrowser(string url)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            else if (OperatingSystem.IsMacOS())
            {
                Process.Start("open", url);
            }
            else if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
            {
                Process.Start(new ProcessStartInfo("xdg-open", url) { RedirectStandardOutput = true, RedirectStandardError = true });
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // no browser here; the URL is printed
        }
    }
}
