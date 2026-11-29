using DvdMenus.Convert.Analysis;
using DvdMenus.Convert.Encoding;
using DvdMenus.Core.Disc;
using DvdMenus.Core.Disc.Ifo;

namespace DvdMenus.Convert.Tests;

public class TitleTimeMapTests
{
    private static CellPlayback Cell(int first, int last, double seconds) =>
        new(first, last, last, TimeSpan.FromSeconds(seconds), CellBlockMode.Normal, true, 0);

    /// <summary>
    /// Two runs like Girl Happy's feature: cells 1-2 (PTM from 1000) and, after a timestamp restart,
    /// cell 3 (PTM from 500). Each VOBU is 0.5 s (45000 ticks); cells of 10, 10 and 5 seconds.
    /// </summary>
    private static (PlannedTitle Title, Pgc Pgc) TwoRuns()
    {
        static List<VobuTime> Vobus(int sector, uint ptm, int count) =>
            Enumerable.Range(0, count).Select(i => new VobuTime(sector + (i * 10), ptm + (uint)(i * 45000), ptm + (uint)((i + 1) * 45000))).ToList();

        var c1 = Cell(0, 199, 10);
        var c2 = Cell(200, 399, 10);
        var c3 = Cell(400, 499, 5);
        var run1 = new CellRun([1, 2], [c1, c2], [.. Vobus(0, 1000, 20), .. Vobus(200, 1000 + 900000, 20)]);
        var run2 = new CellRun([3], [c3], Vobus(400, 500, 10));
        var title = TrackLabelerTests.Title([TrackLabelerTests.Track(0x80, "eng")], [TrackLabelerTests.Track(0x20, "eng")]) with
        {
            Runs = [run1, run2],
            ChapterStarts = [TimeSpan.Zero, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20)],
            Duration = TimeSpan.FromSeconds(25)
        };
        var pgc = new Pgc(1, [1, 2, 3], [c1, c2, c3], [new(1, 1), new(1, 2), new(2, 1)], new uint[16], [0], [], TimeSpan.FromSeconds(25), 0, false);
        return (title, pgc);
    }

    [Fact]
    public void MapsCellsVobusAndChaptersAcrossParts()
    {
        var (t, pgc) = TwoRuns();

        // Part 1 started at PTS 1000 and is 20.0 s; part 2 started at PTS 500 + 3003 (first frame
        // a little after the VOBU start) and its file starts at 0.
        var entry = TitleTimeMap.Compressed(t, pgc, [new PartTiming(0, 1000, 0), new PartTiming(20000, 3503, 0)]);

        Assert.Equal(TitleModes.Compressed, entry.Mode);
        Assert.Equal("t", entry.File);
        Assert.Equal([1, 2, 3], entry.Cells.Select(c => c.Cell));
        Assert.Equal([(1, 1), (1, 2), (2, 1)], entry.Cells.Select(c => (c.VobId, c.CellId)));
        Assert.Equal([0L, 10000, 20000], entry.Cells.Select(c => c.FileStartMs));
        Assert.Equal([10000L, 20000, 24967], entry.Cells.Select(c => c.FileEndMs));
        Assert.Equal([0L, 10000, 20000], entry.Chapters);

        // VOBU times: 500 ms apart; in part 2 offset 20 s and shifted by the 3003-tick late start
        // (the first one is clamped to the part's start).
        Assert.Equal([0L, 0], entry.Cells[0].Vobus[0]);
        Assert.Equal([10L, 500], entry.Cells[0].Vobus[1]);
        Assert.Equal([200L, 10000], entry.Cells[1].Vobus[0]);
        Assert.Equal([400L, 20000], entry.Cells[2].Vobus[0]);
        Assert.Equal([410L, 20467], entry.Cells[2].Vobus[1]);
        Assert.Empty(new ConvertedDisc { Titles = [entry] }.Validate());
    }

    [Fact]
    public void PartStartTimeIsSubtracted()
    {
        var (t, pgc) = TwoRuns();
        var entry = TitleTimeMap.Compressed(t, pgc, [new PartTiming(0, 1000, 0), new PartTiming(20000, 500, 100)]);
        Assert.Equal(20000, entry.Cells[2].FileStartMs);         // clamped to the part's offset
        Assert.Equal([410L, 20400], entry.Cells[2].Vobus[1]);    // 20000 + 500 - 100
    }

    [Fact]
    public void OriginalTitleUsesTitleTime()
    {
        var (t, pgc) = TwoRuns();
        var entry = TitleTimeMap.Original(t with { Mode = TitleMode.Original }, pgc);
        Assert.Null(entry.File);
        Assert.Equal(TitleModes.Original, entry.Mode);
        Assert.Equal([0L, 10000, 20000], entry.Chapters);
        Assert.Equal(25000, entry.Cells[2].FileEndMs);
    }

    [Fact]
    public void KeyframesAtCellStartsRelativeToTheRun()
    {
        var (t, _) = TwoRuns();
        Assert.Equal([TimeSpan.Zero, TimeSpan.FromSeconds(10)], TitleTimeMap.KeyframeTimes(t.Runs[0]));
        Assert.Equal([TimeSpan.Zero], TitleTimeMap.KeyframeTimes(t.Runs[1]));

        // ffmpeg's time 0 is the first PTS fed, here 0.1 s before the run's first VOBU.
        Assert.Equal([TimeSpan.Zero, TimeSpan.FromSeconds(10.1)], TitleTimeMap.KeyframeTimes(t.Runs[0], 1000 - 9000));
    }

    [Fact]
    public void TracksCarryTheFileLabels()
    {
        var (t, pgc) = TwoRuns();
        var entry = TitleTimeMap.Compressed(t, pgc, [new PartTiming(0, 1000, 0), new PartTiming(20000, 500, 0)]);
        var a = Assert.Single(entry.Audio);
        Assert.Equal(("0x80", "eng", true), (a.Id, a.Lang, a.Default));
        var s = Assert.Single(entry.Subtitles);
        Assert.Equal(("0x20", false), (s.Id, s.Default));
    }

    [Fact]
    public void RejectsMismatchedPartCount()
    {
        var (t, pgc) = TwoRuns();
        Assert.Throws<ArgumentException>(() => TitleTimeMap.Compressed(t, pgc, [new PartTiming(0, 0, 0)]));
    }
}
