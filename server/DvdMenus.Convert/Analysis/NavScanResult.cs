namespace DvdMenus.Convert.Analysis;

/// <summary>What NavScanner found in one title VOB set, in one sequential read.</summary>
public sealed class NavScanResult
{
    public required int Vts { get; init; }

    /// <summary>Every VOBU, in sector order.</summary>
    public required IReadOnlyList<VobuTime> Vobus { get; init; }

    /// <summary>True if any NAV pack in the title video has highlight information and buttons.</summary>
    public required bool HasButtons { get; init; }

    /// <summary>Per subpicture stream id (0x20-0x3F): display commands seen.</summary>
    public required IReadOnlyDictionary<int, SubtitleStreamStats> Subtitles { get; init; }

    /// <summary>Stream ids of every elementary stream seen (video 0xE0, audio, subpicture).</summary>
    public required IReadOnlySet<int> StreamIds { get; init; }
}

/// <param name="Units">Subpicture units (SPUs) seen.</param>
/// <param name="ForcedUnits">Units that use the forced start-display command (FSTA_DSP, 0x00).</param>
public sealed record SubtitleStreamStats(int Units, int ForcedUnits);
