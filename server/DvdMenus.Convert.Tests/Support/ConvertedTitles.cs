using System.Diagnostics;
using DvdMenus.Core.Disc;
using DvdMenus.Core.Disc.Ifo;
using DvdMenus.Core.Dvd;

namespace DvdMenus.Convert.Tests.Support;

/// <summary>
/// Adds compressed-title entries to the index.json of a folder made by
/// <see cref="ConvertedFolderBuilder"/>, worked out from the folder's own IFOs and nav.bin: the
/// chain's cells, one [sector, ms] pair per NAV pack and the chapters. File time runs on from cell
/// to cell by each cell's VOBU timestamps, which is what a file encoded from the cells in order
/// (<see cref="EncodeTitle"/>) has. Test support; the real writer is the converter's.
/// </summary>
internal static class ConvertedTitles
{
    private const int SectorSize = 2048;

    /// <summary>Builds the entry for chain <paramref name="pgc"/> of title set <paramref name="vts"/>, file <paramref name="file"/>.</summary>
    public static ConvertedTitle Describe(string folder, int vts, int pgc, string file)
    {
        var info = IfoReader.ReadVts(vts, File.ReadAllBytes(Path.Combine(folder, "VIDEO_TS", $"VTS_{vts:D2}_0.IFO")));
        var chain = info.TitlePgcs[pgc - 1];
        NavIndex nav;
        using (var stream = File.OpenRead(Path.Combine(folder, ConvertedDisc.NavFile)))
        {
            nav = NavIndex.Read(stream);
        }

        var sectors = nav.Sectors(vts);
        var pack = new byte[SectorSize];
        var title = new ConvertedTitle { Vts = vts, Pgc = pgc, File = file, Mode = TitleModes.Compressed, Content = "test" };
        long offset = 0;
        for (int i = 0; i < chain.Cells.Count; i++)
        {
            var cell = chain.Cells[i];
            var position = chain.CellPositions[i];
            var converted = new ConvertedCell
            {
                Cell = i + 1,
                VobId = position.VobId,
                CellId = position.CellId,
                FirstSector = cell.FirstSector,
                LastSector = cell.LastSector,
                FileStartMs = offset
            };

            uint? first = null;
            uint end = 0;
            foreach (int sector in sectors.Where(s => s >= cell.FirstSector && s <= cell.LastSector))
            {
                if (!nav.TryGet(vts, sector, pack) || NavPacket.TryParse(pack) is not { } p)
                {
                    continue;
                }

                first ??= p.VobuStartPtm;
                converted.Vobus.Add([sector, offset + ((p.VobuStartPtm - first.Value) / 90)]);
                end = Math.Max(end, p.VobuEndPtm);
            }

            converted.FileEndMs = first is null ? offset : offset + ((end - first.Value) / 90);
            offset = converted.FileEndMs;
            title.Cells.Add(converted);
        }

        // A chapter starts with the first cell of its program.
        foreach (int firstCell in chain.ProgramFirstCells)
        {
            title.Chapters.Add(title.Cells[firstCell - 1].FileStartMs);
        }

        return title;
    }

    /// <summary>Adds <paramref name="titles"/> to the folder's index.json.</summary>
    public static void Add(string folder, params ConvertedTitle[] titles)
    {
        var disc = ConvertedDisc.Load(folder);
        disc.Titles.AddRange(titles);
        disc.Save(folder);
    }

    /// <summary>
    /// Encodes a chain's cells, read from the ISO in order, into dvdmenus/&lt;file&gt; with ffmpeg:
    /// H.264 (veryfast), the first audio stream copied, and subtitle stream 0x20 copied when it
    /// is there. Quick and small, for the viewer; not what the converter makes.
    /// </summary>
    public static void EncodeTitle(string iso, string folder, ConvertedTitle title, string ffmpeg = "ffmpeg", bool subtitles = true)
    {
        var index = ConvertedDisc.Load(folder);
        var setStart = index.Files.Where(f => f.Name.Equals($"VTS_{title.Vts:D2}_1.VOB", StringComparison.OrdinalIgnoreCase)).Select(f => f.FirstSector).First();
        var output = Path.Combine(folder, "dvdmenus", title.File!);
        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        string[] args =
        [
            "-hide_banner", "-loglevel", "error", "-y", "-fflags", "+genpts", "-probesize", "50M", "-analyzeduration", "50M",
            "-f", "mpeg", "-i", "pipe:0",
            "-map", "0:v:0", "-map", "0:a:0", .. (subtitles ? new[] { "-map", "0:s?" } : []),
            "-c:v", "libx264", "-preset", "veryfast", "-crf", "23", "-g", "48", "-pix_fmt", "yuv420p",
            "-c:a", "copy", "-c:s", "copy", output
        ];
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var process = Process.Start(psi)!;
        var errors = process.StandardError.ReadToEndAsync();
        using (var input = process.StandardInput.BaseStream)
        using (var source = new FileStream(iso, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
        {
            var buffer = new byte[256 * SectorSize];
            try
            {
                foreach (var cell in title.Cells)
                {
                    source.Position = (long)(setStart + cell.FirstSector) * SectorSize;
                    long left = (long)(cell.LastSector - cell.FirstSector + 1) * SectorSize;
                    while (left > 0)
                    {
                        int n = (int)Math.Min(left, buffer.Length);
                        source.ReadExactly(buffer, 0, n);
                        input.Write(buffer, 0, n);
                        left -= n;
                    }
                }
            }
            catch (IOException)
            {
                // ffmpeg stopped reading; its error says why
            }
        }

        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException("ffmpeg failed: " + errors.Result);
        }
    }
}
