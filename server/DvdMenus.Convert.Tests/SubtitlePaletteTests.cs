using DvdMenus.Convert.Encoding;

namespace DvdMenus.Convert.Tests;

public class SubtitlePaletteTests
{
    [Fact]
    public void KnownValues()
    {
        var p = new uint[16];
        p[0] = 0x00108080; // black
        p[1] = 0x00EB8080; // white
        p[2] = 0x0051F05A; // BT.601 red
        p[3] = 0x00912236; // BT.601 green
        p[4] = 0x00296EF0; // BT.601 blue
        p[5] = 0x00FFFFFF; // out of range, clamped
        string[] parts = SubtitlePalette.ToFfmpeg(p).Split(',');
        Assert.Equal(16, parts.Length);
        Assert.Equal("000000", parts[0]);
        Assert.Equal("ffffff", parts[1]);
        AssertNear("ff0000", parts[2]);
        AssertNear("00ff00", parts[3]);
        AssertNear("0000ff", parts[4]);
        Assert.Equal("ffffff", parts[5]);
        Assert.Equal("000000", parts[15]);
    }

    private static void AssertNear(string expected, string actual)
    {
        for (int i = 0; i < 6; i += 2)
        {
            Assert.InRange(Math.Abs(System.Convert.ToInt32(expected.Substring(i, 2), 16) - System.Convert.ToInt32(actual.Substring(i, 2), 16)), 0, 3);
        }
    }

    [Fact]
    public void WrongLengthThrows() => Assert.Throws<ArgumentException>(() => SubtitlePalette.ToFfmpeg(new uint[3]));
}
