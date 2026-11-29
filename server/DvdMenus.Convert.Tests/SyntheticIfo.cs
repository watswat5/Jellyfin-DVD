using System.Buffers.Binary;

namespace DvdMenus.Convert.Tests;

/// <summary>Builds small, made-up IFO files byte by byte, following the DVD-Video layout.</summary>
internal static class SyntheticIfo
{
    public const int Sector = 2048;

    /// <summary>A cell for <see cref="Vts"/>: block mode (0-3), sectors, BCD playback time.</summary>
    public sealed record Cell(int BlockMode, int First, int Last, uint Time, int VobId, int CellId, int Still = 0);

    public sealed record PgcSpec(IReadOnlyList<int> Programs, IReadOnlyList<Cell> Cells, int PostCommands = 0, int NextPgc = 0);

    /// <summary>VIDEO_TS.IFO with a title table: (vts, vtsTitle, chapters, angles) per title.</summary>
    public static byte[] Vmg(int titleSets, params (int Vts, int VtsTitle, int Chapters, int Angles)[] titles)
    {
        var b = new byte[2 * Sector];
        System.Text.Encoding.ASCII.GetBytes("DVDVIDEO-VMG").CopyTo(b, 0);
        U16(b, 0x3E, titleSets);
        U32(b, 0xC4, 1); // TT_SRPT at sector 1
        b[0x100] = 0b01_00_11_00; // menu video: MPEG-2, NTSC, 16:9, pan-scan and letterbox
        int tt = Sector;
        U16(b, tt, titles.Length);
        U32(b, tt + 4, 8 + (titles.Length * 12) - 1);
        for (int i = 0; i < titles.Length; i++)
        {
            int o = tt + 8 + (i * 12);
            b[o + 1] = (byte)titles[i].Angles;
            U16(b, o + 2, titles[i].Chapters);
            b[o + 6] = (byte)titles[i].Vts;
            b[o + 7] = (byte)titles[i].VtsTitle;
        }

        return b;
    }

    /// <summary>
    /// VTS_xx_0.IFO: NTSC 16:9 video, audio 0 = English AC-3 5.1 on physical 0, audio 1 = French
    /// DTS 2.0 commentary on physical 1, subtitle 0 = English (4:3 physical 0, wide 1), subtitle 1 =
    /// German forced (4:3 2, wide 3). Every PGC uses all of them.
    /// </summary>
    public static byte[] Vts(IReadOnlyList<PgcSpec> pgcs, IReadOnlyList<IReadOnlyList<(int Pgc, int Program)>> ptt, IReadOnlyList<int> vobus)
    {
        var b = new byte[8 * Sector];
        System.Text.Encoding.ASCII.GetBytes("DVDVIDEO-VTS").CopyTo(b, 0);
        U32(b, 0xC8, 1); // PTT_SRPT
        U32(b, 0xCC, 2); // PGCIT (two sectors)
        U32(b, 0xE0, 4); // C_ADT
        U32(b, 0xE4, 5); // VOBU_ADMAP

        // Video: MPEG-2 (01), NTSC (00), 16:9 (11), letterbox only (10); 720x480 (00), not letterboxed.
        b[0x200] = 0b01_00_11_10;
        b[0x201] = 0x00;

        b[0x203] = 2;
        WriteAudio(b, 0x204, format: 0, channels: 6, "en", ext: 1);
        WriteAudio(b, 0x20C, format: 6, channels: 2, "fr", ext: 3);
        b[0x255] = 2;
        WriteSubp(b, 0x256, "en", 1);
        WriteSubp(b, 0x25C, "de", 9);

        // PTT_SRPT
        int t = Sector;
        U16(b, t, ptt.Count);
        int offset = 8 + (ptt.Count * 4);
        for (int i = 0; i < ptt.Count; i++)
        {
            U32(b, t + 8 + (i * 4), offset);
            foreach (var (pgc, program) in ptt[i])
            {
                U16(b, t + offset, pgc);
                U16(b, t + offset + 2, program);
                offset += 4;
            }
        }

        U32(b, t + 4, offset - 1);

        // PGCIT
        int pgcit = 2 * Sector;
        U16(b, pgcit, pgcs.Count);
        int at = 8 + (pgcs.Count * 8);
        for (int i = 0; i < pgcs.Count; i++)
        {
            U32(b, pgcit + 8 + (i * 8) + 4, at);
            at += WritePgc(b, pgcit + at, pgcs[i]);
        }

        U32(b, pgcit + 4, at - 1);

        // C_ADT: one entry per distinct cell
        int cadt = 4 * Sector;
        var cells = pgcs.SelectMany(p => p.Cells).DistinctBy(c => (c.VobId, c.CellId)).ToList();
        U16(b, cadt, cells.Select(c => c.VobId).Distinct().Count());
        U32(b, cadt + 4, 8 + (cells.Count * 12) - 1);
        for (int i = 0; i < cells.Count; i++)
        {
            int o = cadt + 8 + (i * 12);
            U16(b, o, cells[i].VobId);
            b[o + 2] = (byte)cells[i].CellId;
            U32(b, o + 4, cells[i].First);
            U32(b, o + 8, cells[i].Last);
        }

        // VOBU_ADMAP
        int admap = 5 * Sector;
        U32(b, admap, 4 + (vobus.Count * 4) - 1);
        for (int i = 0; i < vobus.Count; i++)
        {
            U32(b, admap + 4 + (i * 4), vobus[i]);
        }

        return b;
    }

