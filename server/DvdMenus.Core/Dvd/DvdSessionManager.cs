using System.Collections.Concurrent;
using System.Security.Cryptography;
using DvdMenus.Core.Native;
using Microsoft.Extensions.Logging;

namespace DvdMenus.Core.Dvd;

/// <summary>
/// Owns every running <see cref="DvdSession"/>. Session ids are 128-bit random values and act
/// as bearer tokens: whoever holds one can watch and control that session. This is what lets
/// plain media players (a video element, ExoPlayer) fetch the stream without custom headers.
/// </summary>
public sealed class DvdSessionManager : IDisposable
{
    private readonly ConcurrentDictionary<string, DvdSession> _sessions = new(StringComparer.Ordinal);
    private readonly Func<DvdSessionOptions> _options;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _log;
    private readonly Timer _reaper;

    public DvdSessionManager(Func<DvdSessionOptions> options, ILoggerFactory loggerFactory)
    {
        _options = options;
        _loggerFactory = loggerFactory;
        _log = loggerFactory.CreateLogger<DvdSessionManager>();
        _reaper = new Timer(_ => Reap(), null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
        SweepWorkDirectory();
    }

    /// <summary>Null when libdvdnav is usable, otherwise why not.</summary>
    public static string? UnavailableReason => LibDvdNav.ProbeAvailability();

    public DvdSession Create(string path)
    {
        var options = _options();
        if (_sessions.Count >= options.MaxSessions)
        {
            Reap();
            if (_sessions.Count >= options.MaxSessions)
            {
                throw new InvalidOperationException("Too many DVD menu sessions are open.");
            }
        }

        string id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var session = new DvdSession(id, path, options, _loggerFactory.CreateLogger<DvdSession>());
        _sessions[id] = session;
        _log.LogInformation("DVD menu session {Id} opened for {Path}", id[..8], path);
        return session;
    }

    public DvdSession? Get(string id)
        => _sessions.TryGetValue(id, out var session) ? session : null;

    public bool Close(string id)
    {
        if (!_sessions.TryRemove(id, out var session))
        {
            return false;
        }

        session.Dispose();
        _log.LogInformation("DVD menu session {Id} closed", id[..8]);
        return true;
    }

    public void Dispose()
    {
        _reaper.Dispose();
        foreach (var id in _sessions.Keys.ToArray())
        {
            Close(id);
        }
    }

    private void Reap()
    {
        var limit = TimeSpan.FromSeconds(_options().IdleTimeoutSeconds);
        foreach (var (id, session) in _sessions)
        {
            if (session.IdleTime > limit)
            {
                _log.LogInformation("DVD menu session {Id} idle; closing", id[..8]);
                Close(id);
            }
        }
    }

    /// <summary>Removes leftovers from a previous server run.</summary>
    private void SweepWorkDirectory()
    {
        try
        {
            string root = _options().WorkDirectory;
            if (Directory.Exists(root))
            {
                foreach (var dir in Directory.GetDirectories(root))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogDebug(ex, "Could not clean the DVD menus work directory");
        }
    }
}
