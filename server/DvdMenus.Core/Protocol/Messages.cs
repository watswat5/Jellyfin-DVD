using System.Text.Json.Serialization;

namespace DvdMenus.Core.Protocol;

// Wire format for docs/PROTOCOL.md. Property names are pinned with JsonPropertyName so the
// JSON is identical whatever naming policy the host application (Jellyfin, dev server) uses.

public static class ProtocolInfo
{
    public const int Version = 1;
}

public sealed class ProtocolDescription
{
    [JsonPropertyName("protocol")]
    public int Protocol { get; init; } = ProtocolInfo.Version;

    [JsonPropertyName("server")]
    public string Server { get; init; } = string.Empty;

    [JsonPropertyName("available")]
    public bool Available { get; init; }

    [JsonPropertyName("reason")]
    public string? Reason { get; init; }
}

public sealed class SessionCreated
{
    [JsonPropertyName("protocol")]
    public int Protocol { get; init; } = ProtocolInfo.Version;

    [JsonPropertyName("sessionId")]
    public string SessionId { get; init; } = string.Empty;

    /// <summary>Relative to the DvdMenus API root, e.g. "Sessions/abc/stream.m3u8".</summary>
    [JsonPropertyName("streamPath")]
    public string StreamPath { get; init; } = string.Empty;

    [JsonPropertyName("statePath")]
    public string StatePath { get; init; } = string.Empty;

    [JsonPropertyName("inputPath")]
    public string InputPath { get; init; } = string.Empty;

    [JsonPropertyName("state")]
    public SessionState State { get; init; } = new();
}

public sealed class ButtonRect
{
    [JsonPropertyName("id")]
    public int Id { get; init; }

    // Fractions (0..1) of the video frame, so clients never need the source resolution.
    [JsonPropertyName("x")]
    public double X { get; init; }

    [JsonPropertyName("y")]
    public double Y { get; init; }

    [JsonPropertyName("w")]
    public double W { get; init; }

    [JsonPropertyName("h")]
    public double H { get; init; }

    [JsonPropertyName("auto")]
    public bool Auto { get; init; }
}

public sealed class SubtitleTrack
{
    /// <summary>1-based; pass it back in a "subtitle" input.</summary>
    [JsonPropertyName("id")]
    public int Id { get; init; }

    /// <summary>ISO 639-1 code from the disc, when it has one.</summary>
    [JsonPropertyName("lang")]
    public string? Lang { get; init; }
}

public sealed class AudioTrack
{
    /// <summary>1-based; pass it back in an "audio" input.</summary>
    [JsonPropertyName("id")]
    public int Id { get; init; }

    [JsonPropertyName("lang")]
    public string? Lang { get; init; }

    /// <summary>"ac3", "mpeg", "lpcm", "dts" or "sdds", as stored on the disc.</summary>
    [JsonPropertyName("format")]
    public string? Format { get; init; }

    /// <summary>Channels on the disc (the stream itself is stereo for now). 0 when unknown.</summary>
    [JsonPropertyName("channels")]
    public int Channels { get; init; }
}

public sealed class Chapter
{
    [JsonPropertyName("number")]
    public int Number { get; init; }

    [JsonPropertyName("startMs")]
    public long StartMs { get; init; }
}

public sealed class SessionState
{
    /// <summary>Increases whenever anything a client should react to changes.</summary>
    [JsonPropertyName("seq")]
    public long Seq { get; init; }

    /// <summary>HLS discontinuity sequence this state belongs to. Apply once playback reaches it.</summary>
    [JsonPropertyName("cc")]
    public int Cc { get; init; }

    /// <summary>
    /// Latest discontinuity sequence the player should jump to as soon as it is buffered
    /// (the viewer did something; everything before it is stale). -1 when nothing to flush.
    /// </summary>
    [JsonPropertyName("flushCc")]
    public int FlushCc { get; init; } = -1;

    /// <summary>"firstplay", "menu", "title" or "stopped".</summary>
    [JsonPropertyName("domain")]
    public string Domain { get; init; } = "firstplay";

    [JsonPropertyName("still")]
    public bool Still { get; init; }

    [JsonPropertyName("paused")]
    public bool Paused { get; init; }

    [JsonPropertyName("title")]
    public int Title { get; init; }

    [JsonPropertyName("chapter")]
    public int Chapter { get; init; }

