using System.Buffers.Binary;

namespace DvdMenus.Core.Disc.Ifo;

/// <summary>
/// Parses IFO files from their raw bytes. Pure functions, unit tested with synthetic and real IFOs.
/// Offsets follow the DVD-Video layout as libdvdread's ifo_types.h documents it; every multi-byte
/// field is big-endian and every bitfield is read most significant bit first.
/// </summary>
public static class IfoReader
{
    private const int SectorSize = 2048;

    // VMGI_MAT
    private const int VmgTitleSetCount = 0x3E;
    private const int VmgTtSrpt = 0xC4;
    private const int VmgMenuVideo = 0x100;

    // VTSI_MAT
    private const int VtsPttSrpt = 0xC8;
    private const int VtsPgcit = 0xCC;
    private const int VtsCAdt = 0xE0;
    private const int VtsVobuAdmap = 0xE4;
    private const int VtsVideo = 0x200;
    private const int VtsAudioCount = 0x203;
    private const int VtsAudio = 0x204;
    private const int VtsSubpCount = 0x255;
    private const int VtsSubp = 0x256;

    // PGC
    private const int PgcSize = 236;

    /// <summary>Parses VIDEO_TS.IFO (or .BUP).</summary>
    /// <exception cref="InvalidDataException">Not a video manager IFO, or truncated.</exception>
    public static VmgInfo ReadVmg(ReadOnlySpan<byte> ifo)
    {
        CheckMagic(ifo, "DVDVIDEO-VMG");
        int titleSets = U16(ifo, VmgTitleSetCount);
        var menuVideo = ReadVideo(ifo, VmgMenuVideo);

        var titles = new List<TitleEntry>();
        int tt = SectorOffset(ifo, VmgTtSrpt);
        if (tt > 0)
        {
            int count = U16(ifo, tt);
            for (int i = 0; i < count; i++)
            {
                int o = tt + 8 + (i * 12);
                if (o + 12 > ifo.Length)
                {
                    break; // a short table: keep what is there
                }

                titles.Add(new TitleEntry(
                    Number: i + 1,
                    Vts: ifo[o + 6],
                    VtsTitle: ifo[o + 7],
                    Chapters: U16(ifo, o + 2),
                    Angles: ifo[o + 1]));
            }
        }

        return new VmgInfo(titleSets, titles, menuVideo);
    }

    /// <summary>Parses VTS_xx_0.IFO (or .BUP) of title set <paramref name="number"/>.</summary>
    /// <exception cref="InvalidDataException">Not a title set IFO, or truncated.</exception>
    public static VtsInfo ReadVts(int number, ReadOnlySpan<byte> ifo)
    {
        CheckMagic(ifo, "DVDVIDEO-VTS");
        Need(ifo, VtsSubp + (32 * 6));

        var video = ReadVideo(ifo, VtsVideo);

        int audioCount = Math.Min((int)ifo[VtsAudioCount], 8);
        var audio = new List<AudioAttributes>(audioCount);
        for (int i = 0; i < audioCount; i++)
        {
            audio.Add(ReadAudio(ifo, VtsAudio + (i * 8)));
        }

        int subpCount = Math.Min((int)ifo[VtsSubpCount], 32);
        var subpictures = new List<SubpictureAttributes>(subpCount);
        for (int i = 0; i < subpCount; i++)
        {
            subpictures.Add(ReadSubpicture(ifo, VtsSubp + (i * 6)));
        }

        return new VtsInfo(
            number,
            video,
            audio,
            subpictures,
            ReadPgcit(ifo, SectorOffset(ifo, VtsPgcit)),
            ReadPttSrpt(ifo, SectorOffset(ifo, VtsPttSrpt)),
            ReadCellAddresses(ifo, SectorOffset(ifo, VtsCAdt)),
            ReadVobuAdmap(ifo, SectorOffset(ifo, VtsVobuAdmap)));
    }

    /// <summary>Decodes a BCD dvd_time_t (hours, minutes, seconds, frames with the frame-rate flag).</summary>
    /// <remarks>The two top bits of the frame byte give the rate: 1 is 25 fps, 3 is 29.97 fps.</remarks>
    public static TimeSpan DecodeTime(uint bcd)
    {
        int hours = Bcd((byte)(bcd >> 24));
        int minutes = Bcd((byte)(bcd >> 16));
        int seconds = Bcd((byte)(bcd >> 8));
        byte frameByte = (byte)bcd;
        int frames = Bcd((byte)(frameByte & 0x3F));
        double fps = (frameByte >> 6) switch
        {
            1 => 25.0,
            3 => 30000.0 / 1001.0,
            _ => 0
        };

        long ticks = ((((hours * 60L) + minutes) * 60L) + seconds) * TimeSpan.TicksPerSecond;
        if (fps > 0)
        {
            ticks += (long)Math.Round(frames * TimeSpan.TicksPerSecond / fps);
        }

        return TimeSpan.FromTicks(ticks);
    }

