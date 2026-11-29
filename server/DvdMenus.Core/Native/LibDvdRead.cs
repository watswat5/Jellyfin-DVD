using System.Runtime.InteropServices;

namespace DvdMenus.Core.Native;

/// <summary>
/// libdvdread's file-level API. The bundled libdvdnav has libdvdread linked in and exports these,
/// so they bind to the same library (and the same resolver) as <see cref="LibDvdNav"/>.
/// <see cref="Disc.DvdSource"/> is the safe wrapper.
/// </summary>
internal static class LibDvdRead
{
    private const string Lib = "dvdnav";

    // dvd_read_domain_t
    public const int DomainInfoFile = 0;
    public const int DomainInfoBackupFile = 1;
    public const int DomainMenuVobs = 2;
    public const int DomainTitleVobs = 3;

    public const int BlockSize = 2048;

    static LibDvdRead()
    {
        // Make sure LibDvdNav's static constructor has installed the resolver for "dvdnav".
        _ = LibDvdNav.ProbeAvailability();
    }

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr DVDOpen([MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern void DVDClose(IntPtr dvd);

    /// <param name="titleNum">0 for the video manager (VIDEO_TS.*), otherwise the title set number.</param>
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr DVDOpenFile(IntPtr dvd, int titleNum, int domain);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern void DVDCloseFile(IntPtr file);

    /// <summary>Reads <paramref name="count"/> blocks at block <paramref name="offset"/> of a VOB set. Returns blocks read.</summary>
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern nint DVDReadBlocks(IntPtr file, int offset, nint count, byte[] buffer);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern nint DVDReadBytes(IntPtr file, byte[] buffer, nint size);

    /// <summary>Size of an opened file in blocks, or -1.</summary>
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern nint DVDFileSize(IntPtr file);

    /// <summary>Fills <paramref name="discId"/> (16 bytes) with the MD5 of the disc's IFO files.</summary>
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int DVDDiscID(IntPtr dvd, byte[] discId);

    /// <summary>The UDF volume identifier (up to 32 bytes) and volume set id (128 bytes).</summary>
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int DVDUDFVolumeInfo(IntPtr dvd, byte[] volId, uint volIdSize, byte[] volSetId, uint volSetIdSize);
}