    /// <summary>BCD time with the 29.97 fps flag.</summary>
    public static uint Ntsc(int h, int m, int s, int f = 0) => (Bcd(h) << 24) | (Bcd(m) << 16) | (Bcd(s) << 8) | 0xC0 | Bcd(f);

    private static uint Bcd(int v) => (uint)(((v / 10) << 4) | (v % 10));

    private static int WritePgc(byte[] b, int p, PgcSpec spec)
    {
        b[p + 2] = (byte)spec.Programs.Count;
        b[p + 3] = (byte)spec.Cells.Count;
        U32(b, p + 4, Ntsc(0, 0, 0));
        U16(b, p + 12, 0x8000); // audio 0 -> physical 0
        U16(b, p + 14, 0x8100); // audio 1 -> physical 1
        U32(b, p + 28, 0x8001_0000); // subtitle 0: 4:3 0, wide 1
        U32(b, p + 32, 0x8203_0303); // subtitle 1: 4:3 2, wide 3, letterbox 3, pan-scan 3
        U16(b, p + 156, spec.NextPgc);
        for (int i = 0; i < 16; i++)
        {
            U32(b, p + 164 + (i * 4), (uint)(0x00108080 + i));
        }

        int o = 236;
        U16(b, p + 228, o); // command table
        U16(b, p + o + 2, spec.PostCommands);
        U16(b, p + o + 6, 8 + (spec.PostCommands * 8) - 1);
        o += 8 + (spec.PostCommands * 8);

        U16(b, p + 230, o); // program map
        for (int i = 0; i < spec.Programs.Count; i++)
        {
            b[p + o + i] = (byte)spec.Programs[i];
        }

        o += (spec.Programs.Count + 1) & ~1;

        U16(b, p + 232, o); // cell playback
        for (int i = 0; i < spec.Cells.Count; i++)
        {
            var c = spec.Cells[i];
            int q = p + o + (i * 24);
            b[q] = (byte)((c.BlockMode << 6) | (c.BlockMode != 0 ? 0x10 : 0) | 0x08);
            b[q + 2] = (byte)c.Still;
            U32(b, q + 4, c.Time);
            U32(b, q + 8, c.First);
            U32(b, q + 16, c.Last - 10);
            U32(b, q + 20, c.Last);
        }

        o += spec.Cells.Count * 24;
        U16(b, p + 234, o); // cell position
        for (int i = 0; i < spec.Cells.Count; i++)
        {
            U16(b, p + o + (i * 4), spec.Cells[i].VobId);
            b[p + o + (i * 4) + 3] = (byte)spec.Cells[i].CellId;
        }

        o += spec.Cells.Count * 4;
        return o;
    }

    private static void WriteAudio(byte[] b, int o, int format, int channels, string lang, int ext)
    {
        b[o] = (byte)((format << 5) | (1 << 2)); // lang_type 1
        b[o + 1] = (byte)(channels - 1);
        b[o + 2] = (byte)lang[0];
        b[o + 3] = (byte)lang[1];
        b[o + 5] = (byte)ext;
    }

    private static void WriteSubp(byte[] b, int o, string lang, int ext)
    {
        b[o] = 1; // type 1: language
        b[o + 2] = (byte)lang[0];
        b[o + 3] = (byte)lang[1];
        b[o + 5] = (byte)ext;
    }

    private static void U16(byte[] b, int o, int v) => BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(o), (ushort)v);

    private static void U32(byte[] b, int o, uint v) => BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(o), v);

    private static void U32(byte[] b, int o, int v) => U32(b, o, (uint)v);
}
