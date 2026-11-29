using System.Globalization;
using System.Text.RegularExpressions;
using DvdMenus.Core.Disc;
using DvdMenus.Core.Dvd;

namespace DvdMenus.Convert.Tests.Support;

/// <summary>What <see cref="ConvertedFolderBuilder"/> wrote.</summary>
internal sealed record BuiltFolder(string Folder, long IsoBytes, long VideoTsBytes, long NavBytes, long FilesystemBytes, long IndexBytes, int NavPacks)
{
    public long TotalBytes => VideoTsBytes + NavBytes + FilesystemBytes + IndexBytes;
}

/// <summary>
/// Makes a converted folder from an ISO without encoding anything: IFOs, BUPs and menu VOBs are
/// copied to VIDEO_TS/, the NAV packs of every title VOB set go to nav.bin, every sector outside
/// the VIDEO_TS files goes to filesystem.bin, and index.json lists the files with no titles.
/// Test support; the real writer is the converter's OutputWriter.
/// </summary>
internal static partial class ConvertedFolderBuilder
{
    private const int SectorSize = Iso9660.SectorSize;
    private const int ChunkSectors = 1024;

    public static BuiltFolder Build(string isoPath, string outFolder)
    {
        using var iso = new FileStream(isoPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
        int totalSectors = checked((int)(iso.Length / SectorSize));
        var (volumeId, isoFiles) = Iso9660.ReadVideoTs(iso);

        // Empty files (a title set without a menu has a zero-length VTS_xx_0.VOB) own no sectors.
        var files = isoFiles.Where(f => f.Blocks > 0).ToList();
        var map = new SectorMap(totalSectors, files.Select(f => new FileExtent(f.Name, f.FirstSector, f.Blocks)));

        var videoTs = Path.Combine(outFolder, "VIDEO_TS");
        Directory.CreateDirectory(videoTs);
        Directory.CreateDirectory(Path.Combine(outFolder, "dvdmenus"));

        var disc = new ConvertedDisc
        {
            Source = new SourceInfo { VolumeId = volumeId, Sectors = totalSectors },
            Converter = new ConverterInfo { Version = "test-support" }
        };
        var nav = new NavIndex.Builder();
        var buffer = new byte[ChunkSectors * SectorSize];
        long videoTsBytes = 0;
        int packs = 0;

        foreach (var f in map.Files)
        {
            var title = TitleVobName().Match(f.Name);
            disc.Files.Add(new StoredFile
            {
                Name = f.Name,
                FirstSector = f.FirstSector,
                Blocks = f.Blocks,
                Stored = title.Success ? StoredAs.Nav : StoredAs.File
            });

            if (!title.Success)
            {
                using var copy = File.Create(Path.Combine(videoTs, f.Name));
                CopySectors(iso, f.FirstSector, f.Blocks, buffer, (_, data) => copy.Write(data));
                videoTsBytes += copy.Length;
                continue;
            }

            // Sector numbers in nav.bin count from the start of VTS_xx_1.VOB, as the IFOs do.
            int vts = int.Parse(title.Groups[1].ValueSpan, CultureInfo.InvariantCulture);
            int setStart = map.TitleVobSet(vts)[0].FirstSector;
            CopySectors(iso, f.FirstSector, f.Blocks, buffer, (first, data) =>
            {
                for (int i = 0; i < data.Length / SectorSize; i++)
                {
                    var sector = data.Slice(i * SectorSize, SectorSize);
                    if (PsBlock.Classify(sector).Kind == PsBlockKind.Nav)
                    {
                        nav.Add(vts, first + i - setStart, sector);
                        packs++;
                    }
                }
            });
        }

        var navPath = Path.Combine(outFolder, ConvertedDisc.NavFile);
        using (var stream = new FileStream(navPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
        {
            nav.Write(stream);
        }

        // filesystem.bin: the sectors in no file, in increasing order (see VirtualDisc).
        var filesystemPath = Path.Combine(outFolder, ConvertedDisc.FilesystemFile);
        using (var stream = new FileStream(filesystemPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
        {
            var sector = new byte[SectorSize];
            foreach (int lba in map.FilesystemSectors())
            {
                long offset = (long)lba * SectorSize;
                if (iso.Position != offset)
                {
                    iso.Position = offset;
                }

                iso.ReadExactly(sector);
                stream.Write(sector);
            }
        }

        disc.Save(outFolder);
        return new BuiltFolder(
            outFolder,
            iso.Length,
            videoTsBytes,
            new FileInfo(navPath).Length,
            new FileInfo(filesystemPath).Length,
            new FileInfo(Path.Combine(outFolder, ConvertedDisc.IndexFile)).Length,
            packs);
    }

    [GeneratedRegex(@"^VTS_(\d\d)_[1-9]\.VOB$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TitleVobName();

    private delegate void SectorSink(int firstSector, ReadOnlySpan<byte> data);

    private static void CopySectors(FileStream iso, int firstSector, int blocks, byte[] buffer, SectorSink sink)
    {
        iso.Position = (long)firstSector * SectorSize;
        for (int done = 0; done < blocks;)
        {
            int n = Math.Min(blocks - done, buffer.Length / SectorSize);
            var data = buffer.AsSpan(0, n * SectorSize);
            iso.ReadExactly(data);
            sink(firstSector + done, data);
            done += n;
        }
    }
}
