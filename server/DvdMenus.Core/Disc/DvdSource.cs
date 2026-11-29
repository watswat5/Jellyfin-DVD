namespace DvdMenus.Core.Disc;

/// <summary>
/// An open DVD (ISO image, VIDEO_TS folder or drive) read through libdvdread. Drives are decrypted
/// by libdvdread when the system has libdvdcss. Not thread-safe: each job opens its own.
/// </summary>
public sealed class DvdSource : IDisposable
{
    /// <summary>Opens a disc. Throws <see cref="DiscOpenException"/> with a readable reason.</summary>
    public static DvdSource Open(string path) => throw new NotImplementedException();

    public string Path => throw new NotImplementedException();

    /// <summary>16-byte MD5 of the disc's IFO files (libdvdread's DVDDiscID).</summary>
    public byte[] DiscId => throw new NotImplementedException();

    /// <summary>The UDF volume identifier, such as "THE_WHITEST_KIDS_U_KNOW_S1D1", or null.</summary>
    public string? VolumeId => throw new NotImplementedException();

    /// <summary>The whole IFO of the video manager (0) or a title set (1-99); falls back to the .BUP.</summary>
    public byte[] ReadInfoFile(int vts) => throw new NotImplementedException();

    /// <summary>The title VOBs of a title set (VTS_xx_1.VOB onwards) as one sector-addressed file.</summary>
    public VobSetReader OpenTitleVobs(int vts) => throw new NotImplementedException();

    /// <summary>The menu VOB of the video manager (0, VIDEO_TS.VOB) or of a title set (VTS_xx_0.VOB).</summary>
    public VobSetReader OpenMenuVobs(int vts) => throw new NotImplementedException();

    public void Dispose() => throw new NotImplementedException();
}

/// <summary>
/// A VOB set read by sector. Sector numbers are relative to the start of the set, which is how
/// the IFO's cell addresses count them.
/// </summary>
public sealed class VobSetReader : IDisposable
{
    public int SizeBlocks => throw new NotImplementedException();

    /// <summary>Reads up to <paramref name="count"/> sectors into <paramref name="buffer"/>; returns sectors read.</summary>
    public int Read(int sector, int count, byte[] buffer) => throw new NotImplementedException();

    public void Dispose() => throw new NotImplementedException();
}

public sealed class DiscOpenException : Exception
{
    public DiscOpenException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}
