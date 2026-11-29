using DvdMenus.Core.Disc.Ifo;

namespace DvdMenus.Convert.Tests;

public class StreamAttributesTests
{
    [Theory]
    [InlineData(AudioFormat.Ac3, "en", 1, 2, "English (AC-3 2.0)")]
    [InlineData(AudioFormat.Ac3, "en", 0, 6, "English (AC-3 5.1)")]
    [InlineData(AudioFormat.Ac3, "en", 3, 2, "English – Commentary (AC-3 2.0)")]
    [InlineData(AudioFormat.Dts, "fr", 4, 6, "French – Alternate commentary (DTS 5.1)")]
    [InlineData(AudioFormat.Lpcm, "de", 2, 2, "German – Visually impaired (LPCM 2.0)")]
    [InlineData(AudioFormat.Mpeg1, null, 1, 1, "Unknown (MPEG-1 1.0)")]
    [InlineData(AudioFormat.Mpeg2Extended, "xx", 1, 8, "xx (MPEG-2 7.1)")]
    public void AudioDescribe(AudioFormat format, string? lang, int ext, int channels, string expected)
        => Assert.Equal(expected, new AudioAttributes(format, lang, ext, channels, 48000).Describe());

    [Theory]
    [InlineData("en", 0, "English")]
    [InlineData("en", 1, "English")]
    [InlineData("en", 2, "English (large)")]
    [InlineData("en", 3, "English (children)")]
    [InlineData("en", 5, "English (closed captions)")]
    [InlineData("en", 6, "English (large closed captions)")]
    [InlineData("en", 7, "English (children's closed captions)")]
    [InlineData("en", 9, "English (forced)")]
    [InlineData("es", 13, "Spanish (commentary)")]
    [InlineData("es", 14, "Spanish (large commentary)")]
    [InlineData("es", 15, "Spanish (children's commentary)")]
    [InlineData(null, 1, "Unknown")]
    public void SubpictureDescribe(string? lang, int ext, string expected)
        => Assert.Equal(expected, new SubpictureAttributes(lang, ext).Describe());
}
