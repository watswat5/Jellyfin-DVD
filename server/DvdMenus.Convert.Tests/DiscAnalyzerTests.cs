using DvdMenus.Convert.Analysis;
using DvdMenus.Convert.Encoding;
using DvdMenus.Core.Disc;
using DvdMenus.Core.Disc.Ifo;
using static DvdMenus.Convert.Tests.SyntheticIfo;

namespace DvdMenus.Convert.Tests;

public class DiscAnalyzerTests
{
    private static readonly Cell[] FeatureCells =
    [
        new Cell(0, 0, 99, Ntsc(0, 1, 0), 1, 1),
        new Cell(1, 100, 199, Ntsc(0, 0, 30, 15), 1, 2), // angle 1
        new Cell(3, 200, 299, Ntsc(0, 0, 30, 15), 1, 3), // angle 2
        new Cell(0, 300, 399, Ntsc(0, 2, 0), 2, 1)
    ];

    private static VtsInfo SampleVts() => IfoReader.ReadVts(1, Vts(
        [
            new PgcSpec([1, 2, 4], FeatureCells),
            new PgcSpec([], []),
            new PgcSpec([1], FeatureCells),
            new PgcSpec([1], [new Cell(0, 400, 449, Ntsc(0, 0, 10), 3, 1)])
        ],
        [[(1, 1), (1, 2), (1, 3)], [(4, 1)]],
        [0, 50, 100, 150, 200, 250, 300, 350, 400]));

    /// <summary>VOBUs every 50 sectors; the PTM continues through cells 1-3 and restarts at cell 4 (sector 300).</summary>
    private static NavScanResult SampleScan(
        IReadOnlyList<int>? buttons = null,
        IReadOnlyDictionary<int, SubtitleStreamStats>? subtitles = null) => new()
    {
        Vts = 1,
        Vobus =
        [
            new VobuTime(0, 1000, 46000), new VobuTime(50, 46000, 91000),
            new VobuTime(100, 91000, 136000), new VobuTime(150, 136000, 181000),
            new VobuTime(200, 91000, 136000), new VobuTime(250, 136000, 181000),
            new VobuTime(300, 5000, 50000), new VobuTime(350, 50000, 95000),
            new VobuTime(400, 181000, 226000)
        ],
        HasButtons = buttons is { Count: > 0 },
        ButtonSectors = buttons ?? [],
        Subtitles = subtitles ?? new Dictionary<int, SubtitleStreamStats>(),
        StreamIds = new HashSet<int> { 0xE0, 0x80, 0x89, 0x21, 0x23 },
        PackCounts = new Dictionary<int, long> { [0xE0] = 1000, [0x80] = 100 }
    };

    private static CompressionPlan Plan(NavScanResult scan, EncoderSettings? settings = null)
    {
        var vmg = IfoReader.ReadVmg(Vmg(1, (1, 1, 3, 2), (1, 2, 1, 1)));
        return DiscAnalyzer.Build(new byte[16], "TEST", vmg, [SampleVts()], new Dictionary<int, NavScanResult> { [1] = scan }, settings ?? new EncoderSettings(), [], 0);
    }

    [Fact]
    public void PlansTitles_DedupesAndSkips()
    {
        var plan = Plan(SampleScan());
        Assert.Equal(2, plan.Titles.Count);

        var feature = plan.Titles[0];
        Assert.Equal((1, 1), (feature.Vts, feature.Pgc));
        Assert.Equal([3], feature.AlsoPgcs);
        Assert.Equal("vts01-pgc01.mkv", feature.FileName);
        Assert.Equal(TitleMode.Compressed, feature.Mode);
        Assert.Equal(ContentType.Unknown, feature.Content);
        Assert.Equal("vts01-pgc04.mkv", plan.Titles[1].FileName);

        Assert.Contains(plan.Skipped, s => s is { Vts: 1, Pgc: 2 } && s.Reason.Contains("no cells"));
        Assert.Contains(plan.Skipped, s => s is { Vts: 1, Pgc: 1 } && s.Reason.Contains("angle"));
        Assert.True(plan.EstimatedBytes > 0);
    }

    [Fact]
    public void FirstAngleOnly_RunsSplitAtPtmJumps()
    {
        var feature = Plan(SampleScan()).Titles[0];
        Assert.Equal(2, feature.Runs.Count);
        Assert.Equal([1, 2], feature.Runs[0].CellNumbers);
        Assert.Equal([0, 50, 100, 150], feature.Runs[0].Vobus.Select(v => v.Sector));
        Assert.Equal([4], feature.Runs[1].CellNumbers);
        Assert.Equal(300, feature.Runs[1].Cells[0].FirstSector);

        var oneSecond = TimeSpan.FromSeconds(1);
        Assert.Equal(210.5, feature.Duration.TotalSeconds, 0.1);
        Assert.Equal(3, feature.ChapterStarts.Count);
        Assert.Equal(TimeSpan.Zero, feature.ChapterStarts[0]);
        Assert.Equal(TimeSpan.FromMinutes(1), feature.ChapterStarts[1]);
        Assert.InRange(feature.ChapterStarts[2], TimeSpan.FromSeconds(90) - oneSecond, TimeSpan.FromSeconds(91));
    }

