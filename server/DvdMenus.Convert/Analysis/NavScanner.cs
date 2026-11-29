using System.Buffers.Binary;
using DvdMenus.Core.Disc;
using DvdMenus.Core.Dvd;

namespace DvdMenus.Convert.Analysis;

/// <summary>Receives each NAV pack of the title video: its sector (relative to the title VOB set) and its 2048 bytes.</summary>
public delegate void NavPackHandler(int sector, ReadOnlySpan<byte> pack);

/// <summary>
/// One sequential pass over the title VOB set of a title set, reading every sector. Collects the
/// VOBU times, whether title video has buttons, the elementary streams present and subpicture
/// statistics, and hands every NAV pack to a callback so <c>NavIndex</c> can be filled in the
/// same pass.
/// </summary>
public static class NavScanner
{
    /// <summary>Sectors per read.</summary>
    public const int ChunkSectors = 256;

    private const int SectorSize = 2048;

    /// <summary>Scans the title VOBs of title set <paramref name="vts"/>.</summary>
    /// <param name="onNavPack">Called for every NAV pack, in sector order; the span is only valid during the call.</param>
    /// <param name="progress">Fraction of the set read, 0 to 1.</param>
    /// <exception cref="DiscOpenException">The VOBs are missing, or encrypted and cannot be decrypted.</exception>
    /// <exception cref="IOException">A read failed.</exception>
    public static NavScanResult Scan(DvdSource src, int vts, NavPackHandler? onNavPack, IProgress<double>? progress, CancellationToken ct)
    {
        using var vobs = src.OpenTitleVobs(vts);
        return Scan(vts, vobs.SizeBlocks, (sector, count, buffer) => vobs.Read(sector, count, buffer), onNavPack, progress, ct);
    }

    /// <summary>Scans any sector source; <paramref name="read"/> has the signature of <see cref="VobSetReader.Read"/>.</summary>
    internal static NavScanResult Scan(
        int vts,
        int sizeBlocks,
        Func<int, int, byte[], int> read,
        NavPackHandler? onNavPack,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        var state = new ScanState(vts);
        var buffer = new byte[ChunkSectors * SectorSize];
        int sector = 0;
        while (sector < sizeBlocks)
        {
            ct.ThrowIfCancellationRequested();
            int got = read(sector, Math.Min(ChunkSectors, sizeBlocks - sector), buffer);
            if (got <= 0)
            {
                throw new IOException($"VTS {vts}: the title VOBs end early at sector {sector} of {sizeBlocks}.");
            }

            for (int i = 0; i < got; i++)
            {
                state.Pack(sector + i, buffer.AsSpan(i * SectorSize, SectorSize), onNavPack);
            }

            sector += got;
            progress?.Report((double)sector / sizeBlocks);
        }

        return state.Result();
    }

    /// <summary>
    /// Parses one complete subpicture unit (SPU): walks its display control sequences.
    /// Returns false when the unit is malformed.
    /// </summary>
    internal static bool ParseSpu(ReadOnlySpan<byte> spu, out bool forced)
    {
        forced = false;
        if (spu.Length < 4)
        {
            return false;
        }

        int size = BinaryPrimitives.ReadUInt16BigEndian(spu);
        int offset = BinaryPrimitives.ReadUInt16BigEndian(spu[2..]);
        size = Math.Min(size, spu.Length);
        if (offset < 4 || offset + 4 > size)
        {
            return false;
        }

        for (int sequences = 0; sequences < 256; sequences++)
        {
            int next = BinaryPrimitives.ReadUInt16BigEndian(spu[(offset + 2)..]);
            int p = offset + 4;
            bool end = false;
            while (!end && p < size)
            {
                byte cmd = spu[p++];
                switch (cmd)
                {
                    case 0x00: // FSTA_DSP: forced start of display
                        forced = true;
                        break;
                    case 0x01: // STA_DSP
                    case 0x02: // STP_DSP
                        break;
                    case 0x03: // SET_COLOR
                    case 0x04: // SET_CONTR
                        p += 2;
                        break;
                    case 0x05: // SET_DAREA
                        p += 6;
                        break;
                    case 0x06: // SET_DSPXA
                        p += 4;
                        break;
                    case 0x07: // CHG_COLCON: its size includes the size field
                        if (p + 2 > size)
                        {
                            return false;
                        }

                        p += Math.Max(2, (int)BinaryPrimitives.ReadUInt16BigEndian(spu[p..]));
                        break;
                    case 0xFF: // CMD_END
                        end = true;
                        break;
                    default:
                        return false;
                }
            }

            if (next == offset || next + 4 > size || next < 4)
            {
                return true;
            }

            offset = next;
        }

        return true;
    }

