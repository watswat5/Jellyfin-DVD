namespace DvdMenus.Convert.Commands;

public static class AnalyseCommand
{
    public static Task<int> RunAsync(CommandLine options, CancellationToken ct)
    {
        Console.Error.WriteLine("dvdmenus-convert: analyse is not built yet");
        return Task.FromResult(Program.ExitUsage);
    }
}
