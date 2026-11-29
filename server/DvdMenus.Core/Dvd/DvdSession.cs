using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using DvdMenus.Core.Disc;
using DvdMenus.Core.Disc.Ifo;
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
///
/// A converted folder (dvdmenus/index.json) is played through a <see cref="VirtualDisc"/>. When
/// the VM enters a title that has a compressed file, the session hands the file to the client
/// (<see cref="SessionState.Media"/>), stops encoding and holds the pump; the
/// <see cref="ConvertedTitleFollower"/> then keeps the VM at the client's position, and when the
/// VM leaves the title (usually through its post-commands, after the client reports the end) live
/// encoding resumes.
/// </summary>
public sealed class DvdSession : IDisposable
{
    private const int PaceLeadMs = 1500;
    private const int MaxConsecutiveFailures = 4;
    /// <summary>A VOBU timestamp jump larger than this (100 ms in 90 kHz ticks) starts a new continuous run.</summary>
    public const long MaxPtmGap = 9000;

    private static ReadOnlySpan<byte> SequenceHeader => [0x00, 0x00, 0x01, 0xB3];

    private const int MaxEvents = 400;

    private readonly DvdVm _vm;
    private readonly VirtualDisc? _disc;
    private readonly ConvertedTitleFollower? _follower;
    private readonly ConcurrentQueue<string> _events = new();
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

