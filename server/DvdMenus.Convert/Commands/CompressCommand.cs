namespace DvdMenus.Convert.Commands;

public static class CompressCommand
{
    public static Task<int> RunAsync(CommandLine options, CancellationToken ct)
    {
        Console.Error.WriteLine("dvdmenus-convert: compress is not built yet");
        return Task.FromResult(Program.ExitUsage);
    }
}
