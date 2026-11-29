namespace DvdMenus.Convert.Encoding;

public enum Codec
{
    Av1,
    H264
}

/// <summary>"auto", "off" or a fixed SVT-AV1 film-grain strength (0-50).</summary>
public readonly record struct GrainSetting(bool Auto, int Strength)
{
    public static readonly GrainSetting AutoGrain = new(true, 0);

    public static readonly GrainSetting Off = new(false, 0);

    public static GrainSetting Parse(string value) => value switch
    {
        "auto" => AutoGrain,
        "off" => Off,
        _ when int.TryParse(value, out int n) && n is >= 0 and <= 50 => new GrainSetting(false, n),
        _ => throw new CommandLineException("--grain must be auto, off or 0-50")
    };
}

/// <summary>Defaults are placeholders until the measurements in CONVERT-PLAN step 0.</summary>
public sealed record EncoderSettings
{
    public Codec Codec { get; init; } = Codec.Av1;

    /// <summary>Null means the codec's default (AV1 30, H.264 19).</summary>
    public int? Crf { get; init; }

    /// <summary>Null means the codec's default (SVT-AV1 5, x264 "slow").</summary>
    public int? Preset { get; init; }

    public GrainSetting Grain { get; init; } = GrainSetting.AutoGrain;

    /// <summary>ISO 639-1 codes of audio and subtitle languages to keep; null keeps all.</summary>
    public IReadOnlySet<string>? Languages { get; init; }

    public int Jobs { get; init; } = 1;

    public string FfmpegPath { get; init; } = "ffmpeg";

    public int EffectiveCrf => Crf ?? (Codec == Codec.Av1 ? 30 : 19);

    public string EffectivePreset => Preset?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? (Codec == Codec.Av1 ? "5" : "slow");
}
