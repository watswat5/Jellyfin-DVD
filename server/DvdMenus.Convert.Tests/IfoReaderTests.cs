using DvdMenus.Core.Disc;
using DvdMenus.Core.Disc.Ifo;
using static DvdMenus.Convert.Tests.SyntheticIfo;

namespace DvdMenus.Convert.Tests;

public class IfoReaderTests
{
    internal static byte[] SampleVts() => Vts(
        [
            new PgcSpec(
                Programs: [1, 2, 4],
                Cells:
                [
                    new Cell(0, 0, 99, Ntsc(0, 1, 0), 1, 1),
                    new Cell(1, 100, 199, Ntsc(0, 0, 30, 15), 1, 2),
                    new Cell(3, 200, 299, Ntsc(0, 0, 30, 15), 1, 3),
                    new Cell(0, 300, 399, Ntsc(0, 2, 0), 2, 1)
                ],
                PostCommands: 1,
                NextPgc: 2),
            new PgcSpec([], [])
        ],
        [[(1, 1), (1, 2), (1, 3)]],
        [0, 50, 100, 150, 200, 250, 300, 350]);

    [Fact]
    public void DecodeTime_HandlesBothFrameRates()
    {
        Assert.Equal(new TimeSpan(1, 2, 3), IfoReader.DecodeTime(0x01_02_03_C0));
        Assert.Equal(TimeSpan.FromSeconds(3 + (15 / 25.0)), IfoReader.DecodeTime(0x00_00_03_55)); // 0x40 | 0x15
        Assert.Equal(TimeSpan.FromSeconds(1 + (29 * 1001 / 30000.0)).TotalMilliseconds, IfoReader.DecodeTime(0x00_00_01_E9).TotalMilliseconds, 3);
        Assert.Equal(new TimeSpan(0, 96, 1), IfoReader.DecodeTime(0x01_36_01_C0));
        Assert.Equal(TimeSpan.FromSeconds(59), IfoReader.DecodeTime(0x00_00_59_00)); // no rate flag: frames ignored
    }

    [Fact]
    public void ReadVmg_ParsesTitleTable()
    {
        var vmg = IfoReader.ReadVmg(Vmg(2, (1, 1, 28, 1), (2, 1, 1, 3)));
        Assert.Equal(2, vmg.TitleSetCount);
        Assert.Equal(2, vmg.Titles.Count);
        Assert.Equal(new TitleEntry(1, 1, 1, 28, 1), vmg.Titles[0]);
        Assert.Equal(new TitleEntry(2, 2, 1, 1, 3), vmg.Titles[1]);
        Assert.True(vmg.MenuVideo.Widescreen);
        Assert.Equal(VideoStandard.Ntsc, vmg.MenuVideo.Standard);
    }

    [Fact]
    public void ReadVts_ParsesAttributes()
    {
        var vts = IfoReader.ReadVts(3, SampleVts());
        Assert.Equal(3, vts.Number);
        Assert.Equal(new VideoAttributes(VideoStandard.Ntsc, true, 720, 480, LetterboxAllowed: true, PanScanAllowed: false), vts.Video);
        Assert.Equal([new AudioAttributes(AudioFormat.Ac3, "en", 1, 6, 48000), new AudioAttributes(AudioFormat.Dts, "fr", 3, 2, 48000)], vts.Audio);
        Assert.Equal([new SubpictureAttributes("en", 1), new SubpictureAttributes("de", 9)], vts.Subpictures);
    }

