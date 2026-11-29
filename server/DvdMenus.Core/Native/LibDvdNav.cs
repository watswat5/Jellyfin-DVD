using System.Reflection;
using System.Runtime.InteropServices;

namespace DvdMenus.Core.Native;

/// <summary>
/// Raw P/Invoke bindings for libdvdnav (https://www.videolan.org/developers/libdvdnav.html).
/// Only the calls the session pump needs are bound. All calls for one handle must come
/// from one thread at a time; <see cref="Dvd.DvdVm"/> is the safe wrapper.
/// </summary>
internal static class LibDvdNav
{
    private const string Lib = "dvdnav";

    public const int StatusOk = 1;
    public const int BlockSize = 2048;

    // dvdnav_events.h
    public const int EventBlockOk = 0;
    public const int EventNop = 1;
    public const int EventStillFrame = 2;
    public const int EventSpuStreamChange = 3;
    public const int EventAudioStreamChange = 4;
    public const int EventVtsChange = 5;
    public const int EventCellChange = 6;
    public const int EventNavPacket = 7;
    public const int EventStop = 8;
    public const int EventHighlight = 9;
    public const int EventSpuClutChange = 10;
    public const int EventHopChannel = 12;
    public const int EventWait = 13;

    // DVDMenuID_t
    public const int MenuEscape = 0;
    public const int MenuTitle = 2;
    public const int MenuRoot = 3;
    public const int MenuSubpicture = 4;
    public const int MenuAudio = 5;
    public const int MenuAngle = 6;
    public const int MenuPart = 7;

    private static readonly string[] Candidates =
    [
        "libdvdnav.so.4", "libdvdnav.so",          // Linux
        "libdvdnav.4.dylib", "libdvdnav.dylib",    // macOS
        "libdvdnav-4.dll", "dvdnav.dll", "libdvdnav.dll" // Windows
    ];

    static LibDvdNav()
    {
        NativeLibrary.SetDllImportResolver(typeof(LibDvdNav).Assembly, Resolve);
    }

