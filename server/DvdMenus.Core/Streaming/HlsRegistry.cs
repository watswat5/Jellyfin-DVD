using System.Globalization;
using System.Text;

namespace DvdMenus.Core.Streaming;

/// <summary>
/// Stitches the segments of successive ffmpeg runs into one live HLS playlist.
/// Every run is one "discontinuity sequence" (cc): the DVD VM changes video/audio format,
/// stops for a still or jumps somewhere else, the encoder restarts, and the playlist gets
/// an EXT-X-DISCONTINUITY. HLS players already cope with that, which is why this is the
/// transport every client (web, phone, Android TV) can share.
/// </summary>
public sealed class HlsRegistry
{
    private const int WindowSize = 40;      // segments kept in the playlist
    private const int KeepBehind = 40;      // extra segments kept on disk behind the window

    private readonly object _lock = new();
    private readonly string _directory;
    private readonly List<Segment> _segments = [];
    private int _firstIndex;                // media sequence of _segments[0]
    private string? _activePrefix;
    private int _activeCc;
    private int _activeCount;
    private bool _ended;

    public HlsRegistry(string directory)
    {
        _directory = directory;
    }

    /// <summary>The cc the next run will get: one past the last segment that exists.</summary>
    public int NextCc
    {
        get
        {
            lock (_lock)
            {
                return NextCcLocked();
            }
        }
    }

    public bool HasSegments
    {
        get
        {
            lock (_lock)
            {
                ScanLocked();
                return _segments.Count > 0;
            }
        }
    }

    /// <summary>Registers a new run and returns its cc.</summary>
    public int BeginRun(string prefix)
    {
        lock (_lock)
        {
            _activePrefix = prefix;
            _activeCc = NextCcLocked();
            _activeCount = 0;
            return _activeCc;
        }
    }

    /// <summary>Call after the run's ffmpeg has exited; picks up its final segments.</summary>
    public void EndRun()
    {
        lock (_lock)
        {
            ScanLocked();
            _activePrefix = null;
        }
    }

    public void MarkEnded()
    {
        lock (_lock)
        {
            _ended = true;
        }
    }

    public string BuildPlaylist()
    {
        lock (_lock)
        {
            ScanLocked();

            int start = Math.Max(0, _segments.Count - WindowSize);
            double target = 2;
            for (int i = start; i < _segments.Count; i++)
            {
                target = Math.Max(target, Math.Ceiling(_segments[i].Duration));
            }

            var sb = new StringBuilder();
            sb.Append("#EXTM3U\n#EXT-X-VERSION:3\n");
            sb.Append(CultureInfo.InvariantCulture, $"#EXT-X-TARGETDURATION:{(int)target}\n");
            sb.Append(CultureInfo.InvariantCulture, $"#EXT-X-MEDIA-SEQUENCE:{_firstIndex + start}\n");
            if (start < _segments.Count)
            {
                sb.Append(CultureInfo.InvariantCulture, $"#EXT-X-DISCONTINUITY-SEQUENCE:{_segments[start].Cc}\n");
            }

            for (int i = start; i < _segments.Count; i++)
            {
                var s = _segments[i];
                if (i > start && s.Cc != _segments[i - 1].Cc)
                {
                    sb.Append("#EXT-X-DISCONTINUITY\n");
                }

                sb.Append(CultureInfo.InvariantCulture, $"#EXTINF:{s.Duration:0.000},\nseg/{s.File}\n");
            }

            if (_ended && _activePrefix is null)
            {
                sb.Append("#EXT-X-ENDLIST\n");
            }

            return sb.ToString();
        }
    }

    /// <summary>Full path of a segment, or null if the name is not one of ours.</summary>
    public string? ResolveSegment(string file)
    {
        if (file.Length > 64 || file.IndexOfAny(['/', '\\']) >= 0 || !file.EndsWith(".ts", StringComparison.Ordinal))
        {
            return null;
        }

        string full = Path.Combine(_directory, file);
        return File.Exists(full) ? full : null;
    }

    private int NextCcLocked() => _segments.Count == 0 ? 0 : _segments[^1].Cc + 1;

    private void ScanLocked()
    {
        if (_activePrefix is null)
        {
            return;
        }

        string playlist = Path.Combine(_directory, _activePrefix + ".m3u8");
        string[] lines;
        try
        {
            if (!File.Exists(playlist))
            {
                return;
            }

            lines = File.ReadAllLines(playlist);
        }
        catch (IOException)
        {
            return; // ffmpeg is replacing the file; the next scan will see it
        }

        int index = 0;
        double duration = 0;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.StartsWith("#EXTINF:", StringComparison.Ordinal))
            {
                var value = line.AsSpan(8);
                int comma = value.IndexOf(',');
                if (comma >= 0)
                {
                    value = value[..comma];
                }

                double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out duration);
            }
            else if (line.Length > 0 && line[0] != '#')
            {
                if (index >= _activeCount)
                {
                    _segments.Add(new Segment(Path.GetFileName(line), duration, _activeCc));
                    _activeCount++;
                }

                index++;
            }
        }

        Trim();
    }

    private void Trim()
    {
        int excess = _segments.Count - (WindowSize + KeepBehind);
        if (excess <= 0)
        {
            return;
        }

        for (int i = 0; i < excess; i++)
        {
            try
            {
                File.Delete(Path.Combine(_directory, _segments[i].File));
            }
            catch (IOException)
            {
                // Still being served; the session directory is removed on dispose anyway.
            }
        }

        _segments.RemoveRange(0, excess);
        _firstIndex += excess;
    }

    private readonly record struct Segment(string File, double Duration, int Cc);
}