    [Fact]
    public void Tracks_MapToStreamIds()
    {
        var feature = Plan(SampleScan()).Titles[0];
        Assert.Equal(2, feature.Audio.Count);
        var en = feature.Audio[0];
        Assert.Equal((0x80, 0, "eng", "English (AC-3 5.1)", true, true), (en.StreamId, en.Logical, en.Lang6392, en.Title, en.Keep, en.Default));
        var fr = feature.Audio[1];
        Assert.Equal((0x89, "fre", "French – Commentary (DTS 2.0)", true, false), (fr.StreamId, fr.Lang6392, fr.Title, fr.Keep, fr.Default));

        // 16:9 title set: the wide physical streams.
        Assert.Equal([0x21, 0x23], feature.Subtitles.Select(s => s.StreamId));
        Assert.False(feature.Subtitles[0].Forced);
        Assert.True(feature.Subtitles[1].Forced);
        Assert.Equal("German (forced)", feature.Subtitles[1].Title);
        Assert.Equal("ger", feature.Subtitles[1].Lang6392);
    }

    [Fact]
    public void Tracks_ForcedByCommandsAndLanguageFilter()
    {
        var scan = SampleScan(subtitles: new Dictionary<int, SubtitleStreamStats> { [0x21] = new(5, 5), [0x23] = new(4, 1) });
        var feature = Plan(scan, new EncoderSettings { Languages = new HashSet<string> { "en" } }).Titles[0];
        Assert.True(feature.Audio[0].Keep);
        Assert.False(feature.Audio[1].Keep);
        Assert.True(feature.Subtitles[0].Forced);
        Assert.Equal("English (forced)", feature.Subtitles[0].Title);
        Assert.True(feature.Subtitles[0].Keep);
        Assert.False(feature.Subtitles[1].Keep);

        // No audio in the wanted languages: the first track stays, so the video is not silent.
        var japanese = Plan(SampleScan(), new EncoderSettings { Languages = new HashSet<string> { "ja" } }).Titles[0];
        Assert.Equal([true, false], japanese.Audio.Select(a => a.Keep));
        Assert.True(japanese.Audio[0].Default);
        Assert.All(japanese.Subtitles, s => Assert.False(s.Keep));
    }

    [Fact]
    public void Tracks_MissingFromVideoAreDropped()
    {
        var scan = SampleScan();
        var feature = Plan(new NavScanResult
        {
            Vts = 1,
            Vobus = scan.Vobus,
            HasButtons = false,
            Subtitles = scan.Subtitles,
            StreamIds = new HashSet<int> { 0xE0, 0x89 }
        }).Titles[0];

        Assert.Equal([false, true], feature.Audio.Select(a => a.Keep));
        Assert.True(feature.Audio[1].Default);
        Assert.All(feature.Subtitles, s => Assert.False(s.Keep));
    }

    [Fact]
    public void Buttons_MakeTitleOriginal_OnlyInChosenCells()
    {
        Assert.Equal(TitleMode.Original, Plan(SampleScan(buttons: [350])).Titles[0].Mode);
        Assert.Equal(TitleMode.Compressed, Plan(SampleScan(buttons: [250])).Titles[0].Mode); // angle 2 only
        Assert.Equal(TitleMode.Compressed, Plan(SampleScan(buttons: [350])).Titles[1].Mode);
    }

    [Fact]
    public void GirlHappy_Plan()
    {
        if (!TestDiscs.Has(TestDiscs.GirlHappy))
        {
            return; // the disc is not on this machine
        }

        using var src = DvdSource.Open(TestDiscs.GirlHappy);
        var navPacks = 0;
        var plan = DiscAnalyzer.Analyse(src, new EncoderSettings(), null, CancellationToken.None, vts => (_, _) => navPacks++);

        var feature = plan.Titles.Single(t => t is { Vts: 1, Pgc: 1 });
        Assert.InRange(feature.Duration.TotalMinutes, 95.5, 96.5);
        Assert.Equal(28, feature.ChapterStarts.Count);
        Assert.Equal(217.333, feature.ChapterStarts[1].TotalSeconds, 0.1); // as ffprobe's dvdvideo demuxer reports
        Assert.Equal(TitleMode.Compressed, feature.Mode);
        var audio = Assert.Single(feature.Audio);
        Assert.Equal((0x80, "eng", true, true), (audio.StreamId, audio.Lang6392, audio.Keep, audio.Default));
        Assert.Equal([0x20, 0x22], feature.Subtitles.Select(s => s.StreamId)); // the wide streams
        Assert.Equal(feature.Runs.Sum(r => r.Vobus.Count), feature.Runs.SelectMany(r => r.Vobus).Distinct().Count());
        Assert.True(navPacks > 11000);
        Assert.Equal(8, plan.Titles.Count);
    }

    [Fact]
    public void WhitestKids_Plan()
    {
        if (!TestDiscs.Has(TestDiscs.WhitestKidsS1D1))
        {
            return; // the disc is not on this machine
        }

        using var src = DvdSource.Open(TestDiscs.WhitestKidsS1D1);
        var plan = DiscAnalyzer.Analyse(src, new EncoderSettings(), null, CancellationToken.None);
        Assert.Equal("THE_WHITEST_KIDS_U_KNOW_S1D1", plan.VolumeId);
        Assert.Equal(11, plan.TitleSets.Count);
        Assert.Equal(11, plan.Titles.Count);
        var episode = plan.Titles[0];
        Assert.InRange(episode.Duration.TotalMinutes, 21, 23);
        Assert.Equal([0x80, 0x81], episode.Audio.Select(a => a.StreamId));
        Assert.All(plan.Titles, t => Assert.Equal(TitleMode.Compressed, t.Mode));
    }
}
