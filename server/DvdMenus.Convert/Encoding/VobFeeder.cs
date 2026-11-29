using System.Buffers.Binary;
using DvdMenus.Convert.Analysis;
using DvdMenus.Core.Dvd;

namespace DvdMenus.Convert.Encoding;

/// <summary>An inclusive range of sectors of a title VOB set.</summary>
public readonly record struct SectorRange(int First, int Last)
{
    /// <summary>Sectors in the range.</summary>
    public int Count => Last - First + 1;
}

/// <summary>What <see cref="VobFeeder.Feed"/> wrote.</summary>
/// <param name="Packs">Packs written (2048 bytes each, plus any injected ones).</param>
/// <param name="SkippedBeforeSequence">Packs dropped before the first MPEG-2 sequence header.</param>
/// <param name="FirstPts">The smallest PTS (90 kHz) among the first packets written, or null if none had one.</param>
public sealed record FeedResult(long Packs, long SkippedBeforeSequence, long? FirstPts);

/// <summary>Options of one feed.</summary>
public sealed record FeedOptions
{
    /// <summary>Which packs to pass on, by kind and stream key (see <see cref="PsBlock.Classify"/>). Null passes everything.</summary>
    public Func<PsBlockKind, int, bool>? Keep { get; init; }

    /// <summary>
    /// Subpicture stream ids (0x20-0x3F) for which an invisible subtitle is written right after the
    /// first sequence header, so ffmpeg finds every kept subtitle stream at the start of each part.
    /// </summary>
    public IReadOnlyList<int> InjectSubtitles { get; init; } = [];

    /// <summary>Called after each chunk with the number of sectors read so far.</summary>
    public Action<long>? Progress { get; init; }
}

/// <summary>
/// Pushes sectors of a title VOB set into ffmpeg's stdin as an MPEG program stream. As
/// <c>DvdSession.Feed</c> does, it drops everything before the first MPEG-2 sequence header so
/// the first frame decodes. No pacing: the encoder takes the data as fast as it can.
/// </summary>
/// <remarks>
/// It writes to the stream directly instead of through <c>Streaming/PipeWriter</c>: there is only
/// one input, so a blocking write cannot deadlock, and PipeWriter's unbounded queue would hold most
/// of a title in memory when the reader is faster than the encoder (it always is).
/// </remarks>
public static class VobFeeder
{
    /// <summary>Sectors per read.</summary>
    public const int ChunkSectors = 256;

    /// <summary>How many written packs the first-PTS search looks at.</summary>
    private const int FirstPtsWindow = 256;

    private const int SectorSize = 2048;

    private static ReadOnlySpan<byte> SequenceHeader => [0x00, 0x00, 0x01, 0xB3];

    /// <summary>Feeds the ranges, in order, to <paramref name="output"/>; does not close it.</summary>
    /// <param name="read">Reads sectors like <see cref="Core.Disc.VobSetReader.Read"/>.</param>
    /// <exception cref="IOException">Reading failed, or ffmpeg closed its input.</exception>
    public static FeedResult Feed(
        Func<int, int, byte[], int> read,
        IReadOnlyList<SectorRange> ranges,
        Stream output,
        FeedOptions options,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(ranges);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(options);

        var buffer = new byte[ChunkSectors * SectorSize];
        var outBuffer = new byte[ChunkSectors * SectorSize * 2];
        bool started = false;
        long packs = 0, skipped = 0, sectorsRead = 0;
        long? firstPts = null;
        uint? lastNavPtm = null;

        foreach (var range in ranges)
        {
            int sector = range.First;
            while (sector <= range.Last)
            {
                ct.ThrowIfCancellationRequested();
                int want = Math.Min(ChunkSectors, range.Last - sector + 1);
                int got = read(sector, want, buffer);
                if (got <= 0)
                {
                    throw new IOException($"The title VOBs end early at sector {sector}.");
                }

                int outLength = 0;
                for (int i = 0; i < got; i++)
                {
                    var pack = buffer.AsSpan(i * SectorSize, SectorSize);
                    var (kind, key) = PsBlock.Classify(pack);
                    if (kind == PsBlockKind.Nav && NavVobuStart(pack) is uint ptm)
                    {
                        lastNavPtm = ptm;
                    }

                    if (!started)
                    {
                        if (kind != PsBlockKind.Video || pack.IndexOf(SequenceHeader) < 0)
                        {
                            skipped++;
                            continue;
                        }

                        started = true;
                        pack.CopyTo(outBuffer.AsSpan(outLength));
                        outLength += SectorSize;
                        packs++;
                        firstPts = PesPts(pack);
                        long injectPts = firstPts ?? lastNavPtm ?? 0;
                        foreach (int id in options.InjectSubtitles)
                        {
                            EmptySubtitlePack(pack, id, injectPts).CopyTo(outBuffer.AsSpan(outLength));
                            outLength += SectorSize;
                            packs++;
                        }

                        continue;
                    }

                    if (options.Keep is { } keep && !keep(kind, key))
                    {
                        continue;
                    }

                    if (packs < FirstPtsWindow && kind != PsBlockKind.Nav && PesPts(pack) is long pts)
                    {
                        firstPts = firstPts is long f ? Math.Min(f, pts) : pts;
                    }

                    pack.CopyTo(outBuffer.AsSpan(outLength));
                    outLength += SectorSize;
                    packs++;
                }

                if (outLength > 0)
                {
                    output.Write(outBuffer, 0, outLength);
                }

                sector += got;
                sectorsRead += got;
                options.Progress?.Invoke(sectorsRead);
            }
        }

        output.Flush();
        return new FeedResult(packs, skipped, firstPts);
    }

