using System.Reflection;
using System.Text.Json.Serialization;
using DvdMenus.Core.Api;
using DvdMenus.Core.Disc;
using DvdMenus.Core.Disc.Ifo;
using DvdMenus.Core.Dvd;
using DvdMenus.Core.Protocol;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace DvdMenus.Convert.Viewer;

/// <summary>Body of the viewer's POST Sessions: which of the two discs to open.</summary>
public sealed class ViewerSessionRequest
{
    /// <summary>True for the original disc (--source), false for the converted folder.</summary>
    [JsonPropertyName("source")]
    public bool Source { get; set; }
}

/// <summary>A title of index.json, as the jump list shows it.</summary>
public sealed class ViewerTitle
{
    /// <summary>Title number on the disc (what "title" inputs take), 0 when no title starts at this chain.</summary>
    [JsonPropertyName("number")]
    public int Number { get; init; }

    /// <summary>Title set.</summary>
    [JsonPropertyName("vts")]
    public int Vts { get; init; }

    /// <summary>Program chain.</summary>
    [JsonPropertyName("pgc")]
    public int Pgc { get; init; }

    /// <summary>The compressed file, or null for a title kept as original.</summary>
    [JsonPropertyName("file")]
    public string? File { get; init; }

    /// <summary>"compressed" or "original".</summary>
    [JsonPropertyName("mode")]
    public string Mode { get; init; } = string.Empty;

    /// <summary>Length in the file.</summary>
    [JsonPropertyName("durationMs")]
    public long DurationMs { get; init; }

    /// <summary>Chapter starts in the file.</summary>
    [JsonPropertyName("chapters")]
    public IReadOnlyList<long> Chapters { get; init; } = [];

    /// <summary>Cells of the chain.</summary>
    [JsonPropertyName("cells")]
    public int Cells { get; init; }

    /// <summary>Audio tracks as index.json labels them.</summary>
    [JsonPropertyName("audio")]
    public IReadOnlyList<ConvertedTrack> Audio { get; init; } = [];

    /// <summary>Subtitle tracks as index.json labels them.</summary>
    [JsonPropertyName("subtitles")]
    public IReadOnlyList<ConvertedTrack> Subtitles { get; init; } = [];
}

/// <summary>What GET Index returns.</summary>
public sealed class ViewerIndex
{
    /// <summary>The converted folder.</summary>
    [JsonPropertyName("folder")]
    public string Folder { get; init; } = string.Empty;

    /// <summary>The disc's volume name.</summary>
    [JsonPropertyName("volumeId")]
    public string? VolumeId { get; init; }

    /// <summary>True when --source was given, so the compare player can open it.</summary>
    [JsonPropertyName("hasSource")]
    public bool HasSource { get; init; }

    /// <summary>The titles of index.json.</summary>
    [JsonPropertyName("titles")]
    public IReadOnlyList<ViewerTitle> Titles { get; init; } = [];
}

/// <summary>
/// The test viewer's API: the DVD Menus protocol (sessions on the folder given on the command
/// line, or on --source), the compressed titles' HLS streams, a debug view of a session, the
/// folder's titles, and the viewer page.
/// </summary>
public sealed class ViewerController : DvdMenusControllerBase
{
    private readonly ViewerOptions _viewer;

    /// <summary>Created by ASP.NET Core per request.</summary>
    public ViewerController(DvdSessionManager sessions, ViewerOptions viewer)
        : base(sessions)
    {
        _viewer = viewer;
    }

