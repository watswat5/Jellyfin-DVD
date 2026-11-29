using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using DvdMenus.Core.Native;
using Microsoft.Win32.SafeHandles;

namespace DvdMenus.Core.Disc;

/// <summary>
/// Rebuilds the original disc image from a converted folder, sector by sector, for libdvdnav's
/// stream callbacks (dvdnav_open_stream): filesystem sectors from filesystem.bin, kept files from
/// VIDEO_TS/, NAV packs from nav.bin, and every other title video sector as an MPEG padding pack.
/// <para>
/// <b>filesystem.bin</b> has no header: it is the sectors that belong to no file of index.json
/// (volume descriptors, UDF structures, directories, gaps between files), 2048 bytes each,
/// concatenated in increasing sector order, which is the order of
/// <see cref="SectorMap.FilesystemSectors"/>. Its length is therefore 2048 times the number of
/// such sectors.
/// </para>
/// <para>
/// <b>Kept files</b> ("file") are read from VIDEO_TS/&lt;name&gt; at the same offset as in the image;
/// a file shorter than its extent reads as zeros past its end.
/// </para>
/// <para>
/// <b>Title video</b> ("nav", only VTS_xx_1.VOB onwards): the sector number relative to the start
/// of VTS_xx_1.VOB is looked up in nav.bin. Other sectors are a <b>padding pack</b>: an MPEG-2
/// pack header carrying the SCR and mux rate of the VOBU's NAV pack (SCR 0 before the first one),
/// followed by one padding stream packet (<c>00 00 01 BE</c>, length 2028) that fills the sector.
/// Its payload is <c>0F FF FF ...</c>: the first byte sits where a PES header has its
/// scrambling bits, and libdvdcss must not mistake the pack for an encrypted one.
/// </para>
/// Not thread-safe: open one per <see cref="Dvd.DvdVm"/>.
/// </summary>
public sealed partial class VirtualDisc : IDisposable
{
    /// <summary>Bytes in a sector.</summary>
    public const int SectorSize = 2048;

    private const int PackHeaderSize = 14;

    // SCR 0, mux rate 25200 x 50 bytes/s (10.08 Mbit/s, what DVDs use), no stuffing.
    private static readonly byte[] DefaultPackHeader =
        [0x00, 0x00, 0x01, 0xBA, 0x44, 0x00, 0x04, 0x00, 0x04, 0x01, 0x01, 0x89, 0xC3, 0xF8];

    private readonly string _videoFolder;
    private readonly Segment[] _segments;
    private readonly NavIndex _nav;
    private readonly SafeFileHandle _filesystem;
    private readonly byte[] _padding = new byte[SectorSize];
    private readonly byte[] _navPack = new byte[SectorSize];
    private readonly byte[] _scratch = new byte[SectorSize];
    private byte[] _transfer = [];
    private int _lastSegment;
    private int _paddingVts = -1;
    private int _paddingFrom;
    private int _paddingUntil;
    private long _position;
    private bool _disposed;

