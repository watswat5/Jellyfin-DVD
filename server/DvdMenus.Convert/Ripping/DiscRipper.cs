using System.Diagnostics;
using DvdMenus.Core.Disc;

namespace DvdMenus.Convert.Ripping;

/// <summary>Where a rip stands.</summary>
public sealed record RipProgress(long SectorsDone, long Total, double MbPerSecond, int BadSectors);

/// <summary>A sector that could not be read and was written as zeros.</summary>
/// <param name="Sector">Sector number on the disc.</param>
/// <param name="File">The VIDEO_TS file it belongs to, or "(filesystem)".</param>
/// <param name="Offset">Byte offset inside that file (the sector's byte offset on the disc for "(filesystem)").</param>
public sealed record BadSector(long Sector, string File, long Offset);

/// <summary>The outcome of a rip.</summary>
public sealed record RipResult(string OutputPath, long Sectors, IReadOnlyList<BadSector> BadSectors, TimeSpan Elapsed);

/// <summary>The disc could not be ripped (cannot open, encrypted without libdvdcss, ...).</summary>
public sealed class RipException(string message) : Exception(message);

/// <summary>
/// Copies a disc to a decrypted ISO: every sector in order, each VOB file read with its own title
/// key. Unreadable sectors are retried, then written as zeros and listed.
/// </summary>
public sealed class DiscRipper
{
    private const int ChunkSectors = 512;
    private const int SectorSize = 2048;
    private const int Attempts = 4;

    /// <summary>Milliseconds to wait after the first failed attempt; it grows with each retry.</summary>
    public int RetryBackoffMs { get; init; } = 200;

    /// <summary>Rips <paramref name="device"/> (a drive or an image file) to <paramref name="outputIso"/>.</summary>
    public RipResult Rip(string device, string outputIso, bool resume, IProgress<RipProgress>? progress, CancellationToken ct)
    {
        using var css = LibDvdCss.Open(device);
        using var raw = css is null ? OpenRaw(device) : null;
        using ISectorSource source = css is not null ? new CssSource(css) : new RawSource(raw!);

        int total = Iso9660Reader.ReadVolumeSize(s => ReadOne(source, s, 0));
        var files = Iso9660Reader.ReadVideoTs(s => ReadOne(source, s, 0));
        var vobs = files.Where(f => f.Name.EndsWith(".VOB", StringComparison.OrdinalIgnoreCase)).ToList();

        if (css is null)
        {
            foreach (var vob in vobs)
            {
                // libdvdcss's own test: the PES scrambling-control bits of the first sector.
                if ((ReadOne(source, vob.FirstSector, 0)[0x14] & 0x30) != 0)
                {
                    throw new RipException(LibDvdCss.MissingMessage);
                }
            }
        }

        string part = outputIso + ".part";
        long start = 0;
        if (resume && File.Exists(part))
        {
            start = new FileInfo(part).Length / SectorSize;
        }

        var bad = new List<BadSector>();
        var clock = Stopwatch.StartNew();
        long pos = start;
        int vi = 0, keyed = -1;
        var buffer = new byte[SectorSize * ChunkSectors];

        using (var output = new FileStream(part, start > 0 ? FileMode.Open : FileMode.Create, FileAccess.Write))
        {
            output.SetLength(start * SectorSize);
            output.Seek(start * SectorSize, SeekOrigin.Begin);
            while (pos < total)
            {
                ct.ThrowIfCancellationRequested();
                while (vi < vobs.Count && vobs[vi].EndSector <= pos)
                {
                    vi++;
                }

                bool inVob = vi < vobs.Count && vobs[vi].FirstSector <= pos;
                int n, flags;
                if (inVob)
                {
                    if (keyed != vi)
                    {
                        keyed = vi;
                        if (source.Seek(vobs[vi].FirstSector, LibDvdCss.SeekKey) < 0)
                        {
                            Console.Error.WriteLine($"dvdmenus-convert: no title key for {vobs[vi].Name}");
                        }
                    }

                    n = (int)Math.Min(ChunkSectors, vobs[vi].EndSector - pos);
                    flags = LibDvdCss.ReadDecrypt;
                }
                else
                {
                    long next = vi < vobs.Count ? vobs[vi].FirstSector : total;
                    n = (int)Math.Min(ChunkSectors, Math.Min(next - pos, total - pos));
                    flags = 0;
                }

                ReadChunk(source, (int)pos, n, flags, buffer, files, bad, ct);
                output.Write(buffer, 0, n * SectorSize);
                pos += n;
                double seconds = clock.Elapsed.TotalSeconds;
                double rate = seconds > 0 ? (pos - start) * (double)SectorSize / seconds / 1e6 : 0;
                progress?.Report(new RipProgress(pos, total, rate, bad.Count));
            }
        }

        File.Move(part, outputIso, overwrite: true);
        return new RipResult(outputIso, total, bad, clock.Elapsed);
    }

