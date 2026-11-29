using DvdMenus.Convert.Ripping;
using DvdMenus.Core.Disc;

namespace DvdMenus.Convert.Output;

/// <summary>
/// The raw sectors of the source: an ISO file, or a drive's block device read directly. The
/// filesystem sectors and the IFOs are never encrypted, so they can be read without libdvdcss.
/// The VOBs of a drive can be (CSS); they are read through libdvdread instead (see
/// <see cref="ReadsVobsRaw"/>).
/// </summary>
public sealed class SourceImage : IDisposable
{
    /// <summary>Bytes per sector.</summary>
    public const int SectorSize = 2048;

    private readonly FileStream _stream;

    private SourceImage(string path, FileStream stream, bool isDevice, SectorMap map)
    {
        Path = path;
        _stream = stream;
        IsDevice = isDevice;
        Map = map;
    }

    /// <summary>The path opened.</summary>
    public string Path { get; }

    /// <summary>True for an optical drive.</summary>
    public bool IsDevice { get; }

    /// <summary>
    /// True when the VOB sectors can be copied raw (an ISO, which is decrypted). For a drive they
    /// are read through libdvdread, which decrypts them.
    /// </summary>
    public bool ReadsVobsRaw => !IsDevice;

    /// <summary>Where every file of the image lies, from its ISO 9660 directory.</summary>
    public SectorMap Map { get; }

    /// <summary>
    /// Opens an ISO or a drive. A VIDEO_TS folder has no image: that is refused with a clear message.
    /// </summary>
    /// <exception cref="DiscOpenException">The source is a folder, or has no readable ISO 9660 directory.</exception>
    public static SourceImage Open(string path)
    {
        if (Directory.Exists(path))
        {
            throw new DiscOpenException(
                $"'{path}' is a folder. compress needs an ISO image or a drive: the converted folder keeps the disc's " +
                "filesystem sectors, which a VIDEO_TS folder does not have. Make an ISO first (dvdmenus-convert rip, or mkisofs -dvd-video).");
        }

        bool isDevice = path.StartsWith("/dev/", StringComparison.Ordinal)
                        || (OperatingSystem.IsWindows() && path.Length is 2 or 3 && path[1] == ':');
        FileStream stream;
        try
        {
            string open = OperatingSystem.IsWindows() && isDevice ? $@"\\.\{path[..2]}" : path;
            stream = new FileStream(open, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, FileOptions.RandomAccess);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new DiscOpenException($"'{path}' could not be read: {ex.Message}", ex);
        }

        try
        {
            byte[] Read(int lba)
            {
                var b = new byte[SectorSize];
                ReadAt(stream, lba, 1, b);
                return b;
            }

            int size = Iso9660Reader.ReadVolumeSize(Read);
            var files = Iso9660Reader.ReadVideoTs(Read);
            if (files.Count == 0)
            {
                throw new DiscOpenException($"'{path}' has no VIDEO_TS directory in its ISO 9660 filesystem.");
            }

            if (!isDevice && stream.Length < (long)size * SectorSize)
            {
                throw new DiscOpenException($"'{path}' is truncated: the volume has {size} sectors but the file only {stream.Length / SectorSize}.");
            }

            return new SourceImage(path, stream, isDevice, new SectorMap(size, files));
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or IOException)
        {
            stream.Dispose();
            throw new DiscOpenException($"'{path}': the ISO 9660 directory could not be read: {ex.Message}", ex);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>Reads <paramref name="count"/> sectors at <paramref name="lba"/> into <paramref name="buffer"/>.</summary>
    /// <exception cref="IOException">Short read.</exception>
    public void Read(int lba, int count, byte[] buffer)
    {
        lock (_stream)
        {
            ReadAt(_stream, lba, count, buffer);
        }
    }

    /// <inheritdoc/>
    public void Dispose() => _stream.Dispose();

    private static void ReadAt(FileStream stream, int lba, int count, byte[] buffer)
    {
        int bytes = count * SectorSize;
        int done = 0;
        while (done < bytes)
        {
            int n = RandomAccess.Read(stream.SafeFileHandle, buffer.AsSpan(done, bytes - done), ((long)lba * SectorSize) + done);
            if (n <= 0)
            {
                throw new IOException($"short read at sector {lba + (done / SectorSize)}");
            }

            done += n;
        }
    }
}
