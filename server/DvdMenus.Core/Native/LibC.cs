using System.Runtime.InteropServices;

namespace DvdMenus.Core.Native;

/// <summary>
/// The few POSIX calls needed for named pipes (FIFOs), which .NET has no API for.
/// Only used on Linux and macOS, where the plugin runs.
/// </summary>
internal static class LibC
{
    private const string Lib = "libc";

    private const int ORdOnly = 0;
    private const int ONonBlock = 0x800; // Linux; macOS uses 0x4 (see NonBlock)

    [DllImport(Lib, EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int MkFifoNative(string path, uint mode);

    [DllImport(Lib, EntryPoint = "open", SetLastError = true)]
    private static extern int OpenNative(string path, int flags);

    [DllImport(Lib, EntryPoint = "close", SetLastError = true)]
    private static extern int CloseNative(int fd);

    private static int NonBlock => OperatingSystem.IsMacOS() ? 0x4 : ONonBlock;

    /// <summary>Creates a FIFO readable and writable by the owner only.</summary>
    public static void MkFifo(string path)
    {
        if (MkFifoNative(path, Convert.ToUInt32("600", 8)) != 0)
        {
            throw new IOException($"mkfifo {path} failed (errno {Marshal.GetLastPInvokeError()})");
        }
    }

    /// <summary>
    /// Opens and closes the read end without blocking. A writer stuck in open() because the
    /// reader never came (ffmpeg died first) returns once a reader has existed, so this frees it.
    /// </summary>
    public static void TouchReadEnd(string path)
    {
        int fd = OpenNative(path, ORdOnly | NonBlock);
        if (fd >= 0)
        {
            CloseNative(fd);
        }
    }
}
