using DvdMenus.Core.Disc.Ifo;

namespace DvdMenus.Convert.Tests;

public class LanguageCodesTests
{
    [Theory]
    [InlineData("en", "eng")]
    [InlineData("de", "ger")]
    [InlineData("fr", "fre")]
    [InlineData("nl", "dut")]
    [InlineData("zh", "chi")]
    [InlineData("cs", "cze")]
    [InlineData("el", "gre")]
    [InlineData("fa", "per")]
    [InlineData("ro", "rum")]
    [InlineData("sk", "slo")]
    [InlineData("cy", "wel")]
    [InlineData("sq", "alb")]
    [InlineData("hy", "arm")]
    [InlineData("eu", "baq")]
    [InlineData("my", "bur")]
    [InlineData("ka", "geo")]
    [InlineData("is", "ice")]
    [InlineData("mk", "mac")]
    [InlineData("mi", "mao")]
    [InlineData("ms", "may")]
    [InlineData("bo", "tib")]
    [InlineData("ja", "jpn")]
    [InlineData("es", "spa")]
    [InlineData("EN", "eng")]
    [InlineData(" it ", "ita")]
    [InlineData("iw", "heb")]
    [InlineData(null, "und")]
    [InlineData("", "und")]
    [InlineData("  ", "und")]
    [InlineData("xx", "und")]
    [InlineData("eng", "und")]
    public void ToIso6392(string? input, string expected)
        => Assert.Equal(expected, LanguageCodes.ToIso6392(input));

    [Fact]
    public void DisplayNames()
    {
        Assert.Equal("English", LanguageCodes.DisplayName("en"));
        Assert.Equal("German", LanguageCodes.DisplayName("de"));
        Assert.Equal("Norwegian Bokmål", LanguageCodes.DisplayName("nb"));
        Assert.Null(LanguageCodes.DisplayName("qq"));
        Assert.Null(LanguageCodes.DisplayName(null));
    }

    [Fact]
    public void EveryTwoLetterCodeIsCovered()
    {
        // All 183 current ISO 639-1 codes (2024).
        const string all = "aa ab ae af ak am an ar as av ay az ba be bg bi bm bn bo br bs ca ce ch co cr cs cu cv cy da de dv dz ee el en eo es et eu fa ff fi fj fo fr fy ga gd gl gn gu gv ha he hi ho hr ht hu hy hz ia id ie ig ii ik io is it iu ja jv ka kg ki kj kk kl km kn ko kr ks ku kv kw ky la lb lg li ln lo lt lu lv mg mh mi mk ml mn mr ms mt my na nb nd ne ng nl nn no nr nv ny oc oj om or os pa pi pl ps pt qu rm rn ro ru rw sa sc sd se sg si sk sl sm sn so sq sr ss st su sv sw ta te tg th ti tk tl tn to tr ts tt tw ty ug uk ur uz ve vi vo wa wo xh yi yo za zh zu";
        var codes = all.Split(' ');
        Assert.Equal(183, codes.Length);
        foreach (string code in codes)
        {
            string b = LanguageCodes.ToIso6392(code);
            Assert.True(b.Length == 3 && b != "und", code);
            Assert.NotNull(LanguageCodes.DisplayName(code));
        }
    }
}
