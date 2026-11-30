using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace DvdMenus.Core.Disc;

/// <summary>
/// dvdmenus/index.json of a converted folder. The folder layout:
/// <code>
/// VIDEO_TS/          IFOs, BUPs and menu VOBs copied byte for byte (and titles kept as "original")
/// dvdmenus/index.json, nav.bin, filesystem.bin, *.mkv
/// </code>
/// index.json is written last; its presence means the folder is complete.
/// </summary>
public sealed class ConvertedDisc
{
    public const int CurrentFormat = 1;
    public const string IndexFile = "dvdmenus/index.json";
    public const string NavFile = "dvdmenus/nav.bin";
    public const string FilesystemFile = "dvdmenus/filesystem.bin";

    public int Format { get; set; } = CurrentFormat;

    public SourceInfo Source { get; set; } = new();

    public ConverterInfo Converter { get; set; } = new();

    public List<StoredFile> Files { get; set; } = [];

    public List<ConvertedTitle> Titles { get; set; } = [];

    /// <summary>True if <paramref name="folder"/> has dvdmenus/index.json.</summary>
    public static bool IsConvertedFolder(string folder) => File.Exists(Path.Combine(folder, IndexFile));

    /// <summary>Reads dvdmenus/index.json; throws <see cref="InvalidDataException"/> if it is unreadable or unsupported.</summary>
    public static ConvertedDisc Load(string folder)
    {
        var path = Path.Combine(folder, IndexFile);
        ConvertedDisc? disc;
        try
        {
            using var stream = File.OpenRead(path);
            disc = JsonSerializer.Deserialize(stream, ConvertedDiscJsonContext.Default.ConvertedDisc);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"{path}: invalid JSON: {ex.Message}", ex);
        }

        if (disc is null)
        {
            throw new InvalidDataException($"{path}: empty index.");
        }

        if (disc.Format != CurrentFormat)
        {
            throw new InvalidDataException($"{path}: unsupported format {disc.Format} (expected {CurrentFormat}).");
        }

        return disc;
    }

    /// <summary>Writes index.json atomically (temp file, then rename).</summary>
    public void Save(string folder)
    {
        var path = Path.Combine(folder, IndexFile);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        using (var stream = File.Create(temp))
        {
            JsonSerializer.Serialize(stream, this, ConvertedDiscJsonContext.Default.ConvertedDisc);
            stream.Flush(true);
        }

        File.Move(temp, path, overwrite: true);
    }

    /// <summary>
    /// The disc's main film: its longest title by size on the disc, as Jellyfin picks a DVD's
    /// main title. Null for a disc without titles.
    /// </summary>
    public ConvertedTitle? MainTitle() =>
        Titles.OrderByDescending(t => t.Cells.Sum(c => (long)c.LastSector - c.FirstSector + 1)).FirstOrDefault();

    /// <summary>
    /// The compressed file of <paramref name="folder"/>'s main film, or null when the folder is not
    /// a readable converted folder or its main film was kept as MPEG-2 (no file of its own).
    /// </summary>
    public static string? MainTitleFile(string folder)
    {
        if (!IsConvertedFolder(folder))
        {
            return null;
        }

        ConvertedTitle? main;
        try
        {
            main = Load(folder).MainTitle();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }

        if (main is not { Mode: TitleModes.Compressed, File: { Length: > 0 } name })
        {
            return null;
        }

        string file = Path.Combine(folder, Path.GetDirectoryName(IndexFile)!, name);
        return File.Exists(file) ? file : null;
    }

    /// <summary>Internal consistency; returns the problems found, empty when valid.</summary>
    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();
        if (Format != CurrentFormat)
        {
            problems.Add($"Unsupported format {Format}.");
        }

        for (var i = 0; i < Files.Count; i++)
        {
            var f = Files[i];
            if (f.Stored is not (StoredAs.File or StoredAs.Nav))
            {
                problems.Add($"File {f.Name}: unknown stored kind '{f.Stored}'.");
            }

            if (f.Blocks < 0 || f.FirstSector < 0)
            {
                problems.Add($"File {f.Name}: negative extent.");
            }

            if (i > 0)
            {
                var p = Files[i - 1];
                if (f.FirstSector < p.FirstSector)
                {
                    problems.Add($"File {f.Name}: files are not sorted by first sector.");
                }
                else if (f.FirstSector < p.FirstSector + p.Blocks)
                {
                    problems.Add($"File {f.Name}: overlaps {p.Name}.");
                }
            }
        }

        foreach (var t in Titles)
        {
            var who = $"Title VTS {t.Vts} PGC {t.Pgc}";
            if (t.Mode == TitleModes.Compressed)
            {
                if (string.IsNullOrEmpty(t.File))
                {
                    problems.Add($"{who}: compressed title has no file.");
                }
            }
            else if (t.Mode == TitleModes.Original)
            {
                if (t.File is not null)
                {
                    problems.Add($"{who}: original title must not have a file.");
                }
            }
            else
            {
                problems.Add($"{who}: unknown mode '{t.Mode}'.");
            }

            ValidateCells(t, who, problems);

            for (var i = 1; i < t.Chapters.Count; i++)
            {
                if (t.Chapters[i] < t.Chapters[i - 1])
                {
                    problems.Add($"{who}: chapter {i + 1} starts before chapter {i}.");
                }
            }

            ValidateTracks(t.Audio, "audio", who, problems);
            ValidateTracks(t.Subtitles, "subtitle", who, problems);
        }

        return problems;
    }

    private static void ValidateCells(ConvertedTitle t, string who, List<string> problems)
    {
        ConvertedCell? prev = null;
        foreach (var c in t.Cells)
        {
            var cw = $"{who} cell {c.Cell}";
            if (c.FirstSector > c.LastSector)
            {
                problems.Add($"{cw}: first sector {c.FirstSector} is after last sector {c.LastSector}.");
            }

            if (prev is not null)
            {
                if (c.FirstSector <= prev.LastSector)
                {
                    problems.Add($"{cw}: sectors are not in increasing order.");
                }

                if (c.FileStartMs < prev.FileEndMs)
                {
                    problems.Add($"{cw}: file times go backwards.");
                }
            }

            if (c.FileStartMs > c.FileEndMs)
            {
                problems.Add($"{cw}: start time is after end time.");
            }

            long[]? last = null;
            foreach (var v in c.Vobus)
            {
                if (v is null || v.Length != 2)
                {
                    problems.Add($"{cw}: a VOBU entry is not a [sector, ms] pair.");
                    last = null;
                    continue;
                }

                if (last is not null && (v[0] <= last[0] || v[1] < last[1]))
                {
                    problems.Add($"{cw}: VOBU entries are not increasing.");
                }

                last = v;
            }

            prev = c;
        }
    }

    private static void ValidateTracks(List<ConvertedTrack> tracks, string kind, string who, List<string> problems)
    {
        foreach (var tr in tracks)
        {
            if (!Regex.IsMatch(tr.Id, "^0x[0-9A-Fa-f]{2}$"))
            {
                problems.Add($"{who}: {kind} track id '{tr.Id}' is not like \"0x80\".");
            }

            if (!Regex.IsMatch(tr.Lang, "^[a-z]{3}$"))
            {
                problems.Add($"{who}: {kind} track language '{tr.Lang}' is not 3 letters.");
            }
        }
    }
}