    [JsonPropertyName("buttons")]
    public IReadOnlyList<ButtonRect> Buttons { get; init; } = [];

    /// <summary>Id of the highlighted button, 0 when none.</summary>
    [JsonPropertyName("highlighted")]
    public int Highlighted { get; init; }

    /// <summary>Subtitle tracks of the current title. Empty in menus and on discs without any.</summary>
    [JsonPropertyName("subtitles")]
    public IReadOnlyList<SubtitleTrack> Subtitles { get; init; } = [];

    /// <summary>Id of the subtitle track being shown, 0 when subtitles are off.</summary>
    [JsonPropertyName("subtitle")]
    public int Subtitle { get; init; }

    /// <summary>Audio tracks of the current title. Empty in menus.</summary>
    [JsonPropertyName("audioTracks")]
    public IReadOnlyList<AudioTrack> AudioTracks { get; init; } = [];

    /// <summary>Id of the audio track being played, 0 when unknown or silent.</summary>
    [JsonPropertyName("audio")]
    public int Audio { get; init; }

    /// <summary>Chapters of the current title with their start times. Empty in menus.</summary>
    [JsonPropertyName("chapters")]
    public IReadOnlyList<Chapter> Chapters { get; init; } = [];

    /// <summary>Length of the current title, or null in menus.</summary>
    [JsonPropertyName("durationMs")]
    public long? DurationMs { get; init; }

    /// <summary>
    /// Title time of the first frame of stretch <see cref="Cc"/>. With the player's position
    /// inside that stretch this gives the exact time on screen. Null in menus and until known.
    /// </summary>
    [JsonPropertyName("ccTimeMs")]
    public long? CcTimeMs { get; init; }

    /// <summary>Where the disc is reading in the current title; a couple of seconds ahead of the screen.</summary>
    [JsonPropertyName("timeMs")]
    public long TimeMs { get; init; }

    /// <summary>0..1 through the current title, or null in menus.</summary>
    [JsonPropertyName("position")]
    public double? Position { get; init; }

    [JsonPropertyName("ended")]
    public bool Ended { get; init; }

    [JsonPropertyName("error")]
    public string? Error { get; init; }
}

public sealed class InputMessage
{
    /// <summary>
    /// up, down, left, right, ok, button, pointer, menu, back, next, prev, seek, pause, play, skip,
    /// subtitle, audio, chapter.
    /// </summary>
    [JsonPropertyName("action")]
    public string Action { get; set; } = string.Empty;

    /// <summary>For "button": the button id.</summary>
    [JsonPropertyName("button")]
    public int? Button { get; set; }

    /// <summary>For "button" and "pointer": also press it. Defaults to true for "button".</summary>
    [JsonPropertyName("activate")]
    public bool? Activate { get; set; }

    /// <summary>For "pointer": fractions (0..1) of the video frame.</summary>
    [JsonPropertyName("x")]
    public double? X { get; set; }

    [JsonPropertyName("y")]
    public double? Y { get; set; }

    /// <summary>For "menu": root (default), title, audio, subpicture, angle, chapter.</summary>
    [JsonPropertyName("menu")]
    public string? Menu { get; set; }

    /// <summary>For "seek": milliseconds into the current title. Preferred over "fraction".</summary>
    [JsonPropertyName("timeMs")]
    public long? TimeMs { get; set; }

    /// <summary>For "chapter": the chapter number of the current title to play.</summary>
    [JsonPropertyName("number")]
    public int? Number { get; set; }

    /// <summary>
    /// For "subtitle": a track id, 0 for off, -1 to go back to what the disc chose.
    /// For "audio": a track id, or -1 to go back to what the disc chose.
    /// </summary>
    [JsonPropertyName("stream")]
    public int? Stream { get; set; }

    /// <summary>For "seek": 0..1 through the current title.</summary>
    [JsonPropertyName("fraction")]
    public double? Fraction { get; set; }
}

public sealed class CreateSessionByPath
{
    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;
}

public sealed class CreateSessionByItem
{
    [JsonPropertyName("itemId")]
    public Guid ItemId { get; set; }
}

public sealed class ItemSupport
{
    [JsonPropertyName("itemId")]
    public Guid ItemId { get; init; }

    [JsonPropertyName("playable")]
    public bool Playable { get; init; }
}
