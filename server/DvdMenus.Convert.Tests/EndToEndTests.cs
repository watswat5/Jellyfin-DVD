using DvdMenus.Convert.Commands;
using DvdMenus.Convert.Encoding;
using DvdMenus.Convert.Output;
using DvdMenus.Core.Disc;

namespace DvdMenus.Convert.Tests;

/// <summary>
/// Compresses one short real title and verifies the folder against the ISO. Skipped (returns)
/// when the disc or an ffmpeg with libsvtav1 is missing.
/// </summary>
public sealed class EndToEndTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dvdmenus-e2e-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public async Task GirlHappy_ShortExtra_CompressAndVerify()
    {
        if (!TestDiscs.Has(TestDiscs.GirlHappy))
        {
            return; // the disc is not on this machine
        }

        string ffmpeg = CompressCommand.ResolveFfmpeg(null, Environment.GetEnvironmentVariable("DVDMENUS_FFMPEG"), File.Exists);
        if (await FfmpegProcess.VersionAsync(ffmpeg, CancellationToken.None) is null
            || !(await FfmpegProcess.EncodersAsync(ffmpeg, CancellationToken.None)).Contains("libsvtav1"))
        {
            return; // no usable ffmpeg
        }

        string outDir = Path.Combine(_dir, "gh");
        var options = CommandLine.Parse([TestDiscs.GirlHappy, outDir, "--preset", "12", "--titles", "vts01-pgc02", "--ffmpeg", ffmpeg, "--json"]);
        int code = await CompressCommand.RunAsync(options, CancellationToken.None);
        Assert.Equal(Program.ExitOk, code);
        Assert.False(Directory.Exists(outDir + ".work")); // removed after a passing check

        var index = ConvertedDisc.Load(outDir);
        var title = Assert.Single(index.Titles);
        Assert.Equal((1, 2, "vts01-pgc02.mkv"), (title.Vts, title.Pgc, title.File));
        Assert.Equal("eng", Assert.Single(title.Audio).Lang);
        Assert.Equal(0, title.Cells[0].FileStartMs);
        Assert.InRange(title.Cells[0].FileEndMs, 11_500, 12_600);

        var result = await Verifier.VerifyAsync(outDir, TestDiscs.GirlHappy, ffmpeg, CancellationToken.None);
        Assert.True(result.Passed, string.Join("\n", result.Checks.Where(c => !c.Passed).Select(c => $"{c.Name}: {c.Detail}")));
        Assert.Contains(result.Checks, c => c.Name == "kept files match source");
        Assert.Contains(result.Checks, c => c.Name == "vts01-pgc02.mkv duration");
    }

    [Fact]
    public async Task VideoTsFolderIsRefused()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "VIDEO_TS"));
        var options = CommandLine.Parse([_dir, Path.Combine(_dir, "out"), "--dry-run", "--ffmpeg", "/nonexistent/ffmpeg"]);
        Assert.Equal(Program.ExitSourceUnreadable, await CompressCommand.RunAsync(options, CancellationToken.None));
    }
}
