namespace DvdMenus.Core.Disc;

/// <summary>
/// Rebuilds the original disc image from a converted folder, sector by sector, for libdvdnav's
/// stream callbacks (dvdnav_open_stream): filesystem sectors from filesystem.bin, kept files from
/// VIDEO_TS/, NAV packs from nav.bin, and every other title video sector as an MPEG padding pack.
/// </summary>
public sealed class VirtualDisc : IDisposable
{
    public VirtualDisc(string convertedFolder) => throw new NotImplementedException();

    public ConvertedDisc Index => throw new NotImplementedException();

    public int TotalSectors => throw new NotImplementedException();

    public void ReadSector(int lba, Span<byte> destination) => throw new NotImplementedException();

    public void Dispose() => throw new NotImplementedException();
}
