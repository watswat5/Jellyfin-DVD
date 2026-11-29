using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DvdMenus.Convert.Analysis;
using DvdMenus.Convert.Encoding;
using DvdMenus.Core.Disc;
using DvdMenus.Core.Disc.Ifo;

namespace DvdMenus.Convert.Commands;

/// <summary><c>analyse &lt;source&gt; [--json]</c>: what is on the disc and what <c>compress</c> would do with it.</summary>
public static class AnalyseCommand
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    /// <summary>Runs the command; returns a <see cref="Program"/> exit code.</summary>
    public static Task<int> RunAsync(CommandLine options, CancellationToken ct)
    {
        string source = options.Require(0, "<source>");
        bool json = options.Flag("json");
        var settings = new EncoderSettings
        {
            Codec = options.Value("codec") switch
            {
                null or "av1" => Codec.Av1,
                "h264" => Codec.H264,
                _ => throw new CommandLineException("--codec must be av1 or h264")
            },
            Languages = options.Value("languages") is { } langs
                ? langs.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(l => l.ToLowerInvariant()).ToHashSet()
                : null
        };

        CompressionPlan plan;
        try
        {
            using var src = DvdSource.Open(source);
            var progress = json || Console.IsErrorRedirected ? null : new ConsoleProgress();
            plan = DiscAnalyzer.Analyse(src, settings, progress, ct);
            progress?.Done();
        }
        catch (DiscOpenException ex)
        {
            Console.Error.WriteLine($"dvdmenus-convert: {ex.Message}");
            return Task.FromResult(Program.ExitSourceUnreadable);
        }
        catch (IOException ex)
        {
            Console.Error.WriteLine($"dvdmenus-convert: reading the disc failed: {ex.Message}");
            return Task.FromResult(Program.ExitSourceUnreadable);
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("dvdmenus-convert: cancelled");
            return Task.FromResult(Program.ExitUsage);
        }

        Console.Out.Write(json ? ToJson(plan, source) : ToText(plan, source));
        return Task.FromResult(Program.ExitOk);
    }

    /// <summary>The plan as a readable report.</summary>
    internal static string ToText(CompressionPlan plan, string source)
    {
        var sb = new StringBuilder();
        var inv = CultureInfo.InvariantCulture;
        sb.AppendLine(inv, $"Source     {source}");
        sb.AppendLine(inv, $"Volume     {plan.VolumeId ?? "(none)"}");
        sb.AppendLine(inv, $"Disc id    {System.Convert.ToHexStringLower(plan.DiscId)}");
        sb.AppendLine(inv, $"Titles     {plan.Vmg.Titles.Count} in the title table, {plan.Vmg.TitleSetCount} title sets");
        sb.AppendLine();

        sb.AppendLine("Title sets");
        foreach (var vts in plan.TitleSets)
        {
            var titlesHere = plan.Vmg.Titles.Where(t => t.Vts == vts.Number).Select(t => t.Number.ToString(inv)).ToList();
            string titleList = titlesHere.Count > 0 ? $"; title {string.Join(", ", titlesHere)}" : string.Empty;
            sb.AppendLine(inv,
                $"  VTS {vts.Number,2}  {VideoText(vts.Video)}  {vts.TitlePgcs.Count} PGCs, {vts.Audio.Count} audio, {vts.Subpictures.Count} subtitle streams{titleList}");
        }

        sb.AppendLine();
        sb.AppendLine(inv, $"Planned titles ({plan.Titles.Count})");
        foreach (var t in plan.Titles)
        {
            string also = t.AlsoPgcs.Count > 0 ? $" (also PGC {string.Join(", ", t.AlsoPgcs)})" : string.Empty;
            string titleNumbers = string.Join(", ", TitleNumbersFor(plan, t));
            string titleList = titleNumbers.Length > 0 ? $"  = title {titleNumbers}" : string.Empty;
            sb.AppendLine(inv, $"  {t.FileName}  VTS {t.Vts} PGC {t.Pgc}{also}{titleList}");
            int cellCount = t.Runs.Sum(r => r.Cells.Count);
            string mode = t.Mode == TitleMode.Original ? "ORIGINAL (buttons in title video)" : "compressed";
            string runs = t.Runs.Count == 1 ? "1 run" : $"{t.Runs.Count} runs";
            sb.AppendLine(inv,
                $"      {Duration(t.Duration)}  {t.ChapterStarts.Count} chapters  {cellCount} cells in {runs}  {mode}  content {t.Content.ToString().ToLowerInvariant()}");
            if (t.Runs.Count > 1)
            {
                sb.AppendLine(inv, $"      runs: {string.Join(" | ", t.Runs.Select(r => CellRange(r.CellNumbers)))}");
            }

            foreach (var a in t.Audio)
            {
                sb.AppendLine(inv, $"      audio {a.StreamId:x2}  {a.Lang6392}  {a.Title}{Flags(a)}");
            }

            foreach (var s in t.Subtitles)
            {
                sb.AppendLine(inv, $"      sub   {s.StreamId:x2}  {s.Lang6392}  {s.Title}{Flags(s)}");
            }
        }

        if (plan.Skipped.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine(inv, $"Skipped ({plan.Skipped.Count})");
            foreach (var s in plan.Skipped)
            {
                sb.AppendLine(inv, $"  VTS {s.Vts}{(s.Pgc > 0 ? $" PGC {s.Pgc}" : string.Empty)}: {s.Reason}");
            }
        }

        var total = plan.Titles.Aggregate(TimeSpan.Zero, (sum, t) => sum + t.Duration);
        sb.AppendLine();
        sb.AppendLine(inv, $"Total      {Duration(total)} of video in {plan.Titles.Count} files");
        sb.AppendLine(inv, $"Estimate   {plan.EstimatedBytes / 1e9:0.00} GB (rough: fixed bitrates until the codec measurements)");
        return sb.ToString();
    }

    /// <summary>The plan as JSON; VOBU lists are summarised, not dumped.</summary>
    internal static string ToJson(CompressionPlan plan, string source)
    {
        var doc = new
        {
            source,
            volumeId = plan.VolumeId,
            discId = System.Convert.ToHexStringLower(plan.DiscId),
            titleSetCount = plan.Vmg.TitleSetCount,
            discTitles = plan.Vmg.Titles.Select(t => new { number = t.Number, vts = t.Vts, vtsTitle = t.VtsTitle, chapters = t.Chapters, angles = t.Angles }),
            titleSets = plan.TitleSets.Select(v => new
            {
                vts = v.Number,
                video = v.Video,
                pgcs = v.TitlePgcs.Count,
                audio = v.Audio,
                subtitles = v.Subpictures
            }),
            titles = plan.Titles.Select(t => new
            {
                vts = t.Vts,
                pgc = t.Pgc,
                alsoPgcs = t.AlsoPgcs,
                discTitles = TitleNumbersFor(plan, t),
                file = t.FileName,
                mode = t.Mode,
                content = t.Content,
                durationMs = (long)t.Duration.TotalMilliseconds,
                chaptersMs = t.ChapterStarts.Select(c => (long)c.TotalMilliseconds),
                runs = t.Runs.Select(r => new
                {
                    cells = r.CellNumbers,
                    firstSector = r.Cells[0].FirstSector,
                    lastSector = r.Cells[^1].LastSector,
                    vobus = r.Vobus.Count,
                    firstPtm = r.Vobus.Count > 0 ? r.Vobus[0].StartPtm : (uint?)null,
                    lastPtm = r.Vobus.Count > 0 ? r.Vobus[^1].EndPtm : (uint?)null
                }),
                audio = t.Audio.Select(Track),
                subtitles = t.Subtitles.Select(Track),
                video = t.Video
            }),
            skipped = plan.Skipped,
            estimatedBytes = plan.EstimatedBytes,
            estimateIsRough = true
        };

        return JsonSerializer.Serialize(doc, JsonOptions) + Environment.NewLine;
    }

    private static object Track(PlannedTrack t) => new
    {
        id = $"0x{t.StreamId:x2}",
        logical = t.Logical,
        lang = t.Lang6392,
        title = t.Title,
        keep = t.Keep,
        @default = t.Default,
        forced = t.Forced
    };

    /// <summary>The numbers of the disc titles (TT_SRPT) whose first chapter is in this file's PGCs.</summary>
    private static List<int> TitleNumbersFor(CompressionPlan plan, PlannedTitle t)
    {
        var result = new List<int>();
        var vts = plan.TitleSets.FirstOrDefault(v => v.Number == t.Vts);
        if (vts is null)
        {
            return result;
        }

        foreach (var title in plan.Vmg.Titles.Where(x => x.Vts == t.Vts))
        {
            int index = title.VtsTitle - 1;
            if (index >= 0 && index < vts.PartOfTitle.Count && vts.PartOfTitle[index].Count > 0)
            {
                int pgc = vts.PartOfTitle[index][0].Pgc;
                if (pgc == t.Pgc || t.AlsoPgcs.Contains(pgc))
                {
                    result.Add(title.Number);
                }
            }
        }

        return result;
    }

    private static string Flags(PlannedTrack t)
    {
        var flags = new List<string>();
        if (t.Default)
        {
            flags.Add("default");
        }

        if (t.Forced)
        {
            flags.Add("forced");
        }

        if (!t.Keep)
        {
            flags.Add("dropped");
        }

        return flags.Count > 0 ? $"  [{string.Join(", ", flags)}]" : string.Empty;
    }

    private static string VideoText(VideoAttributes v)
        => $"{(v.Standard == VideoStandard.Pal ? "PAL" : "NTSC")} {v.Width}x{v.Height} {(v.Widescreen ? "16:9" : "4:3")}";

    private static string Duration(TimeSpan t)
        => t.ToString(t.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss", CultureInfo.InvariantCulture);

    private static string CellRange(IReadOnlyList<int> cells)
        => cells.Count == 1 ? $"cell {cells[0]}" : $"cells {cells[0]}-{cells[^1]}";

    /// <summary>A percentage on stderr while the title video is scanned.</summary>
    private sealed class ConsoleProgress : IProgress<double>
    {
        private int _last = -1;

        public void Report(double value)
        {
            int percent = (int)(value * 100);
            if (percent != _last)
            {
                _last = percent;
                Console.Error.Write($"\rscanning title video {percent,3}%");
            }
        }

        public void Done() => Console.Error.Write("\r                            \r");
    }
}
