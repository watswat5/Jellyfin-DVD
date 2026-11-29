using System.Globalization;
using System.Text;

namespace DvdMenus.Convert.Encoding;

/// <summary>Builds the ffmpeg metadata file that carries chapter marks into the final file.</summary>
public static class ChapterWriter
{
    /// <summary>
    /// An <c>;FFMETADATA1</c> document with one <c>[CHAPTER]</c> per start (millisecond timebase, named
    /// "Chapter N"). Each chapter ends where the next starts; the last ends at <paramref name="duration"/>.
    /// Times are already in output time.
    /// </summary>
    public static string Build(IReadOnlyList<TimeSpan> chapterStarts, TimeSpan duration)
    {
        var sb = new StringBuilder(";FFMETADATA1\n");
        for (int i = 0; i < chapterStarts.Count; i++)
        {
            long start = Ms(chapterStarts[i]);
            long end = i + 1 < chapterStarts.Count ? Ms(chapterStarts[i + 1]) : Ms(duration);
            if (end <= start)
            {
                end = start + 1;
            }

            sb.Append("[CHAPTER]\nTIMEBASE=1/1000\n")
              .Append(CultureInfo.InvariantCulture, $"START={start}\nEND={end}\n")
              .Append(CultureInfo.InvariantCulture, $"title=Chapter {i + 1}\n");
        }

        return sb.ToString();
    }

    /// <summary>Writes <see cref="Build"/> output to <paramref name="path"/> (UTF-8, no byte order mark).</summary>
    public static void Write(IReadOnlyList<TimeSpan> chapterStarts, TimeSpan duration, string path) =>
        File.WriteAllText(path, Build(chapterStarts, duration));

    private static long Ms(TimeSpan t) => (long)Math.Round(t.TotalMilliseconds);
}
