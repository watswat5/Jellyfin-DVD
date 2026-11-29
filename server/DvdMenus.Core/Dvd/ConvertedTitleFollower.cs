using DvdMenus.Core.Disc;
using DvdMenus.Core.Disc.Ifo;

namespace DvdMenus.Core.Dvd;

/// <summary>What the pump should do next while a compressed file plays.</summary>
public enum FollowAction
{
    /// <summary>The VM is where the player is: read nothing.</summary>
    Hold,

    /// <summary>Read forward, discarding the blocks, up to the next NAV pack.</summary>
    Read,

    /// <summary>Jump with <see cref="DvdVm.SeekPgcSector"/> to <see cref="FollowStep.PgcOffset"/>.</summary>
    Seek
}

/// <summary>One decision of <see cref="ConvertedTitleFollower.NextStep"/>.</summary>
public readonly record struct FollowStep(FollowAction Action, long PgcOffset = 0);

/// <summary>
/// Keeps the DVD VM in step with a player that plays a title's compressed file instead of the
/// disc's video (see docs/CONVERT-DESIGN.md, "Test viewer"). The VM runs on a
/// <see cref="VirtualDisc"/>, so its title video is padding: it is only read so that libdvdnav
/// passes the NAV packs, cell commands and chapter changes exactly as on the disc.
/// <para>
/// The owner (the session's pump, or a test) drives the VM: it asks <see cref="NextStep"/>,
/// reads or seeks as told, reports every NAV pack with <see cref="OnNav"/>, and leaves with
/// <see cref="Leave"/> once the VM is in another program chain. The player's side arrives
/// through <see cref="OnPosition"/> and <see cref="OnEnded"/>.
/// </para>
/// Not thread-safe: called from the pump thread only (inputs are queued there).
/// </summary>
public sealed class ConvertedTitleFollower
{
    /// <summary>A forward jump longer than this is a seek rather than reading through.</summary>
    public const long ReadThroughLimitMs = 30_000;

    private readonly ConvertedDisc _index;
    private readonly string _folder;
    private readonly Dictionary<int, VtsInfo?> _vts = [];

    // The title being followed.
    private long[] _sectors = [];
    private long[] _ms = [];
    private Pgc? _pgc;
    private int _target;          // index into _sectors of the VOBU the player is in
    private int _vmIndex = -1;    // index of the VOBU the VM's last NAV pack belongs to; -1 unknown
    private int _seekedTo = -1;   // target of the last seek, so a seek that lands elsewhere is not repeated
    private long _positionMs;

    /// <summary>Follows titles of the converted folder <paramref name="folder"/>, whose index is <paramref name="index"/>.</summary>
    public ConvertedTitleFollower(ConvertedDisc index, string folder)
    {
        _index = index;
        _folder = folder;
    }

    /// <summary>The folder's index.json.</summary>
    public ConvertedDisc Index => _index;

    /// <summary>The title whose file is playing, or null.</summary>
    public ConvertedTitle? Title { get; private set; }

    /// <summary>Title set of the program chain being followed.</summary>
    public int Vts { get; private set; }

    /// <summary>Program chain being followed (the one the VM plays, which may share its file with another).</summary>
    public int Pgc { get; private set; }

    /// <summary>True while a compressed file plays.</summary>
    public bool Active => Title is not null;

    /// <summary>File time the player was asked to start at.</summary>
    public long StartMs { get; private set; }

    /// <summary>Length of the file: where its last cell ends.</summary>
    public long DurationMs => Title is { Cells.Count: > 0 } t ? t.Cells[^1].FileEndMs : 0;

    /// <summary>Full path of the file.</summary>
    public string? FilePath => Title?.File is { } f ? Path.Combine(_folder, "dvdmenus", f) : null;

    /// <summary>The player reported the end of the file; the VM runs to the end of the chain.</summary>
    public bool EndRequested { get; private set; }

    /// <summary>Where the player last said it was, in file time.</summary>
    public long PositionMs => _positionMs;

    /// <summary>File time of the VOBU the VM is in (from index.json's vobus), or null before its first NAV pack.</summary>
    public long? VmFileMs => _vmIndex >= 0 ? _ms[_vmIndex] : null;

    /// <summary>
    /// True while the VM has not yet reached the VOBU of the last reported position (between a
    /// report and the pump reading or seeking to it), or is running out the chain after the end.
    /// <see cref="DriftMs"/> only means something when this is false.
    /// </summary>
    public bool CatchingUp => Active && (_vmIndex != _target || EndRequested);

