using System.Text.Json;
using DvdMenus.Convert.Ripping;

namespace DvdMenus.Convert.Commands;

/// <summary>rip &lt;drive&gt; &lt;out.iso&gt; [--resume] [--json]: copies a disc to a decrypted ISO.</summary>
public static class RipCommand
{
    /// <summary>Runs the command and returns the process exit code.</summary>
    public static Task<int> RunAsync(CommandLine options, CancellationToken ct)
    {
        string device = options.Require(0, "drive");
        string output = options.Require(1, "output ISO path");
        bool json = options.Flag("json");
        bool resume = options.Flag("resume");

        if (!File.Exists(device) && !device.StartsWith("/dev/", StringComparison.Ordinal))
        {
            Console.Error.WriteLine($"dvdmenus-convert: {device} not found");
            return Task.FromResult(Program.ExitSourceUnreadable);
        }

        var progress = new LineProgress(json);
        try
        {
            var result = new DiscRipper().Rip(device, output, resume, progress, ct);
            Summarise(result, json);
            return Task.FromResult(Program.ExitOk);
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine($"dvdmenus-convert: cancelled; rerun with --resume to continue from {output}.part");
            return Task.FromResult(Program.ExitSourceUnreadable);
        }
        catch (Exception ex) when (ex is RipException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"dvdmenus-convert: {ex.Message}");
            return Task.FromResult(Program.ExitSourceUnreadable);
        }
    }

    private static void Summarise(RipResult result, bool json)
    {
        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                type = "done",
                output = result.OutputPath,
                sectors = result.Sectors,
                seconds = result.Elapsed.TotalSeconds,
                badSectors = result.BadSectors.Select(b => new { sector = b.Sector, file = b.File, offset = b.Offset })
            }));
            return;
        }

        Console.WriteLine($"done in {result.Elapsed.TotalMinutes:0.0} min: {result.Sectors} sectors, {result.BadSectors.Count} unreadable");
        foreach (var bad in result.BadSectors.Take(20))
        {
            Console.WriteLine($"  sector {bad.Sector}: {bad.File} +{bad.Offset}");
        }

        if (result.BadSectors.Count > 20)
        {
            Console.WriteLine($"  ... and {result.BadSectors.Count - 20} more");
        }
    }

    /// <summary>Prints a progress line at most every few seconds; synchronous, unlike Progress&lt;T&gt;.</summary>
    private sealed class LineProgress(bool json) : IProgress<RipProgress>
    {
        private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
        private DateTime _last = DateTime.UtcNow;

        public void Report(RipProgress p)
        {
            var now = DateTime.UtcNow;
            if (now - _last < Interval)
            {
                return;
            }

            _last = now;
            double percent = p.SectorsDone * 100.0 / p.Total;
            double etaSeconds = p.MbPerSecond > 0 ? (p.Total - p.SectorsDone) * 2048.0 / 1e6 / p.MbPerSecond : 0;
            if (json)
            {
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    type = "progress",
                    sectorsDone = p.SectorsDone,
                    total = p.Total,
                    percent,
                    mbPerSecond = p.MbPerSecond,
                    etaSeconds,
                    unreadable = p.BadSectors
                }));
            }
            else
            {
                Console.WriteLine($"{percent,5:0.0}%  {p.MbPerSecond,5:0.0} MB/s  ETA {etaSeconds / 60,4:0.0} min  unreadable so far: {p.BadSectors}");
            }
        }
    }
}
