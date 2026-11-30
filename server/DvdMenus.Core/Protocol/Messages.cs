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

    /// <summary>
    /// Set while the disc plays a title that has a compressed file (converted discs only): the
    /// client plays that file instead of the menu stream. Null otherwise. While it is set,
    /// <see cref="Chapters"/>, <see cref="DurationMs"/>, <see cref="AudioTracks"/> and
    /// <see cref="Subtitles"/> describe the file, in file time.
    /// </summary>
    [JsonPropertyName("media")]
    public MediaHandoff? Media { get; init; }
}

/// <summary>A compressed title for the client to play in place of the menu stream.</summary>
public sealed class MediaHandoff
{
    /// <summary>
    /// The file as an HLS playlist, relative to the DvdMenus API root like
    /// <see cref="SessionCreated.StreamPath"/>. A new URL (a new generation) means the server
    /// restarted the stream, for another audio track, subtitles or a start time: load it.
    /// </summary>
    [JsonPropertyName("url")]
    public string Url { get; init; } = string.Empty;

    /// <summary>Changes whenever <see cref="Url"/> does.</summary>
    [JsonPropertyName("generation")]
    public int Generation { get; init; }

    /// <summary>File time (ms) to start playing at.</summary>
    [JsonPropertyName("startMs")]
    public long StartMs { get; init; }

    /// <summary>
    /// File time (ms) at the start of the playlist (player time 0). The stream starts on a key
    /// frame, so this is at or a little before <see cref="StartMs"/>. File time = offsetMs +
    /// player time.
    /// </summary>
    [JsonPropertyName("offsetMs")]
    public long OffsetMs { get; init; }

    /// <summary>Length of the file.</summary>
    [JsonPropertyName("durationMs")]
    public long DurationMs { get; init; }

    /// <summary>Video codec of the file as ffprobe names it: "av1", "h264", "mpeg2video".</summary>
    [JsonPropertyName("codec")]
    public string Codec { get; init; } = string.Empty;

    /// <summary>The file's audio tracks; <see cref="AudioTrack.Id"/> is 1-based in file order.</summary>
    [JsonPropertyName("audio")]
    public IReadOnlyList<MediaTrack> Audio { get; init; } = [];

    /// <summary>The file's subtitle tracks; <see cref="SubtitleTrack.Id"/> is 1-based in file order.</summary>
    [JsonPropertyName("subtitles")]
    public IReadOnlyList<MediaTrack> Subtitles { get; init; } = [];

    /// <summary>Id of the audio track the stream carries.</summary>
    [JsonPropertyName("audioTrack")]
    public int AudioTrack { get; init; }

    /// <summary>Id of the subtitle track burned into the stream, 0 for none.</summary>
    [JsonPropertyName("subtitleTrack")]
    public int SubtitleTrack { get; init; }

    /// <summary>Title set and program chain the file holds (for debugging).</summary>
    [JsonPropertyName("vts")]
    public int Vts { get; init; }

    [JsonPropertyName("pgc")]
    public int Pgc { get; init; }
}

/// <summary>A track of a compressed file, labelled as index.json labels it.</summary>
public sealed class MediaTrack
{
    /// <summary>1-based, in file order.</summary>
    [JsonPropertyName("id")]
    public int Id { get; init; }

    /// <summary>ISO 639-1 when there is one, otherwise ISO 639-2.</summary>
    [JsonPropertyName("lang")]
    public string? Lang { get; init; }

    [JsonPropertyName("title")]
    public string Title { get; init; } = string.Empty;

    [JsonPropertyName("default")]
    public bool Default { get; init; }

    [JsonPropertyName("forced")]
    public bool Forced { get; init; }
}

public sealed class InputMessage
{
    /// <summary>
    /// up, down, left, right, ok, button, pointer, menu, back, next, prev, seek, pause, play, skip,
    /// subtitle, audio, chapter, title; while a compressed file plays (<see cref="SessionState.Media"/>)
    /// also position and ended.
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

    /// <summary>
    /// For "seek": milliseconds into the current title (into the file while media plays).
    /// Preferred over "fraction". For "position": where the media player is, in file time.
    /// </summary>
    [JsonPropertyName("timeMs")]
    public long? TimeMs { get; set; }

    /// <summary>For "chapter": the chapter number of the current title to play. For "title": the title to play from its start.</summary>
    [JsonPropertyName("number")]
    public int? Number { get; set; }

    /// <summary>
    /// For "subtitle": a track id, 0 for off, -1 to go back to what the disc chose.
    /// For "audio": a track id, or -1 to go back to what the disc chose.
    /// </summary>
    [JsonPropertyName("stream")]
    public int? Stream { get; set; }

