using DvdMenus.Core.Api;
using DvdMenus.Core.Dvd;
using DvdMenus.Core.Protocol;
using Microsoft.AspNetCore.Mvc;

// A stand-in for Jellyfin: hosts the same protocol and the same web client, but opens discs
// by server path and has no authentication. For development on a trusted machine only.
//
//   dotnet run --project server/DvdMenus.DevServer -- --ffmpeg /usr/bin/ffmpeg --urls http://localhost:8097
//   then open http://localhost:8097/DvdMenus/web/dev.html

var builder = WebApplication.CreateBuilder(args);

var options = new DvdSessionOptions
{
    FfmpegPath = builder.Configuration["ffmpeg"] ?? "ffmpeg",
    MenuLanguage = builder.Configuration["language"] ?? "en",
    AudioLanguage = builder.Configuration["language"] ?? "en"
};

builder.Services.AddSingleton(sp => new DvdSessionManager(() => options, sp.GetRequiredService<ILoggerFactory>()));
builder.Services.AddControllers();

var app = builder.Build();
app.MapControllers();
app.MapGet("/", () => Results.Redirect("/DvdMenus/web/dev.html"));
app.Run();

namespace DvdMenus.DevServer
{
    public sealed class DevController : DvdMenusControllerBase
    {
        public DevController(DvdSessionManager sessions)
            : base(sessions)
        {
        }

        [HttpPost("Sessions")]
        public ActionResult<SessionCreated> CreateSession([FromBody] CreateSessionByPath request)
        {
            if (string.IsNullOrWhiteSpace(request.Path) || (!System.IO.File.Exists(request.Path) && !Directory.Exists(request.Path)))
            {
                return NotFound("No such file or folder on the server.");
            }

            try
            {
                return Describe(Sessions.Create(request.Path));
            }
            catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException)
            {
                return Problem(ex.Message, statusCode: StatusCodes.Status422UnprocessableEntity);
            }
        }
    }
}