public sealed class SourceInfo
{
    /// <summary>Hex of libdvdread's 16-byte disc ID.</summary>
    public string DiscId { get; set; } = string.Empty;

    public string? VolumeId { get; set; }

    public int Sectors { get; set; }
}

public sealed class ConverterInfo
{
    public string Version { get; set; } = string.Empty;

    public string Ffmpeg { get; set; } = string.Empty;

    /// <summary>The encoder settings as given (codec, crf, preset, grain, languages).</summary>
    public Dictionary<string, string> Settings { get; set; } = [];
}

public static class StoredAs
{
    /// <summary>Copied under VIDEO_TS/.</summary>
    public const string File = "file";

    /// <summary>Title video: only its NAV packs are kept, in nav.bin.</summary>
    public const string Nav = "nav";
}

public sealed class StoredFile
{
    public string Name { get; set; } = string.Empty;

    public int FirstSector { get; set; }

    public int Blocks { get; set; }

    /// <summary><see cref="StoredAs.File"/> or <see cref="StoredAs.Nav"/>.</summary>
    public string Stored { get; set; } = StoredAs.File;
}

public static class TitleModes
{
    public const string Compressed = "compressed";

    /// <summary>Kept as MPEG-2 (for example titles with buttons during playback); its VOB files are stored whole.</summary>
    public const string Original = "original";
}

public sealed class ConvertedTitle
{
    public int Vts { get; set; }

    public int Pgc { get; set; }

    /// <summary>The .mkv under dvdmenus/, or null for an original title.</summary>
    public string? File { get; set; }

    public string Mode { get; set; } = TitleModes.Compressed;

    /// <summary>film, softTelecine, progressive, interlaced or mixed.</summary>
    public string Content { get; set; } = string.Empty;

    public List<ConvertedCell> Cells { get; set; } = [];

    /// <summary>Chapter start times in the file, milliseconds.</summary>
    public List<long> Chapters { get; set; } = [];

    public List<ConvertedTrack> Audio { get; set; } = [];

    public List<ConvertedTrack> Subtitles { get; set; } = [];
}

public sealed class ConvertedCell
{
    /// <summary>1-based cell number in the PGC.</summary>
    public int Cell { get; set; }

    public int VobId { get; set; }

    public int CellId { get; set; }

    /// <summary>Relative to the title VOB set, as in the IFO.</summary>
    public int FirstSector { get; set; }

    public int LastSector { get; set; }

    public long FileStartMs { get; set; }

    public long FileEndMs { get; set; }

    /// <summary>Pairs of [sector, milliseconds into the file], one per VOBU, in order.</summary>
    public List<long[]> Vobus { get; set; } = [];
}

public sealed class ConvertedTrack
{
    /// <summary>Physical MPEG stream id as hex, "0x80" or "0x20".</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>ISO 639-2/B.</summary>
    public string Lang { get; set; } = "und";

    public string Title { get; set; } = string.Empty;

    public bool Default { get; set; }

    public bool Forced { get; set; }
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ConvertedDisc))]
internal sealed partial class ConvertedDiscJsonContext : JsonSerializerContext
{
}
