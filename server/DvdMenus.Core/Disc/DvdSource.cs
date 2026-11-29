using System.Text;
using DvdMenus.Core.Native;

namespace DvdMenus.Core.Disc;

/// <summary>
/// An open DVD (ISO image, VIDEO_TS folder or drive) read through libdvdread. Drives are decrypted
/// by libdvdread when the system has libdvdcss. Not thread-safe: each job opens its own.
/// </summary>
public sealed class DvdSource : IDisposable
{
    private IntPtr _handle;
    private byte[]? _discId;
    private string? _volumeId;
    private bool _volumeIdRead;

    private DvdSource(string path, IntPtr handle)
    {
        Path = path;
        _handle = handle;
    }

    /// <summary>The path the disc was opened from.</summary>
    public string Path { get; }

    /// <summary>16-byte MD5 of the disc's IFO files (libdvdread's DVDDiscID).</summary>
    public byte[] DiscId
    {
        get
        {
            if (_discId is null)
            {
                var id = new byte[16];
                if (LibDvdRead.DVDDiscID(Handle, id) < 0)
                {
                    throw new DiscOpenException("libdvdread could not compute the disc id (are the IFO files readable?).");
                }

                _discId = id;
            }

            return (byte[])_discId.Clone();
        }
    }

    /// <summary>The UDF volume identifier, such as "THE_WHITEST_KIDS_U_KNOW_S1D1", or null.</summary>
    public string? VolumeId
    {
        get
        {
            if (!_volumeIdRead)
            {
                _volumeIdRead = true;
                var volId = new byte[33];
                var volSetId = new byte[128];
                if (LibDvdRead.DVDUDFVolumeInfo(Handle, volId, (uint)volId.Length, volSetId, (uint)volSetId.Length) == 0)
                {
                    int end = Array.IndexOf(volId, (byte)0);
                    string text = Encoding.ASCII.GetString(volId, 0, end < 0 ? volId.Length : end).Trim();
                    _volumeId = text.Length == 0 ? null : text;
                }
            }

            return _volumeId;
        }
    }

    private IntPtr Handle => _handle != IntPtr.Zero ? _handle : throw new ObjectDisposedException(nameof(DvdSource));

    /// <summary>Opens a disc. Throws <see cref="DiscOpenException"/> with a readable reason.</summary>
    public static DvdSource Open(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        bool isDevice = IsDevicePath(path);
        if (!isDevice && !File.Exists(path) && !Directory.Exists(path))
        {
            throw new DiscOpenException($"'{path}' does not exist.");
        }

        if (LibDvdNav.ProbeAvailability() is { } reason)
        {
            throw new DiscOpenException(reason);
        }

        IntPtr handle;
        try
        {
            handle = LibDvdRead.DVDOpen(path);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            throw new DiscOpenException("libdvdread could not be loaded: " + ex.Message, ex);
        }

        if (handle == IntPtr.Zero)
        {
            throw new DiscOpenException(isDevice
                ? $"'{path}' could not be opened. Is there a DVD in the drive, and may this user read the device?"
                : $"'{path}' could not be opened as a DVD-Video ISO image or VIDEO_TS folder.");
        }

        var source = new DvdSource(path, handle);
        try
        {
            // Every DVD-Video disc has a video manager; without one this is not a DVD-Video disc.
            _ = source.ReadInfoFile(0);
        }
        catch (DiscOpenException ex)
        {
            source.Dispose();
            throw new DiscOpenException($"'{path}' is not a DVD-Video disc: {ex.Message}", ex);
        }

        return source;
    }

    /// <summary>The whole IFO of the video manager (0) or a title set (1-99); falls back to the .BUP.</summary>
    public byte[] ReadInfoFile(int vts)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(vts);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(vts, 99);
        string name = vts == 0 ? "VIDEO_TS" : $"VTS_{vts:00}_0";
        string magic = vts == 0 ? "DVDVIDEO-VMG" : "DVDVIDEO-VTS";

