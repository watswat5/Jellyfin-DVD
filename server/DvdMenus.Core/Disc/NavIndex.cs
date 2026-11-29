namespace DvdMenus.Core.Disc;

/// <summary>
/// nav.bin: every NAV pack (PCI + DSI, one 2048-byte sector) of the title video, so libdvdnav can
/// run through titles without the video.
/// <code>
/// "DVDMNAV1" | uint32 vtsCount | per VTS: uint32 vts, uint32 packCount,
///                                packCount x { uint32 sector (relative to the title VOB set), byte[2048] }
/// </code>
/// All integers little-endian. Packs are sorted by sector within each VTS.
/// </summary>
public sealed class NavIndex
{
    public const int PackSize = 2048;

    public static NavIndex Read(Stream stream) => throw new NotImplementedException();

    public IReadOnlyCollection<int> TitleSets => throw new NotImplementedException();

    public int Count(int vts) => throw new NotImplementedException();

    /// <summary>The sectors that have a NAV pack, in order.</summary>
    public IReadOnlyList<int> Sectors(int vts) => throw new NotImplementedException();

    /// <summary>Copies the NAV pack at that sector into <paramref name="destination"/> if there is one.</summary>
    public bool TryGet(int vts, int sector, Span<byte> destination) => throw new NotImplementedException();

    public sealed class Builder
    {
        /// <summary>Adds a pack; sectors may arrive in any order and duplicates replace.</summary>
        public void Add(int vts, int sector, ReadOnlySpan<byte> pack) => throw new NotImplementedException();

        public void Write(Stream stream) => throw new NotImplementedException();
    }
}
