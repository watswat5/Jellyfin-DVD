using System.Buffers.Binary;
using DvdMenus.Convert.Analysis;
using DvdMenus.Core.Disc;

namespace DvdMenus.Convert.Tests;

public class NavScannerTests
{
    private const int Sector = 2048;

    internal static byte[] NavPack(uint startPtm, uint endPtm, bool buttons = false)
    {
        var s = PackHeader();
        int o = 14;
        Start(s, o, 0xBB);
        BinaryPrimitives.WriteUInt16BigEndian(s.AsSpan(o + 4), 18);
        o += 6 + 18;
        Start(s, o, 0xBF);
        BinaryPrimitives.WriteUInt16BigEndian(s.AsSpan(o + 4), 0x3D4);
        s[o + 6] = 0x00; // PCI
        int pci = o + 7;
        BinaryPrimitives.WriteUInt32BigEndian(s.AsSpan(pci + 12), startPtm);
        BinaryPrimitives.WriteUInt32BigEndian(s.AsSpan(pci + 16), endPtm);
        if (buttons)
        {
            s[pci + 97] = 1;         // highlight status: new set
            s[pci + 110] = 1 << 4;   // one button group
            s[pci + 113] = 2;        // two buttons
        }

        return s;
    }

    internal static byte[] VideoPack(bool scrambled = false)
    {
        var s = PackHeader();
        Start(s, 14, 0xE0);
        BinaryPrimitives.WriteUInt16BigEndian(s.AsSpan(18), Sector - 20);
        s[20] = (byte)(scrambled ? 0x90 : 0x80);
        return s;
    }

    /// <summary>A subpicture pack carrying <paramref name="data"/> (at most ~2000 bytes) for stream 0x20 + n.</summary>
    internal static byte[] SubpicturePack(int stream, ReadOnlySpan<byte> data, bool pts)
    {
        var s = PackHeader();
        int o = 14;
        Start(s, o, 0xBD);
        int headerLength = pts ? 5 : 0;
        int pesLength = 3 + headerLength + 1 + data.Length;
        BinaryPrimitives.WriteUInt16BigEndian(s.AsSpan(o + 4), (ushort)pesLength);
        s[o + 6] = 0x81;
        s[o + 7] = (byte)(pts ? 0x80 : 0x00);
        s[o + 8] = (byte)headerLength;
        int sub = o + 9 + headerLength;
        s[sub] = (byte)(0x20 + stream);
        data.CopyTo(s.AsSpan(sub + 1));
        return s;
    }

    /// <summary>An SPU of <paramref name="size"/> bytes with one control sequence.</summary>
    internal static byte[] Spu(int size, bool forced)
    {
        var spu = new byte[size];
        int ctrl = size - 12;
        BinaryPrimitives.WriteUInt16BigEndian(spu, (ushort)size);
        BinaryPrimitives.WriteUInt16BigEndian(spu.AsSpan(2), (ushort)ctrl);
        BinaryPrimitives.WriteUInt16BigEndian(spu.AsSpan(ctrl), 0);
        BinaryPrimitives.WriteUInt16BigEndian(spu.AsSpan(ctrl + 2), (ushort)ctrl); // last sequence
        int p = ctrl + 4;
        spu[p++] = forced ? (byte)0x00 : (byte)0x01;
        spu[p++] = 0x03; // SET_COLOR
        spu[p++] = 0x12;
        spu[p++] = 0x34;
        spu[p] = 0xFF;
        return spu;
    }

    private static NavScanResult Scan(List<byte[]> packs, List<int>? navSectors = null)
        => NavScanner.Scan(
            vts: 1,
            sizeBlocks: packs.Count,
            read: (sector, count, buffer) =>
            {
                for (int i = 0; i < count; i++)
                {
                    packs[sector + i].CopyTo(buffer, i * Sector);
                }

                return count;
            },
            onNavPack: navSectors is null ? null : (sector, pack) =>
            {
                Assert.Equal(Sector, pack.Length);
                navSectors.Add(sector);
            },
            progress: null,
            ct: CancellationToken.None);

