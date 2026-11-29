using System.Runtime.InteropServices;
using DvdMenus.Core.Disc;
using DvdMenus.Core.Native;

namespace DvdMenus.Core.Dvd;

public enum DvdDomain
{
    FirstPlay,
    Menu,
    Title,
    Unknown
}

/// <summary>
/// Thin, typed wrapper around one libdvdnav handle. Not thread-safe: the owning
/// <see cref="DvdSession"/> calls it from its pump thread only.
/// </summary>
public sealed class DvdVm : IDisposable
{
    private IntPtr _handle;
    private VirtualDiscStream? _stream;

    public DvdVm(string path, string menuLanguage, string audioLanguage)
    {
        if (LibDvdNav.dvdnav_open(out _handle, path) != LibDvdNav.StatusOk || _handle == IntPtr.Zero)
        {
            _handle = IntPtr.Zero;
            throw new InvalidOperationException($"libdvdnav could not open '{path}'. Is it a DVD-Video image or folder?");
        }

        Configure(menuLanguage, audioLanguage);
    }

    private DvdVm(IntPtr handle, VirtualDiscStream stream, string menuLanguage, string audioLanguage)
    {
        _handle = handle;
        _stream = stream;
        Configure(menuLanguage, audioLanguage);
    }

    /// <summary>
    /// Opens a converted folder: libdvdnav reads the image <paramref name="disc"/> rebuilds through
    /// stream callbacks. The disc must be used by this VM only and stay open until the VM is
    /// disposed; the caller disposes it afterwards.
    /// </summary>
    public static DvdVm OpenStream(VirtualDisc disc, string menuLanguage, string audioLanguage)
    {
        var stream = new VirtualDiscStream(disc);
        try
        {
            if (LibDvdNav.dvdnav_open_stream(out IntPtr handle, stream.Priv, stream.Callbacks) != LibDvdNav.StatusOk || handle == IntPtr.Zero)
            {
                throw new InvalidOperationException("libdvdnav could not open the converted disc.", disc.LastStreamError);
            }

            return new DvdVm(handle, stream, menuLanguage, audioLanguage);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private void Configure(string menuLanguage, string audioLanguage)
    {
        // We pace the stream ourselves and want position info for the whole title.
        LibDvdNav.dvdnav_set_readahead_flag(_handle, 0);
        LibDvdNav.dvdnav_set_PGC_positioning_flag(_handle, 1);
        LibDvdNav.dvdnav_menu_language_select(_handle, menuLanguage);
        LibDvdNav.dvdnav_audio_language_select(_handle, audioLanguage);
        LibDvdNav.dvdnav_spu_language_select(_handle, audioLanguage);
    }

    public string LastError
    {
        get
        {
            var p = LibDvdNav.dvdnav_err_to_string(_handle);
            return p == IntPtr.Zero ? "unknown error" : Marshal.PtrToStringUTF8(p) ?? "unknown error";
        }
    }

    public DvdDomain Domain
    {
        get
        {
            if (LibDvdNav.dvdnav_is_domain_vts(_handle) != 0)
            {
                return DvdDomain.Title;
            }

            if (LibDvdNav.dvdnav_is_domain_vmgm(_handle) != 0 || LibDvdNav.dvdnav_is_domain_vtsm(_handle) != 0)
            {
                return DvdDomain.Menu;
            }

            return LibDvdNav.dvdnav_is_domain_fp(_handle) != 0 ? DvdDomain.FirstPlay : DvdDomain.Unknown;
        }
    }

    /// <summary>1-based number of the highlighted button, 0 when none.</summary>
    public int CurrentButton
        => LibDvdNav.dvdnav_get_current_highlight(_handle, out int b) == LibDvdNav.StatusOk ? b : 0;

    /// <summary>Physical audio stream (0-7) the VM has selected, or -1.</summary>
    public int ActiveAudioStream => LibDvdNav.dvdnav_get_active_audio_stream(_handle);

    /// <summary>
    /// The subpicture (subtitle) stream the disc has selected: its physical number (0-31), and
    /// whether the disc wants it hidden so that only "forced" subtitles show. Null when none.
    /// </summary>
    public (int Physical, bool ForcedOnly)? ActiveSubpicture
    {
        get
        {
            sbyte raw = LibDvdNav.dvdnav_get_active_spu_stream(_handle);
            if (raw == -1)
            {
                return null;
            }

            return (raw & 0x1F, (raw & 0x80) != 0);
        }
    }

    public long CurrentTimeMs => Math.Max(0, LibDvdNav.dvdnav_get_current_time(_handle) / 90);

    /// <summary>Reads the next block or event into <paramref name="buffer"/> (2048 bytes).</summary>
    public bool NextBlock(byte[] buffer, out int evt, out int len)
        => LibDvdNav.dvdnav_get_next_block(_handle, buffer, out evt, out len) == LibDvdNav.StatusOk;

    /// <summary>Number of titles on the disc (0 if unknown).</summary>
    public int TitleCount
        => LibDvdNav.dvdnav_get_number_of_titles(_handle, out int n) == LibDvdNav.StatusOk ? n : 0;

    /// <summary>Number of chapters (parts) of a title (0 if there is no such title).</summary>
    public int ChapterCount(int title)
        => LibDvdNav.dvdnav_get_number_of_parts(_handle, title, out int n) == LibDvdNav.StatusOk ? n : 0;

    public (int Title, int Chapter) TitleInfo()
        => LibDvdNav.dvdnav_current_title_info(_handle, out int t, out int p) == LibDvdNav.StatusOk ? (t, p) : (0, 0);

    /// <summary>
    /// The program chain (within its title set) and program being played. Also set for PGCs no
    /// title points at directly (a "play all" chain reached through NextPgc); 0 when unknown.
    /// </summary>
    public (int Pgc, int Program) CurrentProgram()
    {
        int pgcn = 0;
        int pgn = 0;
        int status = LibDvdNav.dvdnav_current_title_program(_handle, out _, out pgcn, out pgn);
        return status == LibDvdNav.StatusOk || pgcn > 0 ? (Math.Max(0, pgcn), Math.Max(0, pgn)) : (0, 0);
    }

    /// <summary>
    /// Jumps to a sector of the current program chain, counted as libdvdnav's PGC positioning
    /// counts (cell lengths added up, skipping the non-first cells of angle blocks). Lands on the
    /// VOBU that holds that sector.
    /// </summary>
    public bool SeekPgcSector(long offset) => Ok(LibDvdNav.dvdnav_sector_search(_handle, offset, 0 /* SEEK_SET */));

    public (uint Pos, uint Len) Position()
        => LibDvdNav.dvdnav_get_position(_handle, out uint pos, out uint len) == LibDvdNav.StatusOk ? (pos, len) : (0, 0);

    public (int Width, int Height) VideoResolution()
    {
        if (LibDvdNav.dvdnav_get_video_resolution(_handle, out uint w, out uint h) == LibDvdNav.StatusOk && w > 0 && h > 0)
        {
            return ((int)w, (int)h);
        }

        return (720, 480);
    }

    /// <summary>Physical stream carrying logical subtitle track <paramref name="logical"/>, or -1.</summary>
    public int SubpicturePhysical(int logical)
        => LibDvdNav.dvdnav_get_spu_logical_stream(_handle, (byte)logical);

    /// <summary>Two-letter language of a logical subtitle track, or null when the disc does not say.</summary>
    public string? SubpictureLanguage(int logical)
        => LanguageCode(LibDvdNav.dvdnav_spu_stream_to_lang(_handle, (byte)logical));

    private static string? LanguageCode(ushort code)
    {
        char a = (char)(code >> 8);
        char b = (char)(code & 0xFF);
        return char.IsAsciiLetter(a) && char.IsAsciiLetter(b) ? string.Concat(a, b).ToLowerInvariant() : null;
    }

    /// <summary>Physical stream carrying logical audio track <paramref name="logical"/> (0-7), or -1.</summary>
    public int AudioPhysical(int logical)
        => LibDvdNav.dvdnav_get_audio_logical_stream(_handle, (byte)logical);

    public string? AudioLanguage(int logical)
        => LanguageCode(LibDvdNav.dvdnav_audio_stream_to_lang(_handle, (byte)logical));

    /// <summary>"ac3", "mpeg", "lpcm", "dts", "sdds" or null.</summary>
    public string? AudioFormat(int logical)
        => LibDvdNav.dvdnav_audio_stream_format(_handle, (byte)logical) switch
        {
            0 => "ac3",
            2 or 3 => "mpeg",
            4 => "lpcm",
            6 => "dts",
            7 => "sdds",
            _ => null
        };

    public int AudioChannels(int logical)
    {
        int channels = LibDvdNav.dvdnav_audio_stream_channels(_handle, (byte)logical);
        return channels is > 0 and <= 8 ? channels : 0;
    }

    /// <summary>
    /// Length of a title and where each of its chapters starts, in milliseconds.
    /// Null when the disc does not describe the title.
    /// </summary>
    public (long DurationMs, long[] ChapterStartsMs)? DescribeTitle(int title)
    {
        uint count = LibDvdNav.dvdnav_describe_title_chapters(_handle, title, out IntPtr times, out ulong duration);
        if (count == 0 || times == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            // libdvdnav reports the time at which each chapter ends; the last one is the
            // title's length. Chapter 1 starts at zero, chapter n+1 where chapter n ends.
            var starts = new long[count];
            for (int i = 1; i < count; i++)
            {
                starts[i] = Marshal.ReadInt64(times, (i - 1) * 8) / 90;
            }

            return ((long)(duration / 90), starts);
        }
        finally
        {
            LibDvdNav.Free(times);
        }
    }

    public bool PlayChapter(int title, int chapter) => Ok(LibDvdNav.dvdnav_part_play(_handle, title, chapter));

    /// <summary>Jumps to a time within the current title, as closely as the disc's tables allow.</summary>
    public bool SeekTime(long timeMs)
    {
        ulong ticks = (ulong)Math.Max(0, timeMs) * 90;
        return Ok(LibDvdNav.dvdnav_jump_to_sector_by_time(_handle, ticks, 0))
            || Ok(LibDvdNav.dvdnav_time_search(_handle, ticks));
    }

    public void StillSkip() => LibDvdNav.dvdnav_still_skip(_handle);

    public void WaitSkip() => LibDvdNav.dvdnav_wait_skip(_handle);

    public bool Up() => Ok(LibDvdNav.dvdnav_upper_button_select(_handle, Pci));

    public bool Down() => Ok(LibDvdNav.dvdnav_lower_button_select(_handle, Pci));

    public bool Left() => Ok(LibDvdNav.dvdnav_left_button_select(_handle, Pci));

    public bool Right() => Ok(LibDvdNav.dvdnav_right_button_select(_handle, Pci));

    public bool Activate() => Ok(LibDvdNav.dvdnav_button_activate(_handle, Pci));

    public bool SelectButton(int button, bool activate)
        => Ok(activate
            ? LibDvdNav.dvdnav_button_select_and_activate(_handle, Pci, button)
            : LibDvdNav.dvdnav_button_select(_handle, Pci, button));

    public bool Pointer(int x, int y, bool activate)
        => Ok(activate
            ? LibDvdNav.dvdnav_mouse_activate(_handle, Pci, x, y)
            : LibDvdNav.dvdnav_mouse_select(_handle, Pci, x, y));

    public bool MenuCall(int menuId) => Ok(LibDvdNav.dvdnav_menu_call(_handle, menuId));

    public bool GoUp() => Ok(LibDvdNav.dvdnav_go_up(_handle));

    public bool NextChapter() => Ok(LibDvdNav.dvdnav_next_pg_search(_handle));

    public bool PreviousChapter() => Ok(LibDvdNav.dvdnav_prev_pg_search(_handle));

    public bool SeekFraction(double fraction)
    {
        var (_, len) = Position();
        if (len == 0)
        {
            return false;
        }

        long target = (long)(Math.Clamp(fraction, 0, 0.999) * len);
        return Ok(LibDvdNav.dvdnav_sector_search(_handle, target, 0 /* SEEK_SET */));
    }

    public void Dispose()
    {
        if (_handle != IntPtr.Zero)
        {
            LibDvdNav.dvdnav_close(_handle);
            _handle = IntPtr.Zero;
        }

        // Only after dvdnav_close: closing may still read through the callbacks.
        _stream?.Dispose();
        _stream = null;
    }

    private IntPtr Pci => LibDvdNav.dvdnav_get_current_nav_pci(_handle);

    private static bool Ok(int status) => status == LibDvdNav.StatusOk;
}
