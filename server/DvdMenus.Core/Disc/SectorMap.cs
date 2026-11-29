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
    private readonly FileExtent[] _files;

    /// <summary>Validates that the extents are inside the image and do not overlap.</summary>
    public SectorMap(int totalSectors, IEnumerable<FileExtent> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentOutOfRangeException.ThrowIfNegative(totalSectors);
        _files = files.OrderBy(f => f.FirstSector).ThenBy(f => f.Blocks).ToArray();
        TotalSectors = totalSectors;
        long end = 0;
        foreach (var f in _files)
        {
            if (f.FirstSector < 0 || f.Blocks < 0)
            {
                throw new ArgumentException($"{f.Name}: negative extent.", nameof(files));
            }

            if ((long)f.FirstSector + f.Blocks > totalSectors)
            {
                throw new ArgumentException($"{f.Name}: extent {f.FirstSector}+{f.Blocks} is outside the {totalSectors} sectors.", nameof(files));
            }

            if (f.FirstSector < end)
            {
                throw new ArgumentException($"{f.Name}: extent at {f.FirstSector} overlaps the previous file.", nameof(files));
            }

            end = f.EndSector;
        }
    }

    /// <summary>Sectors in the image.</summary>
    public int TotalSectors { get; }

    /// <summary>The VIDEO_TS files, by first sector.</summary>
    public IReadOnlyList<FileExtent> Files => _files;

    /// <summary>The file holding a sector and the offset in it, or (null, 0) for a filesystem sector.</summary>
    public (FileExtent? File, int Offset) Lookup(int lba)
    {
        int lo = 0, hi = _files.Length - 1;
        while (lo <= hi)
        {
            var mid = (lo + hi) >>> 1;
            var f = _files[mid];
            if (lba < f.FirstSector)
            {
                hi = mid - 1;
            }
            else if (lba >= f.EndSector)
            {
                lo = mid + 1;
            }
            else
            {
                return (f, lba - f.FirstSector);
            }
        }

        return (null, 0);
    }

    /// <summary>VTS_xx_1.VOB onwards, in order: the title VOB set whose sectors the IFO counts from 0.</summary>
    public IReadOnlyList<FileExtent> TitleVobSet(int vts)
    {
        var result = new List<FileExtent>();
        for (var part = 1; ; part++)
        {
            var name = $"VTS_{vts:00}_{part}.VOB";
            var f = _files.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
            if (f is null)
            {
                break;
            }

            result.Add(f);
        }

        return result;
    }

    /// <summary>Every sector not in a file, in order (what filesystem.bin holds).</summary>
    public IEnumerable<int> FilesystemSectors()
    {
        var next = 0;
        foreach (var f in _files)
        {
            for (; next < f.FirstSector; next++)
            {
                yield return next;
            }

            next = Math.Max(next, f.EndSector);
        }

        for (; next < TotalSectors; next++)
        {
            yield return next;
        }
    }
}
