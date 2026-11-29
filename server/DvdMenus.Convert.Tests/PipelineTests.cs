using DvdMenus.Convert.Analysis;
using DvdMenus.Convert.Commands;
using DvdMenus.Convert.Encoding;
using DvdMenus.Convert.Output;
using DvdMenus.Convert.Pipeline;
using DvdMenus.Core.Disc;
using DvdMenus.Core.Disc.Ifo;

namespace DvdMenus.Convert.Tests;

public sealed class PipelineTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dvdmenus-tests-" + Guid.NewGuid().ToString("N"));

    public PipelineTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void WorkState_RecordsAndResumes()
    {
        string work = Path.Combine(_dir, "work");
        var state = WorkState.Load(work, "disc", "hash");
        Assert.False(state.Resumed);
        string part = Path.Combine(work, "part-00.mkv");
        File.WriteAllBytes(part, new byte[100]);
        state.MarkPartDone(new PartRecord("t/part-00", part, 100, 5000, 0, 1234));
        state.SetContent("t.mkv", "SoftTelecine");

        var again = WorkState.Load(work, "disc", "hash");
        Assert.True(again.Resumed);
        Assert.Equal(1234, again.FinishedPart("t/part-00")!.FirstPts);
        Assert.Equal("SoftTelecine", again.Content("t.mkv"));
        Assert.Null(again.FinishedPart("t/part-01"));

        // A part whose file changed size is not done any more.
        File.WriteAllBytes(part, new byte[50]);
        Assert.Null(again.FinishedPart("t/part-00"));
    }

    [Fact]
    public void WorkState_DiscardsOtherDiscOrSettings()
    {
        string work = Path.Combine(_dir, "work");
        var state = WorkState.Load(work, "disc", "hash");
        state.SetContent("t.mkv", "Film");
        Assert.Null(WorkState.Load(work, "disc", "other").Content("t.mkv"));
        Assert.Null(WorkState.Load(work, "another", "other").Content("t.mkv"));
        File.WriteAllText(Path.Combine(work, WorkState.FileName), "{ not json");
        Assert.False(WorkState.Load(work, "disc", "hash").Resumed);
    }

    [Fact]
    public void WorkState_TitleRecordRoundTrips()
    {
        string work = Path.Combine(_dir, "work");
        string file = Path.Combine(work, "t.mkv");
        var state = WorkState.Load(work, "d", "h");
        File.WriteAllBytes(file, new byte[10]);
        var entry = new ConvertedTitle { Vts = 1, Pgc = 2, File = "t.mkv", Chapters = [0, 5], Cells = [new ConvertedCell { Cell = 1, Vobus = [[0, 0], [10, 500]] }] };
        state.MarkTitleDone(new TitleRecord("t.mkv", file, 10, entry, ["w"]));
        var back = WorkState.Load(work, "d", "h").FinishedTitle("t.mkv")!;
        Assert.Equal([0L, 5], back.Entry.Chapters);
        Assert.Equal([10L, 500], back.Entry.Cells[0].Vobus[1]);
        Assert.Equal(["w"], back.Warnings);
    }

    [Fact]
    public void SettingsHashChangesWithSettings()
    {
        var a = WorkState.HashSettings(new EncoderSettings(), "0.1.0");
        Assert.Equal(a, WorkState.HashSettings(new EncoderSettings { Jobs = 4, FfmpegPath = "/x" }, "0.1.0"));
        Assert.NotEqual(a, WorkState.HashSettings(new EncoderSettings { Crf = 28 }, "0.1.0"));
        Assert.NotEqual(a, WorkState.HashSettings(new EncoderSettings { Languages = new HashSet<string> { "en" } }, "0.1.0"));
        Assert.NotEqual(a, WorkState.HashSettings(new EncoderSettings(), "0.2.0"));
    }

    [Fact]
    public async Task JobRunner_LongestFirstWithinTheLimit()
    {
        var titles = new[] { 5, 60, 20 }.Select(m => TrackLabelerTests.Title([], []) with { Duration = TimeSpan.FromMinutes(m), FileName = $"{m}" }).ToList();
        Assert.Equal([1, 2, 0], JobRunner.Order(titles));

        int running = 0, peak = 0;
        var started = new List<string>();
        var results = await JobRunner.RunAsync(titles, 2, async (t, ct) =>
        {
            lock (started)
            {
                started.Add(t.FileName);
            }

            int now = Interlocked.Increment(ref running);
            peak = Math.Max(peak, now);
            await Task.Delay(30, ct);
            Interlocked.Decrement(ref running);
            return t.FileName;
        }, CancellationToken.None);

        Assert.Equal(["5", "60", "20"], results);
        Assert.True(peak <= 2);
        Assert.Equal("60", started[0]);
    }

    [Fact]
    public async Task JobRunner_FirstFailureStopsTheRest()
    {
        var titles = Enumerable.Range(0, 4).Select(i => TrackLabelerTests.Title([], []) with { FileName = $"{i}" }).ToList();
        int ran = 0;
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => JobRunner.RunAsync<int>(titles, 1, async (t, ct) =>
        {
            Interlocked.Increment(ref ran);
            await Task.Yield();
            throw new InvalidOperationException("boom " + t.FileName);
        }, CancellationToken.None));
        Assert.Equal("boom 0", ex.Message);
        Assert.Equal(1, ran);
    }

    [Fact]
    public void ParsesFfprobeJson()
    {
        const string json = """
            {
              "chapters": [ { "start_time": "0.000000" }, { "start_time": "217.333000" } ],
              "streams": [
                { "index": 0, "codec_name": "av1", "codec_type": "video", "disposition": { "default": 1, "forced": 0 } },
                { "index": 1, "codec_name": "ac3", "codec_type": "audio", "disposition": { "default": 1, "forced": 0 }, "tags": { "language": "eng", "title": "English (AC-3 1.0)" } },
                { "index": 2, "codec_name": "dvd_subtitle", "codec_type": "subtitle", "disposition": { "default": 0, "forced": 1 }, "tags": { "title": "Unknown" } }
              ],
              "format": { "start_time": "0.033000", "duration": "5761.200000" }
            }
            """;
        var p = FfmpegProcess.ParseProbe(json);
        Assert.Equal(TimeSpan.FromSeconds(5761.2), p.Duration);
        Assert.Equal(33, p.StartTime.TotalMilliseconds, 3);
        Assert.Equal([TimeSpan.Zero, TimeSpan.FromSeconds(217.333)], p.Chapters);
        Assert.Equal(new ProbedStream(1, "audio", "ac3", "eng", "English (AC-3 1.0)", true, false), p.Streams[1]);
        Assert.Equal(new ProbedStream(2, "subtitle", "dvd_subtitle", null, "Unknown", false, true), p.Streams[2]);
    }

    [Fact]
    public void ProgressLinesAreRecognised()
    {
        Assert.True(FfmpegProcess.IsProgressLine("out_time_us=123456"));
        Assert.True(FfmpegProcess.IsProgressLine("progress=continue"));
        Assert.False(FfmpegProcess.IsProgressLine("[matroska @ 0x1] Starting new cluster due to timestamp"));
        Assert.False(FfmpegProcess.IsProgressLine("Error opening input: x=y"));
    }

    [Fact]
    public void FfmpegResolutionOrder()
    {
        Assert.Equal("/opt/ff", CompressCommand.ResolveFfmpeg("/opt/ff", "/env/ff", _ => true));
        Assert.Equal("/env/ff", CompressCommand.ResolveFfmpeg(null, "/env/ff", _ => true));
        Assert.Equal(CompressCommand.JellyfinFfmpeg, CompressCommand.ResolveFfmpeg(null, null, _ => true));
        Assert.Equal("ffmpeg", CompressCommand.ResolveFfmpeg(null, "", _ => false));
    }

    [Fact]
    public void DropsAudioMissingFromAPartAndSubtitlesMissingEverywhere()
    {
        var t = TrackLabelerTests.Title(
            [TrackLabelerTests.Track(0x80, "eng", def: true), TrackLabelerTests.Track(0x81, "eng")],
            [TrackLabelerTests.Track(0x20, "eng"), TrackLabelerTests.Track(0x21, "fre")]);
        var p1 = new Dictionary<int, StreamPresence> { [0x81] = new(10, 0, 0), [0x20] = new(3, 0, 0) };
        var p2 = new Dictionary<int, StreamPresence> { [0x80] = new(10, 0, 0), [0x81] = new(10, 0, 0) };
        var warnings = new List<string>();
        var r = TitleEncodeJob.DropAbsentTracks(t, [p1, p2], warnings);
        Assert.Equal([false, true], r.Audio.Select(a => a.Keep));
        Assert.True(r.Audio[1].Default);          // the default moves to the remaining track
        Assert.Equal([true, false], r.Subtitles.Select(s => s.Keep)); // 0x20 is in part 1 only: kept (injected elsewhere)
        Assert.Equal(2, warnings.Count);
    }

    [Fact]
    public void ProbeWindowGrowsForLateAudio()
    {
        var t = TrackLabelerTests.Title([TrackLabelerTests.Track(0x80, "eng")], []);
        var vobus = Enumerable.Range(0, 1000).Select(i => new VobuTime(i * 250, (uint)(i * 45000), (uint)((i + 1) * 45000))).ToList();
        var run = new CellRun([1], [new CellPlayback(0, 249750, 249999, TimeSpan.FromSeconds(500), CellBlockMode.Normal, true, 0)], vobus);
        Assert.Equal((0, 0), TitleEncodeJob.ProbeWindow(t, run, new Dictionary<int, StreamPresence> { [0x80] = new(5, 2048 * 100, 100) }));

        // First audio pack 150 000 sectors in (300 MB, VOBU 600 = 300 s).
        var late = TitleEncodeJob.ProbeWindow(t, run, new Dictionary<int, StreamPresence> { [0x80] = new(5, 2048L * 150_000, 150_000) });
        Assert.Equal((2048L * 150_000) + TitleEncodeJob.ProbeMarginBytes, late.Bytes);
        Assert.Equal(330_000_000, late.Microseconds);
    }

    [Fact]
    public void OutputWriter_WritesTheLayout()
    {
        // A 40-sector image: filesystem 0-9, VIDEO_TS.IFO 10-11, VTS_01_0.IFO 12-13, VTS_01_0.VOB 14-15,
        // VTS_01_1.VOB 16-29 (title video), VTS_02_0.IFO 30-31, VTS_02_1.VOB 32-35 (an original title), filesystem 36-39.
        var map = new SectorMap(40,
        [
            new FileExtent("VIDEO_TS.IFO", 10, 2), new FileExtent("VTS_01_0.IFO", 12, 2), new FileExtent("VTS_01_0.VOB", 14, 2),
            new FileExtent("VTS_01_1.VOB", 16, 14), new FileExtent("VTS_02_0.IFO", 30, 2), new FileExtent("VTS_02_1.VOB", 32, 4)
        ]);
        var image = Enumerable.Range(0, 40).Select(i => Enumerable.Repeat((byte)i, 2048).ToArray()).ToArray();
        var kept = new FakeKept(image);

        string mkv = Path.Combine(_dir, "a.mkv");
        File.WriteAllText(mkv, "video");
        var compressed = TrackLabelerTests.Title([TrackLabelerTests.Track(0x80, "eng")], []) with
        {
            FileName = "vts01-pgc01.mkv",
            AlsoPgcs = [2],
            Runs = [new CellRun([1], [new CellPlayback(0, 13, 13, TimeSpan.FromSeconds(1), CellBlockMode.Normal, true, 0)], [new VobuTime(0, 0, 90000)])]
        };
        var original = compressed with { Vts = 2, Pgc = 1, AlsoPgcs = [], FileName = "vts02-pgc01.mkv", Mode = TitleMode.Original,
            Runs = [new CellRun([1], [new CellPlayback(0, 3, 3, TimeSpan.FromSeconds(1), CellBlockMode.Normal, true, 0)], [new VobuTime(0, 0, 90000)])] };
        var pgc = new Pgc(1, [1], compressed.Runs[0].Cells, [new(1, 1)], new uint[16], [0], [], TimeSpan.FromSeconds(1), 0, false);
        var titles = new List<EncodedTitle>
        {
            new(compressed, TitleTimeMap.Compressed(compressed, pgc, [new PartTiming(0, 0, 0)]), mkv, 5, []),
            new(original, TitleTimeMap.Original(original, pgc), null, 0, [])
        };
        var nav = new NavIndex.Builder();
        nav.Add(1, 0, image[16]);
        var plan = new CompressionPlan([1], "VOL", new VmgInfo(2, [], new VideoAttributes(VideoStandard.Ntsc, false, 720, 480, false, false)), [], [compressed, original], [], 0);

        string outDir = Path.Combine(_dir, "out");
        var index = OutputWriter.Write(plan, titles, nav, map, kept, (lba, b) => image[lba].CopyTo(b, 0),
            new SourceInfo { DiscId = "ab", VolumeId = "VOL", Sectors = 40 }, new ConverterInfo { Version = "t" }, outDir, CancellationToken.None);

        Assert.False(Directory.Exists(outDir + ".tmp"));
        Assert.True(ConvertedDisc.IsConvertedFolder(outDir));
        Assert.Equal(
            ["VIDEO_TS.IFO", "VTS_01_0.IFO", "VTS_01_0.VOB", "VTS_02_0.IFO", "VTS_02_1.VOB"],
            Directory.GetFiles(Path.Combine(outDir, "VIDEO_TS")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(image[32].Concat(image[33]).Concat(image[34]).Concat(image[35]), File.ReadAllBytes(Path.Combine(outDir, "VIDEO_TS", "VTS_02_1.VOB")));
        Assert.Equal(StoredAs.Nav, index.Files.Single(f => f.Name == "VTS_01_1.VOB").Stored);
        Assert.Equal(StoredAs.File, index.Files.Single(f => f.Name == "VTS_02_1.VOB").Stored);

        // filesystem.bin: sectors 0-9 and 36-39, in order, nothing else.
        var fs = File.ReadAllBytes(Path.Combine(outDir, ConvertedDisc.FilesystemFile));
        Assert.Equal(14 * 2048, fs.Length);
        Assert.Equal(Enumerable.Range(0, 10).Concat(Enumerable.Range(36, 4)).Select(i => (byte)i), fs.Chunk(2048).Select(c => c[0]));

        Assert.Equal("video", File.ReadAllText(Path.Combine(outDir, "dvdmenus", "vts01-pgc01.mkv")));
        Assert.Equal([(1, 1), (1, 2), (2, 1)], index.Titles.Select(t => (t.Vts, t.Pgc)));
        Assert.Equal("vts01-pgc01.mkv", index.Titles[1].File);
        Assert.Null(index.Titles[2].File);
        using (var navFile = File.OpenRead(Path.Combine(outDir, ConvertedDisc.NavFile)))
        {
            Assert.Equal(1, NavIndex.Read(navFile).Count(1));
        }

        Assert.Empty(ConvertedDisc.Load(outDir).Validate());
        Assert.Throws<IOException>(() => OutputWriter.Write(plan, titles, nav, map, kept, (lba, b) => { }, new SourceInfo(), new ConverterInfo(), outDir, CancellationToken.None));
    }

    private sealed class FakeKept(byte[][] image) : IKeptFileSource
    {
        public void Copy(FileExtent file, Stream output, CancellationToken ct)
        {
            for (int i = 0; i < file.Blocks; i++)
            {
                output.Write(image[file.FirstSector + i]);
            }
        }
    }
}