    [Fact]
    public void ReadVts_ParsesPgcs()
    {
        var vts = IfoReader.ReadVts(1, SampleVts());
        Assert.Equal(2, vts.TitlePgcs.Count);
        var pgc = vts.TitlePgcs[0];
        Assert.Equal(1, pgc.Number);
        Assert.Equal([1, 2, 4], pgc.ProgramFirstCells);
        Assert.Equal(4, pgc.Cells.Count);
        Assert.Equal(new CellPlayback(100, 189, 199, IfoReader.DecodeTime(Ntsc(0, 0, 30, 15)), CellBlockMode.AngleFirst, true, 0), pgc.Cells[1]);
        Assert.Equal(CellBlockMode.AngleLast, pgc.Cells[2].BlockMode);
        Assert.Equal(new CellPosition(2, 1), pgc.CellPositions[3]);
        Assert.Equal([0, 1, null, null, null, null, null, null], pgc.AudioControl);
        Assert.Equal(new SubpictureStreamControl(0, 1, 0, 0), pgc.SubpictureControl[0]);
        Assert.Equal(new SubpictureStreamControl(2, 3, 3, 3), pgc.SubpictureControl[1]);
        Assert.Null(pgc.SubpictureControl[2]);
        Assert.Equal(0x00108085u, pgc.Palette[5]);
        Assert.Equal(2, pgc.NextPgc);
        Assert.True(pgc.HasPostCommands);

        Assert.Empty(vts.TitlePgcs[1].Cells);
        Assert.False(vts.TitlePgcs[1].HasPostCommands);
    }

    [Fact]
    public void ReadVts_ParsesTables()
    {
        var vts = IfoReader.ReadVts(1, SampleVts());
        Assert.Single(vts.PartOfTitle);
        Assert.Equal([new PttEntry(1, 1), new PttEntry(1, 2), new PttEntry(1, 3)], vts.PartOfTitle[0]);
        Assert.Equal(4, vts.Cells.Count);
        Assert.Equal(new CellAddress(2, 1, 300, 399), vts.Cells[3]);
        Assert.Equal([0, 50, 100, 150, 200, 250, 300, 350], vts.Vobus);
    }

    [Fact]
    public void Rejects_WrongOrTruncatedFiles()
    {
        Assert.Throws<InvalidDataException>(() => IfoReader.ReadVts(1, Vmg(1)));
        Assert.Throws<InvalidDataException>(() => IfoReader.ReadVmg(SampleVts()));
        Assert.Throws<InvalidDataException>(() => IfoReader.ReadVts(1, SampleVts().AsSpan(0, 3 * Sector)));
        Assert.Throws<InvalidDataException>(() => IfoReader.ReadVmg(new byte[100]));
    }

    [Fact]
    public void GirlHappy_RealIfos()
    {
        if (!TestDiscs.Has(TestDiscs.GirlHappy))
        {
            return; // the disc is not on this machine
        }

        using var src = DvdSource.Open(TestDiscs.GirlHappy);
        Assert.Equal("GIRL_HAPPY", src.VolumeId);
        Assert.Equal(16, src.DiscId.Length);

        var vmg = IfoReader.ReadVmg(src.ReadInfoFile(0));
        Assert.Equal(3, vmg.TitleSetCount);
        Assert.Equal(28, vmg.Titles[0].Chapters);

        var vts = IfoReader.ReadVts(1, src.ReadInfoFile(1));
        Assert.Equal(VideoStandard.Ntsc, vts.Video.Standard);
        Assert.True(vts.Video.Widescreen);
        Assert.Equal(new AudioAttributes(AudioFormat.Ac3, "en", vts.Audio[0].CodeExtension, 1, 48000), vts.Audio[0]);
        Assert.Equal(28, vts.PartOfTitle[0].Count);
        var feature = vts.TitlePgcs[0];
        Assert.Equal(28, feature.ProgramFirstCells.Count);
        Assert.InRange(feature.PlaybackTime.TotalMinutes, 95, 97);
        Assert.Equal(feature.Cells.Count, feature.CellPositions.Count);
        Assert.True(vts.Vobus.Count > 10000);

        using var vobs = src.OpenTitleVobs(1);
        var buffer = new byte[2 * 2048];
        Assert.Equal(2, vobs.Read(feature.Cells[0].FirstSector, 2, buffer));
        Assert.Equal([0, 0, 1, 0xBA], buffer[..4]);
    }

    [Fact]
    public void Open_ReportsReadableErrors()
    {
        var missing = Assert.Throws<DiscOpenException>(() => DvdSource.Open("/nonexistent/disc.iso"));
        Assert.Contains("does not exist", missing.Message);

        string folder = Directory.CreateTempSubdirectory("dvdmenus-test").FullName;
        try
        {
            var notDvd = Assert.Throws<DiscOpenException>(() => DvdSource.Open(folder));
            Assert.Contains("not a DVD-Video disc", notDvd.Message);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }
}