    /// <summary>File time where the VOBU the VM is in ends (where the next starts), or null.</summary>
    public long? VmFileEndMs => _vmIndex < 0 ? null : _vmIndex + 1 < _ms.Length ? Math.Max(_ms[_vmIndex], _ms[_vmIndex + 1]) : Math.Max(_ms[_vmIndex], DurationMs);

    /// <summary>
    /// How far the player's position is outside the VOBU the VM is in: 0 while the VM is in the
    /// VOBU the player is showing, negative when the player is behind it, positive when ahead.
    /// Null before the VM's first NAV pack.
    /// </summary>
    public long? DriftMs
    {
        get
        {
            if (VmFileMs is not long start || VmFileEndMs is not long end)
            {
                return null;
            }

            return _positionMs < start ? _positionMs - start : _positionMs >= end ? _positionMs - end + 1 : 0;
        }
    }

    /// <summary>Sector (relative to the VOB set) of the VOBU the VM is in, or -1.</summary>
    public long VmSector => _vmIndex >= 0 ? _sectors[_vmIndex] : -1;

    /// <summary>Sector of the VOBU the player is in.</summary>
    public long TargetSector => _sectors.Length > 0 ? _sectors[_target] : -1;

    /// <summary>File time of the VOBU the player is in.</summary>
    public long TargetMs => _ms.Length > 0 ? _ms[_target] : 0;

    /// <summary>How many seeks (<see cref="FollowAction.Seek"/>) were asked for, for debugging.</summary>
    public int Seeks { get; private set; }

    /// <summary>
    /// The compressed title for program chain <paramref name="pgc"/> of title set
    /// <paramref name="vts"/>: the one index.json lists for it, or else one of the same title set
    /// whose cells are exactly this chain's (two chains that differ only in their commands share
    /// one file). Null when the chain has no compressed file.
    /// </summary>
    public ConvertedTitle? Find(int vts, int pgc)
    {
        var candidates = _index.Titles
            .Where(t => t.Vts == vts && t.Mode == TitleModes.Compressed && t.File is not null && t.Cells.Count > 0)
            .ToList();
        if (candidates.Find(t => t.Pgc == pgc) is { } exact)
        {
            return exact;
        }

        if (candidates.Count == 0 || ChainOf(vts, pgc) is not { } chain)
        {
            return null;
        }

        var cells = chain.Cells.Select(c => (c.FirstSector, c.LastSector)).ToList();
        return candidates.Find(t => t.Cells.Select(c => (c.FirstSector, c.LastSector)).SequenceEqual(cells));
    }

    /// <summary>
    /// Starts following <paramref name="title"/> (from <see cref="Find"/>) for chain
    /// <paramref name="pgc"/>, the VM having just reached the NAV pack at
    /// <paramref name="sector"/>. <see cref="StartMs"/> becomes that VOBU's file time.
    /// </summary>
    public void Enter(ConvertedTitle title, int vts, int pgc, long sector)
    {
        Title = title;
        Vts = vts;
        Pgc = pgc;
        _pgc = ChainOf(vts, pgc);
        var sectors = new List<long>();
        var ms = new List<long>();
        foreach (var cell in title.Cells)
        {
            foreach (var v in cell.Vobus)
            {
                sectors.Add(v[0]);
                ms.Add(v[1]);
            }
        }

        _sectors = [.. sectors];
        _ms = [.. ms];
        EndRequested = false;
        Seeks = 0;
        _seekedTo = -1;
        _vmIndex = -1;
        OnNav(sector);
        _target = Math.Max(0, _vmIndex);
        StartMs = _ms.Length > 0 ? _ms[_target] : 0;
        _positionMs = StartMs;
    }

    /// <summary>The VM left the chain (or the session is going back to live video).</summary>
    public void Leave()
    {
        Title = null;
        _pgc = null;
        _sectors = [];
        _ms = [];
        _vmIndex = -1;
        EndRequested = false;
    }

    /// <summary>The VM returned the NAV pack at <paramref name="sector"/> (relative to the VOB set).</summary>
    public void OnNav(long sector)
    {
        _vmIndex = IndexOfSector(sector);
        if (_vmIndex >= 0 && _vmIndex == _seekedTo)
        {
            _seekedTo = -1; // landed where asked
        }
    }