    [Fact]
    public void CollectsVobusStreamsAndButtons()
    {
        var packs = new List<byte[]>();
        for (int i = 0; i < 600; i++)
        {
            packs.Add(i % 100 == 0 ? NavPack((uint)(i * 900), (uint)((i + 100) * 900), buttons: i == 300) : VideoPack());
        }

        var nav = new List<int>();
        var result = Scan(packs, nav);
        Assert.Equal([0, 100, 200, 300, 400, 500], result.Vobus.Select(v => v.Sector));
        Assert.Equal([0, 100, 200, 300, 400, 500], nav);
        Assert.Equal(new VobuTime(100, 90000, 180000), result.Vobus[1]);
        Assert.True(result.HasButtons);
        Assert.Equal([300], result.ButtonSectors);
        Assert.Equal([0xE0], result.StreamIds);
        Assert.Equal(594, result.PackCounts[0xE0]);
    }

    [Fact]
    public void ReassemblesSpusAcrossPacks()
    {
        var normal = Spu(3000, forced: false);
        var forced = Spu(500, forced: true);
        var packs = new List<byte[]>
        {
            NavPack(0, 45000),
            SubpicturePack(0, normal.AsSpan(0, 2000), pts: true),
            VideoPack(),
            SubpicturePack(0, normal.AsSpan(2000), pts: false),
            SubpicturePack(0, forced, pts: true),
            SubpicturePack(1, forced, pts: true),
            SubpicturePack(1, forced, pts: true),
            SubpicturePack(2, normal.AsSpan(2000), pts: false) // continuation without a start: ignored
        };

        var result = Scan(packs);
        Assert.False(result.HasButtons);
        Assert.Equal(new SubtitleStreamStats(2, 1), result.Subtitles[0x20]);
        Assert.Equal(new SubtitleStreamStats(2, 2), result.Subtitles[0x21]);
        Assert.Equal(new SubtitleStreamStats(0, 0), result.Subtitles[0x22]);
        Assert.Equal([0x20, 0x21, 0x22, 0xE0], result.StreamIds.Order());
    }

    [Fact]
    public void ScrambledVideoIsReported()
    {
        var ex = Assert.Throws<DiscOpenException>(() => Scan([NavPack(0, 1), VideoPack(scrambled: true)]));
        Assert.Contains("CSS", ex.Message);
    }

    [Fact]
    public void ParseSpu_FollowsSequences()
    {
        var spu = new byte[40];
        BinaryPrimitives.WriteUInt16BigEndian(spu, 40);
        BinaryPrimitives.WriteUInt16BigEndian(spu.AsSpan(2), 10);

        // first sequence at 10: start display, then next at 20
        BinaryPrimitives.WriteUInt16BigEndian(spu.AsSpan(12), 20);
        spu[14] = 0x01;
        spu[15] = 0xFF;

        // second at 20: CHG_COLCON with size 4, forced start, stop, end; points to itself
        BinaryPrimitives.WriteUInt16BigEndian(spu.AsSpan(22), 20);
        spu[24] = 0x07;
        BinaryPrimitives.WriteUInt16BigEndian(spu.AsSpan(25), 4);
        spu[29] = 0x00;
        spu[30] = 0x02;
        spu[31] = 0xFF;

        Assert.True(NavScanner.ParseSpu(spu, out bool forced));
        Assert.True(forced);

        spu[29] = 0x42; // unknown command
        Assert.False(NavScanner.ParseSpu(spu, out _));
        Assert.False(NavScanner.ParseSpu(new byte[3], out _));
    }

    private static byte[] PackHeader()
    {
        var s = new byte[Sector];
        Start(s, 0, 0xBA);
        s[4] = 0x44;
        s[13] = 0xF8; // no stuffing
        return s;
    }

    private static void Start(byte[] s, int o, byte id)
    {
        s[o + 2] = 1;
        s[o + 3] = id;
    }
}