    /// <summary>The ranges a run of cells covers: each cell from its first to its last sector.</summary>
    public static List<SectorRange> RangesOf(CellRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        return run.Cells.Select(c => new SectorRange(c.FirstSector, c.LastSector)).ToList();
    }

    /// <summary>The PTS of the PES packet in a pack, if it has one (MPEG-2 PES headers only).</summary>
    internal static long? PesPts(ReadOnlySpan<byte> pack)
    {
        if (pack.Length < 32)
        {
            return null;
        }

        int o = 14 + (pack[13] & 0x07);
        if (o + 14 > pack.Length || pack[o] != 0 || pack[o + 1] != 0 || pack[o + 2] != 1)
        {
            return null;
        }

        byte id = pack[o + 3];
        if (id is 0xBE or 0xBF or 0xBB || (pack[o + 6] & 0xC0) != 0x80 || (pack[o + 7] & 0x80) == 0)
        {
            return null;
        }

        var p = pack[(o + 9)..];
        return ((long)((p[0] >> 1) & 0x07) << 30) | ((long)p[1] << 22) | ((long)(p[2] >> 1) << 15) | ((long)p[3] << 7) | ((long)p[4] >> 1);
    }

    /// <summary>
    /// A 2048-byte pack with an invisible subpicture unit for stream <paramref name="streamId"/>:
    /// a 2x2 area, fully transparent, shown for one tick. The pack header (and so the SCR) is copied
    /// from <paramref name="template"/>.
    /// </summary>
    internal static byte[] EmptySubtitlePack(ReadOnlySpan<byte> template, int streamId, long pts)
    {
        ReadOnlySpan<byte> spu =
        [
            0x00, 0x24, 0x00, 0x06,             // unit size 36, control sequences at 6
            0x80, 0x80,                         // top and bottom field: 2 pixels of colour 0 each
            0x00, 0x00, 0x00, 0x1E,             // sequence 1: delay 0, next at 30
            0x03, 0x00, 0x00,                   // SET_COLOR
            0x04, 0x00, 0x00,                   // SET_CONTR: all transparent
            0x05, 0x00, 0x00, 0x01, 0x00, 0x00, 0x01, // SET_DAREA x 0-1, y 0-1
            0x06, 0x00, 0x04, 0x00, 0x05,       // SET_DSPXA: fields at 4 and 5
            0x01, 0xFF,                         // STA_DSP, end
            0x00, 0x01, 0x00, 0x1E,             // sequence 2: delay 1, last
            0x02, 0xFF                          // STP_DSP, end
        ];

        var pack = new byte[SectorSize];
        template[..14].CopyTo(pack);
        pack[13] = (byte)(template[13] & 0xF8); // no pack stuffing
        int o = 14;
        int pesLength = 3 + 5 + 1 + spu.Length;  // flags, header length, PTS, substream id, unit
        pack[o] = 0;
        pack[o + 1] = 0;
        pack[o + 2] = 1;
        pack[o + 3] = 0xBD;
        BinaryPrimitives.WriteUInt16BigEndian(pack.AsSpan(o + 4), (ushort)pesLength);
        pack[o + 6] = 0x81;
        pack[o + 7] = 0x80; // PTS only
        pack[o + 8] = 0x05;
        pack[o + 9] = (byte)(0x21 | ((pts >> 29) & 0x0E));
        pack[o + 10] = (byte)(pts >> 22);
        pack[o + 11] = (byte)(((pts >> 14) & 0xFE) | 1);
        pack[o + 12] = (byte)(pts >> 7);
        pack[o + 13] = (byte)(((pts << 1) & 0xFE) | 1);
        pack[o + 14] = (byte)streamId;
        spu.CopyTo(pack.AsSpan(o + 15));

        // The rest of the sector is a padding stream.
        int pad = o + 6 + pesLength;
        pack[pad] = 0;
        pack[pad + 1] = 0;
        pack[pad + 2] = 1;
        pack[pad + 3] = 0xBE;
        BinaryPrimitives.WriteUInt16BigEndian(pack.AsSpan(pad + 4), (ushort)(SectorSize - pad - 6));
        pack.AsSpan(pad + 6).Fill(0xFF);
        return pack;
    }

    /// <summary>VOBU_S_PTM of a NAV pack.</summary>
    private static uint? NavVobuStart(ReadOnlySpan<byte> pack)
        => NavPacket.TryParse(pack) is { } nav ? nav.VobuStartPtm : null;
}

/// <summary>
/// The title VOB set of one title set through its own libdvdread handle, so each reader (one per
/// part encode or detection span) can run on its own thread.
/// </summary>
public sealed class TitleVobs : IDisposable
{
    private readonly Core.Disc.DvdSource _source;
    private readonly Core.Disc.VobSetReader _reader;

    private TitleVobs(Core.Disc.DvdSource source, Core.Disc.VobSetReader reader)
    {
        _source = source;
        _reader = reader;
    }

    /// <summary>Size of the set in sectors.</summary>
    public int SizeBlocks => _reader.SizeBlocks;

    /// <summary>Opens the disc at <paramref name="path"/> and the title VOBs of <paramref name="vts"/>.</summary>
    public static TitleVobs Open(string path, int vts)
    {
        var source = Core.Disc.DvdSource.Open(path);
        try
        {
            return new TitleVobs(source, source.OpenTitleVobs(vts));
        }
        catch
        {
            source.Dispose();
            throw;
        }
    }

    /// <summary>Reads sectors, as <see cref="Core.Disc.VobSetReader.Read"/>.</summary>
    public int Read(int sector, int count, byte[] buffer) => _reader.Read(sector, count, buffer);

    /// <inheritdoc/>
    public void Dispose()
    {
        _reader.Dispose();
        _source.Dispose();
    }
}
