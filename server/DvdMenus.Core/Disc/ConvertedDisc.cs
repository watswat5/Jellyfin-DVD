using System.Text.Json.Serialization;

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
    public static bool IsConvertedFolder(string folder) => throw new NotImplementedException();

    public static ConvertedDisc Load(string folder) => throw new NotImplementedException();

    /// <summary>Writes index.json atomically (temp file, then rename).</summary>
    public void Save(string folder) => throw new NotImplementedException();

    /// <summary>Internal consistency; returns the problems found, empty when valid.</summary>
    public IReadOnlyList<string> Validate() => throw new NotImplementedException();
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
