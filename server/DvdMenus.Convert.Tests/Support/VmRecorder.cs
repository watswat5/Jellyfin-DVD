using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using DvdMenus.Core.Dvd;

namespace DvdMenus.Convert.Tests.Support;

/// <summary>
/// Drives a <see cref="DvdVm"/> and writes down everything it reports, so two runs (the ISO and
/// its virtual disc) can be compared line by line. Every line starts with the number of data
/// blocks returned since the previous line; the blocks themselves are not logged, because on the
/// virtual disc they are padding packs.
/// </summary>
internal sealed class VmRecorder
{
    // dvdnav_events.h
    private const int BlockOk = 0;
    private const int StillFrame = 2;
    private const int CellChange = 6;
    private const int NavPacketEvent = 7;
    private const int Stop = 8;
    private const int Wait = 13;

    private static readonly string[] EventNames =
    [
        "BLOCK", "NOP", "STILL_FRAME", "SPU_STREAM_CHANGE", "AUDIO_STREAM_CHANGE", "VTS_CHANGE", "CELL_CHANGE",
        "NAV_PACKET", "STOP", "HIGHLIGHT", "SPU_CLUT_CHANGE", "11", "HOP_CHANNEL", "WAIT"
    ];

    private readonly DvdVm _vm;
    private readonly byte[] _buffer = new byte[2048];
    private int _blocks;
    private NavPacket? _nav;

    public VmRecorder(DvdVm vm)
    {
        _vm = vm;
        Srand(20261129); // libdvdnav seeds rand() from the clock when it opens; the VM's random commands use it
    }

    public List<string> Log { get; } = [];

    /// <summary>Data blocks returned, in total.</summary>
    public long Blocks { get; private set; }

    /// <summary>Events returned, data blocks included.</summary>
    public long Events { get; private set; }

    /// <summary>NAV packets returned.</summary>
    public long NavPackets { get; private set; }

    /// <summary>Cells entered.</summary>
    public long Cells { get; private set; }

    /// <summary>True once the VM has stopped or failed; pumping does nothing any more.</summary>
    public bool Ended { get; private set; }

    private bool AtMenu => _vm.Domain == DvdDomain.Menu && _nav is { Buttons.Count: > 0 };

    /// <summary>Writes a line that is not an event: a heading, a command and its result.</summary>
    public void Note(string text) => Log.Add(string.Create(CultureInfo.InvariantCulture, $"+{TakeBlocks()} -- {text}"));

    /// <summary>Runs a command and logs its result with the state after it.</summary>
    public void Command(string name, Func<DvdVm, bool> command)
    {
        bool ok = command(_vm);
        Note(string.Create(CultureInfo.InvariantCulture, $"{name} -> {ok} button={_vm.CurrentButton} {State()}"));
    }

    /// <summary>
    /// Reads up to <paramref name="maxEvents"/> events (data blocks count). Stills and waits are
    /// skipped as a player whose timer ran out would, except a still without a time limit on a
    /// menu with buttons: that is the disc waiting for the viewer, and it ends the pump. With
    /// <paramref name="settleAtMenu"/>, the pump also ends that many events after the first NAV
    /// packet of a menu with buttons (menus with video loop for ever).
    /// </summary>
    public void Pump(int maxEvents, int? settleAtMenu = null)
    {
        long end = Events + maxEvents;
        while (!Ended && Events < end)
        {
            Array.Clear(_buffer); // events only fill part of it; keep the rest the same on both runs
            if (!_vm.NextBlock(_buffer, out int evt, out int len))
            {
                Note("ERROR " + _vm.LastError);
                Ended = true;
                return;
            }

            Events++;
            switch (evt)
            {
                case BlockOk:
                    _blocks++;
                    Blocks++;
                    continue;
                case NavPacketEvent:
                    NavPackets++;
                    _nav = NavPacket.TryParse(_buffer);
                    Line(evt, NavText(_nav));
                    if (settleAtMenu is { } settle && AtMenu)
                    {
                        end = Math.Min(end, Events + settle);
                        settleAtMenu = null;
                    }

                    break;
                case StillFrame:
                    int length = BitConverter.ToInt32(_buffer, 0);
                    bool waitsForViewer = length == 0xFF && AtMenu;
                    Line(evt, string.Create(CultureInfo.InvariantCulture, $"length={length} {(waitsForViewer ? "(waiting for the viewer)" : "StillSkip")}"));
                    if (waitsForViewer)
                    {
                        return;
                    }

                    _vm.StillSkip();
                    break;
                case Wait:
                    Line(evt, "WaitSkip");
                    _vm.WaitSkip();
                    break;
                case Stop:
                    Line(evt, string.Empty);
                    Ended = true;
                    break;
                default:
                    if (evt == CellChange)
                    {
                        Cells++;
                    }

                    Line(evt, System.Convert.ToHexString(_buffer, 0, Math.Clamp(len, 0, 64)));
                    break;
            }
        }
    }

    [DllImport("libc", EntryPoint = "srand")]
    private static extern void SrandNative(uint seed);

    private static void Srand(uint seed)
    {
        if (!OperatingSystem.IsWindows())
        {
            SrandNative(seed);
        }
    }

    private static string NavText(NavPacket? nav)
    {
        if (nav is null)
        {
            return "unparsed";
        }

        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"ptm={nav.VobuStartPtm}-{nav.VobuEndPtm} hl={nav.HighlightStatus} buttons=[");
        foreach (var b in nav.Buttons)
        {
            text.Append(CultureInfo.InvariantCulture, $"{b.Number}:{b.XStart},{b.YStart},{b.XEnd},{b.YEnd}{(b.AutoAction ? "a" : string.Empty)} ");
        }

        return text.Append(']').ToString();
    }

    private int TakeBlocks()
    {
        int n = _blocks;
        _blocks = 0;
        return n;
    }

    private string State()
    {
        var (title, chapter) = _vm.TitleInfo();
        var (pos, len) = _vm.Position();
        return string.Create(CultureInfo.InvariantCulture, $"{_vm.Domain} title={title}/{chapter} pos={pos}/{len} time={_vm.CurrentTimeMs} button={_vm.CurrentButton}");
    }

    private void Line(int evt, string detail)
    {
        string name = evt >= 0 && evt < EventNames.Length ? EventNames[evt] : evt.ToString(CultureInfo.InvariantCulture);
        Log.Add(string.Create(CultureInfo.InvariantCulture, $"+{TakeBlocks()} {name} {State()} {detail}"));
    }
}