    /// <summary>
    /// Loads index.json and nav.bin and opens filesystem.bin. Throws
    /// <see cref="InvalidDataException"/> if the folder is not a complete, consistent converted disc.
    /// </summary>
    public VirtualDisc(string convertedFolder)
    {
        ArgumentException.ThrowIfNullOrEmpty(convertedFolder);
        Index = ConvertedDisc.Load(convertedFolder);
        _videoFolder = Path.Combine(convertedFolder, "VIDEO_TS");
        TotalSectors = Index.Source.Sectors;

        SectorMap map;
        try
        {
            map = new SectorMap(TotalSectors, Index.Files.Select(f => new FileExtent(f.Name, f.FirstSector, f.Blocks)));
        }
        catch (ArgumentException ex)
        {
            throw new InvalidDataException($"{convertedFolder}: index.json: {ex.Message}", ex);
        }

        Map = map;
        _segments = BuildSegments(map, Index.Files, out long filesystemSectors);

        var navPath = Path.Combine(convertedFolder, ConvertedDisc.NavFile);
        try
        {
            using var navStream = new FileStream(navPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
            _nav = NavIndex.Read(navStream);
        }
        catch (FileNotFoundException ex)
        {
            throw new InvalidDataException($"{navPath} is missing.", ex);
        }

        var filesystemPath = Path.Combine(convertedFolder, ConvertedDisc.FilesystemFile);
        try
        {
            _filesystem = File.OpenHandle(filesystemPath, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);
        }
        catch (FileNotFoundException ex)
        {
            throw new InvalidDataException($"{filesystemPath} is missing.", ex);
        }

        long expected = filesystemSectors * SectorSize;
        long actual = RandomAccess.GetLength(_filesystem);
        if (actual != expected)
        {
            _filesystem.Dispose();
            throw new InvalidDataException($"{filesystemPath}: {actual} bytes, but index.json leaves {filesystemSectors} sectors ({expected} bytes) outside its files.");
        }

        // The constant part of every padding pack.
        _padding.AsSpan(PackHeaderSize).Fill(0xFF);
        _padding[14] = 0x00;
        _padding[15] = 0x00;
        _padding[16] = 0x01;
        _padding[17] = 0xBE;
        int length = SectorSize - PackHeaderSize - 6;
        _padding[18] = (byte)(length >> 8);
        _padding[19] = (byte)length;
        _padding[20] = 0x0F;
    }

    private enum SegmentKind
    {
        Filesystem,
        File,
        Nav
    }

    /// <summary>The folder's index.json.</summary>
    public ConvertedDisc Index { get; }

    /// <summary>Where the files of the original image lie.</summary>
    public SectorMap Map { get; }

    /// <summary>Sectors in the image.</summary>
    public int TotalSectors { get; }

    /// <summary>The last exception a stream callback caught (libdvdnav only sees a read error).</summary>
    public Exception? LastStreamError { get; private set; }

    /// <summary>True if the sector is title video that is not stored, so it reads as a padding pack.</summary>
    public bool IsPadding(int lba)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(lba);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(lba, TotalSectors);
        var s = Find(lba);
        return s.Kind == SegmentKind.Nav && !_nav.Sectors(s.Vts).Contains(lba - s.SetStart, out _);
    }

    /// <summary>Reads one sector of the rebuilt image into <paramref name="destination"/> (2048 bytes).</summary>
    public void ReadSector(int lba, Span<byte> destination)
    {
        if (destination.Length != SectorSize)
        {
            throw new ArgumentException($"A sector is {SectorSize} bytes.", nameof(destination));
        }

        ReadSectors(lba, destination);
    }

    /// <summary>
    /// Reads consecutive sectors starting at <paramref name="lba"/>; the length of
    /// <paramref name="destination"/> (a multiple of 2048) says how many. They may span files.
    /// </summary>
    public void ReadSectors(int lba, Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (destination.Length % SectorSize != 0)
        {
            throw new ArgumentException($"Not a multiple of {SectorSize} bytes.", nameof(destination));
        }

        int count = destination.Length / SectorSize;
        ArgumentOutOfRangeException.ThrowIfNegative(lba);
        if ((long)lba + count > TotalSectors)
        {
            throw new ArgumentOutOfRangeException(nameof(lba), $"Sectors {lba}+{count} are outside the {TotalSectors} of the disc.");
        }

        while (count > 0)
        {
            var s = Find(lba);
            int run = Math.Min(count, s.EndSector - lba);
            var part = destination[..(run * SectorSize)];
            switch (s.Kind)
            {
                case SegmentKind.Filesystem:
                    if (ReadAt(_filesystem, (s.FilesystemIndex + (lba - s.FirstSector)) * SectorSize, part) != part.Length)
                    {
                        throw new IOException("filesystem.bin is shorter than when it was opened.");
                    }

                    break;
                case SegmentKind.File:
                    int got = ReadAt(Handle(s), (long)(lba - s.FirstSector) * SectorSize, part);
                    part[got..].Clear();
                    break;
                default:
                    for (int i = 0; i < run; i++)
                    {
                        var sector = part.Slice(i * SectorSize, SectorSize);
                        int relative = lba + i - s.SetStart;
                        if (!_nav.TryGet(s.Vts, relative, sector))
                        {
                            WritePadding(s.Vts, relative, sector);
                        }
                    }

                    break;
            }

            destination = destination[part.Length..];
            lba += run;
            count -= run;
        }
    }