    // Converted discs (pump thread, except where noted).
    private int _vts;                     // title set the VM is in (from VTS_CHANGE)
    private int _cell;                    // cell the VM is in (from CELL_CHANGE)
    private uint _lastPtm;                // VOBU start PTM of the last NAV pack
    private long _lastSector = -1;        // sector of the last NAV pack
    private (ConvertedTitle Title, int Pgc)? _pendingMedia; // entered a chain with a file; hand it over at the next NAV pack
    private volatile FileHls? _media;     // read by request threads
    private MediaHandoff? _handoff;
    private int _mediaGeneration;
    private int _mediaAudio;              // 1-based track of the file being streamed
    private int _mediaSubtitle;           // 1-based track drawn in, 0 none
    private string _mediaCodec = string.Empty;
    private IReadOnlyList<string> _mediaAudioCodecs = [];
    private long _positionAtMs = -1;      // _clock time of the last position report
    private long _lastInputMs = -1;       // _clock time of the last input that may move the VM
    private long _endedAtMs = -1;         // _clock time of the "ended" input
    private DebugSnapshot _debug = new();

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
            if (ConvertedDisc.IsConvertedFolder(path))
            {
                _disc = new VirtualDisc(path);
                _vm = DvdVm.OpenStream(_disc, options.MenuLanguage, options.AudioLanguage);
                _follower = new ConvertedTitleFollower(_disc.Index, path);
                Note("opened converted folder " + path);
            }
            else
            {
                _vm = new DvdVm(path, options.MenuLanguage, options.AudioLanguage);
            }
        }
        catch (Exception ex)
        {
            _disc?.Dispose();
            TryDeleteDirectory();
            if (ex is InvalidDataException)
            {
                throw new InvalidOperationException(ex.Message, ex);
            }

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

    /// <summary>True when the session plays a converted folder.</summary>
    public bool IsConverted => _follower is not null;

    /// <summary>
    /// The playlist of the compressed title being played (<see cref="SessionState.Media"/>), or
    /// null when none is. <paramref name="generation"/> asks for a particular stream; null means
    /// the current one.
    /// </summary>
    public async Task<string?> GetMediaPlaylistAsync(int? generation, CancellationToken cancellationToken)
    {
        Touch();
        var media = _media;
        if (media is null || (generation is int g && g != media.Generation))
        {
            return null;
        }

        return await media.GetPlaylistAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Full path of a segment (or init segment) of the current compressed stream, or null.</summary>
    public string? ResolveMediaFile(string file)
    {
        Touch();
        return _media?.ResolveFile(file);
    }

    /// <summary>What the VM and the follower are doing, for a debug view. Refreshed with every state.</summary>
    public DebugSnapshot Debug
    {
        get
        {
            lock (_stateLock)
            {
                return _debug with { Events = [.. _events] };
            }
        }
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
        _media?.Dispose();
        _vm.Dispose();
        _disc?.Dispose();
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

                if (_paused && !Following)
                {
                    _wake.WaitOne(250);
                    continue;
                }

                if (Following && !FollowStep())
                {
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
                        if (Following)
                        {
                            _vm.StillSkip(); // the file has the picture; the VM only has to get past it
                            break;
                        }

                        OnStill(BitConverter.ToInt32(_block, 0));
                        break;
                    case LibDvdNav.EventWait:
                        _vm.WaitSkip();
                        break;
                    case LibDvdNav.EventHopChannel:
                        if (Following)
                        {
                            break; // our own seek; a jump elsewhere shows as a cell or title set change
                        }

                        _jumpArmedNavs = 0;
                        FlushForJump();
                        break;
                    case LibDvdNav.EventVtsChange:
                        _vts = BitConverter.ToInt32(_block, 8); // dvdnav_vts_change_event_t.new_vtsN
                        _pendingMedia = null;
                        if (Following)
                        {
                            LeaveMedia("title set change");
                        }

                        Note($"VTS change to {_vts} ({_vm.Domain})");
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
                        _cell = BitConverter.ToInt32(_block, 0); // dvdnav_cell_change_event_t.cellN
                        if (Following && !InFollowedChain())
                        {
                            LeaveMedia("left the title's program chain");
                        }

                        if (Following)
                        {
                            Publish();
                            break;
                        }

                        if (ConsumeJump())
                        {
                            FlushForJump();
                        }

                        ResolveSubtitle();
                        ResolveAudio();
                        CheckForMedia();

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
                        if (Following)
                        {
                            LeaveMedia("disc stopped");
                        }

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
                _media?.Dispose();
                _media = null;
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
        if (Following)
        {
            return; // padding on a converted disc: the client plays the file
        }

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
        if (_follower is not null)
        {
            var parsed = NavPacket.TryParse(_block.AsSpan(0, len));
            if (parsed is not null)
            {
                _lastSector = parsed.Sector;
                _lastPtm = parsed.VobuStartPtm;
            }

            if (_pendingMedia is { } pending && parsed is not null)
            {
                _pendingMedia = null;
                EnterMedia(pending.Title, pending.Pgc, parsed.Sector);
            }

            if (Following)
            {
                if (parsed is not null)
                {
                    _follower.OnNav(parsed.Sector);
                }

                Publish();
                return;
            }
        }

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
        bool mayJump = action is "ok" or "menu" or "back" or "next" or "prev" or "seek" or "skip" or "chapter" or "title"
            || (action is "button" && (input.Activate ?? true))
            || (action is "pointer" && (input.Activate ?? false));
        if (Following && ApplyToMedia(action, input))
        {
            return;
        }

        if (action is "position" or "ended")
        {
            return; // no compressed file is playing (any more): nothing to follow
        }

        if (mayJump)
        {
            _jumpArmedNavs = 2;
            _lastInputMs = _clock.ElapsedMilliseconds;
        }

        if (_follower is not null)
        {
            Note("input " + action);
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
            case "title":
                if (input.Number is int titleNumber && titleNumber > 0)
                {
                    // libdvdnav keeps a still it is holding across dvdnav_part_play: leave it first.
                    _inStill = false;
                    _vm.StillSkip();
                    _vm.PlayChapter(titleNumber, 1);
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

    // ------------------------------------------------------- converted titles

    private bool Following => _follower is { Active: true };

    /// <summary>
    /// One step of following the client while a compressed file plays. Returns true when the
    /// pump should read the next block, false when it held or seeked instead.
    /// </summary>
    private bool FollowStep()
    {
        var step = _follower!.NextStep();
        switch (step.Action)
        {
            case FollowAction.Read:
                return true;
            case FollowAction.Seek:
                bool ok = _vm.SeekPgcSector(step.PgcOffset);
                Note($"seek VM to PGC sector {step.PgcOffset} (file {_follower.TargetMs} ms): {(ok ? "ok" : "failed: " + _vm.LastError)}");
                if (!ok)
                {
                    return true; // read on instead
                }

                return false;
            default:
                Publish();
                _wake.WaitOne(250);
                return false;
        }
    }

    /// <summary>Still in the program chain whose file is playing.</summary>
    private bool InFollowedChain()
    {
        if (_vm.Domain != DvdDomain.Title || _vts != _follower!.Vts)
        {
            return false;
        }

        return _vm.CurrentProgram().Pgc == _follower.Pgc;
    }

    /// <summary>On entering a cell of title video: does its chain have a compressed file?</summary>
    private void CheckForMedia()
    {
        _pendingMedia = null;
        if (_follower is null || _vm.Domain != DvdDomain.Title)
        {
            return;
        }

        int pgc = _vm.CurrentProgram().Pgc;
        if (pgc > 0 && _follower.Find(_vts, pgc) is { } title)
        {
            _pendingMedia = (title, pgc);
        }

        Note($"cell {_cell} of VTS {_vts} PGC {pgc}: {(_pendingMedia is { } p ? p.Title.File : "no compressed file")}");
    }

    private void EnterMedia(ConvertedTitle title, int pgc, long sector)
    {
        var follower = _follower!;
        EndRun(kill: true, stillOnly: false);
        _awaitingNextRun = true;
        _ccTimeMs = null;
        _buttons = [];
        _highlighted = 0;
        _jumpArmedNavs = 0;

        follower.Enter(title, _vts, pgc, sector);
        if (!follower.Active)
        {
            return;
        }

        // Start with the tracks the disc chose, as a player would.
        _mediaAudio = 0;
        int audio = _vm.ActiveAudioStream;
        for (int i = 0; i < title.Audio.Count; i++)
        {
            if (TrackId(title.Audio[i].Id) is int id && (id & 0x07) == audio)
            {
                _mediaAudio = i + 1;
            }
        }

        if (_mediaAudio == 0 && title.Audio.Count > 0)
        {
            int preferred = title.Audio.FindIndex(t => t.Default);
            _mediaAudio = (preferred < 0 ? 0 : preferred) + 1;
        }

        _mediaSubtitle = 0;
        if (_vm.ActiveSubpicture is { ForcedOnly: false } sp)
        {
            int index = title.Subtitles.FindIndex(t => TrackId(t.Id) == 0x20 + sp.Physical);
            _mediaSubtitle = index + 1;
        }

        string waited = _lastInputMs >= 0 ? $", {_clock.ElapsedMilliseconds - _lastInputMs} ms after the input" : string.Empty;
        Note($"media: VTS {_vts} PGC {pgc} -> {title.File} from {follower.StartMs} ms (cell {_cell}, sector {sector}){waited}");
        if (!StartMediaStream(follower.StartMs))
        {
            follower.Leave();
            _handoff = null;
        }

        Publish();
    }

    /// <summary>(Re)starts the file's stream at <paramref name="fileMs"/> with the chosen tracks.</summary>
    private bool StartMediaStream(long fileMs)
    {
        var follower = _follower!;
        var title = follower.Title!;
        _media?.Dispose();
        _media = null;
        try
        {
            string file = follower.FilePath!;
            var info = FileHls.Probe(_options.FfmpegPath, file);
            _mediaCodec = info.VideoCodec;
            _mediaAudioCodecs = info.AudioCodecs;
            int generation = ++_mediaGeneration;
            int? subtitle = _mediaSubtitle > 0 ? _mediaSubtitle - 1 : null;
            var media = FileHls.Start(_options.FfmpegPath, file, Path.Combine(_directory, "media"), generation, fileMs, _mediaAudio - 1, subtitle, _log);
            _media = media;
            _handoff = new MediaHandoff
            {
                Url = $"Media/{Id}/stream.m3u8?g={generation}",
                Generation = generation,
                StartMs = fileMs,
                OffsetMs = media.OffsetMs,
                DurationMs = follower.DurationMs,
                Codec = info.VideoCodec,
                Audio = title.Audio.Select((t, i) => ToMediaTrack(t, i)).ToList(),
                Subtitles = title.Subtitles.Select((t, i) => ToMediaTrack(t, i)).ToList(),
                AudioTrack = _mediaAudio,
                SubtitleTrack = _mediaSubtitle,
                Vts = follower.Vts,
                Pgc = follower.Pgc
            };
            follower.OnPosition(fileMs);
            _positionAtMs = _clock.ElapsedMilliseconds;
            Note($"media stream g{generation}: from {fileMs} ms (playlist at {media.OffsetMs} ms), audio {_mediaAudio}, subtitle {_mediaSubtitle}, {info.VideoCodec}");
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception or System.Text.Json.JsonException or KeyNotFoundException)
        {
            _log.LogError(ex, "DVD session {Id}: could not stream {File}", Id, title.File);
            Note("media failed: " + ex.Message);
            _error = $"Could not play {title.File}: {ex.Message}";
            return false;
        }
    }

    /// <summary>Back to the disc's own video: the VM left the title whose file was playing.</summary>
    private void LeaveMedia(string why)
    {
        string after = _endedAtMs >= 0 ? $", {_clock.ElapsedMilliseconds - _endedAtMs} ms after ended" : string.Empty;
        Note($"media off: {why}{after}");
        _follower!.Leave();
        _media?.Dispose();
        _media = null;
        _handoff = null;
        _pendingMedia = null;
        _endedAtMs = -1;
        _awaitingNextRun = true;
        _ccTimeMs = null;
        _lastVobuEndPtm = null;
        _flushCc = _hls.NextCc; // the menu stream's buffered tail is stale
        _buttons = [];
        _highlighted = 0;
        Publish();
    }

    /// <summary>Inputs while a compressed file plays. Returns false for those the VM itself takes (menus, buttons).</summary>
    private bool ApplyToMedia(string action, InputMessage input)
    {
        var follower = _follower!;
        var title = follower.Title!;
        long now = follower.PositionMs;
        if (action is "position" or "ended" && input.Generation is int g && g != _mediaGeneration)
        {
            // Sent for a stream that has been replaced (another chain, a restart): requests can
            // overtake each other, and it would move the VM in the wrong file.
            Note($"ignored a stale {action} for g{g}");
            return true;
        }

        switch (action)
        {
            case "position":
                if (input.TimeMs is long t)
                {
                    follower.OnPosition(t);
                    _positionAtMs = _clock.ElapsedMilliseconds;
                }

                return true;
            case "ended":
                Note($"ended at {now} ms");
                _endedAtMs = _clock.ElapsedMilliseconds;
                follower.OnEnded();
                return true;
            case "seek":
                long? target = input.TimeMs ?? (input.Fraction is double f ? (long)(f * follower.DurationMs) : null);
                if (target is long seek)
                {
                    Note($"seek in the file to {seek} ms");
                    StartMediaStream(Math.Clamp(seek, 0, follower.DurationMs));
                }

                return true;
            case "chapter" or "next" or "prev":
                var chapters = title.Chapters;
                long? chapter = action switch
                {
                    "chapter" when input.Number is int n && n >= 1 && n <= chapters.Count => chapters[n - 1],
                    "next" => chapters.Where(c => c > now + 1000).Select(c => (long?)c).FirstOrDefault(),
                    "prev" => chapters.Where(c => c < now - 3000).Select(c => (long?)c).LastOrDefault() ?? 0,
                    _ => null
                };
                if (chapter is long start)
                {
                    Note($"{action}: file {start} ms");
                    StartMediaStream(start);
                }

                return true;
            case "audio":
                if (input.Stream is int audio)
                {
                    int pick = audio >= 1 && audio <= title.Audio.Count ? audio : Math.Max(1, _handoff?.AudioTrack ?? 1);
                    if (pick != _mediaAudio)
                    {
                        _mediaAudio = pick;
                        StartMediaStream(now);
                    }
                }

                return true;
            case "subtitle":
                if (input.Stream is int stream)
                {
                    int pick = stream >= 1 && stream <= title.Subtitles.Count ? stream : 0;
                    if (pick != _mediaSubtitle)
                    {
                        _mediaSubtitle = pick;
                        StartMediaStream(now);
                    }
                }

                return true;
            case "skip":
                return true;
            default:
                return false;
        }
    }

    private static MediaTrack ToMediaTrack(ConvertedTrack track, int index) => new()
    {
        Id = index + 1,
        Lang = LanguageCodes.ToIso6391(track.Lang) ?? (track.Lang == "und" ? null : track.Lang),
        Title = track.Title,
        Default = track.Default,
        Forced = track.Forced
    };

    private static int? TrackId(string hex)
        => hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
           && int.TryParse(hex.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int id) ? id : null;

    /// <summary>Adds a line to the event log of converted sessions (shown by the viewer's debug panel).</summary>
    private void Note(string text)
    {
        if (_follower is null && _disc is null)
        {
            return;
        }

        _events.Enqueue(string.Create(CultureInfo.InvariantCulture, $"{_clock.Elapsed.TotalSeconds,9:F3}  {text}"));
        while (_events.Count > MaxEvents && _events.TryDequeue(out _))
        {
        }

        _log.LogDebug("DVD session {Id}: {Event}", Id, text);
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

        // While a compressed file plays, the title's details are the file's.
        var handoff = Following ? _handoff : null;
        var chapters = _chapters;
        var durationMs = _durationMs;
        var audioTracks = _audioTracks;
        int audioShown = _audioShown;
        var subtitleTracks = _subtitleTracks;
        int subtitleShown = _subtitleShown;
        long timeMs = _vm.CurrentTimeMs;
        if (handoff is not null)
        {
            chapters = _follower!.Title!.Chapters.Select((start, i) => new Chapter { Number = i + 1, StartMs = start }).ToList();
            durationMs = handoff.DurationMs;
            audioTracks = handoff.Audio.Select(t => new AudioTrack
            {
                Id = t.Id,
                Lang = t.Lang,
                Format = t.Id - 1 < _mediaAudioCodecs.Count ? _mediaAudioCodecs[t.Id - 1] : null
            }).ToList();
            audioShown = _mediaAudio;
            subtitleTracks = handoff.Subtitles.Select(t => new SubtitleTrack { Id = t.Id, Lang = t.Lang }).ToList();
            subtitleShown = _mediaSubtitle;
            timeMs = _follower.VmFileMs ?? _follower.PositionMs;
            position = handoff.DurationMs > 0 ? Math.Round((double)_follower.PositionMs / handoff.DurationMs, 4) : null;
        }

        // A still keeps showing the run that just ended; after a jump or a title-set change the
        // state describes content that has not been encoded yet.
        int cc = _awaitingNextRun ? _hls.NextCc : _currentCc;
        string buttonSig = string.Join(';', _buttons.Select(b => $"{b.Id}:{b.X}:{b.Y}:{b.W}:{b.H}"));
        string subtitleSig = string.Join(',', subtitleTracks.Select(t => $"{t.Id}{t.Lang}"));
        string audioSig = string.Join(',', audioTracks.Select(t => $"{t.Id}{t.Lang}"));
        string signature = $"{cc}|{_flushCc}|{domain}|{_inStill}|{_paused}|{title}|{chapter}|{_highlighted}|{_ended}|{_error}|{buttonSig}"
            + $"|{subtitleShown}|{subtitleSig}|{audioShown}|{audioSig}|{(inTitle ? _describedTitle : 0)}|{(inTitle ? _ccTimeMs : null)}"
            + $"|{handoff?.Generation}";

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
                Subtitles = inTitle ? subtitleTracks : [],
                Subtitle = inTitle ? subtitleShown : 0,
                AudioTracks = inTitle ? audioTracks : [],
                Audio = inTitle ? audioShown : 0,
                Chapters = inTitle ? chapters : [],
                DurationMs = inTitle ? durationMs : null,
                CcTimeMs = inTitle && handoff is null ? _ccTimeMs : null,
                TimeMs = timeMs,
                Position = position,
                Ended = _ended,
                Error = _error,
                Media = handoff
            };

            if (_follower is not null)
            {
                _debug = BuildDebug(domain, title, chapter);
            }

            if (changed)
            {
                var old = _changed;
                _changed = NewSignal();
                old.TrySetResult(true);
            }
        }
    }

    private DebugSnapshot BuildDebug(string domain, int title, int chapter)
    {
        var f = _follower!;
        long? positionAge = _positionAtMs >= 0 ? _clock.ElapsedMilliseconds - _positionAtMs : null;
        return new DebugSnapshot
        {
            Domain = domain,
            Vts = _vts,
            Pgc = _vm.Domain == DvdDomain.Title || _vm.Domain == DvdDomain.Menu ? _vm.CurrentProgram().Pgc : 0,
            Cell = _cell,
            Title = title,
            Chapter = chapter,
            Sector = _lastSector,
            Ptm = _lastPtm,
            VmTimeMs = _vm.CurrentTimeMs,
            Source = f.Active ? "file" : "live",
            File = f.Active ? f.Title!.File : null,
            Generation = f.Active ? _mediaGeneration : 0,
            OffsetMs = f.Active ? _handoff?.OffsetMs : null,
            VmFileMs = f.Active ? f.VmFileMs : null,
            TargetMs = f.Active ? f.TargetMs : null,
            PositionMs = f.Active ? f.PositionMs : null,
            PositionAgeMs = f.Active ? positionAge : null,
            VmFileEndMs = f.Active ? f.VmFileEndMs : null,
            DriftMs = f.Active ? f.DriftMs : null,
            CatchingUp = f.CatchingUp,
            Seeks = f.Seeks,
            EndRequested = f.EndRequested,
            Cc = _currentCc,
            Run = _run?.Prefix
        };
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

/// <summary>A converted session's VM and follower state, for the test viewer's debug panel.</summary>
public sealed record DebugSnapshot
{
    /// <summary>"firstplay", "menu", "title" or "stopped".</summary>
    public string Domain { get; init; } = string.Empty;

    /// <summary>Title set the VM is in (0: video manager).</summary>
    public int Vts { get; init; }

    /// <summary>Program chain the VM plays.</summary>
    public int Pgc { get; init; }

    /// <summary>Cell of the chain.</summary>
    public int Cell { get; init; }

    /// <summary>Title number, as the disc counts them.</summary>
    public int Title { get; init; }

    /// <summary>Chapter (part of title).</summary>
    public int Chapter { get; init; }

    /// <summary>Sector of the last NAV pack, relative to its VOB set.</summary>
    public long Sector { get; init; }

    /// <summary>VOBU start PTM of the last NAV pack (90 kHz).</summary>
    public uint Ptm { get; init; }

    /// <summary>libdvdnav's time in the chain.</summary>
    public long VmTimeMs { get; init; }

    /// <summary>"live" (the menu stream) or "file" (a compressed title).</summary>
    public string Source { get; init; } = "live";

    /// <summary>The compressed file playing.</summary>
    public string? File { get; init; }

    /// <summary>Generation of the file's stream.</summary>
    public int Generation { get; init; }

    /// <summary>File time at player time 0.</summary>
    public long? OffsetMs { get; init; }

    /// <summary>File time of the VOBU the VM is in, from index.json's vobus.</summary>
    public long? VmFileMs { get; init; }

    /// <summary>File time of the VOBU the player is in.</summary>
    public long? TargetMs { get; init; }

    /// <summary>The player's last reported position.</summary>
    public long? PositionMs { get; init; }

    /// <summary>How long ago that report came.</summary>
    public long? PositionAgeMs { get; init; }

    /// <summary>File time where the VM's VOBU ends.</summary>
    public long? VmFileEndMs { get; init; }

    /// <summary>
    /// How far the reported position is outside the VM's VOBU (0: the VM is in the VOBU on
    /// screen; see <see cref="ConvertedTitleFollower.DriftMs"/>).
    /// </summary>
    public long? DriftMs { get; init; }

    /// <summary>The VM has not reached the reported position yet; <see cref="DriftMs"/> is not settled.</summary>
    public bool CatchingUp { get; init; }

    /// <summary>Seeks the follower made in this title.</summary>
    public int Seeks { get; init; }

    /// <summary>The player reported the end; the VM runs out the chain.</summary>
    public bool EndRequested { get; init; }

    /// <summary>The live stream's current discontinuity sequence.</summary>
    public int Cc { get; init; }

    /// <summary>The live encoder run, if one is running.</summary>
    public string? Run { get; init; }

    /// <summary>The session's event log, oldest first.</summary>
    public IReadOnlyList<string> Events { get; init; } = [];
}
