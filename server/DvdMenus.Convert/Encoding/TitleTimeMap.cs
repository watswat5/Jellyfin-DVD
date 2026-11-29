using DvdMenus.Convert.Analysis;
using DvdMenus.Core.Disc;
using DvdMenus.Core.Disc.Ifo;

namespace DvdMenus.Convert.Encoding;

/// <summary>Where one encoded part sits in the joined file.</summary>
/// <param name="OffsetMs">Sum of the actual durations of the parts before it (ffprobe), which is where the concat demuxer puts it.</param>
/// <param name="FirstPts">The input PTS (90 kHz) that became time 0 of the part.</param>
/// <param name="StartTimeMs">The part file's own start_time (ffprobe), which the concat demuxer subtracts.</param>
public sealed record PartTiming(long OffsetMs, long FirstPts, long StartTimeMs);

/// <summary>
/// Turns NAV-pack times into file times: the cells, VOBU map and chapters of a title's index.json
/// entry. Pure, so it is unit tested.
/// </summary>
public static class TitleTimeMap
{
    /// <summary>Keyframe times for a part: the start of each cell of the run, in part time.</summary>
    /// <param name="origin">The input PTS that becomes time 0 of the part (<see cref="FeedResult.FirstPts"/>); the run's first VOBU start when null.</param>
    public static List<TimeSpan> KeyframeTimes(CellRun run, long? origin = null)
    {
        ArgumentNullException.ThrowIfNull(run);
        var result = new List<TimeSpan> { TimeSpan.Zero };
        if (run.Vobus.Count == 0)
        {
            return result;
        }

        long first = origin ?? run.Vobus[0].StartPtm;
        foreach (var cell in run.Cells.Skip(1))
        {
            int i = run.Vobus.ToList().FindIndex(x => x.Sector >= cell.FirstSector && x.Sector <= cell.LastSector);
            if (i < 0)
            {
                continue;
            }

            var v = run.Vobus[i];

            var t = TimeSpan.FromSeconds(Math.Max(0, v.StartPtm - first) / 90000.0);
            if (t > result[^1])
            {
                result.Add(t);
            }
        }

        return result;
    }

    /// <summary>The index.json entry of a compressed title from its parts' timings.</summary>
    /// <param name="pgc">The title's PGC (for each cell's VOB and cell id).</param>
    public static ConvertedTitle Compressed(PlannedTitle t, Pgc pgc, IReadOnlyList<PartTiming> parts)
    {
        ArgumentNullException.ThrowIfNull(t);
        ArgumentNullException.ThrowIfNull(parts);
        if (parts.Count != t.Runs.Count)
        {
            throw new ArgumentException($"{t.Runs.Count} runs but {parts.Count} part timings.", nameof(parts));
        }

        long Ms(int run, long ptm)
        {
            var p = parts[run];
            long ms = p.OffsetMs + (long)Math.Round((ptm - p.FirstPts) / 90.0) - p.StartTimeMs;
            return Math.Max(p.OffsetMs, ms);
        }

        var entry = Entry(t, pgc, Ms);
        entry.File = t.FileName;
        entry.Mode = TitleModes.Compressed;
        return entry;
    }

    /// <summary>The index.json entry of a title kept as MPEG-2: times are title times from the NAV packs.</summary>
    public static ConvertedTitle Original(PlannedTitle t, Pgc pgc)
    {
        ArgumentNullException.ThrowIfNull(t);
        var offsets = new long[t.Runs.Count];
        long offset = 0;
        for (int i = 0; i < t.Runs.Count; i++)
        {
            offsets[i] = offset;
            var v = t.Runs[i].Vobus;
            if (v.Count > 0)
            {
                offset += Math.Max(0, ((long)v[^1].EndPtm - v[0].StartPtm) / 90);
            }
        }

        long Ms(int run, long ptm)
        {
            var v = t.Runs[run].Vobus;
            return v.Count == 0 ? offsets[run] : offsets[run] + Math.Max(0, (ptm - v[0].StartPtm) / 90);
        }

        var entry = Entry(t, pgc, Ms);
        entry.File = null;
        entry.Mode = TitleModes.Original;
        return entry;
    }

