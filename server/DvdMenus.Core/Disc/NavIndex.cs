using System.Buffers.Binary;
using System.Text;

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
    /// <summary>Size of one NAV pack.</summary>
    public const int PackSize = 2048;

    private static readonly byte[] Magic = "DVDMNAV1"u8.ToArray();

    private readonly SortedDictionary<int, VtsData> _sets = [];

    private NavIndex()
    {
    }

    /// <summary>Loads a nav.bin; throws <see cref="InvalidDataException"/> if it is corrupt.</summary>
    public static NavIndex Read(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var index = new NavIndex();
        var word = new byte[4];
        Span<byte> magic = stackalloc byte[8];
        ReadExactly(stream, magic);
        if (!magic.SequenceEqual(Magic))
        {
            throw new InvalidDataException("nav.bin: bad magic.");
        }

        uint ReadU32()
        {
            ReadExactly(stream, word);
            return BinaryPrimitives.ReadUInt32LittleEndian(word);
        }

        var vtsCount = ReadU32();
        long lastVts = -1;
        for (uint v = 0; v < vtsCount; v++)
        {
            var vts = ReadU32();
            if (vts > int.MaxValue || vts <= lastVts)
            {
                throw new InvalidDataException("nav.bin: title sets are not sorted or unique.");
            }

            lastVts = vts;
            var count = ReadU32();
            if (count > int.MaxValue / PackSize)
            {
                throw new InvalidDataException("nav.bin: implausible pack count.");
            }

            // Read in bounded chunks so a lying count cannot allocate more than the file holds.
            var sectors = new List<int>();
            var packs = new MemoryStream();
            long last = -1;
            for (uint i = 0; i < count; i++)
            {
                var sector = ReadU32();
                if (sector > int.MaxValue || sector <= last)
                {
                    throw new InvalidDataException("nav.bin: sectors are not sorted or unique.");
                }

                last = sector;
                sectors.Add((int)sector);
                var buffer = new byte[PackSize];
                ReadExactly(stream, buffer);
                packs.Write(buffer);
            }

            index._sets[(int)vts] = new VtsData(sectors.ToArray(), packs.ToArray());
        }

        return index;
    }

    private static void ReadExactly(Stream stream, Span<byte> buffer)
    {
        try
        {
            stream.ReadExactly(buffer);
        }
        catch (EndOfStreamException)
        {
            throw new InvalidDataException("nav.bin: truncated.");
        }
    }

    /// <summary>The title sets that have packs, ascending.</summary>
    public IReadOnlyCollection<int> TitleSets => _sets.Keys;

    /// <summary>Number of packs of a title set (0 if none).</summary>
    public int Count(int vts) => _sets.TryGetValue(vts, out var d) ? d.Sectors.Length : 0;

    /// <summary>The sectors that have a NAV pack, in order.</summary>
    public IReadOnlyList<int> Sectors(int vts) => _sets.TryGetValue(vts, out var d) ? d.Sectors : [];

    /// <summary>Copies the NAV pack at that sector into <paramref name="destination"/> if there is one.</summary>
    public bool TryGet(int vts, int sector, Span<byte> destination)
    {
        if (!_sets.TryGetValue(vts, out var d))
        {
            return false;
        }

        var i = Array.BinarySearch(d.Sectors, sector);
        if (i < 0)
        {
            return false;
        }

        d.Packs.AsSpan(i * PackSize, PackSize).CopyTo(destination);
        return true;
    }

    private sealed record VtsData(int[] Sectors, byte[] Packs);

    /// <summary>Collects packs and writes nav.bin.</summary>
    public sealed class Builder
    {
        private readonly SortedDictionary<int, SortedDictionary<int, byte[]>> _sets = [];

        /// <summary>Adds a pack; sectors may arrive in any order and duplicates replace.</summary>
        public void Add(int vts, int sector, ReadOnlySpan<byte> pack)
        {
            if (pack.Length != PackSize)
            {
                throw new ArgumentException($"A NAV pack is {PackSize} bytes.", nameof(pack));
            }

            ArgumentOutOfRangeException.ThrowIfNegative(vts);
            ArgumentOutOfRangeException.ThrowIfNegative(sector);
            if (!_sets.TryGetValue(vts, out var set))
            {
                _sets[vts] = set = [];
            }

            set[sector] = pack.ToArray();
        }

        /// <summary>Writes the nav.bin format.</summary>
        public void Write(Stream stream)
        {
            ArgumentNullException.ThrowIfNull(stream);
            var word = new byte[4];
            void WriteU32(int value)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(word, (uint)value);
                stream.Write(word);
            }

            stream.Write(Magic);
            WriteU32(_sets.Count);
            foreach (var (vts, set) in _sets)
            {
                WriteU32(vts);
                WriteU32(set.Count);
                foreach (var (sector, pack) in set)
                {
                    WriteU32(sector);
                    stream.Write(pack);
                }
            }
        }
    }
}
