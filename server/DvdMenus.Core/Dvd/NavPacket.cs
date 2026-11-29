namespace DvdMenus.Core.Dvd;

/// <summary>One menu button as stored in a NAV pack, in source-frame pixels.</summary>
public readonly record struct NavButton(int Number, int XStart, int YStart, int XEnd, int YEnd, bool AutoAction);

/// <summary>
/// The parts of a DVD NAV pack (PCI) the session needs. Parsed from the raw big-endian
/// sector instead of libdvdread's in-memory struct, so it does not depend on compiler
/// bitfield layout.
/// </summary>
public sealed class NavPacket
{
    /// <summary>0 = no highlight info, 1 = new set, 2/3 = keep the previous set.</summary>
    public int HighlightStatus { get; private init; }

    /// <summary>Sector of this NAV pack (PCI nv_pck_lbn), relative to the start of its VOB set.</summary>
    public uint Sector { get; private init; }

    public uint VobuStartPtm { get; private init; }

    public uint VobuEndPtm { get; private init; }

    public IReadOnlyList<NavButton> Buttons { get; private init; } = [];

    /// <summary>Presentation length of this VOBU in milliseconds, clamped to something sane.</summary>
    public int DurationMs
    {
        get
        {
            long ticks = (long)VobuEndPtm - VobuStartPtm;
            if (ticks <= 0)
            {
                return 0;
            }

            return (int)Math.Min(ticks / 90, 2000);
        }
    }

    public static NavPacket? TryParse(ReadOnlySpan<byte> sector)
    {
        int pci = FindPci(sector);
        if (pci < 0 || pci + 142 > sector.Length)
        {
            return null;
        }

        var p = sector[pci..];
        uint startPtm = ReadU32(p, 12);
        uint endPtm = ReadU32(p, 16);

        // hl_gi starts at 96: hli_ss(2) hli_s_ptm(4) hli_e_ptm(4) btn_se_e_ptm(4) flags(2) btn_ofn btn_ns ...
        int status = p[97] & 0x03;
        int groups = (p[110] >> 4) & 0x03;
        int count = p[113] & 0x3F;

        var buttons = new List<NavButton>();
        if (status != 0 && groups > 0 && count > 0)
        {
            // btnit starts at 142; the 36 slots are split evenly between button groups.
            // Group 0 is the one libdvdnav itself navigates with.
            count = Math.Min(count, 36 / groups);
            for (int i = 0; i < count; i++)
            {
                int o = 142 + (i * 18);
                if (o + 18 > p.Length)
                {
                    break;
                }

                int xs = ((p[o] & 0x3F) << 4) | (p[o + 1] >> 4);
                int xe = ((p[o + 1] & 0x03) << 8) | p[o + 2];
                bool auto = (p[o + 3] >> 6) != 0;
                int ys = ((p[o + 3] & 0x3F) << 4) | (p[o + 4] >> 4);
                int ye = ((p[o + 4] & 0x03) << 8) | p[o + 5];
                buttons.Add(new NavButton(i + 1, xs, ys, xe, ye, auto));
            }
        }

        return new NavPacket
        {
            HighlightStatus = status,
            Sector = ReadU32(p, 0),
            VobuStartPtm = startPtm,
            VobuEndPtm = endPtm,
            Buttons = buttons
        };
    }

    /// <summary>Offset of the first PCI payload byte, or -1.</summary>
    private static int FindPci(ReadOnlySpan<byte> s)
    {
        if (s.Length < 64 || !IsStartCode(s, 0, 0xBA))
        {
            return -1;
        }

        int o = 14 + (s[13] & 0x07); // pack header plus stuffing
        if (IsStartCode(s, o, 0xBB))
        {
            o += 6 + ((s[o + 4] << 8) | s[o + 5]); // system header
        }

        // private_stream_2, substream 0x00 = PCI
        if (o + 7 < s.Length && IsStartCode(s, o, 0xBF) && s[o + 6] == 0x00)
        {
            return o + 7;
        }

        return -1;
    }

    private static bool IsStartCode(ReadOnlySpan<byte> s, int o, byte id)
        => o + 3 < s.Length && s[o] == 0 && s[o + 1] == 0 && s[o + 2] == 1 && s[o + 3] == id;

    private static uint ReadU32(ReadOnlySpan<byte> s, int o)
        => ((uint)s[o] << 24) | ((uint)s[o + 1] << 16) | ((uint)s[o + 2] << 8) | s[o + 3];
}
