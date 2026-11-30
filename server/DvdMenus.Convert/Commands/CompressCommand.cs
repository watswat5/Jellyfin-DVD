using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using DvdMenus.Convert.Analysis;
using DvdMenus.Convert.Encoding;
using DvdMenus.Convert.Output;
using DvdMenus.Convert.Pipeline;
using DvdMenus.Core.Disc;

namespace DvdMenus.Convert.Commands;

/// <summary>
/// <c>compress &lt;source&gt; &lt;out&gt; [options]</c>: the converted folder ("Compressed"). Analyses the
/// disc, detects each title's content type, encodes the titles (resumable through the work
/// folder), writes the folder and checks it.
/// </summary>
public static class CompressCommand
{
    /// <summary>Where ffmpeg is looked for after --ffmpeg and $DVDMENUS_FFMPEG.</summary>
    public const string JellyfinFfmpeg = "/usr/lib/jellyfin-ffmpeg/ffmpeg";

    /// <summary>Runs the command; returns a <see cref="Program"/> exit code.</summary>
    public static Task<int> RunAsync(CommandLine options, CancellationToken ct) => RunAsync(options, null, null, ct);

    /// <summary>
    /// Runs the command with progress going to <paramref name="report"/> and error messages to
    /// <paramref name="errors"/> (by default the console); returns a <see cref="Program"/> exit code.
    /// </summary>
    public static async Task<int> RunAsync(CommandLine options, ProgressReporter? report, TextWriter? errors, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);
        errors ??= Console.Error;
        string source = options.Require(0, "<source>");
        string outDir = Path.GetFullPath(options.Require(1, "<out folder>"));
        bool json = options.Flag("json");
        bool dryRun = options.Flag("dry-run");
        var settings = ParseSettings(options);
        report ??= new ProgressReporter(json);
        var clock = Stopwatch.StartNew();

        if (!dryRun && (Directory.Exists(outDir) || File.Exists(outDir)))
        {
            errors.WriteLine($"dvdmenus-convert: {outDir} exists already; remove it or choose another folder");
            return Program.ExitUsage;
        }

        string? ffmpegVersion = await FfmpegProcess.VersionAsync(settings.FfmpegPath, ct).ConfigureAwait(false);
        if (ffmpegVersion is null && !dryRun)
        {
            errors.WriteLine($"dvdmenus-convert: ffmpeg not found or not runnable ({settings.FfmpegPath}); give --ffmpeg <path>");
            return Program.ExitUsage;
        }

        if (ffmpegVersion is not null && await MissingEncoderAsync(settings, ct).ConfigureAwait(false) is { } missing)
        {
            errors.WriteLine($"dvdmenus-convert: {settings.FfmpegPath} has no {missing} encoder (jellyfin-ffmpeg has it)");
            return Program.ExitUsage;
        }

        SourceImage image;
        DvdSource src;
        try
        {
            image = SourceImage.Open(source);
            src = DvdSource.Open(source);
        }
        catch (DiscOpenException ex)
        {
            errors.WriteLine($"dvdmenus-convert: {ex.Message}");
            return Program.ExitSourceUnreadable;
        }