    /// <summary>
    /// libdvdread's <c>pf_seek</c>: moves the read position to an absolute byte offset in the
    /// image. Returns 0, or -1 if it is past the end.
    /// </summary>
    public int Seek(ulong bytePosition)
    {
        if (bytePosition > (ulong)TotalSectors * SectorSize)
        {
            return -1;
        }

        _position = (long)bytePosition;
        return 0;
    }

    /// <summary>
    /// libdvdread's <c>pf_read</c>: reads from the current position and advances it. Returns the
    /// bytes read, which is less than asked only at the end of the image (0 when already there).
    /// </summary>
    public int Read(Span<byte> buffer)
    {
        long end = (long)TotalSectors * SectorSize;
        int total = (int)Math.Min(buffer.Length, end - _position);
        buffer = buffer[..total];
        while (buffer.Length > 0)
        {
            int lba = (int)(_position / SectorSize);
            int offset = (int)(_position % SectorSize);
            int done;
            if (offset == 0 && buffer.Length >= SectorSize)
            {
                done = buffer.Length / SectorSize * SectorSize;
                ReadSectors(lba, buffer[..done]);
            }
            else
            {
                // libdvdread only asks for whole sectors; this is for completeness.
                done = Math.Min(buffer.Length, SectorSize - offset);
                ReadSectors(lba, _scratch);
                _scratch.AsSpan(offset, done).CopyTo(buffer);
            }

            buffer = buffer[done..];
            _position += done;
        }

        return total;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _filesystem.Dispose();
        foreach (var s in _segments)
        {
            s.Handle?.Dispose();
            s.Handle = null;
        }
    }

    /// <summary><see cref="Read(Span{byte})"/> into native memory, for the stream callbacks.</summary>
    internal int Read(IntPtr buffer, int bytes)
    {
        if (bytes <= 0)
        {
            return 0;
        }

        if (_transfer.Length < bytes)
        {
            _transfer = new byte[Math.Max(bytes, 32 * SectorSize)];
        }

        int read = Read(_transfer.AsSpan(0, bytes));
        Marshal.Copy(_transfer, 0, buffer, read);
        return read;
    }

    internal void StreamFailed(Exception ex) => LastStreamError = ex;

    private static Segment[] BuildSegments(SectorMap map, List<StoredFile> stored, out long filesystemSectors)
    {
        var kinds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in stored)
        {
            if (f.Name.Length == 0 || f.Name != Path.GetFileName(f.Name) || f.Name is "." or "..")
            {
                throw new InvalidDataException($"index.json: '{f.Name}' is not a plain file name.");
            }

            if (!kinds.TryAdd(f.Name, f.Stored))
            {
                throw new InvalidDataException($"index.json: {f.Name} is listed twice.");
            }
        }

        // Gaps in increasing order, which is the order of SectorMap.FilesystemSectors().
        var segments = new List<Segment>();
        long gapSectors = 0;
        int next = 0;
        void Gap(int until)
        {
            if (until > next)
            {
                segments.Add(new Segment(SegmentKind.Filesystem, next, until - next) { FilesystemIndex = gapSectors });
                gapSectors += until - next;
            }
        }

        foreach (var f in map.Files)
        {
            if (f.Blocks == 0)
            {
                continue;
            }

            Gap(f.FirstSector);
            next = f.EndSector;
            switch (kinds[f.Name])
            {
                case StoredAs.File:
                    segments.Add(new Segment(SegmentKind.File, f.FirstSector, f.Blocks) { Name = f.Name });
                    break;
                case StoredAs.Nav:
                    var m = TitleVobName().Match(f.Name);
                    if (!m.Success)
                    {
                        throw new InvalidDataException($"index.json: {f.Name} is stored as NAV packs, but only title VOBs (VTS_xx_1.VOB onwards) can be.");
                    }

                    // libdvdread addresses a title VOB set as one run of sectors from the start of
                    // its first part, and the IFOs and nav.bin count the same way.
                    int vts = int.Parse(m.Groups[1].ValueSpan, CultureInfo.InvariantCulture);
                    var set = map.TitleVobSet(vts);
                    if (set.Count == 0)
                    {
                        throw new InvalidDataException($"index.json: {f.Name} has no VTS_{vts:00}_1.VOB before it.");
                    }

                    segments.Add(new Segment(SegmentKind.Nav, f.FirstSector, f.Blocks) { Name = f.Name, Vts = vts, SetStart = set[0].FirstSector });
                    break;
                default:
                    throw new InvalidDataException($"index.json: {f.Name}: unknown stored kind '{kinds[f.Name]}'.");
            }
        }

