namespace DvdMenus.Core.Disc;

/// <summary>
/// What a disc on disk is: its identity (libdvdread's disc id, the MD5 of its IFO files) and,
/// for a converted folder, how it was compressed. A converted folder keeps the IFO files byte
/// for byte, so it has the same id as the disc it was made from.
/// </summary>
public sealed class DiscIdentity
{
    /// <summary>32 lowercase hex digits, or null when the disc could not be read.</summary>
    public string? DiscId { get; init; }

    /// <summary>True for a folder made by dvdmenus-convert with compressed titles.</summary>
    public bool Compressed { get; init; }

    /// <summary>Video codec of the compressed titles ("av1", "h264"), or null.</summary>
    public string? Codec { get; init; }

    /// <summary>Bytes the disc takes on disk.</summary>
    public long SizeBytes { get; init; }

    /// <summary>Audio and subtitle tracks of the main title, named from the IFO files.</summary>
    public MainTitleTracks Tracks { get; init; } = MainTitleTracks.None;

    /// <summary>The folder or image Jellyfin gives for a DVD item, normalised to what sessions open.</summary>
    public static string NormalisePath(string path)
    {
        string trimmed = path.TrimEnd('/', '\\');
        return string.Equals(System.IO.Path.GetFileName(trimmed), "VIDEO_TS", StringComparison.OrdinalIgnoreCase)
            ? System.IO.Path.GetDirectoryName(trimmed) ?? trimmed
            : trimmed;
    }

    /// <summary>Reads the identity of an ISO image, a DVD folder or a converted folder.</summary>
    public static DiscIdentity Of(string path)
    {
        path = NormalisePath(path);
        if (Directory.Exists(path) && ConvertedDisc.IsConvertedFolder(path))
        {
            var index = ConvertedDisc.Load(path);
            index.Converter.Settings.TryGetValue("codec", out var codec);
            return new DiscIdentity
            {
                DiscId = string.IsNullOrEmpty(index.Source.DiscId) ? null : index.Source.DiscId.ToLowerInvariant(),
                Compressed = index.Titles.Any(t => t.File is not null),
                Codec = codec,
                SizeBytes = SizeOf(path),
                Tracks = MainTitleTracks.Read(n => File.ReadAllBytes(System.IO.Path.Combine(
                    path, "VIDEO_TS", n == 0 ? "VIDEO_TS.IFO" : $"VTS_{n:00}_0.IFO")))
            };
        }

        string? id = null;
        var tracks = MainTitleTracks.None;
        try
        {
            using var source = DvdSource.Open(path);
            id = Convert.ToHexString(source.DiscId).ToLowerInvariant();
            tracks = MainTitleTracks.Read(source.ReadInfoFile);
        }
        catch (Exception ex) when (ex is DiscOpenException or IOException or DllNotFoundException or EntryPointNotFoundException)
        {
            // unreadable: no id, so it is never merged with anything
        }

        return new DiscIdentity { DiscId = id, SizeBytes = SizeOf(path), Tracks = tracks };
    }

    private static long SizeOf(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                return new FileInfo(path).Length;
            }

            return Directory.Exists(path)
                ? new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length)
                : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }
}