        using (image)
        using (src)
        {
            string workDir = Path.GetFullPath(options.Value("work") ?? outDir + ".work");
            try
            {
                var only = options.Value("titles")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(n => Path.GetFileNameWithoutExtension(n)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                return await CompressAsync(source, outDir, workDir, settings, options.Flag("keep-work"), dryRun, only, ffmpegVersion, image, src, report, clock, ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                errors.WriteLine($"dvdmenus-convert: cancelled; the work folder {workDir} is kept, rerun the same command to resume");
                return Program.ExitEncodeFailed;
            }
            catch (DiscOpenException ex)
            {
                errors.WriteLine($"dvdmenus-convert: {ex.Message}");
                return Program.ExitSourceUnreadable;
            }
            catch (FfmpegException ex)
            {
                errors.WriteLine($"dvdmenus-convert: {ex.Message}");
                errors.WriteLine($"dvdmenus-convert: the work folder {workDir} is kept; rerun to resume");
                return Program.ExitEncodeFailed;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                errors.WriteLine($"dvdmenus-convert: {ex.Message}");
                return Program.ExitEncodeFailed;
            }
        }
    }

    /// <summary>The encoder settings from the command line, with ffmpeg resolved.</summary>
    internal static EncoderSettings ParseSettings(CommandLine options)
    {
        var settings = new EncoderSettings
        {
            Codec = options.Value("codec") switch
            {
                null or "av1" => Codec.Av1,
                "h264" => Codec.H264,
                _ => throw new CommandLineException("--codec must be av1 or h264")
            },
            Crf = options.Int("crf"),
            Grain = options.Value("grain") is { } g ? GrainSetting.Parse(g) : GrainSetting.AutoGrain,
            Languages = options.Value("languages") is { } langs
                ? langs.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(l => l.ToLowerInvariant()).ToHashSet()
                : null,
            Jobs = options.Int("jobs") ?? 1,
            FfmpegPath = ResolveFfmpeg(options.Value("ffmpeg"), Environment.GetEnvironmentVariable("DVDMENUS_FFMPEG"), File.Exists)
        };

        if (options.Int("preset") is int preset)
        {
            settings = settings.Codec == Codec.Av1
                ? settings with { Preset = preset is >= 0 and <= 13 ? preset : throw new CommandLineException("--preset must be 0-13 for av1") }
                : throw new CommandLineException("--preset is only for av1 (x264 uses \"slow\")");
        }

        if (settings.Jobs < 1)
        {
            throw new CommandLineException("--jobs must be at least 1");
        }

        return settings;
    }

    /// <summary>--ffmpeg, then $DVDMENUS_FFMPEG, then jellyfin-ffmpeg, then "ffmpeg" on PATH.</summary>
    internal static string ResolveFfmpeg(string? option, string? environment, Func<string, bool> exists)
    {
        ArgumentNullException.ThrowIfNull(exists);
        if (!string.IsNullOrWhiteSpace(option))
        {
            return option;
        }

        if (!string.IsNullOrWhiteSpace(environment))
        {
            return environment;
        }

        return exists(JellyfinFfmpeg) ? JellyfinFfmpeg : "ffmpeg";
    }

    private static async Task<string?> MissingEncoderAsync(EncoderSettings settings, CancellationToken ct)
    {
        var encoders = await FfmpegProcess.EncodersAsync(settings.FfmpegPath, ct).ConfigureAwait(false);
        string video = settings.Codec == Codec.Av1 ? "libsvtav1" : "libx264";
        return new[] { video, "dvdsub", "flac" }.FirstOrDefault(e => !encoders.Contains(e));
    }

    private static async Task<int> CompressAsync(
        string source,
        string outDir,
        string workDir,
        EncoderSettings settings,
        bool keepWork,
        bool dryRun,
        IReadOnlySet<string>? only,
        string? ffmpegVersion,
        SourceImage image,
        DvdSource src,
        ProgressReporter report,
        Stopwatch clock,
        CancellationToken ct)
    {
        string version = typeof(CompressCommand).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";
        string discId = System.Convert.ToHexStringLower(src.DiscId);

        report.Info($"analysing {source}");
        var nav = new NavIndex.Builder();
        var plan = DiscAnalyzer.Analyse(src, settings, null, ct, vts => (sector, pack) => nav.Add(vts, sector, pack));
        foreach (var s in plan.Skipped)
        {
            report.Info($"skipped VTS {s.Vts}{(s.Pgc > 0 ? $" PGC {s.Pgc}" : string.Empty)}: {s.Reason}");
        }

        if (only is not null)
        {
            // --titles: only these files (for tests and trials); the folder then lacks the others.
            plan = plan with { Titles = plan.Titles.Where(t => only.Contains(Path.GetFileNameWithoutExtension(t.FileName))).ToList() };
            report.Warning($"--titles: only {string.Join(", ", plan.Titles.Select(t => t.FileName))} are converted");
        }

        WorkState? state = dryRun ? null : WorkState.Load(workDir, discId, WorkState.HashSettings(settings, version));
        if (state?.Resumed == true)
        {
            report.Info($"resuming from {workDir}");
        }

        var titles = await DetectContentAsync(plan, source, settings, ffmpegVersion is not null, state, report, ct).ConfigureAwait(false);
        plan = plan with { Titles = titles };
        var job = new TitleEncodeJob(
            settings,
            vts => TitleVobs.Open(source, vts),
            (vts, pgc) => plan.TitleSets.First(v => v.Number == vts).TitlePgcs[pgc - 1],
            workDir,
            state,
            report,
            plan.VolumeId ?? Path.GetFileNameWithoutExtension(source));

        if (dryRun)
        {
            foreach (var line in titles.SelectMany(job.DryRun))
            {
                Console.Out.WriteLine(line);
            }

            return Program.ExitOk;
        }

        report.SetTotals(
            titles.Where(t => t.Mode == TitleMode.Compressed).ToDictionary(t => Path.GetFileNameWithoutExtension(t.FileName), t => t.Duration.TotalSeconds),
            (long)image.Map.TotalSectors * SourceImage.SectorSize);
        var encoded = await JobRunner.RunAsync(
            titles,
            settings.Jobs,
            async (t, token) =>
            {
                var result = await job.RunAsync(t, token).ConfigureAwait(false);
                if (result.File is not null)
                {
                    report.TitleDone(Path.GetFileNameWithoutExtension(t.FileName), result.Bytes);
                }

                return result;
            },
            ct).ConfigureAwait(false);

        report.Info($"writing {outDir}");
        var converter = new ConverterInfo
        {
            Version = version,
            Ffmpeg = ffmpegVersion ?? string.Empty,
            Settings = new Dictionary<string, string>
            {
                ["codec"] = settings.Codec.ToString().ToLowerInvariant(),
                ["crf"] = settings.EffectiveCrf.ToString(CultureInfo.InvariantCulture),
                ["preset"] = settings.EffectivePreset,
                ["grain"] = settings.Grain.Auto ? "auto" : settings.Grain.Strength.ToString(CultureInfo.InvariantCulture),
                ["languages"] = settings.Languages is null ? "all" : string.Join(',', settings.Languages.Order(StringComparer.Ordinal))
            }
        };
        var sourceInfo = new SourceInfo { DiscId = discId, VolumeId = plan.VolumeId, Sectors = image.Map.TotalSectors };
        var kept = new KeptFileSource(image, () => DvdSource.Open(source));
        var index = OutputWriter.Write(plan, encoded, nav, image.Map, kept, (lba, buffer) => image.Read(lba, 1, buffer), sourceInfo, converter, outDir, ct);

        report.Info("checking the result");
        var check = await Verifier.VerifyAsync(outDir, null, settings.FfmpegPath, ct).ConfigureAwait(false);
        foreach (var c in check.Checks.Where(c => !c.Passed))
        {
            report.Warning($"check failed: {c.Name}: {c.Detail}");
        }

        if (!keepWork && check.Passed)
        {
            Directory.Delete(workDir, recursive: true);
        }

        long total = Directory.EnumerateFiles(outDir, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);
        long sourceBytes = (long)image.Map.TotalSectors * SourceImage.SectorSize;
        var fields = new Dictionary<string, object?>
        {
            ["output"] = outDir,
            ["bytes"] = total,
            ["sourceBytes"] = sourceBytes,
            ["seconds"] = Math.Round(clock.Elapsed.TotalSeconds, 1),
            ["verified"] = check.Passed,
            ["titles"] = encoded.Select(e => new Dictionary<string, object?>
            {
                ["file"] = e.Title.FileName,
                ["mode"] = e.Entry.Mode,
                ["content"] = e.Entry.Content,
                ["bytes"] = e.Bytes,
                ["seconds"] = Math.Round(e.Title.Duration.TotalSeconds, 1),
                ["warnings"] = e.Warnings
            }).ToList(),
            ["warnings"] = report.Warnings
        };
        string summary = string.Create(
            CultureInfo.InvariantCulture,
            $"done in {clock.Elapsed:h\\:mm\\:ss}: {total / 1e9:0.000} GB from {sourceBytes / 1e9:0.000} GB ({100.0 * total / sourceBytes:0.0}%), {index.Titles.Count} titles, {report.Warnings.Count} warnings, check {(check.Passed ? "passed" : "FAILED")}");
        foreach (var e in encoded)
        {
            summary += string.Create(
                CultureInfo.InvariantCulture,
                $"{Environment.NewLine}  {e.Title.FileName,-18} {e.Entry.Mode,-10} {e.Entry.Content,-13} {e.Title.Duration:h\\:mm\\:ss}  {e.Bytes / 1e6,8:0.0} MB");
        }

        report.Done(summary, fields);
        return check.Passed ? Program.ExitOk : Program.ExitVerifyFailed;
    }

    /// <summary>The plan's titles with their content type (detected, or cached in the work state).</summary>
    private static async Task<List<PlannedTitle>> DetectContentAsync(
        CompressionPlan plan,
        string source,
        EncoderSettings settings,
        bool haveFfmpeg,
        WorkState? state,
        ProgressReporter report,
        CancellationToken ct)
    {
        var titles = new List<PlannedTitle>();
        foreach (var t in plan.Titles)
        {
            if (t.Mode != TitleMode.Compressed || !haveFfmpeg)
            {
                titles.Add(t);
                continue;
            }

            string name = Path.GetFileNameWithoutExtension(t.FileName);
            ContentType content;
            if (state?.Content(t.FileName) is { } cached && Enum.TryParse(cached, out ContentType c))
            {
                content = c;
            }
            else
            {
                report.Stage(name, "detecting content type");
                var (detected, spans) = await ContentTypeDetector.DetectAsync(t, () => TitleVobs.Open(source, t.Vts), settings.FfmpegPath, ct).ConfigureAwait(false);
                content = detected;
                foreach (var span in spans)
                {
                    var st = span.Stats;
                    report.Info(string.Create(
                        CultureInfo.InvariantCulture,
                        $"{name}: span at {span.Start:hh\\:mm\\:ss}: {st.Frames} frames, repeat flags {st.RepeatFlagShare:P0}, interlaced {st.InterlacedShare:P0}, repeated fields {st.RepeatedFieldShare:P0} -> {span.Content}"));
                }

                state?.SetContent(t.FileName, content.ToString());
            }

            if (content is ContentType.Mixed or ContentType.Unknown)
            {
                report.Warning($"{name}: content type {content}; encoded as interlaced (the safe choice)");
            }

            report.Stage(name, $"content {TitleTimeMap.ContentName(content)}");
            titles.Add(t with { Content = content });
        }

        return titles;
    }
}
