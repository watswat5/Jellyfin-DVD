using System.Text.Json;
using DvdMenus.Convert.Output;

namespace DvdMenus.Convert.Commands;

/// <summary><c>verify &lt;out folder&gt; [--source src] [--json]</c>: checks a converted folder.</summary>
public static class VerifyCommand
{
    /// <summary>Runs the command; returns a <see cref="Program"/> exit code.</summary>
    public static async Task<int> RunAsync(CommandLine options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);
        string folder = options.Require(0, "<out folder>");
        string? source = options.Value("source");
        bool json = options.Flag("json");
        string ffmpeg = CompressCommand.ResolveFfmpeg(options.Value("ffmpeg"), Environment.GetEnvironmentVariable("DVDMENUS_FFMPEG"), File.Exists);
        if (!Directory.Exists(folder))
        {
            Console.Error.WriteLine($"dvdmenus-convert: {folder} is not a folder");
            return Program.ExitUsage;
        }

        VerifyResult result;
        try
        {
            result = await Verifier.VerifyAsync(folder, source, ffmpeg, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("dvdmenus-convert: cancelled");
            return Program.ExitVerifyFailed;
        }

        if (json)
        {
            Console.Out.WriteLine(JsonSerializer.Serialize(new
            {
                type = "done",
                passed = result.Passed,
                checks = result.Checks.Select(c => new { name = c.Name, passed = c.Passed, detail = c.Detail })
            }));
        }
        else
        {
            foreach (var c in result.Checks)
            {
                Console.Out.WriteLine($"{(c.Passed ? "ok  " : "FAIL")}  {c.Name}: {c.Detail}");
            }

            Console.Out.WriteLine(result.Passed
                ? $"passed: {result.Checks.Count} checks"
                : $"FAILED: {result.Checks.Count(c => !c.Passed)} of {result.Checks.Count} checks");
        }

        return result.Passed ? Program.ExitOk : Program.ExitVerifyFailed;
    }
}
