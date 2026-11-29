namespace DvdMenus.Core.Disc.Ifo;

// The parts of the DVD-Video IFO files the converter and the virtual disc need, parsed from the
// raw big-endian bytes by IfoReader (as NavPacket does for NAV packs), never from libdvdread's
// in-memory structs. Field names follow libdvdread's ifo_types.h where one exists.

public enum CellBlockMode
{
    Normal,
    AngleFirst,
    AngleMiddle,
    AngleLast
}

/// <summary>One entry of the video manager's title search pointer table (TT_SRPT).</summary>
public sealed record TitleEntry(int Number, int Vts, int VtsTitle, int Chapters, int Angles);

/// <summary>VIDEO_TS.IFO.</summary>
public sealed record VmgInfo(int TitleSetCount, IReadOnlyList<TitleEntry> Titles, VideoAttributes MenuVideo);

/// <summary>Cell playback information (C_PBIT). Sectors are relative to the title VOB set.</summary>
public sealed record CellPlayback(
    int FirstSector,
    int LastVobuStart,
    int LastSector,
    TimeSpan PlaybackTime,
    CellBlockMode BlockMode,
    bool SeamlessPlay,
    int StillTime);

/// <summary>Cell position information (C_POSIT): which VOB and cell a playback cell shows.</summary>
public sealed record CellPosition(int VobId, int CellId);

/// <summary>Cell address table entry (C_ADT).</summary>
public sealed record CellAddress(int VobId, int CellId, int StartSector, int LastSector);

/// <summary>
/// Which physical subpicture stream (0-31, i.e. stream id 0x20 + n) a logical subtitle track uses,
/// per display mode. Null entries in <see cref="Pgc.SubpictureControl"/> mean the track is unused.
/// </summary>
public sealed record SubpictureStreamControl(int Physical4x3, int PhysicalWide, int PhysicalLetterbox, int PhysicalPanScan);

/// <summary>A program chain.</summary>
/// <param name="ProgramFirstCells">1-based cell number where each program (chapter) starts.</param>
/// <param name="Palette">16 entries of 0x00YYCrCb.</param>
/// <param name="AudioControl">Per logical audio track 0-7: the physical stream (0-7, i.e. 0x80 + n for AC-3), or null if unused.</param>
public sealed record Pgc(
    int Number,
    IReadOnlyList<int> ProgramFirstCells,
    IReadOnlyList<CellPlayback> Cells,
    IReadOnlyList<CellPosition> CellPositions,
    uint[] Palette,
    IReadOnlyList<int?> AudioControl,
    IReadOnlyList<SubpictureStreamControl?> SubpictureControl,
    TimeSpan PlaybackTime,
    int NextPgc,
    bool HasPostCommands);

/// <summary>Part-of-title entry (VTS_PTT_SRPT): where chapter n of a title starts.</summary>
public sealed record PttEntry(int Pgc, int Program);

/// <summary>VTS_xx_0.IFO.</summary>
/// <param name="PartOfTitle">Per VTS title, its chapters.</param>
/// <param name="Vobus">VOBU start sectors of the title VOB set (VTS_VOBU_ADMAP).</param>
public sealed record VtsInfo(
    int Number,
    VideoAttributes Video,
    IReadOnlyList<AudioAttributes> Audio,
    IReadOnlyList<SubpictureAttributes> Subpictures,
    IReadOnlyList<Pgc> TitlePgcs,
    IReadOnlyList<IReadOnlyList<PttEntry>> PartOfTitle,
    IReadOnlyList<CellAddress> Cells,
    IReadOnlyList<int> Vobus);
