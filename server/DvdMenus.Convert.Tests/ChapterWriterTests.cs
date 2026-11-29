using DvdMenus.Convert.Encoding;

namespace DvdMenus.Convert.Tests;

public class ChapterWriterTests
{
    [Fact]
    public void BuildsChaptersEndingAtNextStart()
    {
        string text = ChapterWriter.Build([TimeSpan.Zero, TimeSpan.FromSeconds(90.5)], TimeSpan.FromMinutes(5));
        Assert.Equal(
            ";FFMETADATA1\n" +
            "[CHAPTER]\nTIMEBASE=1/1000\nSTART=0\nEND=90500\ntitle=Chapter 1\n" +
            "[CHAPTER]\nTIMEBASE=1/1000\nSTART=90500\nEND=300000\ntitle=Chapter 2\n",
            text);
    }

    [Fact]
    public void NoChaptersIsJustTheHeader() =>
        Assert.Equal(";FFMETADATA1\n", ChapterWriter.Build([], TimeSpan.FromMinutes(1)));

    [Fact]
    public void WritesFile()
    {
        string path = Path.GetTempFileName();
        try
        {
            ChapterWriter.Write([TimeSpan.Zero], TimeSpan.FromSeconds(1), path);
            Assert.StartsWith(";FFMETADATA1\n", File.ReadAllText(path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
