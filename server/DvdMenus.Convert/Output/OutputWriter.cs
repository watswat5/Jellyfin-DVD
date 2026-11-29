using System.Text.RegularExpressions;
using DvdMenus.Convert.Analysis;
using DvdMenus.Convert.Encoding;
using DvdMenus.Core.Disc;

namespace DvdMenus.Convert.Output;

/// <summary>Reads the bytes of one kept file of the source (raw sectors, or libdvdread for a drive's VOBs).</summary>
public interface IKeptFileSource
{
    /// <summary>Writes all <see cref="FileExtent.Blocks"/> sectors of <paramref name="file"/> to <paramref name="output"/>.</summary>
    void Copy(FileExtent file, Stream output, CancellationToken ct);
}

/// <summary>
/// Writes the converted folder:
/// <code>
/// &lt;out&gt;/VIDEO_TS/   IFO, BUP, VIDEO_TS.VOB, VTS_xx_0.VOB byte for byte; title VOBs of "original" titles
/// &lt;out&gt;/dvdmenus/   nav.bin, filesystem.bin, *.mkv, index.json (last)
/// </code>
/// Everything goes to <c>&lt;out&gt;.tmp</c>, which is renamed to <c>&lt;out&gt;</c> at the end, so a
/// half-written folder never shows up in a library.
/// </summary>
public static class OutputWriter
{
    private static readonly Regex TitleVob = new(@"^VTS_(\d\d)_([1-9])\.VOB$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Writes the folder; returns the index that was saved.</summary>
    /// <param name="titles">Every planned title, encoded (compressed) or with its entry (original).</param>
    /// <param name="filesystemSectors">Reads the filesystem sectors, in <see cref="SectorMap.FilesystemSectors"/> order.</param>
    /// <exception cref="IOException">The output exists already, or writing failed.</exception>
    public static ConvertedDisc Write(
        CompressionPlan plan,
        IReadOnlyList<EncodedTitle> titles,
        NavIndex.Builder nav,
        SectorMap map,
        IKeptFileSource kept,
        Action<int, byte[]> filesystemSectors,
        SourceInfo source,
        ConverterInfo converter,
        string outDir,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(titles);
        ArgumentNullException.ThrowIfNull(nav);
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(kept);
        ArgumentNullException.ThrowIfNull(filesystemSectors);
        outDir = Path.GetFullPath(outDir);
        if (Directory.Exists(outDir) || File.Exists(outDir))
        {
            throw new IOException($"{outDir} exists already.");
        }

        string tmp = outDir + ".tmp";
        if (Directory.Exists(tmp))
        {
            Directory.Delete(tmp, recursive: true);
        }

        string videoTs = Path.Combine(tmp, "VIDEO_TS");
        string menus = Path.Combine(tmp, "dvdmenus");
        Directory.CreateDirectory(videoTs);
        Directory.CreateDirectory(menus);

        var files = StoredFiles(map, titles.Select(t => t.Title).ToList());
        foreach (var f in files.Where(f => f.Stored == StoredAs.File))
        {
            ct.ThrowIfCancellationRequested();
            var extent = map.Files.First(x => x.Name == f.Name && x.FirstSector == f.FirstSector);
            using var output = File.Create(Path.Combine(videoTs, f.Name));
            kept.Copy(extent, output, ct);
        }

        using (var output = File.Create(Path.Combine(tmp, ConvertedDisc.NavFile)))
        {
            nav.Write(output);
        }

        using (var output = File.Create(Path.Combine(tmp, ConvertedDisc.FilesystemFile)))
        {
            var buffer = new byte[SourceImage.SectorSize];
            foreach (int lba in map.FilesystemSectors())
            {
                filesystemSectors(lba, buffer);
                output.Write(buffer);
            }
        }

        var index = new ConvertedDisc { Source = source, Converter = converter, Files = files };
        foreach (var t in titles)
        {
            if (t.File is not null)
            {
                File.Move(t.File, Path.Combine(menus, t.Title.FileName));
            }

            index.Titles.Add(t.Entry);
            foreach (int also in t.Title.AlsoPgcs)
            {
                index.Titles.Add(CopyFor(t.Entry, also));
            }
        }

        index.Titles.Sort((a, b) => a.Vts != b.Vts ? a.Vts.CompareTo(b.Vts) : a.Pgc.CompareTo(b.Pgc));
        var problems = index.Validate();
        if (problems.Count > 0)
        {
            throw new InvalidDataException("index.json would be invalid: " + string.Join("; ", problems));
        }

        index.Save(tmp);
        Directory.Move(tmp, outDir);
        return index;
    }

    /// <summary>
    /// Every file of the image and how it is stored: title VOBs as "nav", unless an original title has
    /// cells in them, then (and everything else) as "file".
    /// </summary>
    internal static List<StoredFile> StoredFiles(SectorMap map, IReadOnlyList<PlannedTitle> titles)
    {
        var originals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in titles.Where(t => t.Mode == TitleMode.Original))
        {
            var set = map.TitleVobSet(t.Vts);
            if (set.Count == 0)
            {
                continue;
            }

            int setStart = set[0].FirstSector;
            foreach (var cell in t.Runs.SelectMany(r => r.Cells))
            {
                foreach (var f in set)
                {
                    int first = f.FirstSector - setStart, last = first + f.Blocks - 1;
                    if (cell.FirstSector <= last && cell.LastSector >= first)
                    {
                        originals.Add(f.Name);
                    }
                }
            }
        }

        return map.Files.Select(f => new StoredFile
        {
            Name = f.Name,
            FirstSector = f.FirstSector,
            Blocks = f.Blocks,
            Stored = TitleVob.IsMatch(f.Name) && !originals.Contains(f.Name) ? StoredAs.Nav : StoredAs.File
        }).ToList();
    }

