using DvdMenus.Convert.Commands;

namespace DvdMenus.Convert;

/// <summary>
/// dvdmenus-convert: rips DVDs and compresses them into folders that keep their menus.
/// See docs/CONVERT-DESIGN.md.
/// </summary>
public static class Program
{
    public const int ExitOk = 0;
    public const int ExitUsage = 1;
    public const int ExitSourceUnreadable = 2;
    public const int ExitEncodeFailed = 3;
    public const int ExitVerifyFailed = 4;

    private const string Usage = """
        usage:
          dvdmenus-convert analyse  <source> [--json]
          dvdmenus-convert rip      <drive> <out.iso> [--resume] [--json]
          dvdmenus-convert compress <source> <out folder> [--codec av1|h264] [--crf n] [--preset n]
                                    [--grain auto|off|n] [--languages en,fr] [--jobs n] [--work dir]
                                    [--keep-work] [--dry-run] [--ffmpeg path] [--titles vts01-pgc02,...] [--json]
          dvdmenus-convert verify   <out folder> [--source src] [--ffmpeg path] [--json]
          dvdmenus-convert view     <out folder> [--source src] [--host addr] [--port n] [--no-browser]
        """;

    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            Console.Error.WriteLine(Usage);
            return args.Length == 0 ? ExitUsage : ExitOk;
        }

        var options = CommandLine.Parse(args.Skip(1));
        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancel.Cancel();
        };

        try
        {
            return args[0] switch
            {
                "analyse" or "analyze" => await AnalyseCommand.RunAsync(options, cancel.Token),
                "rip" => await RipCommand.RunAsync(options, cancel.Token),
                "compress" => await CompressCommand.RunAsync(options, cancel.Token),
                "verify" => await VerifyCommand.RunAsync(options, cancel.Token),
                "view" => await ViewCommand.RunAsync(options, cancel.Token),
                _ => UsageError($"unknown command '{args[0]}'")
            };
        }
        catch (CommandLineException ex)
        {
            return UsageError(ex.Message);
        }
    }

    private static int UsageError(string message)
    {
        Console.Error.WriteLine($"dvdmenus-convert: {message}");
        Console.Error.WriteLine(Usage);
        return ExitUsage;
    }
}