        Gap(map.TotalSectors);
        filesystemSectors = gapSectors;
        return segments.ToArray();
    }

    [GeneratedRegex(@"^VTS_(\d\d)_[1-9]\.VOB$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TitleVobName();

    private static int ReadAt(SafeFileHandle handle, long offset, Span<byte> destination)
    {
        int total = 0;
        while (total < destination.Length)
        {
            int n = RandomAccess.Read(handle, destination[total..], offset + total);
            if (n <= 0)
            {
                break;
            }

            total += n;
        }

        return total;
    }

    private Segment Find(int lba)
    {
        var last = _segments[_lastSegment];
        if (lba >= last.FirstSector && lba < last.EndSector)
        {
            return last;
        }

        int lo = 0, hi = _segments.Length - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >>> 1;
            var s = _segments[mid];
            if (lba < s.FirstSector)
            {
                hi = mid - 1;
            }
            else if (lba >= s.EndSector)
            {
                lo = mid + 1;
            }
            else
            {
                _lastSegment = mid;
                return s;
            }
        }

        throw new ArgumentOutOfRangeException(nameof(lba));
    }

    private SafeFileHandle Handle(Segment s)
    {
        if (s.Handle is null)
        {
            var path = Path.Combine(_videoFolder, s.Name);
            try
            {
                s.Handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                throw new InvalidDataException($"{path} is missing from the converted folder.", ex);
            }
        }

        return s.Handle;
    }

    private void WritePadding(int vts, int sector, Span<byte> destination)
    {
        if (vts != _paddingVts || sector < _paddingFrom || sector >= _paddingUntil)
        {
            LoadPackHeader(vts, sector);
        }

        _padding.CopyTo(destination);
    }

    /// <summary>Puts the pack header of the NAV pack at or before <paramref name="sector"/> into the padding template.</summary>
    private void LoadPackHeader(int vts, int sector)
    {
        var sectors = _nav.Sectors(vts);
        sectors.Contains(sector, out int floor);
        _paddingVts = vts;
        _paddingFrom = floor >= 0 ? sectors[floor] : 0;
        _paddingUntil = floor + 1 < sectors.Count ? sectors[floor + 1] : int.MaxValue;
        DefaultPackHeader.CopyTo(_padding, 0);

        // Only an MPEG-2 pack header ("01" after the start code) has this layout.
        if (floor >= 0 && _nav.TryGet(vts, sectors[floor], _navPack)
            && _navPack.AsSpan(0, 4).SequenceEqual(DefaultPackHeader.AsSpan(0, 4)) && (_navPack[4] & 0xC0) == 0x40)
        {
            _navPack.AsSpan(4, 9).CopyTo(_padding.AsSpan(4)); // SCR and mux rate; no stuffing bytes
        }
    }

    private sealed class Segment(SegmentKind kind, int firstSector, int blocks)
    {
        public SegmentKind Kind { get; } = kind;

        public int FirstSector { get; } = firstSector;

        public int EndSector { get; } = firstSector + blocks;

        public string Name { get; init; } = string.Empty;

        /// <summary>Index in filesystem.bin of the segment's first sector.</summary>
        public long FilesystemIndex { get; init; }

        public int Vts { get; init; }

        /// <summary>First sector of VTS_xx_1.VOB, which the IFO's addresses count from.</summary>
        public int SetStart { get; init; }

        public SafeFileHandle? Handle { get; set; }
    }
}

