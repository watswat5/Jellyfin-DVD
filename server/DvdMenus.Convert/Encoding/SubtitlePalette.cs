namespace DvdMenus.Convert.Encoding;

/// <summary>Converts a PGC subpicture palette to the form ffmpeg's dvdsub decoder takes.</summary>
public static class SubtitlePalette
{
    /// <summary>
    /// Converts 16 palette entries of the form 0x00YYCrCb (the byte order of the PGC palette in the IFO,
    /// as libdvdread exposes it) to RGB with the BT.601 limited-range matrix, and returns them as the
    /// comma-separated lowercase 6-digit hex list for the dvdsub decoder's <c>-palette</c> option.
    /// </summary>
    public static string ToFfmpeg(uint[] ycrcb16)
    {
        ArgumentNullException.ThrowIfNull(ycrcb16);
        if (ycrcb16.Length != 16)
        {
            throw new ArgumentException("A DVD palette has 16 entries.", nameof(ycrcb16));
        }

        return string.Join(',', ycrcb16.Select(ToRgbHex));
    }

    private static string ToRgbHex(uint entry)
    {
        double y = 1.164 * ((int)((entry >> 16) & 0xFF) - 16);
        double cr = (int)((entry >> 8) & 0xFF) - 128;
        double cb = (int)(entry & 0xFF) - 128;
        int r = Clamp(y + 1.596 * cr);
        int g = Clamp(y - 0.813 * cr - 0.392 * cb);
        int b = Clamp(y + 2.017 * cb);
        return $"{r:x2}{g:x2}{b:x2}";
    }

    private static int Clamp(double v) => (int)Math.Clamp(Math.Round(v), 0, 255);
}
