namespace DvdMenus.Core.Disc.Ifo;

/// <summary>Parses IFO files from their raw bytes. Pure functions, unit tested with fixture files.</summary>
public static class IfoReader
{
    public static VmgInfo ReadVmg(ReadOnlySpan<byte> ifo) => throw new NotImplementedException();

    public static VtsInfo ReadVts(int number, ReadOnlySpan<byte> ifo) => throw new NotImplementedException();

    /// <summary>Decodes a BCD dvd_time_t (hours, minutes, seconds, frames with the frame-rate flag).</summary>
    public static TimeSpan DecodeTime(uint bcd) => throw new NotImplementedException();
}
