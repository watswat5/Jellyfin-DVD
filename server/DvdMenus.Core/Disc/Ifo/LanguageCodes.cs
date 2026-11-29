namespace DvdMenus.Core.Disc.Ifo;

public static class LanguageCodes
{
    /// <summary>ISO 639-1 ("en") to ISO 639-2/B ("eng"; "de" becomes "ger"). Null, blank or unknown gives "und".</summary>
    public static string ToIso6392(string? twoLetter) => throw new NotImplementedException();

    /// <summary>English display name ("English"), or null when unknown.</summary>
    public static string? DisplayName(string? twoLetter) => throw new NotImplementedException();
}