    private static List<Pgc> ReadPgcit(ReadOnlySpan<byte> ifo, int pgcit)
    {
        var pgcs = new List<Pgc>();
        if (pgcit <= 0)
        {
            return pgcs;
        }

        int count = U16(ifo, pgcit);
        for (int i = 0; i < count; i++)
        {
            int srp = pgcit + 8 + (i * 8);
            if (srp + 8 > ifo.Length)
            {
                break;
            }

            long start = pgcit + (long)U32(ifo, srp + 4);
            if (start + PgcSize > ifo.Length)
            {
                throw new InvalidDataException($"PGC {i + 1} lies outside the IFO.");
            }

            pgcs.Add(ReadPgc(i + 1, ifo, (int)start));
        }

        return pgcs;
    }

    private static Pgc ReadPgc(int number, ReadOnlySpan<byte> ifo, int p)
    {
        int programCount = ifo[p + 2];
        int cellCount = ifo[p + 3];
        var playback = DecodeTime(U32(ifo, p + 4));

        var audioControl = new int?[8];
        for (int i = 0; i < 8; i++)
        {
            int ac = U16(ifo, p + 12 + (i * 2));
            audioControl[i] = (ac & 0x8000) != 0 ? (ac >> 8) & 0x07 : null;
        }

        var subpControl = new SubpictureStreamControl?[32];
        for (int i = 0; i < 32; i++)
        {
            uint sc = U32(ifo, p + 28 + (i * 4));
            subpControl[i] = (sc & 0x8000_0000) != 0
                ? new SubpictureStreamControl((int)(sc >> 24) & 0x1F, (int)(sc >> 16) & 0x1F, (int)(sc >> 8) & 0x1F, (int)sc & 0x1F)
                : null;
        }

        int nextPgc = U16(ifo, p + 156);

        var palette = new uint[16];
        for (int i = 0; i < 16; i++)
        {
            palette[i] = U32(ifo, p + 164 + (i * 4));
        }

        int commandTable = U16(ifo, p + 228);
        int programMap = U16(ifo, p + 230);
        int cellPlayback = U16(ifo, p + 232);
        int cellPosition = U16(ifo, p + 234);

        bool hasPost = false;
        if (commandTable != 0)
        {
            Need(ifo, p + commandTable + 8);
            hasPost = U16(ifo, p + commandTable + 2) > 0;
        }

        var programs = new List<int>(programCount);
        if (programCount > 0 && programMap != 0)
        {
            Need(ifo, p + programMap + programCount);
            for (int i = 0; i < programCount; i++)
            {
                programs.Add(ifo[p + programMap + i]);
            }
        }

        var cells = new List<CellPlayback>(cellCount);
        var positions = new List<CellPosition>(cellCount);
        if (cellCount > 0 && cellPlayback != 0 && cellPosition != 0)
        {
            Need(ifo, p + cellPlayback + (cellCount * 24));
            Need(ifo, p + cellPosition + (cellCount * 4));
            for (int i = 0; i < cellCount; i++)
            {
                int c = p + cellPlayback + (i * 24);
                byte flags = ifo[c];
                cells.Add(new CellPlayback(
                    FirstSector: (int)U32(ifo, c + 8),
                    LastVobuStart: (int)U32(ifo, c + 16),
                    LastSector: (int)U32(ifo, c + 20),
                    PlaybackTime: DecodeTime(U32(ifo, c + 4)),
                    BlockMode: (CellBlockMode)(flags >> 6),
                    SeamlessPlay: (flags & 0x08) != 0,
                    StillTime: ifo[c + 2]));

                int q = p + cellPosition + (i * 4);
                positions.Add(new CellPosition(U16(ifo, q), ifo[q + 3]));
            }
        }

        return new Pgc(number, programs, cells, positions, palette, audioControl, subpControl, playback, nextPgc, hasPost);
    }

    private static List<IReadOnlyList<PttEntry>> ReadPttSrpt(ReadOnlySpan<byte> ifo, int table)
    {
        var titles = new List<IReadOnlyList<PttEntry>>();
        if (table <= 0)
        {
            return titles;
        }

        int count = U16(ifo, table);
        long lastByte = U32(ifo, table + 4);
        if (lastByte == 0)
        {
            lastByte = (count * 4) + 8 - 1; // some authoring tools leave it empty
        }

        long end = Math.Min(table + lastByte + 1, ifo.Length);
        var starts = new List<long>(count);
        for (int i = 0; i < count && table + 8 + (i * 4) + 4 <= end; i++)
        {
            long start = U32(ifo, table + 8 + (i * 4));
            if (table + start + 4 > end)
            {
                break; // offsets past the table: the rest are bogus
            }

            starts.Add(start);
        }

        for (int i = 0; i < starts.Count; i++)
        {
            long from = table + starts[i];
            long to = i + 1 < starts.Count ? table + starts[i + 1] : end;
            var entries = new List<PttEntry>();
            for (long o = from; o + 4 <= to; o += 4)
            {
                entries.Add(new PttEntry(U16(ifo, (int)o), U16(ifo, (int)o + 2)));
            }

            titles.Add(entries);
        }

        return titles;
    }

