namespace DvdMenus.Core.Dvd;

public enum PsBlockKind
{
    Other,
    Video,
    Audio,
    Subpicture,
    Nav
}

/// <summary>
/// Classifies one 2048-byte DVD program-stream pack. A DVD pack carries exactly one
/// elementary stream, which lets the pump pick a single audio track and drop the rest
/// before the data ever reaches ffmpeg.
/// </summary>
public static class PsBlock
{
    /// <summary>
    /// Returns the kind of pack and, for audio/subpicture, a key identifying the track.
    /// Audio keys: 0x80-0x87 AC-3, 0x88-0x8F DTS, 0xA0-0xA7 LPCM, 0xC0-0xC7 MPEG audio.
    /// The low three bits are always the DVD "physical stream" number.
    /// </summary>
    public static (PsBlockKind Kind, int Key) Classify(ReadOnlySpan<byte> s)
    {
        if (s.Length < 32 || s[0] != 0 || s[1] != 0 || s[2] != 1 || s[3] != 0xBA)
        {
            return (PsBlockKind.Other, 0);
        }

        int o = 14 + (s[13] & 0x07);
        if (o + 9 >= s.Length || s[o] != 0 || s[o + 1] != 0 || s[o + 2] != 1)
        {
            return (PsBlockKind.Other, 0);
        }

        byte id = s[o + 3];
        if (id == 0xBB || id == 0xBF)
        {
            return (PsBlockKind.Nav, 0);
        }

        if (id >= 0xE0 && id <= 0xEF)
        {
            return (PsBlockKind.Video, id);
        }

        if (id >= 0xC0 && id <= 0xDF)
        {
            return (PsBlockKind.Audio, id);
        }

        if (id == 0xBD)
        {
            int sub = o + 9 + s[o + 8]; // skip the PES header extension
            if (sub >= s.Length)
            {
                return (PsBlockKind.Other, 0);
            }

            byte subId = s[sub];
            if (subId >= 0x20 && subId <= 0x3F)
            {
                return (PsBlockKind.Subpicture, subId);
            }

            if ((subId >= 0x80 && subId <= 0x8F) || (subId >= 0xA0 && subId <= 0xA7))
            {
                return (PsBlockKind.Audio, subId);
            }
        }

        return (PsBlockKind.Other, 0);
    }
}
