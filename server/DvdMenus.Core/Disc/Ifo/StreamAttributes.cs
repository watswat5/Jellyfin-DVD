namespace DvdMenus.Core.Disc.Ifo;

public enum VideoStandard
{
    Ntsc,
    Pal
}

public enum AudioFormat
{
    Ac3,
    Mpeg1,
    Mpeg2Extended,
    Lpcm,
    Dts,
    Unknown
}

public sealed record VideoAttributes(
    VideoStandard Standard,
    bool Widescreen,
    int Width,
    int Height,
    bool LetterboxAllowed,
    bool PanScanAllowed);

/// <param name="Language">ISO 639-1 code from the IFO ("en"), or null when the disc gives none.</param>
/// <param name="CodeExtension">0 unspecified, 1 normal, 2 visually impaired, 3 director's comments, 4 alternate director's comments.</param>
public sealed record AudioAttributes(AudioFormat Format, string? Language, int CodeExtension, int Channels, int SampleRate)
{
    /// <summary>A track name such as "English – Commentary (AC-3 2.0)".</summary>
    public string Describe()
    {
        string language = LanguageCodes.DisplayName(Language) ?? (string.IsNullOrWhiteSpace(Language) ? "Unknown" : Language.Trim());
        string? kind = CodeExtension switch
        {
            2 => "Visually impaired",
            3 => "Commentary",
            4 => "Alternate commentary",
            _ => null
        };

        string format = Format switch
        {
            AudioFormat.Ac3 => "AC-3",
            AudioFormat.Mpeg1 => "MPEG-1",
            AudioFormat.Mpeg2Extended => "MPEG-2",
            AudioFormat.Lpcm => "LPCM",
            AudioFormat.Dts => "DTS",
            _ => "unknown format"
        };

        string layout = Channels switch
        {
            <= 0 => string.Empty,
            6 => " 5.1",
            7 => " 6.1",
            8 => " 7.1",
            _ => $" {Channels}.0"
        };

        return kind is null ? $"{language} ({format}{layout})" : $"{language} – {kind} ({format}{layout})";
    }
}

/// <param name="CodeExtension">1 normal, 2 large, 3 children, 5 closed captions, 6 large CC, 7 children's CC,
/// 9 forced, 13 director's comments, 14 large director's comments, 15 director's comments for children.</param>
public sealed record SubpictureAttributes(string? Language, int CodeExtension)
{
    /// <summary>A track name such as "English (forced)".</summary>
    public string Describe()
    {
        string language = LanguageCodes.DisplayName(Language) ?? (string.IsNullOrWhiteSpace(Language) ? "Unknown" : Language.Trim());
        string? kind = CodeExtension switch
        {
            2 => "large",
            3 => "children",
            5 => "closed captions",
            6 => "large closed captions",
            7 => "children's closed captions",
            9 => "forced",
            13 => "commentary",
            14 => "large commentary",
            15 => "children's commentary",
            _ => null
        };

        return kind is null ? language : $"{language} ({kind})";
    }
}
