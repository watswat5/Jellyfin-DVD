using System.Text.Json;
using DvdMenus.Core.Disc;

namespace DvdMenus.Convert.Tests;

public class ConvertedDiscTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cdt-" + Guid.NewGuid().ToString("N"));

    public ConvertedDiscTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, true);

    private static ConvertedDisc Good() => new()
    {
        Source = new SourceInfo { DiscId = "00ff", VolumeId = "TEST", Sectors = 1000 },
        Converter = new ConverterInfo { Version = "1", Ffmpeg = "7", Settings = { ["crf"] = "22" } },
        Files =
        [
            new StoredFile { Name = "VIDEO_TS.IFO", FirstSector = 10, Blocks = 2 },
            new StoredFile { Name = "VTS_01_1.VOB", FirstSector = 20, Blocks = 100, Stored = StoredAs.Nav },
        ],
        Titles =
        [
            new ConvertedTitle
            {
                Vts = 1,
                Pgc = 1,
                File = "t1.mkv",
                Content = "film",
                Chapters = [0, 1000, 1000, 5000],
                Audio = [new ConvertedTrack { Id = "0x80", Lang = "eng" }],
                Subtitles = [new ConvertedTrack { Id = "0x20", Lang = "fra" }],
                Cells =
                [
                    new ConvertedCell { Cell = 1, FirstSector = 0, LastSector = 49, FileStartMs = 0, FileEndMs = 1000, Vobus = [[0, 0], [20, 500]] },
                    new ConvertedCell { Cell = 2, FirstSector = 50, LastSector = 99, FileStartMs = 1000, FileEndMs = 2000, Vobus = [[50, 1000], [50 + 25, 1000]] },
                ],
            },
            new ConvertedTitle { Vts = 2, Pgc = 1, Mode = TitleModes.Original },
        ],
    };

    private static void ExpectProblem(Action<ConvertedDisc> mutate, string contains)
    {
        var d = Good();
        mutate(d);
        var problems = d.Validate();
        Assert.Contains(problems, p => p.Contains(contains, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void MainTitleFileIsTheLongestTitlesFile()
    {
        var disc = Good();
        disc.Titles.Add(new ConvertedTitle
        {
            Vts = 3,
            Pgc = 1,
            File = "film.mkv",
            Cells = [new ConvertedCell { Cell = 1, FirstSector = 0, LastSector = 999 }],
        });
        disc.Save(_dir);
        Assert.Null(ConvertedDisc.MainTitleFile(_dir)); // its file is missing

        string film = Path.Combine(_dir, "dvdmenus", "film.mkv");
        File.WriteAllBytes(film, [1]);
        Assert.Equal(film, ConvertedDisc.MainTitleFile(_dir));
    }

    [Fact]
    public void MainTitleKeptAsMpeg2HasNoFile()
    {
        var disc = Good();
        disc.Titles.Add(new ConvertedTitle
        {
            Vts = 3,
            Pgc = 1,
            Mode = TitleModes.Original,
            Cells = [new ConvertedCell { Cell = 1, FirstSector = 0, LastSector = 999 }],
        });
        disc.Save(_dir);
        File.WriteAllBytes(Path.Combine(_dir, "dvdmenus", "t1.mkv"), [1]);
        Assert.Null(ConvertedDisc.MainTitleFile(_dir));
    }

    [Fact]
    public void MainTitleFileOfAFolderThatIsNotConverted()
    {
        Assert.Null(ConvertedDisc.MainTitleFile(_dir));
        Directory.CreateDirectory(Path.Combine(_dir, "dvdmenus"));
        File.WriteAllText(Path.Combine(_dir, ConvertedDisc.IndexFile), "{ not json");
        Assert.Null(ConvertedDisc.MainTitleFile(_dir));
    }

    [Fact]
    public void GoodDiscIsValid() => Assert.Empty(Good().Validate());

    [Fact]
    public void SaveLoadRoundTrips()
    {
        Assert.False(ConvertedDisc.IsConvertedFolder(_dir));
        Good().Save(_dir);
        Assert.True(ConvertedDisc.IsConvertedFolder(_dir));
        Assert.False(File.Exists(Path.Combine(_dir, "dvdmenus", "index.json.tmp")));
        var d = ConvertedDisc.Load(_dir);
        Assert.Empty(d.Validate());
        Assert.Equal("TEST", d.Source.VolumeId);
        Assert.Equal("22", d.Converter.Settings["crf"]);
        Assert.Equal(StoredAs.Nav, d.Files[1].Stored);
        Assert.Equal(2, d.Titles.Count);
        Assert.Equal(new long[] { 20, 500 }, d.Titles[0].Cells[0].Vobus[1]);
        Assert.Equal("0x20", d.Titles[0].Subtitles[0].Id);
        Assert.Null(d.Titles[1].File);
    }

    [Fact]
    public void SaveOverwritesExisting()
    {
        var d = Good();
        d.Save(_dir);
        d.Source.VolumeId = "OTHER";
        d.Save(_dir);
        Assert.Equal("OTHER", ConvertedDisc.Load(_dir).Source.VolumeId);
    }

    [Fact]
    public void JsonIsCamelCaseWithPairArrays()
    {
        Good().Save(_dir);
        var text = File.ReadAllText(Path.Combine(_dir, ConvertedDisc.IndexFile));
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        Assert.Equal(1, root.GetProperty("format").GetInt32());
        var cell = root.GetProperty("titles")[0].GetProperty("cells")[0];
        Assert.True(cell.TryGetProperty("firstSector", out _));
        Assert.True(cell.TryGetProperty("fileStartMs", out _));
        var pair = cell.GetProperty("vobus")[1];
        Assert.Equal(JsonValueKind.Array, pair.ValueKind);
        Assert.Equal(20, pair[0].GetInt64());
        Assert.Equal(500, pair[1].GetInt64());
    }

    [Fact]
    public void LoadRejectsBadJsonAndUnsupportedFormat()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "dvdmenus"));
        var path = Path.Combine(_dir, ConvertedDisc.IndexFile);
        File.WriteAllText(path, "{ not json");
        Assert.Throws<InvalidDataException>(() => ConvertedDisc.Load(_dir));
        File.WriteAllText(path, "null");
        Assert.Throws<InvalidDataException>(() => ConvertedDisc.Load(_dir));
        File.WriteAllText(path, "{\"format\": 99}");
        var ex = Assert.Throws<InvalidDataException>(() => ConvertedDisc.Load(_dir));
        Assert.Contains("99", ex.Message);
    }

    [Fact]
    public void ValidateFormat() => ExpectProblem(d => d.Format = 2, "format");

    [Fact]
    public void ValidateFilesSorted() => ExpectProblem(d => d.Files[1].FirstSector = 5, "sorted");

    [Fact]
    public void ValidateFilesOverlap() => ExpectProblem(d => d.Files[1].FirstSector = 11, "overlap");

    [Fact]
    public void ValidateCompressedNeedsFile() => ExpectProblem(d => d.Titles[0].File = null, "no file");

    [Fact]
    public void ValidateOriginalHasNoFile() => ExpectProblem(d => d.Titles[1].File = "x.mkv", "must not have a file");

    [Fact]
    public void ValidateUnknownMode() => ExpectProblem(d => d.Titles[1].Mode = "weird", "mode");

    [Fact]
    public void ValidateCellSectorOrder() => ExpectProblem(d => d.Titles[0].Cells[1].FirstSector = 40, "increasing");

    [Fact]
    public void ValidateCellFirstAfterLast() => ExpectProblem(d => d.Titles[0].Cells[0].LastSector = -1, "after last");

    [Fact]
    public void ValidateCellTimesBackwards() => ExpectProblem(d => d.Titles[0].Cells[1].FileStartMs = 500, "backwards");

    [Fact]
    public void ValidateStartAfterEnd() => ExpectProblem(d => d.Titles[0].Cells[0].FileEndMs = -5, "after end");

    [Fact]
    public void ValidateVobuPairLength() => ExpectProblem(d => d.Titles[0].Cells[0].Vobus[0] = [1, 2, 3], "pair");

    [Fact]
    public void ValidateVobuSectorIncreasing() => ExpectProblem(d => d.Titles[0].Cells[0].Vobus[1][0] = 0, "VOBU");

    [Fact]
    public void ValidateVobuMsNonDecreasing() => ExpectProblem(d => { d.Titles[0].Cells[0].Vobus[0][1] = 900; }, "VOBU");

    [Fact]
    public void ValidateChaptersNonDecreasing() => ExpectProblem(d => d.Titles[0].Chapters[3] = 10, "chapter");

    [Fact]
    public void ValidateTrackId()
    {
        ExpectProblem(d => d.Titles[0].Audio[0].Id = "80", "track id");
        ExpectProblem(d => d.Titles[0].Subtitles[0].Id = "0x2", "track id");
    }

    [Fact]
    public void ValidateLanguage()
    {
        ExpectProblem(d => d.Titles[0].Audio[0].Lang = "en", "language");
        ExpectProblem(d => d.Titles[0].Subtitles[0].Lang = "engl", "language");
    }
}
