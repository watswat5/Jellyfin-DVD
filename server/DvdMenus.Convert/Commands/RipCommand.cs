namespace DvdMenus.Convert.Commands;

public static class RipCommand
{
    public static Task<int> RunAsync(CommandLine options, CancellationToken ct)
    {
        Console.Error.WriteLine("dvdmenus-convert: rip is not built yet");
        return Task.FromResult(Program.ExitUsage);
    }
}
