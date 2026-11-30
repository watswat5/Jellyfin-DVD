using DvdMenus.Core.Api;
using DvdMenus.Core.Dvd;
using DvdMenus.Core.Protocol;
using Jellyfin.Plugin.DvdMenus.Library;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DvdMenus.Api;

/// <summary>
/// Jellyfin's side of the protocol: sessions are created for a library item by a signed-in
/// user who is allowed to see that item. Everything after that is inherited from the core.
/// </summary>
public class DvdMenusController : DvdMenusControllerBase
{
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly DiscCatalog _catalog;
    private readonly CompressionService _compression;
    private readonly ILogger<DvdMenusController> _log;

    public DvdMenusController(
        DvdSessionManager sessions,
        ILibraryManager libraryManager,
        IUserManager userManager,
        DiscCatalog catalog,
        CompressionService compression,
        ILogger<DvdMenusController> log)
        : base(sessions)
    {
        _compression = compression;
        _libraryManager = libraryManager;
        _userManager = userManager;
        _catalog = catalog;
        _log = log;
    }

    /// <summary>
    /// Tells a client whether to offer "play with menus" for an item, whether it is a compressed
    /// copy, and which other copies of the same disc it can be played from.
    /// </summary>
    [HttpGet("Items/{itemId}")]
    [Authorize]
    public ActionResult<ItemSupport> GetItemSupport([FromRoute] Guid itemId)
    {
        var item = FindItem(itemId);
        if (item is null || !DiscCatalog.IsDvd(item) || DvdSessionManager.UnavailableReason is not null)
        {
            return new ItemSupport { ItemId = itemId };
        }

        var videos = Versions((Video)item).ToList();
        var versions = videos.Select(Describe).ToList();
        return new ItemSupport
        {
            ItemId = itemId,
            Playable = true,
            Compressed = versions.FirstOrDefault(v => v.ItemId == item.Id)?.Compressed ?? _catalog.Identify(item).Compressed,
            Versions = versions,
            Compress = IsAdministrator ? _compression.Offer(videos.Zip(versions, (v, d) => (v, d.Compressed)).ToList()) : null
        };
    }

    /// <summary>Compresses a title's ISO into a converted folder next to it (administrators).</summary>
    [HttpPost("Compress")]
    [Authorize(Policy = "RequiresElevation")]
    public ActionResult<CompressJob> StartCompression([FromBody] CompressRequest request)
    {
        if (FindItem(request.ItemId) is not Video item || !DiscCatalog.IsDvd(item))
        {
            return NotFound("Item not found.");
        }

        try
        {
            return _compression.Start(item, request.DeleteOriginal);
        }
        catch (InvalidOperationException ex)
        {
            return Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
    }

    /// <summary>All compression jobs: waiting, running and recently finished.</summary>
    [HttpGet("Compress")]
    [Authorize(Policy = "RequiresElevation")]
    public ActionResult<IReadOnlyList<CompressJob>> GetCompressions() => Ok(_compression.Jobs);

    [HttpGet("Compress/{itemId}")]
    [Authorize(Policy = "RequiresElevation")]
    public ActionResult<CompressJob> GetCompression([FromRoute] Guid itemId) =>
        _compression.Get(itemId) is { } job ? job : NotFound();

    /// <summary>Stops a waiting or running job (its work is kept for a later resume), or forgets a finished one.</summary>
    [HttpDelete("Compress/{itemId}")]
    [Authorize(Policy = "RequiresElevation")]
    public ActionResult StopCompression([FromRoute] Guid itemId) =>
        _compression.Cancel(itemId) ? NoContent() : NotFound();

    private bool IsAdministrator => User.IsInRole("Administrator");

    [HttpPost("Sessions")]
    [Authorize]
    public ActionResult<SessionCreated> CreateSession([FromBody] CreateSessionByItem request)
    {
        var item = FindItem(request.ItemId);
        if (item is null)
        {
            return NotFound("Item not found.");
        }

        if (!DiscCatalog.IsDvd(item))
        {
            return BadRequest("This item is not a DVD image or VIDEO_TS folder.");
        }

        string? reason = DvdSessionManager.UnavailableReason;
        if (reason is not null)
        {
            return Problem(reason, statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        try
        {
            return Describe(Sessions.Create(DiscCatalog.DiscPath(item)));
        }
        catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException)
        {
            _log.LogWarning(ex, "Could not open {Path} with DVD menus", item.Path);
            return Problem(ex.Message, statusCode: StatusCodes.Status422UnprocessableEntity);
        }
    }

    /// <summary>The DVD copies of the item's title the user may see: the primary version first.</summary>
    private IEnumerable<Video> Versions(Video video)
    {
        Video primary = video;
        if (video.PrimaryVersionId is Guid primaryId && FindItem(primaryId) is Video p)
        {
            primary = p;
        }

        yield return primary;
        foreach (var alternate in primary.GetAllVersions())
        {
            if (alternate.Id != primary.Id && DiscCatalog.IsDvd(alternate) && FindItem(alternate.Id) is not null)
            {
                yield return alternate;
            }
        }
    }

    private DiscVersion Describe(Video video)
    {
        var identity = _catalog.Identify(video);
        return new DiscVersion
        {
            ItemId = video.Id,
            Name = Path.GetFileNameWithoutExtension(DiscCatalog.DiscPath(video)),
            Compressed = identity.Compressed,
            Codec = identity.Codec,
            SizeBytes = identity.SizeBytes,
            Audio = identity.Tracks.Audio,
            Subtitles = identity.Tracks.Subtitles
        };
    }

    /// <summary>The item, if it exists and the calling user may see it.</summary>
    private BaseItem? FindItem(Guid itemId)
    {
        var item = _libraryManager.GetItemById(itemId);
        if (item is null)
        {
            return null;
        }

        string? userId = User.FindFirst("Jellyfin-UserId")?.Value;
        if (!Guid.TryParse(userId, out var userGuid))
        {
            return null;
        }

        var user = _userManager.GetUserById(userGuid);
        return user is not null && item.IsVisible(user) ? item : null;
    }
}
