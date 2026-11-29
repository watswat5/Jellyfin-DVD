using DvdMenus.Core.Disc.Ifo;

namespace DvdMenus.Convert.Analysis;

public enum TitleMode
{
    Compressed,

    /// <summary>Kept as MPEG-2, e.g. because it has buttons during playback.</summary>
    Original
}

public enum ContentType
{
    Unknown,

    /// <summary>Hard telecine: 3:2 pulldown baked into interlaced frames. fieldmatch + decimate.</summary>
    Film,

    /// <summary>Progressive frames with repeat-field flags. No filter; output at 24000/1001.</summary>
    SoftTelecine,

    Progressive,

    /// <summary>True interlaced video. bwdif.</summary>
    Interlaced,

    /// <summary>A mix the detector could not resolve; encoded as <see cref="Interlaced"/>.</summary>
    Mixed
}

/// <summary>What `compress` will do with a disc. Built by DiscAnalyzer, printed by `analyse`.</summary>
public sealed record CompressionPlan(
    byte[] DiscId,
    string? VolumeId,
    VmgInfo Vmg,
    IReadOnlyList<VtsInfo> TitleSets,
    IReadOnlyList<PlannedTitle> Titles,
    IReadOnlyList<SkippedPart> Skipped,
    long EstimatedBytes);

/// <summary>One output file: a title program chain (shared by every PGC with the same cell list).</summary>
/// <param name="AlsoPgcs">Other PGCs of the same VTS with the identical cell list, which use this file too.</param>
public sealed record PlannedTitle(
    int Vts,
    int Pgc,
    IReadOnlyList<int> AlsoPgcs,
    string FileName,
    TitleMode Mode,
    ContentType Content,
    IReadOnlyList<CellRun> Runs,
    IReadOnlyList<TimeSpan> ChapterStarts,
    IReadOnlyList<PlannedTrack> Audio,
    IReadOnlyList<PlannedTrack> Subtitles,
    VideoAttributes Video,
    uint[] Palette,
    TimeSpan Duration);

/// <summary>
/// Consecutive cells of a PGC whose timestamps continue (no VOBU PTM jump larger than
/// DvdSession.MaxPtmGap between them). Each run is encoded as one part.
/// </summary>
/// <param name="CellNumbers">1-based cell numbers in the PGC, parallel to <see cref="Cells"/>.</param>
public sealed record CellRun(IReadOnlyList<int> CellNumbers, IReadOnlyList<CellPlayback> Cells, IReadOnlyList<VobuTime> Vobus);

/// <summary>One VOBU of title video: its sector (relative to the title VOB set) and NAV-pack times (90 kHz).</summary>
public readonly record struct VobuTime(int Sector, uint StartPtm, uint EndPtm);

/// <param name="StreamId">MPEG stream id: 0x80-0x87 AC-3, 0x88-0x8F DTS, 0xA0-0xA7 LPCM, 0xC0-0xC7 MPEG audio, 0x20-0x3F subpicture.</param>
/// <param name="Keep">False when filtered out by --languages.</param>
/// <param name="Forced">Subpicture only: forced track (code extension 9, or every unit uses the forced-start command).</param>
public sealed record PlannedTrack(
    int StreamId,
    int Logical,
    string Lang6392,
    string Title,
    bool Keep,
    bool Default,
    bool Forced,
    AudioAttributes? AudioInfo,
    SubpictureAttributes? SubpictureInfo);

public sealed record SkippedPart(int Vts, int Pgc, string Reason);