    private static List<CellAddress> ReadCellAddresses(ReadOnlySpan<byte> ifo, int table)
    {
        var cells = new List<CellAddress>();
        if (table <= 0)
        {
            return cells;
        }

        long end = Math.Min(table + (long)U32(ifo, table + 4) + 1, ifo.Length);
        for (long o = table + 8; o + 12 <= end; o += 12)
        {
            int e = (int)o;
            cells.Add(new CellAddress(U16(ifo, e), ifo[e + 2], (int)U32(ifo, e + 4), (int)U32(ifo, e + 8)));
        }

        return cells;
    }

    private static List<int> ReadVobuAdmap(ReadOnlySpan<byte> ifo, int table)
    {
        var vobus = new List<int>();
        if (table <= 0)
        {
            return vobus;
        }

        long end = Math.Min(table + (long)U32(ifo, table) + 1, ifo.Length);
        for (long o = table + 4; o + 4 <= end; o += 4)
        {
            vobus.Add((int)U32(ifo, (int)o));
        }

        return vobus;
    }

    private static VideoAttributes ReadVideo(ReadOnlySpan<byte> ifo, int o)
    {
        Need(ifo, o + 2);
        byte a = ifo[o];
        byte b = ifo[o + 1];
        var standard = ((a >> 4) & 0x03) == 1 ? VideoStandard.Pal : VideoStandard.Ntsc;
        bool wide = ((a >> 2) & 0x03) == 3;
        int permitted = a & 0x03; // 0 both, 1 pan & scan only, 2 letterbox only, 3 neither
        int fullHeight = standard == VideoStandard.Pal ? 576 : 480;
        (int width, int height) = ((b >> 4) & 0x03) switch
        {
            0 => (720, fullHeight),
            1 => (704, fullHeight),
            2 => (352, fullHeight),
            _ => (352, fullHeight / 2)
        };

        return new VideoAttributes(standard, wide, width, height, LetterboxAllowed: wide && permitted is 0 or 2, PanScanAllowed: wide && permitted is 0 or 1);
    }

    private static AudioAttributes ReadAudio(ReadOnlySpan<byte> ifo, int o)
    {
        var format = (ifo[o] >> 5) switch
        {
            0 => AudioFormat.Ac3,
            2 => AudioFormat.Mpeg1,
            3 => AudioFormat.Mpeg2Extended,
            4 => AudioFormat.Lpcm,
            6 => AudioFormat.Dts,
            _ => AudioFormat.Unknown
        };

        int sampleRate = ((ifo[o + 1] >> 4) & 0x03) == 1 ? 96000 : 48000;
        int channels = (ifo[o + 1] & 0x07) + 1;
        return new AudioAttributes(format, Language(ifo, o + 2), ifo[o + 5], channels, sampleRate);
    }

    private static SubpictureAttributes ReadSubpicture(ReadOnlySpan<byte> ifo, int o)
        => new(Language(ifo, o + 2), ifo[o + 5]);

    /// <summary>The two-letter code at <paramref name="o"/>, lower-cased, or null when it is not two letters.</summary>
    private static string? Language(ReadOnlySpan<byte> ifo, int o)
    {
        char a = (char)ifo[o];
        char b = (char)ifo[o + 1];
        return char.IsAsciiLetter(a) && char.IsAsciiLetter(b)
            ? new string([char.ToLowerInvariant(a), char.ToLowerInvariant(b)])
            : null;
    }

    private static void CheckMagic(ReadOnlySpan<byte> ifo, string magic)
    {
        Need(ifo, SectorSize);
        for (int i = 0; i < magic.Length; i++)
        {
            if (ifo[i] != magic[i])
            {
                throw new InvalidDataException($"Not a {magic} file.");
            }
        }
    }

    /// <summary>The byte offset of a table whose sector number is stored at <paramref name="field"/>; 0 when absent.</summary>
    private static int SectorOffset(ReadOnlySpan<byte> ifo, int field)
    {
        long sector = U32(ifo, field);
        if (sector == 0)
        {
            return 0;
        }

        long offset = sector * SectorSize;
        if (offset + 8 > ifo.Length)
        {
            throw new InvalidDataException($"A table at sector {sector} lies outside the IFO ({ifo.Length} bytes).");
        }

        return (int)offset;
    }

    private static void Need(ReadOnlySpan<byte> ifo, long length)
    {
        if (length > ifo.Length)
        {
            throw new InvalidDataException($"The IFO is truncated ({ifo.Length} bytes, needs {length}).");
        }
    }

    private static int Bcd(byte b) => ((b >> 4) * 10) + (b & 0x0F);

    private static int U16(ReadOnlySpan<byte> s, int o)
    {
        Need(s, (long)o + 2);
        return BinaryPrimitives.ReadUInt16BigEndian(s[o..]);
    }

    private static uint U32(ReadOnlySpan<byte> s, int o)
    {
        Need(s, (long)o + 4);
        return BinaryPrimitives.ReadUInt32BigEndian(s[o..]);
    }
}
