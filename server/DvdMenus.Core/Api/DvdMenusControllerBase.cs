using System.Reflection;
using DvdMenus.Core.Dvd;
using DvdMenus.Core.Protocol;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace DvdMenus.Core.Api;

/// <summary>
/// The client-facing protocol (docs/PROTOCOL.md), minus session creation, which each host
/// implements its own way (Jellyfin: by library item with user auth; dev server: by path).
/// Everything under Sessions/{id} is authorised by the unguessable session id alone.
/// </summary>
[ApiController]
[Route("DvdMenus")]
public abstract class DvdMenusControllerBase : ControllerBase
{
    private static readonly Dictionary<string, string> WebFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        ["dvdmenus.js"] = "text/javascript; charset=utf-8",
        ["hls.light.min.js"] = "text/javascript; charset=utf-8",
        ["dev.html"] = "text/html; charset=utf-8"
    };

    protected DvdMenusControllerBase(DvdSessionManager sessions)
    {
        Sessions = sessions;
    }

    protected DvdSessionManager Sessions { get; }

    [HttpGet("Protocol")]
    [AllowAnonymous]
    public ActionResult<ProtocolDescription> GetProtocol()
    {
        string? reason = DvdSessionManager.UnavailableReason;
        return new ProtocolDescription
        {
            Server = typeof(DvdMenusControllerBase).Assembly.GetName().Version?.ToString(3) ?? "0",
            Available = reason is null,
            Reason = reason
        };
    }

    [HttpGet("Sessions/{id}/State")]
    [AllowAnonymous]
    public async Task<ActionResult<SessionState>> GetState(
        [FromRoute] string id,
        [FromQuery] long since = -1,
        [FromQuery] int waitMs = 0)
    {
        var session = Sessions.Get(id);
        if (session is null)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "no-store";
        return await session.WaitForStateAsync(since, Math.Clamp(waitMs, 0, 30_000), HttpContext.RequestAborted);
    }

    [HttpPost("Sessions/{id}/Input")]
    [AllowAnonymous]
    public ActionResult PostInput([FromRoute] string id, [FromBody] InputMessage input)
    {
        var session = Sessions.Get(id);
        if (session is null)
        {
            return NotFound();
        }

        session.Enqueue(input);
        return NoContent();
    }

    [HttpGet("Sessions/{id}/stream.m3u8")]
    [AllowAnonymous]
    public async Task<ActionResult> GetPlaylist([FromRoute] string id)
    {
        var session = Sessions.Get(id);
        if (session is null)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "no-store";
        string playlist = await session.GetPlaylistAsync(HttpContext.RequestAborted);
        return Content(playlist, "application/vnd.apple.mpegurl");
    }

    [HttpGet("Sessions/{id}/seg/{file}")]
    [AllowAnonymous]
    public ActionResult GetSegment([FromRoute] string id, [FromRoute] string file)
    {
        string? path = Sessions.Get(id)?.ResolveSegment(file);
        if (path is null)
        {
            return NotFound();
        }

        return PhysicalFile(path, "video/mp2t");
    }

    /// <summary>The playlist of the compressed title a session is playing; <paramref name="g"/> picks a generation.</summary>
    [HttpGet("Media/{id}/stream.m3u8")]
    [AllowAnonymous]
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
    [AllowAnonymous]
    public ActionResult GetMediaFile([FromRoute] string id, [FromRoute] string file)
    {
        string? path = Sessions.Get(id)?.ResolveMediaFile(file);
        if (path is null)
        {
            return NotFound();
        }

        return PhysicalFile(path, file.EndsWith(".m4s", StringComparison.OrdinalIgnoreCase) ? "video/iso.segment" : "video/mp4");
    }

    [HttpDelete("Sessions/{id}")]
    [AllowAnonymous]
    public ActionResult DeleteSession([FromRoute] string id)
        => Sessions.Close(id) ? NoContent() : NotFound();

    /// <summary>The embedded web client, so no file has to be copied into Jellyfin's web folder.</summary>
    [HttpGet("web/{file}")]
    [AllowAnonymous]
    public ActionResult GetWebFile([FromRoute] string file)
    {
        if (!WebFiles.TryGetValue(file, out var contentType))
        {
            return NotFound();
        }

        Stream? stream = typeof(DvdMenusControllerBase).GetTypeInfo().Assembly.GetManifestResourceStream("web/" + file.ToLowerInvariant());
        if (stream is null)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "no-cache";
        return File(stream, contentType);
    }

    protected SessionCreated Describe(DvdSession session) => new()
    {
        SessionId = session.Id,
        StreamPath = $"Sessions/{session.Id}/stream.m3u8",
        StatePath = $"Sessions/{session.Id}/State",
        InputPath = $"Sessions/{session.Id}/Input",
        State = session.State
    };
}
