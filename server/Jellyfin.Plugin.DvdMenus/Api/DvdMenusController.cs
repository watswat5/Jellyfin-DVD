using DvdMenus.Core.Api;
using DvdMenus.Core.Dvd;
using DvdMenus.Core.Protocol;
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
    private readonly ILogger<DvdMenusController> _log;

    public DvdMenusController(
        DvdSessionManager sessions,
        ILibraryManager libraryManager,
        IUserManager userManager,
        ILogger<DvdMenusController> log)
        : base(sessions)
    {
        _libraryManager = libraryManager;
        _userManager = userManager;
        _log = log;
    }

    /// <summary>Tells a client whether to offer "play with menus" for an item.</summary>
    [HttpGet("Items/{itemId}")]
    [Authorize]
    public ActionResult<ItemSupport> GetItemSupport([FromRoute] Guid itemId)
    {
        var item = FindItem(itemId);
        return new ItemSupport
        {
            ItemId = itemId,
            Playable = item is not null && IsDvd(item) && DvdSessionManager.UnavailableReason is null
        };
    }

    [HttpPost("Sessions")]
    [Authorize]
    public ActionResult<SessionCreated> CreateSession([FromBody] CreateSessionByItem request)
    {
        var item = FindItem(request.ItemId);
        if (item is null)
        {
            return NotFound("Item not found.");
        }

        if (!IsDvd(item))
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
            return Describe(Sessions.Create(item.Path));
        }
        catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException)
        {
            _log.LogWarning(ex, "Could not open {Path} with DVD menus", item.Path);
            return Problem(ex.Message, statusCode: StatusCodes.Status422UnprocessableEntity);
        }
    }

    private static bool IsDvd(BaseItem item)
    {
        if (item is not Video video || string.IsNullOrEmpty(video.Path))
        {
            return false;
        }

        return video.VideoType == VideoType.Dvd
            || (video.VideoType == VideoType.Iso && video.IsoType != IsoType.BluRay);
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
