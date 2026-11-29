using DvdMenus.Convert.Analysis;
using DvdMenus.Convert.Encoding;
using DvdMenus.Core.Disc.Ifo;

namespace DvdMenus.Convert.Tests;

public class FfmpegCommandBuilderTests
{
    private static readonly CellRun Run = new([1], [], []);

    private static readonly uint[] Palette = Enumerable.Range(0, 16).Select(_ => 0x00108080u).ToArray();

    private const string Pal16 = "000000,000000,000000,000000,000000,000000,000000,000000,000000,000000,000000,000000,000000,000000,000000,000000";

    private static List<string> Part(PlannedTitle t, EncoderSettings? s = null, params double[] keys) =>
        FfmpegCommandBuilder.Part(t, Run, s ?? new EncoderSettings(), "out.mkv", keys.Select(TimeSpan.FromSeconds).ToList());

    private static PlannedTitle Title(ContentType c, VideoStandard std = VideoStandard.Ntsc, bool wide = true) =>
        TrackLabelerTests.Title([TrackLabelerTests.Track(0x80, "eng")], [], c, std, wide, Palette);

    private static string Vf(List<string> args) => args[args.IndexOf("-vf") + 1];

    [Fact]
    public void Av1FilmWholeCommand()
    {
        var t = TrackLabelerTests.Title(
            [TrackLabelerTests.Track(0x80, "eng"), TrackLabelerTests.Track(0x81, "fre", keep: false), TrackLabelerTests.Track(0x82, "spa")],
            [TrackLabelerTests.Track(0x20, "eng"), TrackLabelerTests.Track(0x21, "fre", keep: false)],
            ContentType.Film, palette: Palette);
        var a = Part(t, new EncoderSettings(), 0, 600.5);
        Assert.Equal(
        [
            "-hide_banner", "-nostats", "-loglevel", "warning", "-progress", "pipe:2", "-y",
            "-fflags", "+genpts", "-probesize", "64M", "-analyzeduration", "120M",
            "-palette", Pal16, "-f", "mpeg", "-i", "pipe:0",
            "-map", "0:i:0x1e0", "-map", "0:i:0x80", "-map", "0:i:0x82", "-map", "0:i:0x20",
            "-vf", "fieldmatch=order=auto:combmatch=full,yadif=deint=interlaced,decimate,setdar=16/9",
            "-c:v", "libsvtav1", "-preset", "5", "-crf", "30", "-pix_fmt", "yuv420p10le",
            "-svtav1-params", "tune=0:film-grain=8:film-grain-denoise=1",
            "-g", "240", "-force_key_frames", "0.000,600.500",
            "-c:a", "copy", "-c:s", "dvdsub", "-palette", Pal16,
            "-max_muxing_queue_size", "4096", "-f", "matroska", "out.mkv"
        ], a);
    }

    [Fact]
    public void H264ProgressiveWholeCommand()
    {
        var a = Part(Title(ContentType.Progressive, wide: false), new EncoderSettings { Codec = Codec.H264 });
        Assert.Equal(
        [
            "-hide_banner", "-nostats", "-loglevel", "warning", "-progress", "pipe:2", "-y",
            "-fflags", "+genpts", "-probesize", "64M", "-analyzeduration", "120M",
            "-f", "mpeg", "-i", "pipe:0", "-map", "0:i:0x1e0", "-map", "0:i:0x80",
            "-vf", "setdar=4/3",
            "-c:v", "libx264", "-preset", "slow", "-crf", "20", "-tune", "film", "-pix_fmt", "yuv420p",
            "-g", "240", "-c:a", "copy",
            "-max_muxing_queue_size", "4096", "-f", "matroska", "out.mkv"
        ], a);
    }

    [Theory]
    [InlineData(ContentType.Film, VideoStandard.Ntsc, "fieldmatch=order=auto:combmatch=full,yadif=deint=interlaced,decimate,setdar=16/9")]
    [InlineData(ContentType.Film, VideoStandard.Pal, "fieldmatch=order=auto:combmatch=full,yadif=deint=interlaced,setdar=16/9")]
    [InlineData(ContentType.SoftTelecine, VideoStandard.Ntsc, "fps=24000/1001,setdar=16/9")]
    [InlineData(ContentType.SoftTelecine, VideoStandard.Pal, "setdar=16/9")]
    [InlineData(ContentType.Progressive, VideoStandard.Ntsc, "setdar=16/9")]
    [InlineData(ContentType.Interlaced, VideoStandard.Ntsc, "bwdif=mode=send_field:deint=all,setdar=16/9")]
    [InlineData(ContentType.Mixed, VideoStandard.Pal, "bwdif=mode=send_field:deint=all,setdar=16/9")]
    [InlineData(ContentType.Unknown, VideoStandard.Ntsc, "bwdif=mode=send_field:deint=all,setdar=16/9")]
    public void FilterChainPerContentType(ContentType c, VideoStandard std, string expected)
    {
        foreach (var codec in new[] { Codec.Av1, Codec.H264 })
        {
            Assert.Equal(expected, Vf(Part(Title(c, std), new EncoderSettings { Codec = codec })));
        }
    }

