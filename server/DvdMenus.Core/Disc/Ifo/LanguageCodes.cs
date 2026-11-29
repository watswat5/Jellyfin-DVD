using System.Collections.Frozen;

namespace DvdMenus.Core.Disc.Ifo;

/// <summary>
/// Language codes as DVDs store them (ISO 639-1, two letters) and as Matroska wants them
/// (ISO 639-2, bibliographic "B" forms such as "ger" and "fre").
/// </summary>
public static class LanguageCodes
{
    /// <summary>Every ISO 639-1 code: its ISO 639-2/B code and English name.</summary>
    private static readonly FrozenDictionary<string, (string Iso6392, string Name)> Table = new Dictionary<string, (string, string)>(StringComparer.Ordinal)
    {
        ["aa"] = ("aar", "Afar"),
        ["ab"] = ("abk", "Abkhazian"),
        ["ae"] = ("ave", "Avestan"),
        ["af"] = ("afr", "Afrikaans"),
        ["ak"] = ("aka", "Akan"),
        ["am"] = ("amh", "Amharic"),
        ["an"] = ("arg", "Aragonese"),
        ["ar"] = ("ara", "Arabic"),
        ["as"] = ("asm", "Assamese"),
        ["av"] = ("ava", "Avaric"),
        ["ay"] = ("aym", "Aymara"),
        ["az"] = ("aze", "Azerbaijani"),
        ["ba"] = ("bak", "Bashkir"),
        ["be"] = ("bel", "Belarusian"),
        ["bg"] = ("bul", "Bulgarian"),
        ["bh"] = ("bih", "Bihari"),
        ["bi"] = ("bis", "Bislama"),
        ["bm"] = ("bam", "Bambara"),
        ["bn"] = ("ben", "Bengali"),
        ["bo"] = ("tib", "Tibetan"),
        ["br"] = ("bre", "Breton"),
        ["bs"] = ("bos", "Bosnian"),
        ["ca"] = ("cat", "Catalan"),
        ["ce"] = ("che", "Chechen"),
        ["ch"] = ("cha", "Chamorro"),
        ["co"] = ("cos", "Corsican"),
        ["cr"] = ("cre", "Cree"),
        ["cs"] = ("cze", "Czech"),
        ["cu"] = ("chu", "Church Slavic"),
        ["cv"] = ("chv", "Chuvash"),
        ["cy"] = ("wel", "Welsh"),
        ["da"] = ("dan", "Danish"),
        ["de"] = ("ger", "German"),
        ["dv"] = ("div", "Divehi"),
        ["dz"] = ("dzo", "Dzongkha"),
        ["ee"] = ("ewe", "Ewe"),
        ["el"] = ("gre", "Greek"),
        ["en"] = ("eng", "English"),
        ["eo"] = ("epo", "Esperanto"),
        ["es"] = ("spa", "Spanish"),
        ["et"] = ("est", "Estonian"),
        ["eu"] = ("baq", "Basque"),
        ["fa"] = ("per", "Persian"),
        ["ff"] = ("ful", "Fulah"),
        ["fi"] = ("fin", "Finnish"),
        ["fj"] = ("fij", "Fijian"),
        ["fo"] = ("fao", "Faroese"),
        ["fr"] = ("fre", "French"),
        ["fy"] = ("fry", "Western Frisian"),
        ["ga"] = ("gle", "Irish"),
        ["gd"] = ("gla", "Scottish Gaelic"),
        ["gl"] = ("glg", "Galician"),
        ["gn"] = ("grn", "Guarani"),
        ["gu"] = ("guj", "Gujarati"),
        ["gv"] = ("glv", "Manx"),
        ["ha"] = ("hau", "Hausa"),
        ["he"] = ("heb", "Hebrew"),
        ["hi"] = ("hin", "Hindi"),
        ["ho"] = ("hmo", "Hiri Motu"),
        ["hr"] = ("hrv", "Croatian"),
        ["ht"] = ("hat", "Haitian Creole"),
        ["hu"] = ("hun", "Hungarian"),
        ["hy"] = ("arm", "Armenian"),
        ["hz"] = ("her", "Herero"),
        ["ia"] = ("ina", "Interlingua"),
        ["id"] = ("ind", "Indonesian"),
        ["ie"] = ("ile", "Interlingue"),
        ["ig"] = ("ibo", "Igbo"),
        ["ii"] = ("iii", "Sichuan Yi"),
        ["ik"] = ("ipk", "Inupiaq"),
        ["io"] = ("ido", "Ido"),
        ["is"] = ("ice", "Icelandic"),
        ["it"] = ("ita", "Italian"),
        ["iu"] = ("iku", "Inuktitut"),
        ["ja"] = ("jpn", "Japanese"),
        ["jv"] = ("jav", "Javanese"),
        ["ka"] = ("geo", "Georgian"),
        ["kg"] = ("kon", "Kongo"),
        ["ki"] = ("kik", "Kikuyu"),
        ["kj"] = ("kua", "Kuanyama"),
        ["kk"] = ("kaz", "Kazakh"),
        ["kl"] = ("kal", "Kalaallisut"),
        ["km"] = ("khm", "Khmer"),
        ["kn"] = ("kan", "Kannada"),
        ["ko"] = ("kor", "Korean"),
        ["kr"] = ("kau", "Kanuri"),
        ["ks"] = ("kas", "Kashmiri"),
        ["ku"] = ("kur", "Kurdish"),
        ["kv"] = ("kom", "Komi"),
        ["kw"] = ("cor", "Cornish"),
        ["ky"] = ("kir", "Kyrgyz"),
        ["la"] = ("lat", "Latin"),
        ["lb"] = ("ltz", "Luxembourgish"),
        ["lg"] = ("lug", "Ganda"),
        ["li"] = ("lim", "Limburgish"),
        ["ln"] = ("lin", "Lingala"),
        ["lo"] = ("lao", "Lao"),
        ["lt"] = ("lit", "Lithuanian"),
        ["lu"] = ("lub", "Luba-Katanga"),
        ["lv"] = ("lav", "Latvian"),
        ["mg"] = ("mlg", "Malagasy"),
        ["mh"] = ("mah", "Marshallese"),
        ["mi"] = ("mao", "Maori"),
        ["mk"] = ("mac", "Macedonian"),
        ["ml"] = ("mal", "Malayalam"),
        ["mn"] = ("mon", "Mongolian"),
        ["mr"] = ("mar", "Marathi"),
        ["ms"] = ("may", "Malay"),
        ["mt"] = ("mlt", "Maltese"),
        ["my"] = ("bur", "Burmese"),
        ["na"] = ("nau", "Nauru"),
        ["nb"] = ("nob", "Norwegian Bokmål"),
        ["nd"] = ("nde", "North Ndebele"),
        ["ne"] = ("nep", "Nepali"),
        ["ng"] = ("ndo", "Ndonga"),
        ["nl"] = ("dut", "Dutch"),
        ["nn"] = ("nno", "Norwegian Nynorsk"),
        ["no"] = ("nor", "Norwegian"),
        ["nr"] = ("nbl", "South Ndebele"),
        ["nv"] = ("nav", "Navajo"),
        ["ny"] = ("nya", "Chichewa"),
        ["oc"] = ("oci", "Occitan"),
        ["oj"] = ("oji", "Ojibwa"),
        ["om"] = ("orm", "Oromo"),
        ["or"] = ("ori", "Oriya"),
        ["os"] = ("oss", "Ossetian"),
        ["pa"] = ("pan", "Punjabi"),
        ["pi"] = ("pli", "Pali"),
        ["pl"] = ("pol", "Polish"),
        ["ps"] = ("pus", "Pashto"),
        ["pt"] = ("por", "Portuguese"),
        ["qu"] = ("que", "Quechua"),
        ["rm"] = ("roh", "Romansh"),
        ["rn"] = ("run", "Rundi"),
        ["ro"] = ("rum", "Romanian"),
        ["ru"] = ("rus", "Russian"),
        ["rw"] = ("kin", "Kinyarwanda"),
        ["sa"] = ("san", "Sanskrit"),
        ["sc"] = ("srd", "Sardinian"),
        ["sd"] = ("snd", "Sindhi"),
        ["se"] = ("sme", "Northern Sami"),
        ["sg"] = ("sag", "Sango"),
        ["si"] = ("sin", "Sinhala"),
        ["sk"] = ("slo", "Slovak"),
        ["sl"] = ("slv", "Slovenian"),
        ["sm"] = ("smo", "Samoan"),
        ["sn"] = ("sna", "Shona"),
        ["so"] = ("som", "Somali"),
        ["sq"] = ("alb", "Albanian"),
        ["sr"] = ("srp", "Serbian"),
        ["ss"] = ("ssw", "Swati"),
        ["st"] = ("sot", "Southern Sotho"),
        ["su"] = ("sun", "Sundanese"),
        ["sv"] = ("swe", "Swedish"),
        ["sw"] = ("swa", "Swahili"),
        ["ta"] = ("tam", "Tamil"),
        ["te"] = ("tel", "Telugu"),
        ["tg"] = ("tgk", "Tajik"),
        ["th"] = ("tha", "Thai"),
        ["ti"] = ("tir", "Tigrinya"),
        ["tk"] = ("tuk", "Turkmen"),
        ["tl"] = ("tgl", "Tagalog"),
        ["tn"] = ("tsn", "Tswana"),
        ["to"] = ("ton", "Tongan"),
        ["tr"] = ("tur", "Turkish"),
        ["ts"] = ("tso", "Tsonga"),
        ["tt"] = ("tat", "Tatar"),
        ["tw"] = ("twi", "Twi"),
        ["ty"] = ("tah", "Tahitian"),
        ["ug"] = ("uig", "Uyghur"),
        ["uk"] = ("ukr", "Ukrainian"),
        ["ur"] = ("urd", "Urdu"),
        ["uz"] = ("uzb", "Uzbek"),
        ["ve"] = ("ven", "Venda"),
        ["vi"] = ("vie", "Vietnamese"),
        ["vo"] = ("vol", "Volapük"),
        ["wa"] = ("wln", "Walloon"),
        ["wo"] = ("wol", "Wolof"),
        ["xh"] = ("xho", "Xhosa"),
        ["yi"] = ("yid", "Yiddish"),
        ["yo"] = ("yor", "Yoruba"),
        ["za"] = ("zha", "Zhuang"),
        ["zh"] = ("chi", "Chinese"),
        ["zu"] = ("zul", "Zulu"),

        // Withdrawn 639-1 codes that older discs still carry.
        ["iw"] = ("heb", "Hebrew"),
        ["ji"] = ("yid", "Yiddish"),
        ["in"] = ("ind", "Indonesian"),
        ["jw"] = ("jav", "Javanese"),
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>ISO 639-1 ("en") to ISO 639-2/B ("eng"; "de" becomes "ger"). Null, blank or unknown gives "und".</summary>
    public static string ToIso6392(string? twoLetter)
        => Lookup(twoLetter) is { } entry ? entry.Iso6392 : "und";

    /// <summary>ISO 639-2/B ("eng", "ger") back to ISO 639-1 ("en", "de"). Null when unknown or "und".</summary>
    public static string? ToIso6391(string? threeLetter)
    {
        if (string.IsNullOrWhiteSpace(threeLetter))
        {
            return null;
        }

        return Reverse.Value.TryGetValue(threeLetter.Trim().ToLowerInvariant(), out var code) ? code : null;
    }

    private static readonly Lazy<FrozenDictionary<string, string>> Reverse = new(() =>
        Table.Where(kv => kv.Key is not ("iw" or "ji" or "in" or "jw"))
            .GroupBy(kv => kv.Value.Iso6392, StringComparer.Ordinal)
            .ToFrozenDictionary(g => g.Key, g => g.First().Key, StringComparer.Ordinal));

    /// <summary>English display name ("English"), or null when unknown.</summary>
    public static string? DisplayName(string? twoLetter)
        => Lookup(twoLetter)?.Name;

    private static (string Iso6392, string Name)? Lookup(string? twoLetter)
    {
        if (string.IsNullOrWhiteSpace(twoLetter))
        {
            return null;
        }

        string key = twoLetter.Trim().ToLowerInvariant();
        return Table.TryGetValue(key, out var entry) ? entry : null;
    }
}
