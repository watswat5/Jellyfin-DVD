using DvdMenus.Convert.Analysis;
using DvdMenus.Convert.Encoding;
using DvdMenus.Core.Dvd;

namespace DvdMenus.Convert.Tests;

public class VobFeederTests
{
    /// <summary>A 2048-byte pack: pack header, then one PES of <paramref name="streamId"/> (0xBD with a substream id).</summary>
    internal static byte[] Pack(byte streamId, int sub = -1, long? pts = null, bool sequenceHeader = false)
    {
        var p = new byte[2048];
        p[0] = 0; p[1] = 0; p[2] = 1; p[3] = 0xBA;
        p[4] = 0x44; p[13] = 0xF8;
        int o = 14;
        p[o + 2] = 1;
        p[o + 3] = streamId;
        p[o + 4] = 0x07; p[o + 5] = 0xEC;
        p[o + 6] = 0x81;
        p[o + 7] = (byte)(pts is null ? 0 : 0x80);
        p[o + 8] = (byte)(pts is null ? 0 : 5);
        int h = o + 9;
        if (pts is long v)
        {
            p[h] = (byte)(0x21 | ((v >> 29) & 0x0E));
            p[h + 1] = (byte)(v >> 22);
            p[h + 2] = (byte)(((v >> 14) & 0xFE) | 1);
            p[h + 3] = (byte)(v >> 7);
            p[h + 4] = (byte)(((v << 1) & 0xFE) | 1);
            h += 5;
        }

        if (sub >= 0)
        {
            p[h++] = (byte)sub;
        }

        if (sequenceHeader)
        {
            p[h] = 0; p[h + 1] = 0; p[h + 2] = 1; p[h + 3] = 0xB3;
        }

        return p;
    }

    private static Func<int, int, byte[], int> Reader(IReadOnlyList<byte[]> sectors) => (sector, count, buffer) =>
    {
        int n = Math.Min(count, sectors.Count - sector);
        for (int i = 0; i < n; i++)
        {
            sectors[sector + i].CopyTo(buffer, i * 2048);
        }

        return n;
    };

    [Fact]
    public void DropsUntilTheFirstSequenceHeader_FiltersAndInjects()
    {
        var sectors = new List<byte[]>
        {
            Pack(0xE0, pts: 100),                            // video before any sequence header: dropped
            Pack(0xBD, sub: 0x80, pts: 50),                  // audio before it: dropped
            Pack(0xE0, pts: 9000, sequenceHeader: true),     // start
            Pack(0xBD, sub: 0x80, pts: 8000),                // kept audio, earlier PTS
            Pack(0xBD, sub: 0x81, pts: 8500),                // audio not kept
            Pack(0xBD, sub: 0x20, pts: 9500)                 // kept subtitle
        };
        var output = new MemoryStream();
        var keep = new HashSet<int> { 0x80, 0x20 };
        var result = VobFeeder.Feed(Reader(sectors), [new SectorRange(0, 5)], output,
            new FeedOptions { Keep = (kind, key) => kind == PsBlockKind.Video || keep.Contains(key), InjectSubtitles = [0x20, 0x21] }, CancellationToken.None);

        Assert.Equal(2, result.SkippedBeforeSequence);
        Assert.Equal(8000, result.FirstPts);
        var packs = output.ToArray().Chunk(2048).ToList();
        Assert.Equal(5, result.Packs);
        Assert.Equal(5, packs.Count);
        Assert.Equal((PsBlockKind.Video, 0xE0), PsBlock.Classify(packs[0]));
        Assert.Equal((PsBlockKind.Subpicture, 0x20), PsBlock.Classify(packs[1]));
        Assert.Equal((PsBlockKind.Subpicture, 0x21), PsBlock.Classify(packs[2]));
        Assert.Equal(9000, VobFeeder.PesPts(packs[1]));
        Assert.Equal((PsBlockKind.Audio, 0x80), PsBlock.Classify(packs[3]));
        Assert.Equal((PsBlockKind.Subpicture, 0x20), PsBlock.Classify(packs[4]));
    }

    [Fact]
    public void InjectedSubtitleIsAValidInvisibleUnit()
    {
        var pack = VobFeeder.EmptySubtitlePack(Pack(0xE0, pts: 1), 0x25, 0x1_2345_6789);
        Assert.Equal(2048, pack.Length);
        Assert.Equal((PsBlockKind.Subpicture, 0x25), PsBlock.Classify(pack));
        Assert.Equal(0x1_2345_6789, VobFeeder.PesPts(pack));

        int o = 14;
        int pesLength = (pack[o + 4] << 8) | pack[o + 5];
        var spu = pack.AsSpan(o + 15, pesLength - 9);
        Assert.Equal(spu.Length, (spu[0] << 8) | spu[1]);
        Assert.True(NavScanner.ParseSpu(spu, out bool forced));
        Assert.False(forced);

        // The rest of the sector is one padding packet.
        int pad = o + 6 + pesLength;
        Assert.Equal(0xBE, pack[pad + 3]);
        Assert.Equal(2048, pad + 6 + ((pack[pad + 4] << 8) | pack[pad + 5]));
    }

    [Fact]
    public void FeedsRangesInOrder()
    {
        var sectors = Enumerable.Range(0, 600).Select(i => Pack(0xE0, pts: i, sequenceHeader: i == 0)).ToList();
        var output = new MemoryStream();
        long progress = 0;
        var result = VobFeeder.Feed(Reader(sectors), [new SectorRange(0, 299), new SectorRange(500, 599)], output,
            new FeedOptions { Progress = n => progress = n }, CancellationToken.None);
        Assert.Equal(400, result.Packs);
        Assert.Equal(400, progress);
        Assert.Equal(500, VobFeeder.PesPts(output.ToArray().AsSpan(300 * 2048, 2048)));
    }
}
