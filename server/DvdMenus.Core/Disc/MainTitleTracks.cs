using DvdMenus.Core.Disc.Ifo;

namespace DvdMenus.Core.Disc;

/// <summary>
/// The audio and subtitle tracks of a disc's main title (its longest), named from the IFO files
/// ("English (AC-3 5.1)", "French"), for showing on the item page before the disc plays.
/// </summary>
public sealed record MainTitleTracks(IReadOnlyList<string> Audio, IReadOnlyList<string> Subtitles)
{
    public static readonly MainTitleTracks None = new([], []);

    /// <summary>Reads the tracks; <paramref name="readIfo"/> gives the bytes of IFO n (0 = VIDEO_TS.IFO).</summary>
    public static MainTitleTracks Read(Func<int, byte[]> readIfo)
    {
        try
        {
            var vmg = IfoReader.ReadVmg(readIfo(0));
            var titleSets = new Dictionary<int, VtsInfo?>();
            VtsInfo? bestVts = null;
            Pgc? best = null;
            TimeSpan bestLength = TimeSpan.Zero;
            foreach (var title in vmg.Titles)
            {
                if (!titleSets.TryGetValue(title.Vts, out var vts))
                {
                    try { vts = IfoReader.ReadVts(title.Vts, readIfo(title.Vts)); }
                    catch (Exception ex) when (ex is InvalidDataException or DiscOpenException or IOException) { vts = null; }
                    titleSets[title.Vts] = vts;
                }

                if (vts is null || title.VtsTitle < 1 || title.VtsTitle > vts.PartOfTitle.Count)
                {
                    continue;
                }

                // The title's length: every program chain its chapters use, each counted once.
                var pgcs = vts.PartOfTitle[title.VtsTitle - 1].Select(p => p.Pgc).Distinct()
                    .Where(n => n >= 1 && n <= vts.TitlePgcs.Count).Select(n => vts.TitlePgcs[n - 1]).ToList();
                if (pgcs.Count == 0)
                {
                    continue;
                }

                var length = pgcs.Aggregate(TimeSpan.Zero, (sum, p) => sum + p.PlaybackTime);
                if (best is null || length > bestLength)
                {
                    best = pgcs[0];
                    bestVts = vts;
                    bestLength = length;
                }
            }

            if (best is null || bestVts is null)
            {
                return None;
            }

            var audio = new List<string>();
            for (int i = 0; i < best.AudioControl.Count && i < bestVts.Audio.Count; i++)
            {
                if (best.AudioControl[i] is not null) { audio.Add(bestVts.Audio[i].Describe()); }
            }

            var subtitles = new List<string>();
            for (int i = 0; i < best.SubpictureControl.Count && i < bestVts.Subpictures.Count; i++)
            {
                if (best.SubpictureControl[i] is not null) { subtitles.Add(bestVts.Subpictures[i].Describe()); }
            }

            return new MainTitleTracks(audio.Distinct().ToList(), subtitles.Distinct().ToList());
        }
        catch (Exception ex) when (ex is InvalidDataException or DiscOpenException or IOException)
        {
            return None;
        }
    }
}
