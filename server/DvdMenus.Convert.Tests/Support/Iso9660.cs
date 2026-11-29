using System.Buffers.Binary;

namespace DvdMenus.Convert.Tests.Support;

/// <summary>A file in an ISO 9660 directory: where it starts and its length in bytes.</summary>
internal sealed record IsoFile(string Name, int FirstSector, long Length)
{
    public int Blocks => (int)((Length + Iso9660.SectorSize - 1) / Iso9660.SectorSize);
}

/// <summary>
/// The little of ISO 9660 the tests need: the volume name and the files of /VIDEO_TS with their
/// extents. DVD-Video discs carry an ISO 9660 directory next to the UDF one (UDF bridge), and it
/// is far simpler to read.
/// </summary>
internal static class Iso9660
{
    public const int SectorSize = 2048;

    /// <summary>Volume identifier and the files of /VIDEO_TS, by first sector.</summary>
    public static (string VolumeId, List<IsoFile> Files) ReadVideoTs(Stream image)
    {
        var pvd = new byte[SectorSize];
        ReadAt(image, 16L * SectorSize, pvd);
        if (pvd[0] != 1 || !pvd.AsSpan(1, 5).SequenceEqual("CD001"u8))
        {
            throw new InvalidDataException("No ISO 9660 primary volume descriptor at sector 16.");
        }

        string volumeId = System.Text.Encoding.ASCII.GetString(pvd, 40, 32).TrimEnd();
        var videoTs = ReadDirectory(image, pvd.AsSpan(156, 34))
            .FirstOrDefault(e => e.IsDirectory && e.Name.Equals("VIDEO_TS", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException("The image has no VIDEO_TS directory.");
        var files = ReadDirectory(image, videoTs.Record)
            .Where(e => !e.IsDirectory)
            .Select(e => new IsoFile(e.Name, e.FirstSector, e.Length))
            .OrderBy(f => f.FirstSector)
            .ToList();
        return (volumeId, files);
    }

    private static List<Entry> ReadDirectory(Stream image, ReadOnlySpan<byte> record)
    {
        int lba = BinaryPrimitives.ReadInt32LittleEndian(record[2..]);
        int length = BinaryPrimitives.ReadInt32LittleEndian(record[10..]);
        var data = new byte[length];
        ReadAt(image, (long)lba * SectorSize, data);

        var entries = new List<Entry>();
        int o = 0;
        while (o < data.Length)
        {
            int size = data[o];
            if (size == 0)
            {
                // Records do not cross sectors; the rest of this one is unused.
                o = ((o / SectorSize) + 1) * SectorSize;
                continue;
            }

            var r = data.AsSpan(o, size);
            int nameLength = r[32];
            bool special = nameLength == 1 && r[33] <= 1; // "." and ".."
            if (!special)
            {
                string name = System.Text.Encoding.ASCII.GetString(r.Slice(33, nameLength));
                int version = name.IndexOf(';', StringComparison.Ordinal);
                if (version >= 0)
                {
                    name = name[..version];
                }

                entries.Add(new Entry(
                    name.TrimEnd('.'),
                    BinaryPrimitives.ReadInt32LittleEndian(r[2..]),
                    BinaryPrimitives.ReadUInt32LittleEndian(r[10..]),
                    (r[25] & 0x02) != 0,
                    r[..34].ToArray()));
            }

            o += size;
        }

        return entries;
    }

    private static void ReadAt(Stream image, long offset, Span<byte> destination)
    {
        image.Position = offset;
        image.ReadExactly(destination);
    }

    private sealed record Entry(string Name, int FirstSector, long Length, bool IsDirectory, byte[] Record);
}
