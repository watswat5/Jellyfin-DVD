using DvdMenus.Convert.Commands;
using DvdMenus.Convert.Encoding;
using DvdMenus.Convert.Service;
using DvdMenus.Core.Disc;

namespace DvdMenus.Convert.Tests;

public sealed class CompressionQueueTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dvdmenus-queue-" + Guid.NewGuid().ToString("N"));

    public CompressionQueueTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public async Task OutputThatExistsFailsWithoutTouchingTheSource()
    {
        string source = Path.Combine(_dir, "disc.iso");
        File.WriteAllBytes(source, new byte[2048]);
        string output = Directory.CreateDirectory(Path.Combine(_dir, "Film (1965)")).FullName;

        using var queue = new CompressionQueue();
        queue.Enqueue(Request(source, output, deleteOriginal: true));
        await queue.WhenIdleAsync(CancellationToken.None);

        var status = queue.Get("item")!;
        Assert.Equal(CompressionState.Failed, status.State);
        Assert.Contains("exists already", status.Error, StringComparison.Ordinal);
        Assert.True(File.Exists(source));
        Assert.False(status.OriginalDeleted);
    }

    [Fact]
    public async Task UnreadableDiscFailsAndKeepsTheSource()
    {
        string source = Path.Combine(_dir, "disc.iso");
        File.WriteAllBytes(source, new byte[2048 * 20]);
        using var queue = new CompressionQueue();
        queue.Enqueue(Request(source, Path.Combine(_dir, "Film"), deleteOriginal: true) with { FfmpegPath = Ffmpeg() ?? "ffmpeg" });
        await queue.WhenIdleAsync(CancellationToken.None);

        var status = queue.Get("item")!;
        Assert.Equal(CompressionState.Failed, status.State);
        Assert.False(string.IsNullOrEmpty(status.Error));
        Assert.True(File.Exists(source));
        Assert.False(Directory.Exists(Path.Combine(_dir, "Film")));
    }

    /// <summary>One short real title, through the queue as the plugin runs it, deleting the "original" (a link to the disc).</summary>
    [Fact]
    public async Task GirlHappy_ShortExtra_IntoTheLibraryAndOriginalDeleted()
    {
        string? ffmpeg = Ffmpeg();
        if (!TestDiscs.Has(TestDiscs.GirlHappy) || ffmpeg is null)
        {
            return; // the disc or a usable ffmpeg is not on this machine
        }

        string link = Path.Combine(_dir, "GIRL_HAPPY.iso");
        File.CreateSymbolicLink(link, TestDiscs.GirlHappy);
        string output = Path.Combine(_dir, "Girl Happy (1965)");
        bool scanned = false;
        var seen = new List<string>();

        using var queue = new CompressionQueue();
        queue.Enqueue(Request(link, output, deleteOriginal: true) with
        {
            FfmpegPath = ffmpeg,
            ExtraArguments = ["--preset", "12", "--titles", "vts01-pgc02"],
            AfterDone = _ =>
            {
                scanned = true;
                return Task.CompletedTask;
            }
        });

        // While it runs: a second job for the same disc is refused, another waits and can be stopped.
        Assert.Throws<InvalidOperationException>(() => queue.Enqueue(Request(link, Path.Combine(_dir, "Other"), false)));
        Assert.Equal(CompressionState.Queued, queue.Enqueue(Request(link, Path.Combine(_dir, "Other"), false) with { Key = "other" }).State);
        Assert.True(queue.Cancel("other"));
        Assert.Equal(CompressionState.Cancelled, queue.Get("other")!.State);

        while (queue.Get("item")!.State is CompressionState.Queued or CompressionState.Running)
        {
            seen.Add(queue.Get("item")!.Stage);
            await Task.Delay(50);
        }

        var status = queue.Get("item")!;
        Assert.True(status.State == CompressionState.Done, status.Error);
        Assert.Equal(1, status.Fraction);
        Assert.True(status.OriginalDeleted);
        Assert.True(scanned);
        Assert.True(status.OutputBytes > 0);
        Assert.Equal(new FileInfo(TestDiscs.GirlHappy).Length, status.SourceBytes);
        Assert.Contains("Checking the result", seen);

        Assert.False(File.Exists(link));
        Assert.True(File.Exists(TestDiscs.GirlHappy)); // only the link went
        Assert.False(Directory.Exists(output + CompressionQueue.PartialSuffix));
        Assert.True(ConvertedDisc.IsConvertedFolder(output));
        Assert.False(Directory.Exists(Path.Combine(_dir, "work"))); // removed after a passing check
    }

    private CompressionRequest Request(string source, string output, bool deleteOriginal) => new()
    {
        Key = "item",
        Name = "Film",
        Source = source,
        Output = output,
        WorkDirectory = Path.Combine(_dir, "work"),
        FfmpegPath = "/nonexistent/ffmpeg",
        DeleteOriginal = deleteOriginal
    };

    private static string? Ffmpeg()
    {
        string ffmpeg = CompressCommand.ResolveFfmpeg(null, Environment.GetEnvironmentVariable("DVDMENUS_FFMPEG"), File.Exists);
        return FfmpegProcess.VersionAsync(ffmpeg, CancellationToken.None).GetAwaiter().GetResult() is not null
            && FfmpegProcess.EncodersAsync(ffmpeg, CancellationToken.None).GetAwaiter().GetResult().Contains("libsvtav1")
            ? ffmpeg
            : null;
    }
}
