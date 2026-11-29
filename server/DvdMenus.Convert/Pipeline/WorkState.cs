using System.Security.Cryptography;
using System.Text.Json;
using DvdMenus.Convert.Encoding;
using DvdMenus.Core.Disc;

namespace DvdMenus.Convert.Pipeline;

/// <summary>A finished part, as recorded in state.json.</summary>
/// <param name="Key">"&lt;title file&gt;/part-NN".</param>
/// <param name="Bytes">Size of the part file, to check it is still the one recorded.</param>
/// <param name="FirstPts">The first input PTS the feeder saw (90 kHz).</param>
public sealed record PartRecord(string Key, string File, long Bytes, long DurationMs, long StartTimeMs, long FirstPts);

/// <summary>A finished title: its joined file in the work folder and its index.json entry.</summary>
public sealed record TitleRecord(string FileName, string File, long Bytes, ConvertedTitle Entry, IReadOnlyList<string> Warnings);

/// <summary>
/// work/state.json: what is already done, so an interrupted compress resumes. Everything is
/// discarded when the disc id or the settings hash differ. Every change is written atomically
/// (temp file, then rename). Thread-safe.
/// </summary>
public sealed class WorkState
{
    /// <summary>File name in the work folder.</summary>
    public const string FileName = "state.json";

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly object _lock = new();
    private readonly string _path;
    private readonly Data _data;

    private WorkState(string path, Data data)
    {
        _path = path;
        _data = data;
    }

    /// <summary>The disc id the state belongs to (hex).</summary>
    public string DiscId => _data.DiscId;

    /// <summary>The settings hash the state belongs to.</summary>
    public string SettingsHash => _data.SettingsHash;

    /// <summary>True when <see cref="Load"/> found and kept an earlier state.</summary>
    public bool Resumed { get; private set; }

    /// <summary>
    /// Loads work/state.json, or starts empty when it is missing, unreadable, or for another disc or
    /// other settings.
    /// </summary>
    public static WorkState Load(string workDir, string discId, string settingsHash)
    {
        Directory.CreateDirectory(workDir);
        string path = Path.Combine(workDir, FileName);
        Data? data = null;
        if (File.Exists(path))
        {
            try
            {
                data = JsonSerializer.Deserialize<Data>(File.ReadAllText(path), Json);
            }
            catch (JsonException)
            {
                data = null;
            }
        }

        bool resumed = data is not null && data.DiscId == discId && data.SettingsHash == settingsHash;
        if (!resumed)
        {
            data = new Data { DiscId = discId, SettingsHash = settingsHash };
        }

        var state = new WorkState(path, data!) { Resumed = resumed };
        state.Save();
        return state;
    }

    /// <summary>A hash of everything that changes the encoded output.</summary>
    public static string HashSettings(EncoderSettings s, string converterVersion)
    {
        ArgumentNullException.ThrowIfNull(s);
        string text = string.Join(
            '|',
            converterVersion,
            s.Codec,
            s.EffectiveCrf,
            s.EffectivePreset,
            s.Grain.Auto ? "auto" : s.Grain.Strength.ToString(System.Globalization.CultureInfo.InvariantCulture),
            s.Languages is null ? "*" : string.Join(',', s.Languages.Order(StringComparer.Ordinal)));
        return System.Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)))[..16];
    }

    /// <summary>The recorded part, if its file is still there with the recorded size.</summary>
    public PartRecord? FinishedPart(string key)
    {
        lock (_lock)
        {
            return _data.Parts.TryGetValue(key, out var p) && FileHasSize(p.File, p.Bytes) ? p : null;
        }
    }

    /// <summary>Records a finished part.</summary>
    public void MarkPartDone(PartRecord part)
    {
        ArgumentNullException.ThrowIfNull(part);
        lock (_lock)
        {
            _data.Parts[part.Key] = part;
            Save();
        }
    }

    /// <summary>The recorded title, if its file is still there with the recorded size.</summary>
    public TitleRecord? FinishedTitle(string fileName)
    {
        lock (_lock)
        {
            return _data.Titles.TryGetValue(fileName, out var t) && FileHasSize(t.File, t.Bytes) ? t : null;
        }
    }

    /// <summary>Records a finished title.</summary>
    public void MarkTitleDone(TitleRecord title)
    {
        ArgumentNullException.ThrowIfNull(title);
        lock (_lock)
        {
            _data.Titles[title.FileName] = title;
            Save();
        }
    }

    /// <summary>The content type detected earlier for a title file, if any.</summary>
    public string? Content(string fileName)
    {
        lock (_lock)
        {
            return _data.Content.GetValueOrDefault(fileName);
        }
    }

    /// <summary>Records a detected content type.</summary>
    public void SetContent(string fileName, string content)
    {
        lock (_lock)
        {
            _data.Content[fileName] = content;
            Save();
        }
    }

    private static bool FileHasSize(string path, long bytes)
    {
        var info = new FileInfo(path);
        return info.Exists && info.Length == bytes;
    }

    private void Save()
    {
        string temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(_data, Json));
        File.Move(temp, _path, overwrite: true);
    }

    private sealed class Data
    {
        public int Format { get; set; } = 1;

        public string DiscId { get; set; } = string.Empty;

        public string SettingsHash { get; set; } = string.Empty;

        public Dictionary<string, string> Content { get; set; } = [];

        public Dictionary<string, PartRecord> Parts { get; set; } = [];

        public Dictionary<string, TitleRecord> Titles { get; set; } = [];
    }
}