    /// <summary>The player is at <paramref name="fileMs"/> in the file.</summary>
    public void OnPosition(long fileMs)
    {
        if (_ms.Length == 0)
        {
            return;
        }

        _positionMs = Math.Max(0, fileMs);
        int target = IndexOfTime(_positionMs);
        if (target != _target)
        {
            _seekedTo = -1;
        }

        _target = target;
        EndRequested = false;
    }

    /// <summary>The player reached the end of the file: let the VM finish the chain.</summary>
    public void OnEnded()
    {
        if (_ms.Length == 0)
        {
            return;
        }

        EndRequested = true;
        _target = _sectors.Length - 1;
        _positionMs = DurationMs;
    }

    /// <summary>What the pump should do now.</summary>
    public FollowStep NextStep()
    {
        if (!Active || _sectors.Length == 0)
        {
            return new FollowStep(FollowAction.Hold);
        }

        if (_vmIndex < 0)
        {
            // Between a seek and its NAV pack, or in a part of the chain the file does not hold.
            return new FollowStep(FollowAction.Read);
        }

        bool behind = _vmIndex < _target;
        bool ahead = _vmIndex > _target;
        bool far = behind && _ms[_target] - _ms[_vmIndex] > ReadThroughLimitMs;
        if ((ahead || far) && _seekedTo != _target && PgcOffsetOf(_sectors[_target]) is long offset)
        {
            _seekedTo = _target;
            Seeks++;
            _vmIndex = -1;
            return new FollowStep(FollowAction.Seek, offset);
        }

        // At the end, read on through the last VOBU into the post-commands.
        return behind || EndRequested ? new FollowStep(FollowAction.Read) : new FollowStep(FollowAction.Hold);
    }

    /// <summary>
    /// libdvdnav's PGC position of a sector of the followed chain: cell lengths added up in
    /// chain order, skipping the non-first cells of angle blocks, as dvdnav_sector_search counts.
    /// Null when the sector is in none of the chain's cells.
    /// </summary>
    public long? PgcOffsetOf(long sector)
    {
        if (_pgc is null)
        {
            return null;
        }

        long offset = 0;
        foreach (var cell in _pgc.Cells)
        {
            if (cell.BlockMode is CellBlockMode.AngleMiddle or CellBlockMode.AngleLast)
            {
                continue;
            }

            long length = cell.LastSector - cell.FirstSector + 1;
            if (sector >= cell.FirstSector && sector <= cell.LastSector)
            {
                return offset + (sector - cell.FirstSector);
            }

            offset += length;
        }

        return null;
    }

    /// <summary>The program chain as the title set's IFO describes it, or null when unreadable.</summary>
    public Pgc? ChainOf(int vts, int pgc)
    {
        if (!_vts.TryGetValue(vts, out var info))
        {
            info = ReadVts(vts);
            _vts[vts] = info;
        }

        return info is not null && pgc >= 1 && pgc <= info.TitlePgcs.Count ? info.TitlePgcs[pgc - 1] : null;
    }

    private VtsInfo? ReadVts(int vts)
    {
        foreach (var ext in new[] { "IFO", "BUP" })
        {
            var path = Path.Combine(_folder, "VIDEO_TS", $"VTS_{vts:D2}_0.{ext}");
            try
            {
                return IfoReader.ReadVts(vts, File.ReadAllBytes(path));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            {
                // try the backup
            }
        }

        return null;
    }

    /// <summary>The VOBU entry at <paramref name="sector"/>, or the one before it in the same cell; -1 if none.</summary>
    private int IndexOfSector(long sector)
    {
        int i = Array.BinarySearch(_sectors, sector);
        if (i >= 0)
        {
            return i;
        }

        i = ~i - 1;
        if (i < 0 || Title is null)
        {
            return -1;
        }

        // Only within a cell of the title: a sector between cells is not in the file.
        foreach (var cell in Title.Cells)
        {
            if (sector >= cell.FirstSector && sector <= cell.LastSector)
            {
                return _sectors[i] >= cell.FirstSector ? i : -1;
            }
        }

        return -1;
    }

    /// <summary>The last VOBU that starts at or before <paramref name="fileMs"/>.</summary>
    private int IndexOfTime(long fileMs)
    {
        int lo = 0;
        int hi = _ms.Length - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (_ms[mid] <= fileMs)
            {
                lo = mid;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return lo;
    }
}
