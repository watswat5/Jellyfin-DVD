using System.Buffers.Binary;
using DvdMenus.Convert.Ripping;

namespace DvdMenus.Convert.Tests;

public class Iso9660ReaderTests
{
    private const int Sector = 2048;

    private static void Record(byte[] sector, ref int pos, string name, int extent, uint size, bool dir)
    {
        byte[] n = System.Text.Encoding.ASCII.GetBytes(name);
        int len = 33 + n.Length + (n.Length % 2 == 0 ? 1 : 0);
        sector[pos] = (byte)len;
        BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(pos + 2), (uint)extent);
        BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(pos + 10), size);
        sector[pos + 25] = (byte)(dir ? 2 : 0);
        sector[pos + 32] = (byte)n.Length;
        n.CopyTo(sector, pos + 33);
        pos += len;
    }

    /// <summary>Root at 20, VIDEO_TS at 21 (spills into a second sector), 100 sectors in all.</summary>
    private static Dictionary<int, byte[]> Image()
    {
        var s = new Dictionary<int, byte[]>();
        var pvd = new byte[Sector];
        pvd[0] = 1;
        "CD001"u8.CopyTo(pvd.AsSpan(1));
        BinaryPrimitives.WriteUInt32LittleEndian(pvd.AsSpan(80), 100);
        int p = 156;
        Record(pvd, ref p, "\0", 20, Sector, true);
        s[16] = pvd;

        var root = new byte[Sector];
        p = 0;
        Record(root, ref p, "\0", 20, Sector, true);
        Record(root, ref p, "\u0001", 20, Sector, true);
        Record(root, ref p, "VIDEO_TS", 21, 2 * Sector, true);
        s[20] = root;

        var d1 = new byte[Sector];
        p = 0;
        Record(d1, ref p, "\0", 21, 2 * Sector, true);
        Record(d1, ref p, "VIDEO_TS.IFO;1", 30, 5000, false);
        // Fill the sector so the next record lands in the second one.
        s[21] = d1;
        var d2 = new byte[Sector];
        p = 0;
        Record(d2, ref p, "VTS_01_1.VOB;1", 40, 3 * Sector + 1, false);
        s[22] = d2;
        return s;
    }

    [Fact]
    public void ReadsVolumeSizeAndVideoTsFiles()
    {
        var image = Image();
        byte[] Read(int sector) => image.TryGetValue(sector, out var d) ? d : new byte[Sector];

        Assert.Equal(100, Iso9660Reader.ReadVolumeSize(Read));
        var files = Iso9660Reader.ReadVideoTs(Read);

        Assert.Equal(["VIDEO_TS.IFO", "VTS_01_1.VOB"], files.Select(f => f.Name));
        Assert.Equal((30, 3), (files[0].FirstSector, files[0].Blocks));
        Assert.Equal((40, 4), (files[1].FirstSector, files[1].Blocks));
    }

    [Fact]
    public void RejectsImageWithoutDescriptor()
    {
        Assert.Throws<InvalidDataException>(() => Iso9660Reader.ReadVolumeSize(_ => new byte[Sector]));
    }
}