    /// <summary>
    /// For "position" and "ended": the <see cref="MediaHandoff.Generation"/> the player is
    /// playing. The server ignores reports for a stream it has replaced. Optional.
    /// </summary>
    [JsonPropertyName("generation")]
    public int? Generation { get; set; }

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

    /// <summary>True when this item is a converted folder whose titles are compressed.</summary>
    [JsonPropertyName("compressed")]
    public bool Compressed { get; init; }

    /// <summary>
    /// Every playable copy of the title, the item itself included: more than one when the server
    /// groups identical discs (an original disc and its compressed copy, say).
    /// </summary>
    [JsonPropertyName("versions")]
    public IReadOnlyList<DiscVersion> Versions { get; init; } = [];

    /// <summary>
    /// Administrators only: whether the title's original disc image can be compressed from the
    /// item page, and the job doing it. Null when there is nothing to offer (not an administrator,
    /// no ISO, or a compressed copy exists already).
    /// </summary>
    [JsonPropertyName("compress")]
    public CompressOffer? Compress { get; init; }
}

/// <summary>Compressing a title's ISO into a converted folder next to it.</summary>
public sealed class CompressOffer
{
    /// <summary>The version that would be compressed (the original ISO).</summary>
    [JsonPropertyName("itemId")]
    public Guid ItemId { get; init; }

    [JsonPropertyName("available")]
    public bool Available { get; init; }

    /// <summary>Why it is not available, in words.</summary>
    [JsonPropertyName("reason")]
    public string? Reason { get; init; }

    /// <summary>Name of the folder that would be created next to the ISO.</summary>
    [JsonPropertyName("folder")]
    public string Folder { get; init; } = string.Empty;

    /// <summary>The latest job for this ISO, if there is one.</summary>
    [JsonPropertyName("job")]
    public CompressJob? Job { get; init; }
}

/// <summary>A compression job (POST/GET DvdMenus/Compress).</summary>
public sealed class CompressJob
{
    [JsonPropertyName("itemId")]
    public Guid ItemId { get; init; }

    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    /// <summary>"queued", "running", "done", "failed" or "cancelled".</summary>
    [JsonPropertyName("state")]
    public string State { get; init; } = string.Empty;

    /// <summary>What it is doing now, in words.</summary>
    [JsonPropertyName("stage")]
    public string Stage { get; init; } = string.Empty;

    /// <summary>Share of the encoding done, 0-1.</summary>
    [JsonPropertyName("fraction")]
    public double Fraction { get; init; }

    [JsonPropertyName("secondsLeft")]
    public double? SecondsLeft { get; init; }

    [JsonPropertyName("elapsedSeconds")]
    public double ElapsedSeconds { get; init; }

    [JsonPropertyName("sourceBytes")]
    public long SourceBytes { get; init; }

    [JsonPropertyName("outputBytes")]
    public long OutputBytes { get; init; }

    /// <summary>The folder's name.</summary>
    [JsonPropertyName("folder")]
    public string Folder { get; init; } = string.Empty;

    [JsonPropertyName("deleteOriginal")]
    public bool DeleteOriginal { get; init; }

    [JsonPropertyName("originalDeleted")]
    public bool OriginalDeleted { get; init; }

    [JsonPropertyName("error")]
    public string? Error { get; init; }

    [JsonPropertyName("warnings")]
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>Body of POST DvdMenus/Compress.</summary>
public sealed class CompressRequest
{
    [JsonPropertyName("itemId")]
    public Guid ItemId { get; set; }

    /// <summary>Delete the ISO once the compressed folder has been checked and is in place.</summary>
    [JsonPropertyName("deleteOriginal")]
    public bool DeleteOriginal { get; set; }
}

/// <summary>One copy of a disc, as the item page lists it.</summary>
public sealed class DiscVersion
{
    [JsonPropertyName("itemId")]
    public Guid ItemId { get; init; }

    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("compressed")]
    public bool Compressed { get; init; }

    /// <summary>Video codec of the compressed titles ("av1", "h264"), or null for an original disc.</summary>
    [JsonPropertyName("codec")]
    public string? Codec { get; init; }

    [JsonPropertyName("sizeBytes")]
    public long SizeBytes { get; init; }

    /// <summary>Audio tracks of the disc's main title ("English (AC-3 5.1)"), from its IFO files.</summary>
    [JsonPropertyName("audio")]
    public IReadOnlyList<string> Audio { get; init; } = [];

    /// <summary>Subtitle tracks of the disc's main title ("French", "English (forced)").</summary>
    [JsonPropertyName("subtitles")]
    public IReadOnlyList<string> Subtitles { get; init; } = [];
}
