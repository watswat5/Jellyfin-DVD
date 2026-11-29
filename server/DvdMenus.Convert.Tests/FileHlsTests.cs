using System.Diagnostics;
using DvdMenus.Core.Streaming;
using Microsoft.Extensions.Logging.Abstractions;

namespace DvdMenus.Convert.Tests;

/// <summary>
/// FileHls on a small Matroska file made with ffmpeg (H.264 with a key frame every 2 s, AC-3
/// audio, 12 s). Skipped when ffmpeg is not on PATH.
/// </summary>
public sealed class FileHlsTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "dvdmenus-filehls-" + Guid.NewGuid().ToString("N")[..8]);

    public FileHlsTests()
    {
        Directory.CreateDirectory(_folder);
    }

    [FfmpegFact]
    public void ProbeReadsCodecsAndLength()
    {
        string mkv = MakeFile();
        var info = FileHls.Probe("ffmpeg", mkv);
        Assert.Equal("h264", info.VideoCodec);
        Assert.Equal(["ac3"], info.AudioCodecs);
        Assert.InRange(info.DurationMs, 11_900, 12_200);
    }

    [FfmpegFact]
    public async Task CopyingStartsOnTheKeyFrameBeforeTheStart()
    {
        string mkv = MakeFile();
        using var hls = FileHls.Start("ffmpeg", mkv, Path.Combine(_folder, "out"), 1, 5_000, 0, null, NullLogger.Instance);
        Assert.Equal(4_000, hls.OffsetMs); // key frames at 0, 2, 4, ... s

        string? playlist = await hls.GetPlaylistAsync(CancellationToken.None);
        Assert.NotNull(playlist);
        Assert.Contains("#EXT-X-MAP:URI=\"g001-init.mp4\"", playlist);
        Assert.Contains("#EXT-X-ENDLIST", playlist); // a short file is served whole
        Assert.NotNull(hls.ResolveFile("g001-init.mp4"));
        Assert.NotNull(hls.ResolveFile("g001-00000.m4s"));
        Assert.Null(hls.ResolveFile("../g001-00000.m4s"));
        Assert.Null(hls.ResolveFile("g002-00000.m4s"));
    }

    [FfmpegFact]
    public void FromTheStartTheOffsetIsZero()
    {
        string mkv = MakeFile();
        using var hls = FileHls.Start("ffmpeg", mkv, Path.Combine(_folder, "out"), 2, 0, 0, null, NullLogger.Instance);
        Assert.Equal(0, hls.OffsetMs);
    }

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private string MakeFile()
    {
        string mkv = Path.Combine(_folder, "title.mkv");
        var psi = new ProcessStartInfo("ffmpeg") { RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in new[]
        {
            "-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", "testsrc=size=320x240:rate=25:duration=12",
            "-f", "lavfi", "-i", "sine=frequency=440:duration=12",
            "-c:v", "libx264", "-preset", "ultrafast", "-g", "50", "-keyint_min", "50", "-sc_threshold", "0",
            "-c:a", "ac3", mkv
        })
        {
            psi.ArgumentList.Add(a);
        }

        using var p = Process.Start(psi)!;
        string errors = p.StandardError.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, errors);
        return mkv;
    }

    /// <summary>A fact that needs ffmpeg with libx264 on PATH.</summary>
    [AttributeUsage(AttributeTargets.Method)]
    private sealed class FfmpegFactAttribute : FactAttribute
    {
        public FfmpegFactAttribute()
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo("ffmpeg", "-hide_banner -encoders") { RedirectStandardOutput = true, UseShellExecute = false });
                string encoders = p!.StandardOutput.ReadToEnd();
                p.WaitForExit();
                if (!encoders.Contains("libx264", StringComparison.Ordinal))
                {
                    Skip = "ffmpeg has no libx264.";
                }
            }
            catch (System.ComponentModel.Win32Exception)
            {
                Skip = "ffmpeg is not on PATH.";
            }
        }
    }
}