    private static ConvertedTitle CopyFor(ConvertedTitle e, int pgc) => new()
    {
        Vts = e.Vts,
        Pgc = pgc,
        File = e.File,
        Mode = e.Mode,
        Content = e.Content,
        Cells = e.Cells,
        Chapters = e.Chapters,
        Audio = e.Audio,
        Subtitles = e.Subtitles
    };
}

/// <summary>
/// Kept files from the source: raw image sectors for an ISO; for a drive, IFOs and BUPs raw and the
/// VOBs through libdvdread (which decrypts CSS), so the copies are what a decrypted image would hold.
/// </summary>
public sealed class KeptFileSource : IKeptFileSource
{
    private readonly SourceImage _image;
    private readonly Func<DvdSource> _openDvd;

    /// <param name="openDvd">Opens the disc through libdvdread (only used for a drive's VOBs).</param>
    public KeptFileSource(SourceImage image, Func<DvdSource> openDvd)
    {
        _image = image;
        _openDvd = openDvd;
    }

    /// <inheritdoc/>
    public void Copy(FileExtent file, Stream output, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(output);
        const int Chunk = 256;
        var buffer = new byte[Chunk * SourceImage.SectorSize];
        bool vob = file.Name.EndsWith(".VOB", StringComparison.OrdinalIgnoreCase);
        if (_image.ReadsVobsRaw || !vob)
        {
            for (int done = 0; done < file.Blocks;)
            {
                ct.ThrowIfCancellationRequested();
                int n = Math.Min(Chunk, file.Blocks - done);
                _image.Read(file.FirstSector + done, n, buffer);
                output.Write(buffer, 0, n * SourceImage.SectorSize);
                done += n;
            }

            return;
        }

        // A drive's VOB: through libdvdread, at the file's offset in its VOB set.
        var m = Regex.Match(file.Name, @"^(?:VTS_(\d\d)_(\d)|VIDEO_TS)\.VOB$", RegexOptions.IgnoreCase);
        if (!m.Success)
        {
            throw new IOException($"{file.Name}: not a VOB name libdvdread knows.");
        }

        int vts = m.Groups[1].Success ? int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : 0;
        int part = m.Groups[2].Success ? int.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture) : 0;
        using var dvd = _openDvd();
        using var reader = part == 0 ? dvd.OpenMenuVobs(vts) : dvd.OpenTitleVobs(vts);
        int offset = part <= 1 ? 0 : file.FirstSector - _image.Map.TitleVobSet(vts)[0].FirstSector;
        for (int done = 0; done < file.Blocks;)
        {
            ct.ThrowIfCancellationRequested();
            int got = reader.Read(offset + done, Math.Min(Chunk, file.Blocks - done), buffer);
            if (got <= 0)
            {
                throw new IOException($"{file.Name}: read failed at sector {done}.");
            }

            output.Write(buffer, 0, got * SourceImage.SectorSize);
            done += got;
        }
    }
}
