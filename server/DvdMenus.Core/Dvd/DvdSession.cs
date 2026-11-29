using System.Collections.Concurrent;
using System.Diagnostics;
using DvdMenus.Core.Native;
using DvdMenus.Core.Protocol;
using DvdMenus.Core.Streaming;
using Microsoft.Extensions.Logging;

namespace DvdMenus.Core.Dvd;

/// <summary>
/// One viewer playing one disc. A dedicated pump thread drives the DVD virtual machine:
/// it reads blocks and events from libdvdnav, feeds the video/audio to ffmpeg in real time,
/// applies the viewer's input, and publishes a <see cref="SessionState"/> for clients.
///
/// The stream is cut into "runs" (one ffmpeg process each). A run ends when
///  - the VM moves to another title set or domain (formats may change),
///  - the VM shows a still (ffmpeg must flush so the frame becomes visible), or
///  - the viewer jumps (button press, menu call, chapter skip): the run is killed and the
///    state's flushCc tells clients to skip straight to the new content.
/// </summary>
public sealed class DvdSession : IDisposable
{
    private const int PaceLeadMs = 1500;
    private const int MaxConsecutiveFailures = 4;
    /// <summary>A VOBU timestamp jump larger than this (100 ms in 90 kHz ticks) starts a new continuous run.</summary>
    public const long MaxPtmGap = 9000;

    private static ReadOnlySpan<byte> SequenceHeader => [0x00, 0x00, 0x01, 0xB3];

    private readonly DvdVm _vm;
    private readonly DvdSessionOptions _options;
    private readonly ILogger _log;
    private readonly HlsRegistry _hls;
    private readonly string _directory;
    private readonly Thread _thread;
    private readonly ConcurrentQueue<InputMessage> _inputs = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly object _stateLock = new();
    private readonly byte[] _block = new byte[LibDvdNav.BlockSize];
    private readonly List<byte[]> _pre = [];

    private volatile bool _stop;
    private long _lastAccessTicks = Stopwatch.GetTimestamp();

    // Pump-thread state.
    private FfmpegRun? _run;
    private int _runCounter;
    private bool _runHasSequence;
    private int _runSkipped;
    private int _preNavs;
    private int _lastVobuMs;
    private uint? _lastVobuEndPtm;
    private bool _vobuVideo;              // the VOBU being read has brought video so far
    private bool _vobuAudio;              // ... and audio
    private int _failures;
    private bool _inStill;
    private long _stillDeadlineMs = -1;
    private bool _paused;
    private long _pauseStartMs;
    private bool _ended;
    private string? _error;
    private int _flushCc = -1;
    private int _currentCc;
    private string? _palette;             // the disc's subtitle colours, as ffmpeg wants them
    private int? _subtitleOverride;       // null: what the disc chose; 0: off; n: track id
    private int? _lastDiscSubpicture;     // the disc's own choice when last looked at
    private bool _subtitlesBroken;        // ffmpeg failed with subtitles on; carry on without
    private int? _audioOverride;          // null: what the disc chose; n: track id
    private int? _lastDiscAudio;          // the disc's own choice when last looked at
    private IReadOnlyList<AudioTrack> _audioTracks = [];
    private int _audioShown;
    private long? _ccTimeMs;              // title time where the current (or coming) run starts
    private int _describedTitle = -1;     // title the two fields below describe
    private IReadOnlyList<Chapter> _chapters = [];
    private long? _durationMs;
    private IReadOnlyList<SubtitleTrack> _subtitleTracks = [];
    private int _subtitleShown;
    private int _jumpArmedNavs;           // >0: an input that may jump was applied this many NAV packs ago at most
    private bool _awaitingNextRun = true; // true: published states describe the run that is about to start
    private IReadOnlyList<ButtonRect> _buttons = [];
    private int _highlighted;
    private (int Width, int Height) _resolution = (720, 480);
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    // Published state.
    private SessionState _state = new();
    private string _signature = string.Empty;
    private TaskCompletionSource<bool> _changed = NewSignal();

    public DvdSession(string id, string path, DvdSessionOptions options, ILogger log)
    {
        Id = id;
        _options = options;
        _log = log;
        _directory = Path.Combine(options.WorkDirectory, id);
        Directory.CreateDirectory(_directory);
        _hls = new HlsRegistry(_directory);

        try
        {
            _vm = new DvdVm(path, options.MenuLanguage, options.AudioLanguage);
        }
        catch
        {
            TryDeleteDirectory();
            throw;
        }

        _thread = new Thread(Pump) { IsBackground = true, Name = "dvdmenus-" + id[..8] };
        _thread.Start();
    }

