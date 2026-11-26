using System.Runtime.InteropServices;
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

    public DvdVm(string path, string menuLanguage, string audioLanguage)
    {
        if (LibDvdNav.dvdnav_open(out _handle, path) != LibDvdNav.StatusOk || _handle == IntPtr.Zero)
        {
            _handle = IntPtr.Zero;
            throw new InvalidOperationException($"libdvdnav could not open '{path}'. Is it a DVD-Video image or folder?");
        }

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

    public long CurrentTimeMs => Math.Max(0, LibDvdNav.dvdnav_get_current_time(_handle) / 90);

    /// <summary>Reads the next block or event into <paramref name="buffer"/> (2048 bytes).</summary>
    public bool NextBlock(byte[] buffer, out int evt, out int len)
        => LibDvdNav.dvdnav_get_next_block(_handle, buffer, out evt, out len) == LibDvdNav.StatusOk;

    public (int Title, int Chapter) TitleInfo()
        => LibDvdNav.dvdnav_current_title_info(_handle, out int t, out int p) == LibDvdNav.StatusOk ? (t, p) : (0, 0);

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
    }

    private IntPtr Pci => LibDvdNav.dvdnav_get_current_nav_pci(_handle);

    private static bool Ok(int status) => status == LibDvdNav.StatusOk;
}
