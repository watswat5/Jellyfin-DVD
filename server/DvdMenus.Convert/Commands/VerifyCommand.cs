namespace DvdMenus.Convert.Commands;

public static class VerifyCommand
{
    public static Task<int> RunAsync(CommandLine options, CancellationToken ct)
    {
        Console.Error.WriteLine("dvdmenus-convert: verify is not built yet");
        return Task.FromResult(Program.ExitUsage);
    }
}