/// <summary>
/// Binds a <see cref="VirtualDisc"/> to libdvdread's stream callbacks: the native
/// <c>dvd_reader_stream_cb</c> struct and the <c>priv</c> pointer (a GC handle to the disc) for
/// <see cref="LibDvdNav.dvdnav_open_stream"/>. Dispose after dvdnav_close.
/// </summary>
internal sealed class VirtualDiscStream : IDisposable
{
    private static readonly IntPtr SeekPointer = Pointer(nameof(SeekCallback));
    private static readonly IntPtr ReadPointer = Pointer(nameof(ReadCallback));
    private static readonly IntPtr ReadVPointer = Pointer(nameof(ReadVCallback));

    private GCHandle _disc;
    private IntPtr _callbacks;

    public VirtualDiscStream(VirtualDisc disc)
    {
        ArgumentNullException.ThrowIfNull(disc);
        _disc = GCHandle.Alloc(disc);
        _callbacks = Marshal.AllocHGlobal(Marshal.SizeOf<LibDvdNav.DvdReaderStreamCb>());
        Marshal.StructureToPtr(
            new LibDvdNav.DvdReaderStreamCb { Seek = SeekPointer, Read = ReadPointer, ReadV = ReadVPointer },
            _callbacks,
            false);
    }

    /// <summary>The <c>priv</c> argument: what the callbacks get back.</summary>
    public IntPtr Priv => GCHandle.ToIntPtr(_disc);

    /// <summary>Pointer to the native <c>dvd_reader_stream_cb</c>.</summary>
    public IntPtr Callbacks => _callbacks;

    public void Dispose()
    {
        if (_callbacks != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_callbacks);
            _callbacks = IntPtr.Zero;
            _disc.Free();
        }
    }

    // The address of an [UnmanagedCallersOnly] method, without needing an unsafe context.
    private static IntPtr Pointer(string method)
        => typeof(VirtualDiscStream).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static)!.MethodHandle.GetFunctionPointer();

    private static VirtualDisc? Disc(IntPtr priv) => GCHandle.FromIntPtr(priv).Target as VirtualDisc;

    // Exceptions must not cross into native code: every callback turns them into an error return.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int SeekCallback(IntPtr priv, ulong position)
    {
        VirtualDisc? disc = null;
        try
        {
            disc = Disc(priv);
            return disc is null ? -1 : disc.Seek(position);
        }
        catch (Exception ex)
        {
            disc?.StreamFailed(ex);
            return -1;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReadCallback(IntPtr priv, IntPtr buffer, int bytes)
    {
        VirtualDisc? disc = null;
        try
        {
            disc = Disc(priv);
            return disc is null ? -1 : disc.Read(buffer, bytes);
        }
        catch (Exception ex)
        {
            disc?.StreamFailed(ex);
            return -1;
        }
    }

    // struct iovec { void *iov_base; size_t iov_len; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReadVCallback(IntPtr priv, IntPtr iovec, int count)
    {
        VirtualDisc? disc = null;
        try
        {
            disc = Disc(priv);
            if (disc is null)
            {
                return -1;
            }

            int total = 0;
            for (int i = 0; i < count; i++)
            {
                IntPtr entry = iovec + (i * 2 * IntPtr.Size);
                int length = (int)Marshal.ReadIntPtr(entry, IntPtr.Size);
                int read = disc.Read(Marshal.ReadIntPtr(entry), length);
                total += read;
                if (read < length)
                {
                    break;
                }
            }

            return total;
        }
        catch (Exception ex)
        {
            disc?.StreamFailed(ex);
            return -1;
        }
    }
}

internal static class SortedSectorListExtensions
{
    /// <summary>
    /// Binary search in an ascending list. <paramref name="floor"/> is the index of the last
    /// entry not above <paramref name="value"/>, or -1.
    /// </summary>
    public static bool Contains(this IReadOnlyList<int> sorted, int value, out int floor)
    {
        int lo = 0, hi = sorted.Count - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >>> 1;
            if (sorted[mid] <= value)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        floor = hi;
        return hi >= 0 && sorted[hi] == value;
    }
}