    private static ConvertedTitle Entry(PlannedTitle t, Pgc pgc, Func<int, long, long> ms)
    {
        ArgumentNullException.ThrowIfNull(pgc);
        var labels = TrackLabeler.Label(t);
        var entry = new ConvertedTitle
        {
            Vts = t.Vts,
            Pgc = t.Pgc,
            Content = ContentName(t.Content),
            Audio = Tracks(t.Audio, labels, 'a'),
            Subtitles = Tracks(t.Subtitles, labels, 's')
        };

        // Title-time start of every cell (as DiscAnalyzer counts chapters) and its file-time start.
        var cellStarts = new List<(TimeSpan Title, long File)>();
        var titleTime = TimeSpan.Zero;
        long lastMs = 0;
        for (int r = 0; r < t.Runs.Count; r++)
        {
            var run = t.Runs[r];
            for (int c = 0; c < run.Cells.Count; c++)
            {
                var cell = run.Cells[c];
                int number = run.CellNumbers[c];
                var position = number - 1 < pgc.CellPositions.Count ? pgc.CellPositions[number - 1] : new CellPosition(0, 0);
                var converted = new ConvertedCell
                {
                    Cell = number,
                    VobId = position.VobId,
                    CellId = position.CellId,
                    FirstSector = cell.FirstSector,
                    LastSector = cell.LastSector
                };

                var vobus = run.Vobus.Where(v => v.Sector >= cell.FirstSector && v.Sector <= cell.LastSector).ToList();
                if (vobus.Count > 0)
                {
                    converted.FileStartMs = Math.Max(lastMs, ms(r, vobus[0].StartPtm));
                    long prev = converted.FileStartMs;
                    foreach (var v in vobus)
                    {
                        long at = Math.Max(prev, ms(r, v.StartPtm));
                        converted.Vobus.Add([v.Sector, at]);
                        prev = at;
                    }

                    converted.Vobus[0][1] = converted.FileStartMs;
                    converted.FileEndMs = Math.Max(prev, ms(r, vobus[^1].EndPtm));
                }
                else
                {
                    converted.FileStartMs = lastMs;
                    converted.FileEndMs = lastMs;
                }

                lastMs = converted.FileEndMs;
                cellStarts.Add((titleTime, converted.FileStartMs));
                titleTime += cell.PlaybackTime;
                entry.Cells.Add(converted);
            }
        }

        foreach (var start in t.ChapterStarts)
        {
            long at;
            int exact = cellStarts.FindIndex(c => c.Title == start);
            if (exact >= 0)
            {
                at = cellStarts[exact].File;
            }
            else
            {
                // Not on a cell start (should not happen): the last cell before it, plus the rest.
                var before = cellStarts.LastOrDefault(c => c.Title <= start);
                at = before.File + (long)(start - before.Title).TotalMilliseconds;
            }

            if (entry.Chapters.Count == 0 || at > entry.Chapters[^1])
            {
                entry.Chapters.Add(entry.Chapters.Count == 0 ? 0 : at);
            }
        }

        if (entry.Chapters.Count == 0)
        {
            entry.Chapters.Add(0);
        }

        return entry;
    }

    /// <summary>The content type as index.json spells it.</summary>
    public static string ContentName(ContentType c) => c switch
    {
        ContentType.Film => "film",
        ContentType.SoftTelecine => "softTelecine",
        ContentType.Progressive => "progressive",
        ContentType.Interlaced => "interlaced",
        ContentType.Mixed => "mixed",
        _ => "unknown"
    };

    /// <summary>The kept tracks of one kind with the labels the file gets (so index.json and the file agree).</summary>
    private static List<ConvertedTrack> Tracks(IReadOnlyList<PlannedTrack> tracks, IReadOnlyList<StreamLabel> labels, char kind)
    {
        var kept = tracks.Where(x => x.Keep).ToList();
        var mine = labels.Where(l => l.Kind == kind).OrderBy(l => l.OutputIndex).ToList();
        return kept.Select((p, i) => new ConvertedTrack
        {
            Id = $"0x{p.StreamId:x2}",
            Lang = i < mine.Count ? mine[i].Language : "und",
            Title = i < mine.Count ? mine[i].Title : p.Title,
            Default = i < mine.Count && mine[i].Default,
            Forced = i < mine.Count && mine[i].Forced
        }).ToList();
    }
}
