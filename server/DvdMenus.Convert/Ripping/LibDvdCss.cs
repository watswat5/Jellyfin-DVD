using System.Runtime.InteropServices;

namespace DvdMenus.Convert.Ripping;

/// <summary>
/// The system's libdvdcss, loaded at run time. It is never bundled: when it is missing, unencrypted
/// discs still rip and encrypted ones fail with a message that says what to install.
/// </summary>
public sealed unsafe class LibDvdCss : IDisposable
{
    /// <summary>Flag for <c>dvdcss_seek</c>: find the title key of the file that starts here.</summary>
    public const int SeekKey = 2;

    /// <summary>Flag for <c>dvdcss_read</c>: decrypt what is read.</summary>
    public const int ReadDecrypt = 1;

    /// <summary>Shown when an encrypted disc needs the library and it is not installed.</summary>
    public const string MissingMessage =
        "this disc is CSS-encrypted and libdvdcss is not installed. Install your distribution's libdvdcss " +
        "package (for example libdvd-pkg or libdvdcss2) and try again; this project does not ship libdvdcss.";

    private static readonly string[] Candidates =
        ["libdvdcss.so.2", "libdvdcss.so", "libdvdcss.2.dylib", "libdvdcss-2.dll"];

    private static readonly Lazy<nint> Library = new(LoadLibrary);

    private readonly delegate* unmanaged[Cdecl]<nint, nint> _close;
    private readonly delegate* unmanaged[Cdecl]<nint, int, int, int> _seek;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, int, int, int> _read;
    private readonly delegate* unmanaged[Cdecl]<nint, nint> _error;
    private readonly delegate* unmanaged[Cdecl]<nint, int> _isScrambled;
    private nint _handle;

    private LibDvdCss(nint handle, nint lib)
    {
        _handle = handle;
        _close = (delegate* unmanaged[Cdecl]<nint, nint>)NativeLibrary.GetExport(lib, "dvdcss_close");
        _seek = (delegate* unmanaged[Cdecl]<nint, int, int, int>)NativeLibrary.GetExport(lib, "dvdcss_seek");
        _read = (delegate* unmanaged[Cdecl]<nint, nint, int, int, int>)NativeLibrary.GetExport(lib, "dvdcss_read");
        _error = (delegate* unmanaged[Cdecl]<nint, nint>)NativeLibrary.GetExport(lib, "dvdcss_error");
        _isScrambled = (delegate* unmanaged[Cdecl]<nint, int>)NativeLibrary.GetExport(lib, "dvdcss_is_scrambled");
    }

    /// <summary>True when a libdvdcss could be loaded.</summary>
    public static bool IsAvailable => Library.Value != 0;

    /// <summary>Opens a device or image file; null when the library is missing or the open fails.</summary>
    public static LibDvdCss? Open(string device)
    {
        nint lib = Library.Value;
        if (lib == 0)
        {
            return null;
        }

        var open = (delegate* unmanaged[Cdecl]<nint, nint>)NativeLibrary.GetExport(lib, "dvdcss_open");
        nint path = Marshal.StringToCoTaskMemUTF8(device);
        try
        {
            nint handle = open(path);
            return handle == 0 ? null : new LibDvdCss(handle, lib);
        }
        finally
        {
            Marshal.FreeCoTaskMem(path);
        }
    }

    /// <summary>Seeks to a sector; with <see cref="SeekKey"/> it also fetches that file's title key. Negative on failure.</summary>
    public int Seek(int sector, int flags) => _seek(_handle, sector, flags);

    /// <summary>Reads whole sectors into <paramref name="buffer"/>; returns how many were read, negative on failure.</summary>
    public int Read(Span<byte> buffer, int sectors, int flags)
    {
        fixed (byte* p = buffer)
        {
            return _read(_handle, (nint)p, sectors, flags);
        }
    }

    /// <summary>The last error text of the library.</summary>
    public string Error() => Marshal.PtrToStringUTF8(_error(_handle)) ?? "";

    /// <summary>True when the disc is scrambled (CSS-encrypted).</summary>
    public bool IsScrambled() => _isScrambled(_handle) > 0;

    /// <inheritdoc />
    public void Dispose()
    {
        if (_handle != 0)
        {
            _close(_handle);
            _handle = 0;
        }
    }

    private static nint LoadLibrary()
    {
        foreach (string name in Candidates)
        {
            if (NativeLibrary.TryLoad(name, out nint lib))
            {
                return lib;
            }
        }

        return 0;
    }
}
