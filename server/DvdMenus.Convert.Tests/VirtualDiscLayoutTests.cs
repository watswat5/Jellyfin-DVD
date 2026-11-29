using DvdMenus.Core.Disc;

namespace DvdMenus.Convert.Tests;

/// <summary>The virtual disc on a tiny made-up folder: where each sector comes from, without a real disc.</summary>
public sealed class VirtualDiscLayoutTests : IDisposable
{
    private const int SectorSize = VirtualDisc.SectorSize;
    private const int TotalSectors = 40;

    // SCR and mux-rate bytes of the two made-up NAV packs (MPEG-2 pack headers).
    private static readonly byte[] FirstScr = [0x44, 0x00, 0x04, 0x00, 0x0C, 0x01, 0x01, 0x89, 0xC3];
    private static readonly byte[] SecondScr = [0x44, 0x00, 0x04, 0x01, 0x04, 0x01, 0x01, 0x89, 0xC3];

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "dvdmenus-layout-" + Guid.NewGuid().ToString("N")[..8]);

    public VirtualDiscLayoutTests()
    {
        // Sectors: 0-3 filesystem | 4-5 VIDEO_TS.IFO | 6-7 filesystem | 8-9 VTS_01_0.VOB |
        // 10-19 VTS_01_1.VOB | 20-24 VTS_01_2.VOB | 25-29 filesystem | 30-31 VTS_01_0.BUP | 32-39 filesystem
        var disc = new ConvertedDisc { Source = new SourceInfo { Sectors = TotalSectors } };
        disc.Files.Add(new StoredFile { Name = "VIDEO_TS.IFO", FirstSector = 4, Blocks = 2 });
        disc.Files.Add(new StoredFile { Name = "VTS_01_0.VOB", FirstSector = 8, Blocks = 2 });
        disc.Files.Add(new StoredFile { Name = "VTS_01_1.VOB", FirstSector = 10, Blocks = 10, Stored = StoredAs.Nav });
        disc.Files.Add(new StoredFile { Name = "VTS_01_2.VOB", FirstSector = 20, Blocks = 5, Stored = StoredAs.Nav });
        disc.Files.Add(new StoredFile { Name = "VTS_01_0.BUP", FirstSector = 30, Blocks = 2 });

        Directory.CreateDirectory(Path.Combine(_folder, "VIDEO_TS"));
        Directory.CreateDirectory(Path.Combine(_folder, "dvdmenus"));
        foreach (var f in disc.Files.Where(f => f.Stored == StoredAs.File))
        {
            File.WriteAllBytes(Path.Combine(_folder, "VIDEO_TS", f.Name), Sectors(Enumerable.Range(f.FirstSector, f.Blocks)));
        }

        // The BUP is one byte short of its extent: the rest reads as zero.
        var bup = Path.Combine(_folder, "VIDEO_TS", "VTS_01_0.BUP");
        File.WriteAllBytes(bup, File.ReadAllBytes(bup)[..^1]);

        var map = new SectorMap(TotalSectors, disc.Files.Select(f => new FileExtent(f.Name, f.FirstSector, f.Blocks)));
        File.WriteAllBytes(Path.Combine(_folder, ConvertedDisc.FilesystemFile), Sectors(map.FilesystemSectors()));

        // NAV packs at sectors 2 and 12 of the set, which are sectors 12 and 22 of the disc.
        var nav = new NavIndex.Builder();
        nav.Add(1, 2, NavPack(FirstScr));
        nav.Add(1, 12, NavPack(SecondScr));
        using (var stream = File.Create(Path.Combine(_folder, ConvertedDisc.NavFile)))
        {
            nav.Write(stream);
        }

        disc.Save(_folder);
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void EverySectorComesFromItsSource()
    {
        using var disc = new VirtualDisc(_folder);
        Assert.Equal(TotalSectors, disc.TotalSectors);
        var all = new byte[TotalSectors * SectorSize];
        disc.ReadSectors(0, all); // one read across every source

        var one = new byte[SectorSize];
        for (int lba = 0; lba < TotalSectors; lba++)
        {
            disc.ReadSector(lba, one);
            var sector = all.AsSpan(lba * SectorSize, SectorSize);
            Assert.True(sector.SequenceEqual(one), $"Sector {lba} differs between a single and a spanning read.");

            if (lba is 12 or 22)
            {
                Assert.False(disc.IsPadding(lba));
                Assert.True(sector.SequenceEqual(NavPack(lba == 12 ? FirstScr : SecondScr)), $"Sector {lba} should be its NAV pack.");
            }
            else if (lba is >= 10 and < 25)
            {
                Assert.True(disc.IsPadding(lba));
                Assert.True(sector[..4].SequenceEqual<byte>([0, 0, 1, 0xBA]));
                byte[] scr = lba < 12 ? [0x44, 0x00, 0x04, 0x00, 0x04, 0x01, 0x01, 0x89, 0xC3] : lba < 22 ? FirstScr : SecondScr;
                Assert.True(sector.Slice(4, 9).SequenceEqual(scr), $"Padding sector {lba} has the wrong SCR.");
                Assert.Equal(0xF8, sector[13]);
                Assert.True(sector.Slice(14, 7).SequenceEqual<byte>([0, 0, 1, 0xBE, 0x07, 0xEC, 0x0F]));
                Assert.True(sector[21..].IndexOfAnyExcept((byte)0xFF) < 0);
            }
            else
            {
                Assert.False(disc.IsPadding(lba));
                var expected = Sectors([lba]);
                if (lba == 31)
                {
                    expected[^1] = 0;
                }

                Assert.True(sector.SequenceEqual(expected), $"Sector {lba} should be stored as it was.");
            }
        }
    }

    [Fact]
    public void RejectsAFilesystemFileOfTheWrongSize()
    {
        var path = Path.Combine(_folder, ConvertedDisc.FilesystemFile);
        File.WriteAllBytes(path, File.ReadAllBytes(path)[..^SectorSize]);
        Assert.Throws<InvalidDataException>(() => new VirtualDisc(_folder));
    }

    [Fact]
    public void RejectsNavStorageForAnythingButTitleVobs()
    {
        var index = ConvertedDisc.Load(_folder);
        index.Files[1].Stored = StoredAs.Nav; // the menu VOB
        index.Save(_folder);
        Assert.Throws<InvalidDataException>(() => new VirtualDisc(_folder));
    }

    [Fact]
    public void RejectsFileNamesWithAPath()
    {
        var index = ConvertedDisc.Load(_folder);
        index.Files[0].Name = "../VIDEO_TS.IFO";
        index.Save(_folder);
        Assert.Throws<InvalidDataException>(() => new VirtualDisc(_folder));
    }

    [Fact]
    public void AMissingKeptFileFailsWhenItIsRead()
    {
        File.Delete(Path.Combine(_folder, "VIDEO_TS", "VIDEO_TS.IFO"));
        using var disc = new VirtualDisc(_folder);
        var sector = new byte[SectorSize];
        disc.ReadSector(0, sector);
        Assert.Throws<InvalidDataException>(() => disc.ReadSector(4, sector));
    }

    /// <summary>Recognisable content: every sector is filled with a value made from its number.</summary>
    private static byte[] Sectors(IEnumerable<int> lbas)
    {
        var list = lbas.ToList();
        var data = new byte[list.Count * SectorSize];
        for (int i = 0; i < list.Count; i++)
        {
            data.AsSpan(i * SectorSize, SectorSize).Fill((byte)(0x40 + list[i]));
        }

        return data;
    }

    private static byte[] NavPack(byte[] scr)
    {
        var pack = new byte[SectorSize];
        pack.AsSpan().Fill(0x5A);
        new byte[] { 0, 0, 1, 0xBA }.CopyTo(pack, 0);
        scr.CopyTo(pack, 4);
        pack[13] = 0xF8;
        new byte[] { 0, 0, 1, 0xBB }.CopyTo(pack, 14);
        return pack;
    }
}
