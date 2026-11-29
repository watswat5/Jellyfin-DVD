using DvdMenus.Core.Disc;

namespace DvdMenus.Convert.Tests;

public class SectorMapTests
{
    private static SectorMap Small() => new(100,
    [
        new FileExtent("VTS_01_2.VOB", 50, 20),
        new FileExtent("VIDEO_TS.IFO", 10, 5),
        new FileExtent("VTS_01_1.VOB", 20, 30),
        new FileExtent("VTS_02_1.VOB", 70, 30),
    ]);

    [Fact]
    public void FilesAreSortedByFirstSector()
    {
        Assert.Equal(new[] { 10, 20, 50, 70 }, Small().Files.Select(f => f.FirstSector));
    }

    [Fact]
    public void LookupFindsFirstAndLastSectorOfEachFileAndGaps()
    {
        var m = Small();
        foreach (var f in m.Files)
        {
            Assert.Equal((f, 0), m.Lookup(f.FirstSector));
            Assert.Equal((f, f.Blocks - 1), m.Lookup(f.EndSector - 1));
        }

        Assert.Equal(("VTS_01_1.VOB", 5), (m.Lookup(25).File!.Name, m.Lookup(25).Offset));
        Assert.Null(m.Lookup(0).File);
        Assert.Null(m.Lookup(9).File);
        Assert.Null(m.Lookup(15).File);
        Assert.Null(m.Lookup(19).File);
        Assert.Null(m.Lookup(-1).File);
        Assert.Null(m.Lookup(100).File);
    }

    [Fact]
    public void TitleVobSetIsOrderedAndStopsAtGap()
    {
        var m = Small();
        Assert.Equal(new[] { "VTS_01_1.VOB", "VTS_01_2.VOB" }, m.TitleVobSet(1).Select(f => f.Name));
        Assert.Equal(new[] { "VTS_02_1.VOB" }, m.TitleVobSet(2).Select(f => f.Name));
        Assert.Empty(m.TitleVobSet(3));
    }

    [Fact]
    public void FilesystemSectorsAreTheGaps()
    {
        var expected = Enumerable.Range(0, 100)
            .Where(s => s < 10 || (s >= 15 && s < 20))
            .ToList();
        Assert.Equal(expected, Small().FilesystemSectors().ToList());
    }

    [Fact]
    public void FilesystemSectorsWithoutFilesIsEverything()
    {
        Assert.Equal(5, new SectorMap(5, []).FilesystemSectors().Count());
    }

    [Fact]
    public void ZeroBlockFilesAreHarmless()
    {
        var m = new SectorMap(10, [new FileExtent("A", 3, 0), new FileExtent("B", 3, 2)]);
        Assert.Equal(8, m.FilesystemSectors().Count());
        Assert.Equal("B", m.Lookup(3).File!.Name);
    }

    [Fact]
    public void OverlapIsRejected()
    {
        Assert.Throws<ArgumentException>(() => new SectorMap(100, [new FileExtent("A", 0, 10), new FileExtent("B", 9, 5)]));
    }

    [Fact]
    public void ExtentOutsideImageIsRejected()
    {
        Assert.Throws<ArgumentException>(() => new SectorMap(10, [new FileExtent("A", 5, 6)]));
        Assert.Throws<ArgumentException>(() => new SectorMap(10, [new FileExtent("A", -1, 2)]));
        _ = new SectorMap(10, [new FileExtent("A", 5, 5)]);
    }

    [Fact]
    public void WhitestKidsLayout()
    {
        // Layout as given by isoinfo -l on the Season 1 Disc 1 image.
        var m = new SectorMap(3295808,
        [
            new FileExtent("VIDEO_TS.IFO", 300, 2),
            new FileExtent("VTS_01_0.IFO", 310, 20),
            new FileExtent("VTS_01_1.VOB", 1185, 524202),
            new FileExtent("VTS_01_2.VOB", 525387, 524202),
            new FileExtent("VTS_01_3.VOB", 1049589, 100000),
        ]);

        var set = m.TitleVobSet(1);
        Assert.Equal(new[] { "VTS_01_1.VOB", "VTS_01_2.VOB", "VTS_01_3.VOB" }, set.Select(f => f.Name));
        Assert.Equal(m.Files[2].EndSector, m.Files[3].FirstSector);
        Assert.Equal(("VTS_01_2.VOB", 0), (m.Lookup(525387).File!.Name, m.Lookup(525387).Offset));
        Assert.Equal(("VTS_01_1.VOB", 524201), (m.Lookup(525386).File!.Name, m.Lookup(525386).Offset));
        Assert.Null(m.Lookup(1184).File);
        Assert.Equal(3295808 - m.Files.Sum(f => f.Blocks), m.FilesystemSectors().Count());
    }
}