    /// <summary>Opens the converted folder, or the source disc with <c>{"source": true}</c>.</summary>
    [HttpPost("Sessions")]
    public ActionResult<SessionCreated> CreateSession([FromBody] ViewerSessionRequest? request)
    {
        string? path = request?.Source == true ? _viewer.Source : _viewer.Folder;
        if (path is null)
        {
            return NotFound("The viewer was started without --source.");
        }

        try
        {
            return Describe(Sessions.Create(path));
        }
        catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException or IOException)
        {
            return Problem(ex.Message, statusCode: StatusCodes.Status422UnprocessableEntity);
        }
    }

    /// <summary>The playlist of the compressed title a session is playing; <paramref name="g"/> picks a generation.</summary>
    [HttpGet("Media/{id}/stream.m3u8")]
    public async Task<ActionResult> GetMediaPlaylist([FromRoute] string id, [FromQuery] int? g)
    {
        var session = Sessions.Get(id);
        if (session is null)
        {
            return NotFound();
        }

        string? playlist = await session.GetMediaPlaylistAsync(g, HttpContext.RequestAborted);
        if (playlist is null)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "no-store";
        return Content(playlist, "application/vnd.apple.mpegurl");
    }

    /// <summary>A segment or init segment of the compressed title's stream.</summary>
    [HttpGet("Media/{id}/{file}")]
    public ActionResult GetMediaFile([FromRoute] string id, [FromRoute] string file)
    {
        string? path = Sessions.Get(id)?.ResolveMediaFile(file);
        if (path is null)
        {
            return NotFound();
        }

        return PhysicalFile(path, file.EndsWith(".m4s", StringComparison.OrdinalIgnoreCase) ? "video/iso.segment" : "video/mp4");
    }

    /// <summary>VM and follower state with the session's event log, for the debug panel.</summary>
    [HttpGet("Debug/{id}")]
    public ActionResult<DebugSnapshot> GetDebug([FromRoute] string id)
    {
        var session = Sessions.Get(id);
        if (session is null)
        {
            return NotFound();
        }

        session.Touch();
        Response.Headers.CacheControl = "no-store";
        return session.Debug;
    }

    /// <summary>The folder's titles for the jump list.</summary>
    [HttpGet("Index")]
    public ActionResult<ViewerIndex> GetIndex()
    {
        var disc = ConvertedDisc.Load(_viewer.Folder);
        var numbers = TitleNumbers(_viewer.Folder);
        return new ViewerIndex
        {
            Folder = _viewer.Folder,
            VolumeId = disc.Source.VolumeId,
            HasSource = _viewer.Source is not null,
            Titles = disc.Titles.Select(t => new ViewerTitle
            {
                Number = numbers.GetValueOrDefault((t.Vts, t.Pgc)),
                Vts = t.Vts,
                Pgc = t.Pgc,
                File = t.File,
                Mode = t.Mode,
                DurationMs = t.Cells.Count > 0 ? t.Cells[^1].FileEndMs : 0,
                Chapters = t.Chapters,
                Cells = t.Cells.Count,
                Audio = t.Audio,
                Subtitles = t.Subtitles
            }).ToList()
        };
    }

    /// <summary>The viewer page and its script, embedded in this program.</summary>
    [HttpGet("web/viewer.html")]
    public ActionResult GetViewerPage() => Embedded("viewer.html", "text/html; charset=utf-8");

    /// <inheritdoc cref="GetViewerPage"/>
    [HttpGet("web/viewer.js")]
    public ActionResult GetViewerScript() => Embedded("viewer.js", "text/javascript; charset=utf-8");

    private ActionResult Embedded(string name, string contentType)
    {
        Stream? stream = typeof(ViewerController).GetTypeInfo().Assembly.GetManifestResourceStream("viewer/" + name);
        if (stream is null)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "no-cache";
        return File(stream, contentType);
    }

    /// <summary>(VTS, PGC) of each title's first chapter -> title number, from the IFOs.</summary>
    private static Dictionary<(int Vts, int Pgc), int> TitleNumbers(string folder)
    {
        var result = new Dictionary<(int, int), int>();
        try
        {
            var vmg = IfoReader.ReadVmg(System.IO.File.ReadAllBytes(Path.Combine(folder, "VIDEO_TS", "VIDEO_TS.IFO")));
            var sets = new Dictionary<int, VtsInfo>();
            foreach (var title in vmg.Titles)
            {
                if (!sets.TryGetValue(title.Vts, out var vts))
                {
                    vts = IfoReader.ReadVts(title.Vts, System.IO.File.ReadAllBytes(Path.Combine(folder, "VIDEO_TS", $"VTS_{title.Vts:D2}_0.IFO")));
                    sets[title.Vts] = vts;
                }

                if (title.VtsTitle >= 1 && title.VtsTitle <= vts.PartOfTitle.Count && vts.PartOfTitle[title.VtsTitle - 1].Count > 0)
                {
                    result.TryAdd((title.Vts, vts.PartOfTitle[title.VtsTitle - 1][0].Pgc), title.Number);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
        {
            // the jump list then has no title numbers
        }

        return result;
    }
}