    private static FileStream OpenRaw(string device)
    {
        try
        {
            return new FileStream(device, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, FileOptions.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new RipException($"cannot open {device}: {ex.Message}");
        }
    }

    private static byte[] ReadOne(ISectorSource source, int sector, int flags)
    {
        var data = new byte[SectorSize];
        source.Seek(sector, 0);
        if (source.Read(data, 1, flags) != 1)
        {
            throw new RipException($"cannot read sector {sector} of the disc");
        }

        return data;
    }

    /// <summary>Reads n sectors at pos into the buffer; per sector with retries if the bulk read falls short.</summary>
    private void ReadChunk(ISectorSource source, int pos, int n, int flags, byte[] buffer,
        IReadOnlyList<FileExtent> files, List<BadSector> bad, CancellationToken ct)
    {
        source.Seek(pos, 0);
        if (source.Read(buffer, n, flags) == n)
        {
            return;
        }

        var one = new byte[SectorSize];
        for (int i = 0; i < n; i++)
        {
            int sector = pos + i;
            bool ok = false;
            for (int attempt = 0; attempt < Attempts && !ok; attempt++)
            {
                source.Seek(sector, 0);
                if (source.Read(one, 1, flags) == 1)
                {
                    ok = true;
                }
                else
                {
                    ct.ThrowIfCancellationRequested();
                    Thread.Sleep(RetryBackoffMs * (attempt + 1));
                }
            }

            if (ok)
            {
                one.CopyTo(buffer, i * SectorSize);
            }
            else
            {
                Array.Clear(buffer, i * SectorSize, SectorSize);
                var file = files.FirstOrDefault(f => f.FirstSector <= sector && sector < f.EndSector);
                bad.Add(file is null
                    ? new BadSector(sector, "(filesystem)", sector * (long)SectorSize)
                    : new BadSector(sector, file.Name, (sector - file.FirstSector) * (long)SectorSize));
            }
        }
    }

    private interface ISectorSource : IDisposable
    {
        int Seek(int sector, int flags);

        int Read(byte[] buffer, int sectors, int flags);
    }

    private sealed class CssSource(LibDvdCss css) : ISectorSource
    {
        public int Seek(int sector, int flags) => css.Seek(sector, flags);

        public int Read(byte[] buffer, int sectors, int flags) => css.Read(buffer, sectors, flags);

        public void Dispose()
        {
        }
    }

    private sealed class RawSource(FileStream stream) : ISectorSource
    {
        public int Seek(int sector, int flags)
        {
            if (flags == 0)
            {
                stream.Seek(sector * (long)SectorSize, SeekOrigin.Begin);
            }

            return sector;
        }

        public int Read(byte[] buffer, int sectors, int flags)
        {
            int want = sectors * SectorSize;
            int got = 0;
            try
            {
                while (got < want)
                {
                    int r = stream.Read(buffer, got, want - got);
                    if (r <= 0)
                    {
                        break;
                    }

                    got += r;
                }
            }
            catch (IOException)
            {
                return -1;
            }

            return got == want ? sectors : -1;
        }

        public void Dispose()
        {
        }
    }
}
