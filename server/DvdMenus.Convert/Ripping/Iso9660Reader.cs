using System.Buffers.Binary;
using DvdMenus.Core.Disc;

namespace DvdMenus.Convert.Ripping;

/// <summary>Just enough ISO 9660 to find the VIDEO_TS files and the volume size.</summary>
public static class Iso9660Reader
{
    private const int SectorSize = 2048;
    private const int PrimaryDescriptorSector = 16;

    /// <summary>The volume size in sectors, from the primary volume descriptor.</summary>
    public static int ReadVolumeSize(Func<int, byte[]> readSector)
    {
        byte[] pvd = ReadPrimary(readSector);
        return (int)BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(80));
    }

    /// <summary>The files of the VIDEO_TS directory (names without the ";1" suffix), by first sector.</summary>
    public static IReadOnlyList<FileExtent> ReadVideoTs(Func<int, byte[]> readSector)
    {
        byte[] pvd = ReadPrimary(readSector);
        // The root directory record is 34 bytes at offset 156.
        var root = ParseRecord(pvd.AsSpan(156));
        var videoTs = ReadDirectory(readSector, root)
            .FirstOrDefault(r => r.IsDirectory && r.Name.Equals("VIDEO_TS", StringComparison.OrdinalIgnoreCase));
        if (videoTs is null)
        {
            return [];
        }

        return ReadDirectory(readSector, videoTs)
            .Where(r => !r.IsDirectory)
            .Select(r => new FileExtent(r.Name, r.Extent, (int)((r.Size + SectorSize - 1) / SectorSize)))
            .OrderBy(f => f.FirstSector)
            .ToList();
    }

    private static byte[] ReadPrimary(Func<int, byte[]> readSector)
    {
        byte[] pvd = readSector(PrimaryDescriptorSector);
        if (pvd.Length < SectorSize || pvd[0] != 1 || pvd[1] != (byte)'C' || pvd[2] != (byte)'D' || pvd[3] != (byte)'0')
        {
            throw new InvalidDataException("no ISO 9660 primary volume descriptor at sector 16");
        }

        return pvd;
    }

    private static List<Record> ReadDirectory(Func<int, byte[]> readSector, Record dir)
    {
        var records = new List<Record>();
        long remaining = dir.Size;
        for (int sector = dir.Extent; remaining > 0; sector++, remaining -= SectorSize)
        {
            byte[] data = readSector(sector);
            int pos = 0;
            while (pos < SectorSize && data[pos] != 0)
            {
                int length = data[pos];
                if (pos + length > SectorSize)
                {
                    break;
                }

                var record = ParseRecord(data.AsSpan(pos, length));
                if (record.Name is not ("." or ".."))
                {
                    records.Add(record);
                }

                pos += length;
            }
        }

        return records;
    }

    private static Record ParseRecord(ReadOnlySpan<byte> r)
    {
        int extent = (int)BinaryPrimitives.ReadUInt32LittleEndian(r[2..]);
        long size = BinaryPrimitives.ReadUInt32LittleEndian(r[10..]);
        bool isDirectory = (r[25] & 2) != 0;
        int nameLength = r[32];
        var raw = r.Slice(33, nameLength);
        string name = nameLength == 1 && raw[0] == 0 ? "."
            : nameLength == 1 && raw[0] == 1 ? ".."
            : System.Text.Encoding.ASCII.GetString(raw);
        int semicolon = name.IndexOf(';');
        if (semicolon >= 0)
        {
            name = name[..semicolon];
        }

        return new Record(name, extent, size, isDirectory);
    }

    private sealed record Record(string Name, int Extent, long Size, bool IsDirectory);
}