    private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? path)
    {
        if (name != Lib)
        {
            return IntPtr.Zero;
        }

        return TryLoad(assembly, path, out var handle) ? handle : IntPtr.Zero;
        // IntPtr.Zero falls through to the default probing, which raises DllNotFoundException
    }

    /// <summary>Returns null when the library loads, otherwise a human-readable reason.</summary>
    public static string? ProbeAvailability()
    {
        if (TryLoad(typeof(LibDvdNav).Assembly, null, out _))
        {
            return null;
        }

        return BundledPath(typeof(LibDvdNav).Assembly) is { } bundled
            ? $"libdvdnav could not be loaded from {bundled} or from the system."
            : $"This plugin has no libdvdnav for {RuntimeInformation.RuntimeIdentifier} ({RuntimeInformation.ProcessArchitecture}). " +
              "Install libdvdnav on the server (Debian/Ubuntu: apt install libdvdnav4) and restart.";
    }

    /// <summary>The copy shipped in the plugin's <c>runtimes/&lt;rid&gt;/native</c> folder wins over a system one.</summary>
    private static bool TryLoad(Assembly assembly, DllImportSearchPath? path, out IntPtr handle)
    {
        if (BundledPath(assembly) is { } bundled && NativeLibrary.TryLoad(bundled, out handle))
        {
            return true;
        }

        foreach (var candidate in Candidates)
        {
            if (NativeLibrary.TryLoad(candidate, assembly, path, out handle))
            {
                return true;
            }
        }

        handle = IntPtr.Zero;
        return false;
    }

    private static string? BundledPath(Assembly assembly)
    {
        string arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            _ => string.Empty
        };
        (string os, string file) = OperatingSystem.IsWindows() ? ("win", "libdvdnav-4.bin") // not .dll: Jellyfin would try to load it as an assembly
            : OperatingSystem.IsMacOS() ? ("osx", "libdvdnav.4.dylib")
            : OperatingSystem.IsLinux() ? ("linux", "libdvdnav.so.4")
            : (string.Empty, string.Empty);
        string directory = Path.GetDirectoryName(assembly.Location) ?? string.Empty;
        if (arch.Length == 0 || os.Length == 0 || directory.Length == 0)
        {
            return null;
        }

        string candidate = Path.Combine(directory, "runtimes", $"{os}-{arch}", "native", file);
        return File.Exists(candidate) ? candidate : null;
    }

    /// <summary>
    /// Frees memory libdvdnav allocated with malloc. On Windows that is the C runtime's heap, not
    /// the one <see cref="Marshal.FreeHGlobal"/> uses; the bundled DLL is built against msvcrt.
    /// </summary>
    public static void Free(IntPtr memory)
    {
        if (OperatingSystem.IsWindows())
        {
            MsvcrtFree(memory);
        }
        else
        {
            Marshal.FreeHGlobal(memory); // free() on Linux and macOS
        }
    }

    [DllImport("msvcrt", EntryPoint = "free", CallingConvention = CallingConvention.Cdecl)]
    private static extern void MsvcrtFree(IntPtr memory);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dvdnav_open(out IntPtr handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    /// <summary>
    /// libdvdread's <c>dvd_reader_stream_cb</c> (libdvdnav's <c>dvdnav_stream_cb</c>): three C function
    /// pointers that read a disc image from somewhere other than a path. Each gets the <c>priv</c>
    /// pointer given to <see cref="dvdnav_open_stream"/> as its first argument.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct DvdReaderStreamCb
    {
        /// <summary><c>int pf_seek(void *priv, uint64_t pos)</c>: absolute position in bytes; 0 on success, non-zero on error.</summary>
        public IntPtr Seek;

        /// <summary><c>int pf_read(void *priv, void *buffer, int bytes)</c>: bytes read (0 at the end), negative on error.</summary>
        public IntPtr Read;

        /// <summary>
        /// <c>int pf_readv(void *priv, void *iovec, int count)</c>: fills <c>count</c> <c>struct iovec</c>
        /// entries; total bytes read, negative on error. Only libdvdcss calls it.
        /// </summary>
        public IntPtr ReadV;
    }

    /// <summary>
    /// Opens a disc image read through callbacks. <paramref name="priv"/> must not be null.
    /// libdvdnav copies the struct, but the functions and <paramref name="priv"/> must stay valid
    /// until <see cref="dvdnav_close"/>.
    /// </summary>
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dvdnav_open_stream(out IntPtr handle, IntPtr priv, IntPtr streamCb);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dvdnav_close(IntPtr self);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr dvdnav_err_to_string(IntPtr self);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dvdnav_set_readahead_flag(IntPtr self, int flag);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dvdnav_set_PGC_positioning_flag(IntPtr self, int flag);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dvdnav_get_next_block(IntPtr self, byte[] buffer, out int evt, out int len);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dvdnav_still_skip(IntPtr self);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dvdnav_wait_skip(IntPtr self);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dvdnav_menu_call(IntPtr self, int menu);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dvdnav_go_up(IntPtr self);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dvdnav_prev_pg_search(IntPtr self);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dvdnav_next_pg_search(IntPtr self);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dvdnav_get_number_of_titles(IntPtr self, out int titles);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dvdnav_get_number_of_parts(IntPtr self, int title, out int parts);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dvdnav_current_title_info(IntPtr self, out int title, out int part);

    /// <summary>Title, program chain and program the VM is in. pgcn is set even when the title is unknown.</summary>
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dvdnav_current_title_program(IntPtr self, out int title, out int pgcn, out int pgn);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dvdnav_get_position(IntPtr self, out uint pos, out uint len);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dvdnav_sector_search(IntPtr self, long offset, int origin);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern long dvdnav_get_current_time(IntPtr self);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dvdnav_get_current_highlight(IntPtr self, out int button);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr dvdnav_get_current_nav_pci(IntPtr self);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dvdnav_button_activate(IntPtr self, IntPtr pci);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dvdnav_upper_button_select(IntPtr self, IntPtr pci);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dvdnav_lower_button_select(IntPtr self, IntPtr pci);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dvdnav_left_button_select(IntPtr self, IntPtr pci);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dvdnav_right_button_select(IntPtr self, IntPtr pci);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dvdnav_button_select(IntPtr self, IntPtr pci, int button);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dvdnav_button_select_and_activate(IntPtr self, IntPtr pci, int button);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dvdnav_mouse_select(IntPtr self, IntPtr pci, int x, int y);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dvdnav_mouse_activate(IntPtr self, IntPtr pci, int x, int y);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dvdnav_menu_language_select(IntPtr self, [MarshalAs(UnmanagedType.LPUTF8Str)] string code);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dvdnav_audio_language_select(IntPtr self, [MarshalAs(UnmanagedType.LPUTF8Str)] string code);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dvdnav_spu_language_select(IntPtr self, [MarshalAs(UnmanagedType.LPUTF8Str)] string code);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern sbyte dvdnav_get_active_audio_stream(IntPtr self);

    // The same naming quirk as the subpicture call below: logical in, physical out (or -1).
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern sbyte dvdnav_get_audio_logical_stream(IntPtr self, byte logical);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern ushort dvdnav_audio_stream_to_lang(IntPtr self, byte logical);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern ushort dvdnav_audio_stream_format(IntPtr self, byte logical);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern ushort dvdnav_audio_stream_channels(IntPtr self, byte logical);

    // *times is allocated with malloc and must be freed by the caller.
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint dvdnav_describe_title_chapters(IntPtr self, int title, out IntPtr times, out ulong duration);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dvdnav_part_play(IntPtr self, int title, int part);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dvdnav_jump_to_sector_by_time(IntPtr self, ulong timeInPtsTicks, int mode);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dvdnav_time_search(IntPtr self, ulong timeInPtsTicks);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern sbyte dvdnav_get_active_spu_stream(IntPtr self);

    // Despite its name this takes a logical stream number and returns the physical one (or -1).
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern sbyte dvdnav_get_spu_logical_stream(IntPtr self, byte logical);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern ushort dvdnav_spu_stream_to_lang(IntPtr self, byte logical);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern sbyte dvdnav_is_domain_fp(IntPtr self);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern sbyte dvdnav_is_domain_vmgm(IntPtr self);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern sbyte dvdnav_is_domain_vtsm(IntPtr self);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern sbyte dvdnav_is_domain_vts(IntPtr self);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    public static extern int dvdnav_get_video_resolution(IntPtr self, out uint width, out uint height);
}