        return TryReadWholeFile(vts, LibDvdRead.DomainInfoFile, magic)
            ?? TryReadWholeFile(vts, LibDvdRead.DomainInfoBackupFile, magic)
            ?? throw new DiscOpenException($"{name}.IFO and {name}.BUP are both missing or unreadable.");
    }

    /// <summary>The title VOBs of a title set (VTS_xx_1.VOB onwards) as one sector-addressed file.</summary>
    public VobSetReader OpenTitleVobs(int vts)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(vts, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(vts, 99);
        return OpenVobs(vts, LibDvdRead.DomainTitleVobs, $"VTS_{vts:00}_1.VOB");
    }

    /// <summary>The menu VOB of the video manager (0, VIDEO_TS.VOB) or of a title set (VTS_xx_0.VOB).</summary>
    public VobSetReader OpenMenuVobs(int vts)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(vts);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(vts, 99);
        return OpenVobs(vts, LibDvdRead.DomainMenuVobs, vts == 0 ? "VIDEO_TS.VOB" : $"VTS_{vts:00}_0.VOB");
    }

    public void Dispose()
    {
        if (_handle != IntPtr.Zero)
        {
            LibDvdRead.DVDClose(_handle);
            _handle = IntPtr.Zero;
        }
    }

    private VobSetReader OpenVobs(int vts, int domain, string name)
    {
        IntPtr file = LibDvdRead.DVDOpenFile(Handle, vts, domain);
        if (file == IntPtr.Zero)
        {
            throw new DiscOpenException($"{name} is missing or could not be opened.");
        }

        long size = LibDvdRead.DVDFileSize(file);
        if (size < 0)
        {
            LibDvdRead.DVDCloseFile(file);
            throw new DiscOpenException($"The size of {name} could not be read.");
        }

        return new VobSetReader(file, (int)Math.Min(size, int.MaxValue), name);
    }

    private byte[]? TryReadWholeFile(int vts, int domain, string magic)
    {
        IntPtr file = LibDvdRead.DVDOpenFile(Handle, vts, domain);
        if (file == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            long blocks = LibDvdRead.DVDFileSize(file);
            if (blocks <= 0 || blocks > 64 * 1024)
            {
                return null; // IFOs are at most a few MB
            }

            var data = new byte[blocks * LibDvdRead.BlockSize];
            long read = LibDvdRead.DVDReadBytes(file, data, data.Length);
            if (read < LibDvdRead.BlockSize || !Encoding.ASCII.GetString(data, 0, 12).Equals(magic, StringComparison.Ordinal))
            {
                return null;
            }

            return read == data.Length ? data : data[..(int)read];
        }
        finally
        {
            LibDvdRead.DVDCloseFile(file);
        }
    }

    private static bool IsDevicePath(string path)
        => path.StartsWith("/dev/", StringComparison.Ordinal)
           || (OperatingSystem.IsWindows() && path.Length is 2 or 3 && path[1] == ':' && (path.Length == 2 || path[2] is '\\' or '/'));
}

/// <summary>
/// A VOB set read by sector. Sector numbers are relative to the start of the set, which is how
/// the IFO's cell addresses count them.
/// </summary>
public sealed class VobSetReader : IDisposable
{
    private readonly string _name;
    private IntPtr _file;

    internal VobSetReader(IntPtr file, int sizeBlocks, string name)
    {
        _file = file;
        _name = name;
        SizeBlocks = sizeBlocks;
    }

    /// <summary>Size of the whole set in 2048-byte sectors.</summary>
    public int SizeBlocks { get; }

    /// <summary>Reads up to <paramref name="count"/> sectors into <paramref name="buffer"/>; returns sectors read.</summary>
    /// <exception cref="IOException">The disc could not be read at this sector.</exception>
    public int Read(int sector, int count, byte[] buffer)
    {
        ObjectDisposedException.ThrowIf(_file == IntPtr.Zero, this);
        ArgumentOutOfRangeException.ThrowIfNegative(sector);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        count = Math.Min(count, Math.Min(SizeBlocks - sector, buffer.Length / LibDvdRead.BlockSize));
        if (count <= 0)
        {
            return 0;
        }

        long read = LibDvdRead.DVDReadBlocks(_file, sector, count, buffer);
        if (read < 0)
        {
            throw new IOException($"Could not read {_name} at sector {sector} ({count} sectors).");
        }

        return (int)read;
    }

    public void Dispose()
    {
        if (_file != IntPtr.Zero)
        {
            LibDvdRead.DVDCloseFile(_file);
            _file = IntPtr.Zero;
        }
    }
}

/// <summary>The disc could not be opened or read; the message says why, for the user.</summary>
public sealed class DiscOpenException : Exception
{
    public DiscOpenException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}
