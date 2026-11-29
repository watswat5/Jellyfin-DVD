using DvdMenus.Convert.Analysis;
using DvdMenus.Convert.Encoding;
using DvdMenus.Core.Disc.Ifo;

namespace DvdMenus.Convert.Tests;

public class ContentTypeDetectorTests
{
    // Shapes of the lines ffmpeg 8 prints for "-vf idet,showinfo=checksum=0" (captured from Girl Happy).
    private static string Frame(int n, long pts, int duration) =>
        $"[Parsed_showinfo_1 @ 0x7b1dd4004680] n:{n,4} pts:{pts,7} pts_time:{pts / 90000.0:0.######} duration:{duration,7} duration_time:{duration / 90000.0:0.#######} fmt:yuv420p cl:left sar:32/27 s:720x480 i:P iskey:0 type:B";

    private static List<string> Capture(int frames, Func<int, int> duration, string multi, string repeated)
    {
        var lines = new List<string>
        {
            "Input #0, mpeg, from 'pipe:0':",
            "[Parsed_showinfo_1 @ 0x7b1dd4004680] config in time_base: 1/90000, frame_rate: 30000/1001"
        };
        long pts = 0;
        for (int i = 0; i < frames; i++)
        {
            lines.Add(Frame(i, pts, duration(i)));
            lines.Add("[Parsed_showinfo_1 @ 0x7b1dd4004680]   side data - AVPanScan: (24 bytes)");
            pts += duration(i);
        }

        lines.Add($"[Parsed_idet_0 @ 0x72fd70004300] Repeated Fields: {repeated}");
        lines.Add("[Parsed_idet_0 @ 0x72fd70004300] Single frame detection: TFF:     0 BFF:     0 Progressive:   369 Undetermined:   112");
        lines.Add($"[Parsed_idet_0 @ 0x72fd70004300] Multi frame detection: {multi}");
        lines.Add("frame=  480 fps=0.0 q=-0.0 Lsize=N/A time=00:00:19.98 bitrate=N/A speed= 102x elapsed=0:00:00.19");
        return lines;
    }

    [Fact]
    public void SoftTelecine_FromFrameDurations()
    {
        var lines = Capture(480, i => i % 2 == 1 ? 4504 : 3003,
            "TFF:     0 BFF:     0 Progressive:   443 Undetermined:    38", "Neither:   481 Top:     0 Bottom:     0");
        var s = ContentTypeDetector.Parse(lines);
        Assert.Equal(480, s.Frames);
        Assert.Equal(240, s.RepeatFlagged);
        Assert.Equal((0, 0, 443, 38), (s.Tff, s.Bff, s.Progressive, s.Undetermined));
        Assert.Equal((481, 0, 0), (s.RepeatedNeither, s.RepeatedTop, s.RepeatedBottom));
        Assert.Equal(ContentType.SoftTelecine, ContentTypeDetector.Classify(s));
    }

    [Fact]
    public void HardTelecine_IsFilm()
    {
        var lines = Capture(600, _ => 3003,
            "TFF:   350 BFF:     0 Progressive:   240 Undetermined:    10", "Neither:   360 Top:   120 Bottom:   120");
        Assert.Equal(ContentType.Film, ContentTypeDetector.Classify(ContentTypeDetector.Parse(lines)));
    }

    [Fact]
    public void VideoInterlaced()
    {
        var lines = Capture(600, _ => 3003,
            "TFF:   590 BFF:     0 Progressive:     2 Undetermined:     8", "Neither:   598 Top:     1 Bottom:     2");
        Assert.Equal(ContentType.Interlaced, ContentTypeDetector.Classify(ContentTypeDetector.Parse(lines)));
    }

    [Fact]
    public void ProgressiveWithoutRepeats()
    {
        var lines = Capture(600, _ => 3003,
            "TFF:     0 BFF:     0 Progressive:   590 Undetermined:    10", "Neither:   600 Top:     0 Bottom:     0");
        Assert.Equal(ContentType.Progressive, ContentTypeDetector.Classify(ContentTypeDetector.Parse(lines)));
    }

    [Fact]
    public void SomeRepeatFlagsAreMixed()
    {
        // Girl Happy's 12-second trailer clip: 13 % repeat flags, 20 % interlaced.
        var lines = Capture(339, i => i % 8 == 0 ? 4504 : 3003,
            "TFF:    60 BFF:     0 Progressive:   240 Undetermined:    39", "Neither:   339 Top:     0 Bottom:     0");
        Assert.Equal(ContentType.Mixed, ContentTypeDetector.Classify(ContentTypeDetector.Parse(lines)));
    }

    [Fact]
    public void TooFewFramesIsUnknown()
    {
        var s = ContentTypeDetector.Parse(Capture(3, _ => 3003, "TFF: 3 BFF: 0 Progressive: 0 Undetermined: 0", "Neither: 3 Top: 0 Bottom: 0"));
        Assert.Equal(ContentType.Unknown, ContentTypeDetector.Classify(s));
        Assert.Equal(ContentType.Unknown, ContentTypeDetector.Classify(ContentTypeDetector.Parse(["nothing here"])));
    }

    [Fact]
    public void CombineSpans()
    {
        Assert.Equal(ContentType.SoftTelecine, ContentTypeDetector.Combine([ContentType.SoftTelecine, ContentType.Unknown, ContentType.SoftTelecine]));
        Assert.Equal(ContentType.Mixed, ContentTypeDetector.Combine([ContentType.Progressive, ContentType.Interlaced]));
        Assert.Equal(ContentType.Unknown, ContentTypeDetector.Combine([]));
    }

    [Fact]
    public void SpanPositions()
    {
        Assert.Equal(
            [(TimeSpan.FromSeconds(60), ContentTypeDetector.SpanLength), (TimeSpan.FromSeconds(300), ContentTypeDetector.SpanLength), (TimeSpan.FromSeconds(510), ContentTypeDetector.SpanLength)],
            ContentTypeDetector.Spans(TimeSpan.FromMinutes(10)));
        Assert.Equal([(TimeSpan.Zero, TimeSpan.FromSeconds(12))], ContentTypeDetector.Spans(TimeSpan.FromSeconds(12)));
        Assert.Empty(ContentTypeDetector.Spans(TimeSpan.Zero));
    }

    [Fact]
    public void SpanRangesStayInsideTheRunAndCells()
    {
        // One run of two cells (sectors 0-99 and 200-299), a VOBU every 10 sectors and 0.5 s.
        var vobus = Enumerable.Range(0, 10).Select(i => new VobuTime(i * 10, (uint)(i * 45000), (uint)((i + 1) * 45000)))
            .Concat(Enumerable.Range(0, 10).Select(i => new VobuTime(200 + (i * 10), (uint)((10 + i) * 45000), (uint)((11 + i) * 45000))))
            .ToList();
        var run = new CellRun([1, 2],
            [new CellPlayback(0, 90, 99, TimeSpan.FromSeconds(5), CellBlockMode.Normal, true, 0), new CellPlayback(200, 290, 299, TimeSpan.FromSeconds(5), CellBlockMode.Normal, true, 0)],
            vobus);
        var t = TrackLabelerTests.Title([], []) with { Runs = [run], Duration = TimeSpan.FromSeconds(10) };

        Assert.Equal([new SectorRange(30, 99), new SectorRange(200, 219)], ContentTypeDetector.SpanRanges(t, TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(4.5)));
        Assert.Equal([new SectorRange(250, 299)], ContentTypeDetector.SpanRanges(t, TimeSpan.FromSeconds(7.5), TimeSpan.FromSeconds(20)));
    }
}