    public string Id { get; }

    public TimeSpan IdleTime => Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastAccessTicks));

    public SessionState State
    {
        get
        {
            lock (_stateLock)
            {
                return _state;
            }
        }
    }

    public void Touch() => Interlocked.Exchange(ref _lastAccessTicks, Stopwatch.GetTimestamp());

    public void Enqueue(InputMessage input)
    {
        Touch();
        _inputs.Enqueue(input);
        _wake.Set();
    }

    /// <summary>Long-poll: completes when the state is newer than <paramref name="since"/> or the wait runs out.</summary>
    public async Task<SessionState> WaitForStateAsync(long since, int waitMs, CancellationToken cancellationToken)
    {
        Touch();
        Task signal;
        lock (_stateLock)
        {
            if (_state.Seq > since || waitMs <= 0)
            {
                return _state;
            }

            signal = _changed.Task;
        }

        try
        {
            await signal.WaitAsync(TimeSpan.FromMilliseconds(waitMs), cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // fall through and return whatever is current
        }

        Touch();
        return State;
    }

    /// <summary>The live playlist. Waits briefly for the very first segment.</summary>
    public async Task<string> GetPlaylistAsync(CancellationToken cancellationToken)
    {
        Touch();
        for (int i = 0; i < 50 && !_hls.HasSegments && !_stop && !_ended; i++)
        {
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }

        return _hls.BuildPlaylist();
    }

    public string? ResolveSegment(string file)
    {
        Touch();
        return _hls.ResolveSegment(file);
    }

    public void Dispose()
    {
        if (_stop)
        {
            return;
        }

        _stop = true;
        _wake.Set();
        if (_thread.IsAlive && Thread.CurrentThread != _thread)
        {
            _thread.Join(TimeSpan.FromSeconds(15));
        }

        _run?.Dispose();
        _vm.Dispose();
        _wake.Dispose();
        TryDeleteDirectory();
    }

    // ---------------------------------------------------------------- pump

    private void Pump()
    {
        try
        {
            while (!_stop && !_ended)
            {
                ProcessInputs();

                if (_paused)
                {
                    _wake.WaitOne(250);
                    continue;
                }

                if (!_vm.NextBlock(_block, out int evt, out int len))
                {
                    throw new InvalidOperationException("libdvdnav: " + _vm.LastError);
                }

                if (evt != LibDvdNav.EventStillFrame)
                {
                    _inStill = false;
                }

                if (evt != LibDvdNav.EventBlockOk && evt != LibDvdNav.EventStillFrame && _log.IsEnabled(LogLevel.Trace))
                {
                    _log.LogTrace("DVD session {Id}: event {Event} armed={Armed}", Id, evt, _jumpArmedNavs);
                }

                switch (evt)
                {
                    case LibDvdNav.EventBlockOk:
                        OnBlock(len);
                        break;
                    case LibDvdNav.EventNavPacket:
                        OnNavPacket(len);
                        break;
                    case LibDvdNav.EventStillFrame:
                        OnStill(BitConverter.ToInt32(_block, 0));
                        break;
                    case LibDvdNav.EventWait:
                        _vm.WaitSkip();
                        break;
                    case LibDvdNav.EventHopChannel:
                        _jumpArmedNavs = 0;
                        FlushForJump();
                        break;
                    case LibDvdNav.EventVtsChange:
                        if (ConsumeJump())
                        {
                            FlushForJump();
                        }
                        else
                        {
                            EndRun(kill: false, stillOnly: false);
                            _awaitingNextRun = true;
                            _ccTimeMs = null;
                        }

                        _resolution = _vm.VideoResolution();
                        _buttons = [];
                        Publish();
                        break;
                    case LibDvdNav.EventCellChange:
                        if (ConsumeJump())
                        {
                            FlushForJump();
                        }

                        ResolveSubtitle();
                        ResolveAudio();

                        Publish();
                        break;
                    case LibDvdNav.EventHighlight:
                        _highlighted = _vm.CurrentButton;
                        Publish();
                        break;
                    case LibDvdNav.EventAudioStreamChange:
                        OnAudioChange();
                        break;
                    case LibDvdNav.EventSpuStreamChange:
                        OnSubtitleSelectionChanged(byViewer: false);
                        break;
                    case LibDvdNav.EventSpuClutChange:
                        OnPaletteChange();
                        break;
                    case LibDvdNav.EventStop:
                        EndRun(kill: false, stillOnly: false);
                        _ended = true;
                        break;
                    default:
                        break; // NOP
                }
            }
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "DVD session {Id} failed", Id);
            _error = ex.Message;
            _ended = true;
        }
        finally
        {
            try
            {
                _run?.Kill();
                _hls.EndRun();
            }
            catch (Exception ex)
            {
                _log.LogDebug(ex, "Cleanup of DVD session {Id}", Id);
            }

            _hls.MarkEnded();
            if (!_stop)
            {
                Publish();
            }
        }
    }

    private void OnBlock(int len)
    {
        var (kind, key) = PsBlock.Classify(_block.AsSpan(0, len));
        if (kind != PsBlockKind.Video && kind != PsBlockKind.Audio && kind != PsBlockKind.Subpicture)
        {
            return;
        }

        _vobuVideo |= kind == PsBlockKind.Video;
        _vobuAudio |= kind == PsBlockKind.Audio;

        if (_run is { VideoEnded: true })
        {
            if (kind == PsBlockKind.Subpicture)
            {
                return; // nothing to draw it on until the video comes back
            }

            if (kind == PsBlockKind.Video)
            {
                // The held picture is over: this run's video input is closed, so start another.
                EndRun(kill: false, stillOnly: false);
                _awaitingNextRun = true;
            }
        }

        if (_run is null)
        {
            _pre.Add(_block.AsSpan(0, len).ToArray());
            return;
        }

        // One audio track and at most one subtitle stream go to ffmpeg; the rest is dropped.
        if ((kind == PsBlockKind.Audio && key != _run.AudioKey) ||
            (kind == PsBlockKind.Subpicture && key != _run.SubtitleKey))
        {
            return;
        }

        if (!Feed(_block, len, kind))
        {
            OnRunFailed();
        }
    }

    /// <summary>
    /// Writes a pack to the current run, but drops everything before the run's first MPEG-2
    /// sequence header: ffmpeg cannot decode that video, and some discs (cells entered
    /// mid-GOP, clips authored with late headers) hold megabytes of it, more than ffmpeg
    /// probes before giving up on finding the video stream at all.
    /// </summary>
    private bool Feed(byte[] block, int len, PsBlockKind kind)
    {
        if (!_runHasSequence)
        {
            if (kind != PsBlockKind.Video || block.AsSpan(0, len).IndexOf(SequenceHeader) < 0)
            {
                _runSkipped++;
                return true;
            }

            _runHasSequence = true;
            if (_runSkipped > 0)
            {
                _log.LogDebug("DVD session {Id}: skipped {Count} packs before the first sequence header", Id, _runSkipped);
            }
        }

        return _run!.Write(block, len);
    }

    private void OnNavPacket(int len)
    {
        // A VOBU that brought audio but no video: the disc shows a picture and plays on (a menu
        // over music, a slideshow). The run holds its last frame from here; see RunSettings.SplitVideo.
        if (_run is { HasVideo: true, VideoEnded: false } run && run.Settings.SplitVideo && _vobuAudio && !_vobuVideo)
        {
            _log.LogDebug("DVD session {Id}: video stopped, audio goes on; holding the picture", Id);
            run.EndVideo();
        }

        _vobuVideo = false;
        _vobuAudio = false;

        var nav = NavPacket.TryParse(_block.AsSpan(0, len));
        if (nav is not null)
        {
            // Within a run ffmpeg needs timestamps that carry on. Playback that moves to another
            // stretch of the same title set (a different title, a non-seamless cell) without a VTS
            // change restarts them, often earlier, and ffmpeg then holds its output until they
            // catch up: seconds of frozen picture. Start a new run there instead.
            if (_run is not null && _lastVobuEndPtm is uint lastEnd && Math.Abs((long)nav.VobuStartPtm - lastEnd) > MaxPtmGap)
            {
                _log.LogDebug("DVD session {Id}: timestamps jump {From} -> {To}; new run", Id, lastEnd, nav.VobuStartPtm);
                EndRun(kill: false, stillOnly: false);
                _awaitingNextRun = true;
            }

            _lastVobuEndPtm = nav.VobuEndPtm;

            if (nav.HighlightStatus == 0)
            {
                _buttons = [];
            }
            else if (nav.HighlightStatus == 1 || _buttons.Count == 0)
            {
                _buttons = ToRects(nav.Buttons);
            }
        }

        _highlighted = _buttons.Count == 0 ? 0 : _vm.CurrentButton;
        if (_jumpArmedNavs > 0)
        {
            _jumpArmedNavs--; // playback simply carried on: the input did not jump after all
        }

        if (_run is null)
        {
            // Buffer one whole VOBU before starting ffmpeg, so we know which audio it has.
            if (_preNavs == 0)
            {
                _ccTimeMs = _vm.CurrentTimeMs; // the first frame of the coming run
            }

            _preNavs++;
            if (_preNavs >= 2)
            {
                StartRun(stillOnly: false);
            }
        }
        else
        {
            _run.ContentMs += _lastVobuMs;
        }

        _lastVobuMs = nav?.DurationMs ?? 500;
        Publish();

        if (_run is not null)
        {
            Pace(_run);
        }
    }

    private void OnStill(int lengthSeconds)
    {
        if (!_inStill)
        {
            _inStill = true;
            _stillDeadlineMs = lengthSeconds is > 0 and < 0xFF
                ? _clock.ElapsedMilliseconds + (lengthSeconds * 1000L)
                : -1;

            EndRun(kill: false, stillOnly: true); // flush, so the still frame reaches the player
            _highlighted = _buttons.Count == 0 ? 0 : _vm.CurrentButton;
            Publish();
        }

        if (_stillDeadlineMs >= 0 && _clock.ElapsedMilliseconds >= _stillDeadlineMs)
        {
            _inStill = false;
            _vm.StillSkip();
            return;
        }

        _wake.WaitOne(100);
    }

    /// <summary>
    /// The viewer went somewhere else: what is queued is stale. Drop it and tell clients to
    /// jump to the next discontinuity as soon as they have it.
    /// </summary>
    private void FlushForJump()
    {
        EndRun(kill: true, stillOnly: false);
        _awaitingNextRun = true;
        _ccTimeMs = null;
        _flushCc = _hls.NextCc;
        _buttons = [];
        _highlighted = 0;
        Publish();
    }

    /// <summary>
    /// True once after an input that can move the VM (see <see cref="Apply"/>). libdvdnav
    /// reports some of those jumps as HOP_CHANNEL but others only as a cell or title-set
    /// change, so the first such change after the input counts as the viewer's jump.
    /// </summary>
    private bool ConsumeJump()
    {
        if (_jumpArmedNavs <= 0)
        {
            return false;
        }

        _jumpArmedNavs = 0;
        return true;
    }

    private void OnAudioChange() => OnAudioSelectionChanged(byViewer: false);

    /// <summary>
    /// Works out which physical audio stream (0-7) should be heard right now and refreshes the
    /// published track list. Same rules as subtitles: the disc decides, unless the viewer
    /// picked a track directly and has not used the disc's own audio menu since.
    /// </summary>
    private int ResolveAudio()
    {
        _audioTracks = [];
        int active = _vm.ActiveAudioStream;
        if (_vm.Domain != DvdDomain.Title)
        {
            return active;
        }

        var tracks = new List<AudioTrack>();
        var physicalOfTrack = new Dictionary<int, int>();
        for (int logical = 0; logical < 8; logical++)
        {
            int p = _vm.AudioPhysical(logical);
            if (p >= 0)
            {
                tracks.Add(new AudioTrack
                {
                    Id = logical + 1,
                    Lang = _vm.AudioLanguage(logical),
                    Format = _vm.AudioFormat(logical),
                    Channels = _vm.AudioChannels(logical)
                });
                physicalOfTrack[logical + 1] = p;
            }
        }

        _audioTracks = tracks;

        if (_lastDiscAudio is int last && last != active)
        {
            _audioOverride = null; // the viewer used the disc's audio menu: the disc wins again
        }

        _lastDiscAudio = active;

        int wanted = active;
        if (_audioOverride is int pick)
        {
            if (physicalOfTrack.TryGetValue(pick, out int p))
            {
                wanted = p;
            }
            else
            {
                _audioOverride = null; // this title has no such track
            }
        }

        // What is actually being encoded wins for display; before a run starts, what is wanted.
        int heard = _run?.AudioKey is int key ? key & 0x07 : wanted;
        _audioShown = physicalOfTrack.FirstOrDefault(kv => kv.Value == heard).Key;
        return wanted;
    }

    private void OnAudioSelectionChanged(bool byViewer)
    {
        int wanted = ResolveAudio();
        if (_run?.AudioKey is int key && wanted >= 0 && (key & 0x07) != wanted)
        {
            if (byViewer)
            {
                FlushForJump();
            }
            else
            {
                EndRun(kill: false, stillOnly: false);
            }

            ResolveAudio();
        }

        Publish();
    }

    /// <summary>Chapter times and length of the title being played; looked up once per title.</summary>
    private void DescribeCurrentTitle(int title)
    {
        if (title == _describedTitle)
        {
            return;
        }

        _describedTitle = title;
        _chapters = [];
        _durationMs = null;
        if (title <= 0 || _vm.DescribeTitle(title) is not { } info)
        {
            return;
        }

        _durationMs = info.DurationMs;
        _chapters = info.ChapterStartsMs.Select((start, i) => new Chapter { Number = i + 1, StartMs = start }).ToList();
    }

    private void StartRun(bool stillOnly)
    {
        int? audioKey = ChooseAudio();
        var (subtitleKey, forcedOnly) = ResolveSubtitle();

        // ffmpeg must see the subtitle stream at the very start (see SubpicturePrimer).
        byte[]? primer = null;
        if (subtitleKey is int wanted)
        {
            foreach (var block in _pre)
            {
                if (PsBlock.Classify(block).Kind == PsBlockKind.Video && (primer = SubpicturePrimer.Build(block, wanted)) is not null)
                {
                    break;
                }
            }

            if (primer is null)
            {
                subtitleKey = null;
            }
        }

        var settings = new RunSettings
        {
            AudioKey = audioKey,
            SubtitleKey = subtitleKey,
            ForcedSubtitlesOnly = forcedOnly,
            Palette = _palette,
            StillOnly = stillOnly
        };

        string prefix = $"r{_runCounter++:D4}";
        int cc = _hls.BeginRun(prefix);

        try
        {
            _run = FfmpegRun.Start(_options.FfmpegPath, _directory, prefix, cc, settings, _log);
        }
        catch (Exception ex)
        {
            _hls.EndRun();
            throw new InvalidOperationException($"Could not start ffmpeg ('{_options.FfmpegPath}'): {ex.Message}", ex);
        }

        _currentCc = cc;
        _awaitingNextRun = false;
        _runHasSequence = false;
        _runSkipped = 0;
        ResolveAudio(); // now that the run exists, "audio" in the state reflects what it carries
        _log.LogDebug(
            "DVD session {Id}: run {Prefix} cc={Cc} audio={Audio} subtitle={Subtitle} forcedOnly={Forced} still={Still}",
            Id, prefix, cc, audioKey, subtitleKey, forcedOnly, stillOnly);

        if (primer is not null)
        {
            _run.Write(primer, primer.Length);
        }

        foreach (var block in _pre)
        {
            var (kind, key) = PsBlock.Classify(block);
            if ((kind == PsBlockKind.Audio && key != audioKey) || (kind == PsBlockKind.Subpicture && key != subtitleKey))
            {
                continue;
            }

            if (!Feed(block, block.Length, kind))
            {
                break;
            }
        }

        _pre.Clear();
        _preNavs = 0;
    }

    /// <summary>Ends the current run, or turns buffered-but-unstarted data into one.</summary>
    private void EndRun(bool kill, bool stillOnly)
    {
        if (_run is null && _pre.Count > 0 && !kill)
        {
            StartRun(stillOnly);
        }

        _pre.Clear();
        _preNavs = 0;
        _lastVobuMs = 0;
        if (kill)
        {
            _ccTimeMs = null; // the next stretch starts somewhere else
        }

        if (_run is null)
        {
            return;
        }

        bool failed = _run.Failed;
        if (kill)
        {
            _run.Kill();
        }
        else
        {
            _run.Finish();
        }

        NoteSubtitleFailure(_run, failed || _run.ExitedWithError);

        _run.Dispose();
        _run = null;
        _hls.EndRun();
        _failures = failed ? _failures + 1 : 0;
    }

    private void OnRunFailed()
    {
        _failures++;
        if (_run is not null)
        {
            NoteSubtitleFailure(_run, failed: true);
        }

        _run?.Dispose();
        _run = null;
        _hls.EndRun();
        if (_failures >= MaxConsecutiveFailures)
        {
            throw new InvalidOperationException("ffmpeg keeps failing on this disc; see the server log.");
        }
    }

    /// <summary>Subtitles must never cost the viewer the picture: if a run with them fails, stop using them.</summary>
    private void NoteSubtitleFailure(FfmpegRun run, bool failed)
    {
        if (failed && run.SubtitleKey is not null && !_subtitlesBroken)
        {
            _subtitlesBroken = true;
            _log.LogWarning("DVD session {Id}: ffmpeg failed with subtitles on; continuing without subtitles", Id);
        }
    }

    /// <summary>
    /// Works out which subpicture stream belongs in the picture right now, and refreshes the
    /// track list and "shown" id that are published to clients.
    /// Menus always follow the disc: their subpictures are part of the menu's artwork.
    /// In a title the disc's own choice applies unless the viewer picked something directly.
    /// </summary>
    private (int? Key, bool ForcedOnly) ResolveSubtitle()
    {
        _subtitleShown = 0;
        _subtitleTracks = [];
        if (_subtitlesBroken)
        {
            return (null, false);
        }

        var active = _vm.ActiveSubpicture;
        if (_vm.Domain != DvdDomain.Title)
        {
            return active is null ? (null, false) : (0x20 + active.Value.Physical, false);
        }

        var tracks = new List<SubtitleTrack>();
        var physicalOfTrack = new Dictionary<int, int>();
        for (int logical = 0; logical < 32; logical++)
        {
            int p = _vm.SubpicturePhysical(logical);
            if (p >= 0)
            {
                tracks.Add(new SubtitleTrack { Id = logical + 1, Lang = _vm.SubpictureLanguage(logical) });
                physicalOfTrack[logical + 1] = p;
            }
        }

        _subtitleTracks = tracks;
        if (tracks.Count == 0)
        {
            return (null, false);
        }

        // If the disc's own choice moved (the viewer used the disc's subtitle menu), it wins
        // over an earlier direct pick.
        int disc = active is null ? -1 : active.Value.Physical | (active.Value.ForcedOnly ? 0x80 : 0);
        if (_lastDiscSubpicture is int last && last != disc)
        {
            _subtitleOverride = null;
        }

        _lastDiscSubpicture = disc;

        int? physical = active?.Physical;
        bool forcedOnly = active?.ForcedOnly ?? true;
        if (_subtitleOverride is int pick)
        {
            if (pick == 0)
            {
                forcedOnly = true;
            }
            else if (physicalOfTrack.TryGetValue(pick, out int p))
            {
                physical = p;
                forcedOnly = false;
            }
            else
            {
                _subtitleOverride = null; // this title has no such track
            }
        }

        if (physical is null)
        {
            return (null, false);
        }

        if (!forcedOnly)
        {
            _subtitleShown = physicalOfTrack.FirstOrDefault(kv => kv.Value == physical).Key;
        }

        return (0x20 + physical.Value, forcedOnly);
    }

    private void OnSubtitleSelectionChanged(bool byViewer)
    {
        var (key, forcedOnly) = ResolveSubtitle();
        if (_run is not null && (_run.SubtitleKey != key || _run.Settings.ForcedSubtitlesOnly != forcedOnly))
        {
            // The picture has to be re-encoded with the new choice. If the viewer asked, do
            // it now and skip what is buffered; if the disc did, let the current run play out.
            if (byViewer)
            {
                FlushForJump();
            }
            else
            {
                EndRun(kill: false, stillOnly: false);
            }
        }

        Publish();
    }

    /// <summary>The disc announced the 16 colours its subpictures use from here on.</summary>
    private void OnPaletteChange()
    {
        var parts = new string[16];
        for (int i = 0; i < 16; i++)
        {
            uint v = BitConverter.ToUInt32(_block, i * 4); // 0x00 Y Cr Cb
            double y = ((v >> 16) & 0xFF) - 16;
            double cr = ((v >> 8) & 0xFF) - 128;
            double cb = (v & 0xFF) - 128;
            int r = (int)Math.Clamp(Math.Round((1.164 * y) + (1.596 * cr)), 0, 255);
            int g = (int)Math.Clamp(Math.Round((1.164 * y) - (0.813 * cr) - (0.391 * cb)), 0, 255);
            int b = (int)Math.Clamp(Math.Round((1.164 * y) + (2.018 * cb)), 0, 255);
            parts[i] = $"{r:x2}{g:x2}{b:x2}";
        }

        string palette = string.Join(',', parts);
        if (palette == _palette)
        {
            return;
        }

        _palette = palette;
        if (_run?.SubtitleKey is not null)
        {
            EndRun(kill: false, stillOnly: false); // the next run picks up the new colours
        }
    }

    private int? ChooseAudio()
    {
        var present = new SortedSet<int>();
        foreach (var block in _pre)
        {
            var (kind, key) = PsBlock.Classify(block);
            if (kind == PsBlockKind.Audio)
            {
                present.Add(key);
            }
        }

        if (present.Count == 0)
        {
            return null;
        }

        int wanted = ResolveAudio();
        foreach (int key in present)
        {
            if (wanted >= 0 && (key & 0x07) == wanted)
            {
                return key;
            }
        }

        return present.Min;
    }

    /// <summary>Holds the pump back so ffmpeg gets data in real time, a little ahead.</summary>
    private void Pace(FfmpegRun run)
    {
        while (!_stop)
        {
            long ahead = run.ContentMs - PaceLeadMs - run.ElapsedMs;
            if (ahead <= 0)
            {
                return;
            }

            if (_wake.WaitOne((int)Math.Min(ahead, 250)) && ProcessInputs())
            {
                return; // the VM may have jumped; go and find out
            }
        }
    }

    // --------------------------------------------------------------- input

    private bool ProcessInputs()
    {
        bool any = false;
        while (_inputs.TryDequeue(out var input))
        {
            any = true;
            try
            {
                Apply(input);
            }
            catch (Exception ex)
            {
                _log.LogDebug(ex, "DVD session {Id}: input {Action} failed", Id, input.Action);
            }
        }

        if (any)
        {
            _highlighted = _buttons.Count == 0 ? 0 : _vm.CurrentButton;
            Publish();
        }

        return any;
    }

    private void Apply(InputMessage input)
    {
        string action = input.Action.ToLowerInvariant();
        bool mayJump = action is "ok" or "menu" or "back" or "next" or "prev" or "seek" or "skip" or "chapter"
            || (action is "button" && (input.Activate ?? true))
            || (action is "pointer" && (input.Activate ?? false));
        if (mayJump)
        {
            _jumpArmedNavs = 2;
        }

        _log.LogTrace("DVD session {Id}: input {Action}", Id, action);

        switch (action)
        {
            case "up": _vm.Up(); break;
            case "down": _vm.Down(); break;
            case "left": _vm.Left(); break;
            case "right": _vm.Right(); break;
            case "ok": _vm.Activate(); break;
            case "button":
                if (input.Button is int b && b > 0)
                {
                    _vm.SelectButton(b, input.Activate ?? true);
                }

                break;
            case "pointer":
                if (input.X is double x && input.Y is double y)
                {
                    _vm.Pointer(
                        (int)(Math.Clamp(x, 0, 1) * _resolution.Width),
                        (int)(Math.Clamp(y, 0, 1) * _resolution.Height),
                        input.Activate ?? false);
                }

                break;
            case "menu":
                int menu = input.Menu?.ToLowerInvariant() switch
                {
                    "title" => LibDvdNav.MenuTitle,
                    "audio" => LibDvdNav.MenuAudio,
                    "subpicture" => LibDvdNav.MenuSubpicture,
                    "angle" => LibDvdNav.MenuAngle,
                    "chapter" => LibDvdNav.MenuPart,
                    _ => LibDvdNav.MenuRoot
                };

                // Plenty of discs have no root menu in the title set; a player's Menu key then
                // lands on the disc's top menu, so do the same.
                if (!_vm.MenuCall(menu) && menu == LibDvdNav.MenuRoot)
                {
                    _vm.MenuCall(LibDvdNav.MenuTitle);
                }

                break;
            case "back": _vm.GoUp(); break;
            case "next": _vm.NextChapter(); break;
            case "prev": _vm.PreviousChapter(); break;
            case "seek":
                if (input.TimeMs is long ms)
                {
                    _vm.SeekTime(ms);
                }
                else if (input.Fraction is double f)
                {
                    _vm.SeekFraction(f);
                }

                break;
            case "chapter":
                if (input.Number is int number && number > 0)
                {
                    _vm.PlayChapter(_vm.TitleInfo().Title, number);
                }

                break;
            case "audio":
                if (input.Stream is int audio)
                {
                    _audioOverride = audio <= 0 ? null : audio;
                    OnAudioSelectionChanged(byViewer: true);
                }

                break;
            case "subtitle":
                if (input.Stream is int stream)
                {
                    _subtitleOverride = stream < 0 ? null : stream;
                    OnSubtitleSelectionChanged(byViewer: true);
                }

                break;
            case "skip":
                if (_inStill)
                {
                    _inStill = false;
                    _vm.StillSkip();
                }

                break;
            case "pause":
                if (!_paused)
                {
                    _paused = true;
                    _pauseStartMs = _clock.ElapsedMilliseconds;
                }

                break;
            case "play":
                if (_paused)
                {
                    _paused = false;
                    if (_run is not null)
                    {
                        _run.PausedMs += _clock.ElapsedMilliseconds - _pauseStartMs;
                    }
                }

                break;
            default:
                _log.LogDebug("DVD session {Id}: unknown input '{Action}'", Id, input.Action);
                break;
        }
    }

    // --------------------------------------------------------------- state

    private IReadOnlyList<ButtonRect> ToRects(IReadOnlyList<NavButton> buttons)
    {
        double w = _resolution.Width;
        double h = _resolution.Height;
        var rects = new List<ButtonRect>(buttons.Count);
        foreach (var b in buttons)
        {
            if (b.XEnd <= b.XStart || b.YEnd <= b.YStart)
            {
                continue;
            }

            rects.Add(new ButtonRect
            {
                Id = b.Number,
                X = Math.Round(b.XStart / w, 4),
                Y = Math.Round(b.YStart / h, 4),
                W = Math.Round((b.XEnd - b.XStart) / w, 4),
                H = Math.Round((b.YEnd - b.YStart) / h, 4),
                Auto = b.AutoAction
            });
        }

        return rects;
    }

    private void Publish()
    {
        var domain = _ended ? "stopped" : _vm.Domain switch
        {
            DvdDomain.Menu => "menu",
            DvdDomain.Title => "title",
            _ => "firstplay"
        };

        var (title, chapter) = _vm.TitleInfo();
        double? position = null;
        bool inTitle = domain == "title";
        if (inTitle)
        {
            var (pos, len) = _vm.Position();
            position = len > 0 ? Math.Round((double)pos / len, 4) : null;
            DescribeCurrentTitle(title);
        }

        // A still keeps showing the run that just ended; after a jump or a title-set change the
        // state describes content that has not been encoded yet.
        int cc = _awaitingNextRun ? _hls.NextCc : _currentCc;
        string buttonSig = string.Join(';', _buttons.Select(b => $"{b.Id}:{b.X}:{b.Y}:{b.W}:{b.H}"));
        string subtitleSig = string.Join(',', _subtitleTracks.Select(t => $"{t.Id}{t.Lang}"));
        string audioSig = string.Join(',', _audioTracks.Select(t => $"{t.Id}{t.Lang}"));
        string signature = $"{cc}|{_flushCc}|{domain}|{_inStill}|{_paused}|{title}|{chapter}|{_highlighted}|{_ended}|{_error}|{buttonSig}"
            + $"|{_subtitleShown}|{subtitleSig}|{_audioShown}|{audioSig}|{(inTitle ? _describedTitle : 0)}|{(inTitle ? _ccTimeMs : null)}";

        lock (_stateLock)
        {
            bool changed = signature != _signature;
            _signature = signature;
            _state = new SessionState
            {
                Seq = changed ? _state.Seq + 1 : _state.Seq,
                Cc = cc,
                FlushCc = _flushCc,
                Domain = domain,
                Still = _inStill,
                Paused = _paused,
                Title = title,
                Chapter = chapter,
                Buttons = _buttons,
                Highlighted = _highlighted,
                Subtitles = inTitle ? _subtitleTracks : [],
                Subtitle = inTitle ? _subtitleShown : 0,
                AudioTracks = inTitle ? _audioTracks : [],
                Audio = inTitle ? _audioShown : 0,
                Chapters = inTitle ? _chapters : [],
                DurationMs = inTitle ? _durationMs : null,
                CcTimeMs = inTitle ? _ccTimeMs : null,
                TimeMs = _vm.CurrentTimeMs,
                Position = position,
                Ended = _ended,
                Error = _error
            };

            if (changed)
            {
                var old = _changed;
                _changed = NewSignal();
                old.TrySetResult(true);
            }
        }
    }

    private static TaskCompletionSource<bool> NewSignal()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void TryDeleteDirectory()
    {
        try
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }
        catch (IOException)
        {
            // A client is still reading a segment; the manager's work directory sweep gets it later.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
