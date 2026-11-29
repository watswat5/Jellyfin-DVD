namespace DvdMenus.Convert.Commands;

public static class ViewCommand
{
    public static Task<int> RunAsync(CommandLine options, CancellationToken ct)
    {
        Console.Error.WriteLine("dvdmenus-convert: view is not built yet");
        return Task.FromResult(Program.ExitUsage);
    }
}
