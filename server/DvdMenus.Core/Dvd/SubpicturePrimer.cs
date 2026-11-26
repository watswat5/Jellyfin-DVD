namespace DvdMenus.Core.Dvd;

/// <summary>
/// Subtitles on a DVD are sparse: minutes can pass before the first one. ffmpeg only overlays
/// streams it has seen while probing the start of its input, so every run that should carry
/// subtitles begins with one synthetic, empty subpicture for the chosen stream. It displays
/// nothing; it just makes the stream exist from the first byte.
/// </summary>
public static class SubpicturePrimer
{
    // A complete subpicture unit with no pixels: size 10, control sequence at offset 4,
    // which is its own successor, containing "stop display" and "end".
    private static readonly byte[] EmptyUnit = [0x00, 0x0A, 0x00, 0x04, 0x00, 0x00, 0x00, 0x04, 0x02, 0xFF];

    /// <summary>
    /// Builds a 2048-byte pack for subpicture stream <paramref name="subtitleKey"/> (0x20-0x3F),
    /// timed like <paramref name="videoPack"/>. Returns null if that pack has no timestamp to copy.
    /// </summary>
    public static byte[]? Build(ReadOnlySpan<byte> videoPack, int subtitleKey)
    {
        if (videoPack.Length < 2048 || videoPack[0] != 0 || videoPack[1] != 0 || videoPack[2] != 1 || videoPack[3] != 0xBA)
        {
            return null;
        }

        int pes = 14 + (videoPack[13] & 0x07);
        bool isPes = videoPack[pes] == 0 && videoPack[pes + 1] == 0 && videoPack[pes + 2] == 1;
        if (!isPes || (videoPack[pes + 7] & 0x80) == 0)
        {
            return null; // no PTS in this pack
        }

        var pack = new byte[2048];
        videoPack[..14].CopyTo(pack);
        pack[13] = (byte)(pack[13] & 0xF8); // no stuffing bytes

        int p = 14;
        int length = 3 + 5 + 1 + EmptyUnit.Length;
        pack[p++] = 0x00;
        pack[p++] = 0x00;
        pack[p++] = 0x01;
        pack[p++] = 0xBD; // private stream 1
        pack[p++] = (byte)(length >> 8);
        pack[p++] = (byte)length;
        pack[p++] = 0x81;
        pack[p++] = 0x80; // PTS only
        pack[p++] = 0x05;
        videoPack.Slice(pes + 9, 5).CopyTo(pack.AsSpan(p));
        pack[p] = (byte)((pack[p] & 0x0F) | 0x20);
        p += 5;
        pack[p++] = (byte)subtitleKey;
        EmptyUnit.CopyTo(pack, p);
        p += EmptyUnit.Length;

        // Fill the rest of the sector with a padding stream.
        int rest = 2048 - p - 6;
        pack[p++] = 0x00;
        pack[p++] = 0x00;
        pack[p++] = 0x01;
        pack[p++] = 0xBE;
        pack[p++] = (byte)(rest >> 8);
        pack[p++] = (byte)rest;
        pack.AsSpan(p).Fill(0xFF);
        return pack;
    }
}
