namespace DvdMenus.Core.Disc;

/// <summary>A file of the original image and where it lies, in 2048-byte sectors.</summary>
public sealed record FileExtent(string Name, int FirstSector, int Blocks)
{
    public int EndSector => FirstSector + Blocks;
}

/// <summary>
/// Where every sector of the original image lives. Sectors in no file (volume descriptors, UDF
/// structures, directories) are the filesystem sectors stored in filesystem.bin.
/// </summary>
public sealed class SectorMap
{
    public SectorMap(int totalSectors, IEnumerable<FileExtent> files) => throw new NotImplementedException();

    public int TotalSectors => throw new NotImplementedException();

    /// <summary>The VIDEO_TS files, by first sector.</summary>
    public IReadOnlyList<FileExtent> Files => throw new NotImplementedException();

    /// <summary>The file holding a sector and the offset in it, or (null, 0) for a filesystem sector.</summary>
    public (FileExtent? File, int Offset) Lookup(int lba) => throw new NotImplementedException();

    /// <summary>VTS_xx_1.VOB onwards, in order: the title VOB set whose sectors the IFO counts from 0.</summary>
    public IReadOnlyList<FileExtent> TitleVobSet(int vts) => throw new NotImplementedException();

    /// <summary>Every sector not in a file, in order (what filesystem.bin holds).</summary>
    public IEnumerable<int> FilesystemSectors() => throw new NotImplementedException();
}
