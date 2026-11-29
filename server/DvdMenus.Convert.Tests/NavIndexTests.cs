using DvdMenus.Core.Disc;

namespace DvdMenus.Convert.Tests;

public class NavIndexTests
{
    private static byte[] Pack(byte fill) => Enumerable.Repeat(fill, NavIndex.PackSize).ToArray();

    private static byte[] Serialize(NavIndex.Builder b)
    {
        using var ms = new MemoryStream();
        b.Write(ms);
        return ms.ToArray();
    }

    private static NavIndex Read(byte[] data)
    {
        using var ms = new MemoryStream(data);
        return NavIndex.Read(ms);
    }

    [Fact]
    public void RoundTripsWithPacksInAnyOrder()
    {
        var b = new NavIndex.Builder();
        b.Add(2, 500, Pack(5));
        b.Add(1, 300, Pack(3));
        b.Add(1, 0, Pack(1));
        b.Add(1, 100, Pack(2));
        var nav = Read(Serialize(b));

        Assert.Equal(new[] { 1, 2 }, nav.TitleSets);
        Assert.Equal(3, nav.Count(1));
        Assert.Equal(1, nav.Count(2));
        Assert.Equal(0, nav.Count(9));
        Assert.Equal(new[] { 0, 100, 300 }, nav.Sectors(1));
        Assert.Empty(nav.Sectors(9));

        var buf = new byte[NavIndex.PackSize];
        Assert.True(nav.TryGet(1, 100, buf));
        Assert.All(buf, x => Assert.Equal(2, x));
        Assert.True(nav.TryGet(2, 500, buf));
        Assert.All(buf, x => Assert.Equal(5, x));
        Assert.False(nav.TryGet(1, 101, buf));
        Assert.False(nav.TryGet(3, 0, buf));
    }

    [Fact]
    public void DuplicatesReplace()
    {
        var b = new NavIndex.Builder();
        b.Add(1, 7, Pack(1));
        b.Add(1, 7, Pack(9));
        var nav = Read(Serialize(b));
        Assert.Equal(1, nav.Count(1));
        var buf = new byte[NavIndex.PackSize];
        Assert.True(nav.TryGet(1, 7, buf));
        Assert.Equal(9, buf[0]);
    }

    [Fact]
    public void EmptyRoundTrips()
    {
        var nav = Read(Serialize(new NavIndex.Builder()));
        Assert.Empty(nav.TitleSets);
    }

    [Fact]
    public void LayoutIsLittleEndian()
    {
        var b = new NavIndex.Builder();
        b.Add(1, 0x01020304, Pack(0));
        var data = Serialize(b);
        Assert.Equal("DVDMNAV1", System.Text.Encoding.ASCII.GetString(data, 0, 8));
        Assert.Equal(new byte[] { 1, 0, 0, 0 }, data[8..12]);
        Assert.Equal(new byte[] { 1, 0, 0, 0 }, data[12..16]);
        Assert.Equal(new byte[] { 1, 0, 0, 0 }, data[16..20]);
        Assert.Equal(new byte[] { 4, 3, 2, 1 }, data[20..24]);
        Assert.Equal(24 + NavIndex.PackSize, data.Length);
    }

    [Fact]
    public void BadPackSizeThrows()
    {
        var b = new NavIndex.Builder();
        Assert.Throws<ArgumentException>(() => b.Add(1, 0, new byte[10]));
    }

    [Fact]
    public void BadMagicIsRejected()
    {
        var b = new NavIndex.Builder();
        b.Add(1, 0, Pack(0));
        var data = Serialize(b);
        data[0] = (byte)'X';
        Assert.Throws<InvalidDataException>(() => Read(data));
    }

    [Fact]
    public void TruncationIsRejectedAtEveryPoint()
    {
        var b = new NavIndex.Builder();
        b.Add(1, 0, Pack(0));
        b.Add(1, 1, Pack(1));
        var data = Serialize(b);
        foreach (var len in new[] { 0, 4, 8, 11, 15, 19, 23, 100, data.Length - 1 })
        {
            Assert.Throws<InvalidDataException>(() => Read(data[..len]));
        }
    }

    [Fact]
    public void UnsortedOrDuplicateSectorsAreRejected()
    {
        var b = new NavIndex.Builder();
        b.Add(1, 5, Pack(0));
        b.Add(1, 9, Pack(0));
        var data = Serialize(b);
        // Second sector field sits after magic(8)+count(4)+vts(4)+packs(4)+sector(4)+pack.
        var off = 20 + 4 + NavIndex.PackSize;
        BitConverter.GetBytes(5u).CopyTo(data, off);
        Assert.Throws<InvalidDataException>(() => Read(data));
        BitConverter.GetBytes(2u).CopyTo(data, off);
        Assert.Throws<InvalidDataException>(() => Read(data));
    }

    [Fact]
    public void UnsortedTitleSetsAreRejected()
    {
        var b = new NavIndex.Builder();
        b.Add(1, 0, Pack(0));
        b.Add(2, 0, Pack(0));
        var data = Serialize(b);
        BitConverter.GetBytes(1u).CopyTo(data, 12 + 8 + 4 + NavIndex.PackSize); // second vts field
        Assert.Throws<InvalidDataException>(() => Read(data));
    }

    [Fact]
    public void LyingPackCountIsRejectedWithoutHugeAllocation()
    {
        var b = new NavIndex.Builder();
        b.Add(1, 0, Pack(0));
        var data = Serialize(b);
        BitConverter.GetBytes(1_000_000u).CopyTo(data, 16);
        Assert.Throws<InvalidDataException>(() => Read(data));
    }
}
