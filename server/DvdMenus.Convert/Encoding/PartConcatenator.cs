using System.Text;

namespace DvdMenus.Convert.Encoding;

/// <summary>Joins a title's parts into its final file (stream copy), with chapters and track labels.</summary>
public static class PartConcatenator
{
    /// <summary>Largest allowed difference between the joined duration and the sum of the parts.</summary>
    public static readonly TimeSpan MaxDurationDrift = TimeSpan.FromSeconds(0.5);

    /// <summary>The concat demuxer list for the parts (absolute paths, quoted).</summary>
    public static string ListFile(IEnumerable<string> parts)
    {
        var sb = new StringBuilder("ffconcat version 1.0\n");
        foreach (var p in parts)
        {
            sb.Append("file '").Append(Path.GetFullPath(p).Replace("'", "'\\''", StringComparison.Ordinal)).Append("'\n");
        }

        return sb.ToString();
    }

    /// <summary>
    /// Writes parts.txt next to <paramref name="chaptersFile"/>, runs <see cref="FfmpegCommandBuilder.Concat"/>
    /// into <paramref name="output"/> (via a temporary file), and checks the result's duration. With one
    /// part this is a plain remux that adds the chapters and labels.
    /// </summary>
    /// <exception cref="FfmpegException">ffmpeg failed.</exception>
    /// <exception cref="InvalidDataException">The joined file is not as long as its parts.</exception>
    public static async Task<ProbeResult> JoinAsync(
        string ffmpegPath,
        IReadOnlyList<PartResult> parts,
        string chaptersFile,
        IReadOnlyList<StreamLabel> labels,
        string title,
        string output,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(parts);
        string list = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(chaptersFile))!, "parts.txt");
        await File.WriteAllTextAsync(list, ListFile(parts.Select(p => p.File)), ct).ConfigureAwait(false);
        string temp = output + ".partial.mkv";
        var args = FfmpegCommandBuilder.Concat(list, chaptersFile, labels, title, temp);
        args.InsertRange(args.IndexOf("-map"), ["-f", "matroska"]);
        await FfmpegProcess.RunAsync(ffmpegPath, args, null, null, ct, "ffmpeg (join)").ConfigureAwait(false);

        var probe = await FfmpegProcess.ProbeAsync(ffmpegPath, temp, ct).ConfigureAwait(false);
        var sum = parts.Aggregate(TimeSpan.Zero, (s, p) => s + p.Duration);
        if ((probe.Duration - sum).Duration() > MaxDurationDrift)
        {
            throw new InvalidDataException($"{Path.GetFileName(output)}: joined file is {probe.Duration.TotalSeconds:0.000} s, its parts {sum.TotalSeconds:0.000} s.");
        }

        File.Move(temp, output, overwrite: true);
        return probe;
    }
}