    private sealed class ScanState(int vts)
    {
        private readonly List<VobuTime> _vobus = [];
        private readonly List<int> _buttonSectors = [];
        private readonly HashSet<int> _streams = [];
        private readonly Dictionary<int, long> _packCounts = [];
        private readonly Dictionary<int, SpuAssembler> _spus = [];

        public void Pack(int sector, ReadOnlySpan<byte> pack, NavPackHandler? onNavPack)
        {
            var (kind, key) = PsBlock.Classify(pack);
            switch (kind)
            {
                case PsBlockKind.Nav:
                    if (NavPacket.TryParse(pack) is { } nav)
                    {
                        _vobus.Add(new VobuTime(sector, nav.VobuStartPtm, nav.VobuEndPtm));
                        if (nav.HighlightStatus != 0 && nav.Buttons.Count > 0)
                        {
                            _buttonSectors.Add(sector);
                        }

                        onNavPack?.Invoke(sector, pack);
                    }

                    break;
                case PsBlockKind.Video:
                case PsBlockKind.Audio:
                    CheckNotScrambled(sector, pack);
                    Count(key);
                    break;
                case PsBlockKind.Subpicture:
                    CheckNotScrambled(sector, pack);
                    Count(key);
                    Subpicture(key, pack);
                    break;
            }
        }

        public NavScanResult Result() => new()
        {
            Vts = vts,
            Vobus = _vobus,
            HasButtons = _buttonSectors.Count > 0,
            ButtonSectors = _buttonSectors,
            Subtitles = _spus.ToDictionary(p => p.Key, p => new SubtitleStreamStats(p.Value.Units, p.Value.ForcedUnits)),
            StreamIds = _streams,
            PackCounts = _packCounts
        };

        private void Count(int key)
        {
            _streams.Add(key);
            _packCounts[key] = _packCounts.GetValueOrDefault(key) + 1;
        }

        private void Subpicture(int key, ReadOnlySpan<byte> pack)
        {
            int o = 14 + (pack[13] & 0x07);
            int pesEnd = Math.Min(o + 6 + ((pack[o + 4] << 8) | pack[o + 5]), pack.Length);
            bool hasPts = (pack[o + 7] & 0x80) != 0;
            int payload = o + 9 + pack[o + 8] + 1; // after the substream id
            if (payload >= pesEnd)
            {
                return;
            }

            if (!_spus.TryGetValue(key, out var spu))
            {
                spu = new SpuAssembler();
                _spus[key] = spu;
            }

            spu.Add(pack[payload..pesEnd], hasPts);
        }

        private void CheckNotScrambled(int sector, ReadOnlySpan<byte> pack)
        {
            int o = 14 + (pack[13] & 0x07);
            if (o + 6 < pack.Length && (pack[o + 6] & 0xC0) == 0x80 && (pack[o + 6] & 0x30) != 0)
            {
                throw new DiscOpenException(
                    $"The title video of VTS {vts} is CSS-encrypted (sector {sector}) and could not be decrypted. " +
                    "Install libdvdcss to read the disc from a drive, or use a decrypted image.");
            }
        }
    }

    /// <summary>Reassembles the SPUs of one subpicture stream from its PES payloads.</summary>
    private sealed class SpuAssembler
    {
        private byte[] _buffer = new byte[4096];
        private int _length;
        private int _expected;
        private bool _active;

        public int Units { get; private set; }

        public int ForcedUnits { get; private set; }

        public void Add(ReadOnlySpan<byte> data, bool startsUnit)
        {
            if (startsUnit)
            {
                _length = 0; // an unfinished unit before a new one is lost
                _expected = 0;
                _active = true;
            }
            else if (!_active)
            {
                return; // continuation of a unit whose start we did not see
            }

            if (_length + data.Length > _buffer.Length)
            {
                Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _length + data.Length));
            }

            data.CopyTo(_buffer.AsSpan(_length));
            _length += data.Length;
            if (_expected == 0)
            {
                if (_length < 2)
                {
                    return;
                }

                _expected = (_buffer[0] << 8) | _buffer[1];
                if (_expected < 4)
                {
                    _length = 0;
                    _expected = 0;
                    _active = false;
                    return;
                }
            }

            if (_length >= _expected)
            {
                if (ParseSpu(_buffer.AsSpan(0, _expected), out bool forced))
                {
                    Units++;
                    if (forced)
                    {
                        ForcedUnits++;
                    }
                }

                _length = 0;
                _expected = 0;
                _active = false;
            }
        }
    }
}