    [Theory]
    [InlineData(ContentType.SoftTelecine)]
    [InlineData(ContentType.Film)]
    [InlineData(ContentType.Progressive)]
    public void NeverTheRateOption(ContentType c)
    {
        // -r would move the first frame to time 0 and the video ahead of the audio; soft telecine
        // gets the fps filter instead (see FilterChainPerContentType).
        Assert.DoesNotContain("-r", Part(Title(c)));
    }

    [Theory]
    [InlineData(ContentType.Film, 8)]
    [InlineData(ContentType.SoftTelecine, 8)]
    [InlineData(ContentType.Progressive, 8)]
    [InlineData(ContentType.Interlaced, 0)]
    [InlineData(ContentType.Mixed, 0)]
    public void AutoGrain(ContentType c, int grain)
    {
        var a = Part(Title(c));
        Assert.Equal($"tune=0:film-grain={grain}:film-grain-denoise={(grain > 0 ? 1 : 0)}", a[a.IndexOf("-svtav1-params") + 1]);
    }

    [Fact]
    public void FixedAndOffGrain()
    {
        var on = Part(Title(ContentType.Interlaced), new EncoderSettings { Grain = GrainSetting.Parse("12"), Crf = 35, Preset = 8 });
        Assert.Equal("tune=0:film-grain=12:film-grain-denoise=1", on[on.IndexOf("-svtav1-params") + 1]);
        Assert.Equal("35", on[on.IndexOf("-crf") + 1]);
        Assert.Equal("8", on[on.IndexOf("-preset") + 1]);
        var off = Part(Title(ContentType.Film), new EncoderSettings { Grain = GrainSetting.Off });
        Assert.Equal("tune=0:film-grain=0:film-grain-denoise=0", off[off.IndexOf("-svtav1-params") + 1]);
    }

    [Fact]
    public void LpcmBecomesFlacAtItsOutputIndex()
    {
        var lpcm = new PlannedTrack(0xA0, 2, "eng", "x", true, false, false,
            new AudioAttributes(AudioFormat.Lpcm, "en", 0, 2, 48000), null);
        var t = TrackLabelerTests.Title([TrackLabelerTests.Track(0x80, "eng"), TrackLabelerTests.Track(0x81, "fre", keep: false), lpcm], []);
        var a = Part(t);
        Assert.Equal(["-c:a", "copy", "-c:a:1", "flac"], a.Skip(a.IndexOf("-c:a")).Take(4));
        Assert.Contains("0:i:0xa0", a);
        Assert.DoesNotContain("0:i:0x81", a);
    }

    [Fact]
    public void NoSubtitlesMeansNoPaletteOrSubtitleCodec()
    {
        var a = Part(Title(ContentType.Film));
        Assert.DoesNotContain("-palette", a);
        Assert.DoesNotContain("-c:s", a);
    }

    [Fact]
    public void ConcatLabels()
    {
        var labels = new[]
        {
            new StreamLabel('a', 0, "eng", "English (AC-3 2.0)", true, false),
            new StreamLabel('s', 0, "eng", "English (forced)", false, true)
        };
        Assert.Equal(
        [
            "-hide_banner", "-nostats", "-loglevel", "warning", "-y",
            "-f", "concat", "-safe", "0", "-i", "parts.txt", "-i", "ch.ffmeta",
            "-map", "0", "-map_metadata", "-1", "-map_chapters", "1", "-c", "copy",
            "-metadata:s:a:0", "language=eng", "-metadata:s:a:0", "title=English (AC-3 2.0)", "-disposition:a:0", "default",
            "-metadata:s:s:0", "language=eng", "-metadata:s:s:0", "title=English (forced)", "-disposition:s:0", "forced",
            "-metadata", "title=Disc", "out.mkv"
        ], FfmpegCommandBuilder.Concat("parts.txt", "ch.ffmeta", labels, "Disc", "out.mkv"));
    }

    [Fact]
    public void ProbeArguments() =>
        Assert.Equal(
            ["-v", "error", "-show_entries", "format=start_time,duration:stream=index,codec_name,codec_type", "-of", "json", "a.mkv"],
            FfmpegCommandBuilder.Probe("a.mkv"));

    [Fact]
    public void ShellStringQuotesOnlyWhenNeeded() =>
        Assert.Equal("-map 0:i:0x80 'title=It'\\''s a b' '' a.mkv",
            FfmpegCommandBuilder.ToShellString(["-map", "0:i:0x80", "title=It's a b", "", "a.mkv"]));
}
