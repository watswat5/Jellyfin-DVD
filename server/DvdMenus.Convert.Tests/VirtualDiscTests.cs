using System.Diagnostics;
using System.Globalization;
using DvdMenus.Convert.Tests.Support;
using DvdMenus.Core.Disc;
using DvdMenus.Core.Dvd;
using Xunit.Abstractions;

namespace DvdMenus.Convert.Tests;

/// <summary>
/// The virtual disc against the real one, on real discs (skipped when they are not on this
/// machine). The converted folders are built without encoding by
/// <see cref="ConvertedFolderBuilder"/>. Set DVDMENUS_TEST_KEEP_LOGS to a folder to keep the VM
/// event logs of both runs for reading.
/// </summary>
public class VirtualDiscTests : IClassFixture<ConvertedFolders>
{
    private const int SectorSize = VirtualDisc.SectorSize;

    private readonly ConvertedFolders _folders;
    private readonly ITestOutputHelper _output;

    public VirtualDiscTests(ConvertedFolders folders, ITestOutputHelper output)
    {
        _folders = folders;
        _output = output;
    }

    [RealDiscTheory]
    [InlineData(RealDiscs.GirlHappy)]
    [InlineData(RealDiscs.WhitestKidsS1D1)]
    public void FolderIsAFractionOfTheIso(string disc)
    {
        if (_folders.Get(disc) is not { } built)
        {
            return;
        }

        static string Mb(long bytes) => (bytes / 1048576.0).ToString("F1", CultureInfo.InvariantCulture) + " MB";
        _output.WriteLine(
            $"{disc}: ISO {Mb(built.IsoBytes)}; converted folder without compressed video {Mb(built.TotalBytes)} " +
            $"({100.0 * built.TotalBytes / built.IsoBytes:F2}%): VIDEO_TS {Mb(built.VideoTsBytes)}, " +
            $"nav.bin {Mb(built.NavBytes)} ({built.NavPacks} packs), filesystem.bin {Mb(built.FilesystemBytes)}, index.json {built.IndexBytes} bytes");
        Assert.True(built.TotalBytes < built.IsoBytes / 4, "The navigation should be a small part of the disc.");
        Assert.Empty(ConvertedDisc.Load(built.Folder).Validate());
    }

    [RealDiscTheory]
    [InlineData(RealDiscs.GirlHappy)]
    [InlineData(RealDiscs.WhitestKidsS1D1)]
    public void StoredSectorsAreIdenticalAndTheRestIsPadding(string disc)
    {
        if (_folders.Get(disc) is not { } built)
        {
            return;
        }

        var watch = Stopwatch.StartNew();
        using var virtualDisc = new VirtualDisc(built.Folder);
        using var iso = new FileStream(RealDiscs.Path(disc), FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
        Assert.Equal(iso.Length / SectorSize, virtualDisc.TotalSectors);

        // An odd chunk size, so reads cross file boundaries at different places.
        const int Chunk = 500;
        var expected = new byte[Chunk * SectorSize];
        var actual = new byte[Chunk * SectorSize];
        var navHeader = new byte[9];
        string? navHeaderSet = null;
        long padding = 0;
        for (int lba = 0; lba < virtualDisc.TotalSectors; lba += Chunk)
        {
            int n = Math.Min(Chunk, virtualDisc.TotalSectors - lba);
            var want = expected.AsSpan(0, n * SectorSize);
            var got = actual.AsSpan(0, n * SectorSize);
            iso.ReadExactly(want);
            virtualDisc.ReadSectors(lba, got);
            if (want.SequenceEqual(got))
            {
                continue;
            }

            for (int i = 0; i < n; i++)
            {
                int sector = lba + i;
                var w = want.Slice(i * SectorSize, SectorSize);
                var g = got.Slice(i * SectorSize, SectorSize);
                string? set = SetOf(virtualDisc.Map.Lookup(sector).File?.Name);
                if (!virtualDisc.IsPadding(sector))
                {
                    Assert.True(w.SequenceEqual(g), $"Sector {sector} is stored but differs from the ISO.");
                    if (set is not null)
                    {
                        // A stored sector of title video is a NAV pack: the next padding packs carry its SCR.
                        g.Slice(4, 9).CopyTo(navHeader);
                        navHeaderSet = set;
                    }

                    continue;
                }

                padding++;
                Assert.True(PsBlock.Classify(w).Kind != PsBlockKind.Nav, $"Sector {sector} is a NAV pack on the ISO but padding on the virtual disc.");
                AssertPaddingPack(g, sector);
                if (navHeaderSet == set)
                {
                    Assert.True(g.Slice(4, 9).SequenceEqual(navHeader), $"Padding sector {sector} does not carry the SCR of its VOBU's NAV pack.");
                }
            }
        }

        long stored = virtualDisc.TotalSectors - padding;
        Assert.Equal(((built.VideoTsBytes + built.FilesystemBytes) / SectorSize) + built.NavPacks, stored);
        _output.WriteLine($"{disc}: {virtualDisc.TotalSectors} sectors, {stored} stored and identical, {padding} padding packs, compared in {watch.Elapsed.TotalSeconds:F0} s");
    }

    [RealDiscTheory]
    [InlineData(RealDiscs.GirlHappy)]
    [InlineData(RealDiscs.WhitestKidsS1D1)]
    public void StreamReadsMatchTheIsoAtAnyOffset(string disc)
    {
        if (_folders.Get(disc) is not { } built)
        {
            return;
        }

        using var virtualDisc = new VirtualDisc(built.Folder);
        using var iso = File.OpenRead(RealDiscs.Path(disc));

        // Everything before the first title VOB is stored for real: filesystem, IFO, menu VOB, BUP.
        long storedBytes = (long)virtualDisc.Index.Files.First(f => f.Stored == StoredAs.Nav).FirstSector * SectorSize;
        var random = new Random(1);
        var expected = new byte[70000];
        var actual = new byte[70000];
        for (int i = 0; i < 400; i++)
        {
            int length = random.Next(1, expected.Length);
            long offset = random.NextInt64(0, storedBytes - length);
            iso.Position = offset;
            iso.ReadExactly(expected, 0, length);
            Assert.Equal(0, virtualDisc.Seek((ulong)offset));
            Assert.Equal(length, virtualDisc.Read(actual.AsSpan(0, length)));
            Assert.True(expected.AsSpan(0, length).SequenceEqual(actual.AsSpan(0, length)), $"{length} bytes at {offset} differ.");
        }

        // Sequential reads continue where the last one ended.
        Assert.Equal(0, virtualDisc.Seek(1000));
        virtualDisc.Read(actual.AsSpan(0, 3000));
        Assert.Equal(5000, virtualDisc.Read(actual.AsSpan(0, 5000)));
        iso.Position = 4000;
        iso.ReadExactly(expected, 0, 5000);
        Assert.True(expected.AsSpan(0, 5000).SequenceEqual(actual.AsSpan(0, 5000)));

        // The end of the image: a short read, then nothing, and no seeking past it.
        long end = (long)virtualDisc.TotalSectors * SectorSize;
        Assert.Equal(0, virtualDisc.Seek((ulong)(end - 3000)));
        Assert.Equal(3000, virtualDisc.Read(actual.AsSpan(0, 5000)));
        Assert.Equal(0, virtualDisc.Read(actual.AsSpan(0, 5000)));
        Assert.Equal(0, virtualDisc.Seek((ulong)end));
        Assert.Equal(-1, virtualDisc.Seek((ulong)end + 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => virtualDisc.ReadSector(virtualDisc.TotalSectors, new byte[SectorSize]));
    }

    /// <summary>
    /// From the start through the first menu, button presses, into the main title, seeks, chapter
    /// skips and menu calls: the VM must report exactly the same on the virtual disc.
    /// </summary>
    [RealDiscTheory]
    [InlineData(RealDiscs.GirlHappy)]
    [InlineData(RealDiscs.WhitestKidsS1D1)]
    public void VmBehavesTheSameThroughMenusAndTitlePlayback(string disc)
        => AssertSameVmLog(disc, "menus", (vm, r) =>
        {
            int main = Queries(vm, r);
            long duration = vm.DescribeTitle(main)?.DurationMs ?? 0;

            r.Note("== start: intro through the first menu");
            r.Pump(60000, settleAtMenu: 300);

            r.Note("== button navigation");
            r.Command("Down", v => v.Down());
            r.Pump(60);
            r.Command("Down", v => v.Down());
            r.Pump(60);
            r.Command("Up", v => v.Up());
            r.Pump(60);
            r.Command("Right", v => v.Right());
            r.Pump(60);
            r.Command("Left", v => v.Left());
            r.Pump(60);
            r.Command("SelectButton(1)", v => v.SelectButton(1, activate: false));
            r.Pump(60);
            r.Command("Activate", v => v.Activate());
            r.Pump(8000, settleAtMenu: 300);

            r.Note("== main title");
            r.Command($"PlayChapter({main}, 2)", v => v.PlayChapter(main, Math.Min(2, v.ChapterCount(main))));
            r.Pump(20000);
            Streams(vm, r);
            r.Command("SeekTime(half)", v => v.SeekTime(duration / 2));
            r.Pump(8000);
            r.Command("NextChapter", v => v.NextChapter());
            r.Pump(4000);
            r.Command("PreviousChapter", v => v.PreviousChapter());
            r.Pump(4000);
            r.Command("SeekFraction(0.8)", v => v.SeekFraction(0.8));
            r.Pump(4000);
            r.Command("SeekTime(0)", v => v.SeekTime(0));
            r.Pump(4000);

            r.Note("== menu call from the title");
            r.Command("MenuCall(Root)", v => v.MenuCall(3));
            r.Pump(30000, settleAtMenu: 300);
            r.Command("Down", v => v.Down());
            r.Pump(60);
            r.Command("Activate", v => v.Activate());
            r.Pump(8000, settleAtMenu: 300);
            r.Command("MenuCall(Title)", v => v.MenuCall(2));
            r.Pump(30000, settleAtMenu: 300);
            r.Command("GoUp", v => v.GoUp());
            r.Pump(4000, settleAtMenu: 300);
        });

    /// <summary>Every title from its first chapter, and the shortest ones to their end and whatever the disc does next.</summary>
    [RealDiscTheory]
    [InlineData(RealDiscs.GirlHappy)]
    [InlineData(RealDiscs.WhitestKidsS1D1)]
    public void VmBehavesTheSameInEveryTitle(string disc)
        => AssertSameVmLog(disc, "titles", (vm, r) =>
        {
            int main = Queries(vm, r);
            int titles = vm.TitleCount;
            for (int t = 1; t <= titles; t++)
            {
                r.Note($"== title {t}");
                r.Command($"PlayChapter({t}, 1)", v => v.PlayChapter(t, 1));
                r.Pump(3000);
                Streams(vm, r);
                int last = vm.ChapterCount(t);
                r.Command($"PlayChapter({t}, {last})", v => v.PlayChapter(t, last));
                r.Pump(1500);
            }

            // The two shortest titles to the end: cell and PGC post-commands, usually back to a menu.
            var shortest = Enumerable.Range(1, titles)
                .Select(t => (Title: t, Ms: vm.DescribeTitle(t)?.DurationMs ?? 0))
                .Where(x => x.Ms >= 2000 && x.Title != main)
                .OrderBy(x => x.Ms)
                .Take(2);
            foreach (var (t, ms) in shortest)
            {
                r.Note($"== title {t} ({ms} ms) to its end");
                r.Command($"PlayChapter({t}, 1)", v => v.PlayChapter(t, 1));
                r.Pump(400000, settleAtMenu: 300);
            }
        });

    /// <summary>The whole main title, start to end, and back to wherever the disc goes after it.</summary>
    [RealDiscTheory]
    [InlineData(RealDiscs.GirlHappy)]
    [InlineData(RealDiscs.WhitestKidsS1D1)]
    public void VmBehavesTheSameThroughTheWholeMainTitle(string disc)
        => AssertSameVmLog(disc, "main", (vm, r) =>
        {
            int main = Queries(vm, r);
            r.Command($"PlayChapter({main}, 1)", v => v.PlayChapter(main, 1));
            r.Pump(6_000_000, settleAtMenu: 300);
        });

    /// <summary>Title queries that do not depend on the VM's position; returns the longest title.</summary>
    private static int Queries(DvdVm vm, VmRecorder r)
    {
        r.Note($"== queries: {vm.TitleCount} titles, video {vm.VideoResolution()}");
        int main = 1;
        long longest = -1;
        for (int t = 1; t <= vm.TitleCount; t++)
        {
            var described = vm.DescribeTitle(t);
            r.Note($"title {t}: {vm.ChapterCount(t)} chapters, {described?.DurationMs.ToString(CultureInfo.InvariantCulture) ?? "no"} ms, chapters at [{string.Join(' ', described?.ChapterStartsMs ?? [])}]");
            if ((described?.DurationMs ?? 0) > longest)
            {
                longest = described?.DurationMs ?? 0;
                main = t;
            }
        }

        Assert.Null(vm.DescribeTitle(vm.TitleCount + 1));
        return main;
    }

    /// <summary>The audio and subtitle tracks of the title set the VM is in.</summary>
    private static void Streams(DvdVm vm, VmRecorder r)
    {
        var audio = Enumerable.Range(0, 8)
            .Select(i => $"{i}:{vm.AudioPhysical(i)}/{vm.AudioLanguage(i)}/{vm.AudioFormat(i)}/{vm.AudioChannels(i)}");
        var subtitles = Enumerable.Range(0, 32)
            .Select(i => (Physical: vm.SubpicturePhysical(i), Language: vm.SubpictureLanguage(i), Index: i))
            .Where(s => s.Physical >= 0)
            .Select(s => $"{s.Index}:{s.Physical}/{s.Language}");
        r.Note($"streams: video {vm.VideoResolution()} audio active={vm.ActiveAudioStream} [{string.Join(' ', audio)}] subpicture active={vm.ActiveSubpicture} [{string.Join(' ', subtitles)}]");
    }

    private static string? SetOf(string? fileName)
        => fileName is { Length: 12 } && fileName.StartsWith("VTS_", StringComparison.OrdinalIgnoreCase) && fileName[7] != '0'
            && fileName.EndsWith(".VOB", StringComparison.OrdinalIgnoreCase)
            ? fileName[..6]
            : null;

    private static void AssertPaddingPack(ReadOnlySpan<byte> s, int sector)
    {
        bool valid =
            s[0] == 0 && s[1] == 0 && s[2] == 1 && s[3] == 0xBA      // pack start code
            && (s[4] & 0xC4) == 0x44 && (s[6] & 0x04) != 0            // MPEG-2, SCR marker bits
            && (s[8] & 0x04) != 0 && (s[9] & 0x01) != 0
            && (s[12] & 0x03) == 0x03 && s[13] == 0xF8                // mux rate markers, no stuffing
            && s[14] == 0 && s[15] == 0 && s[16] == 1 && s[17] == 0xBE // padding stream
            && ((s[18] << 8) | s[19]) == SectorSize - 20              // which fills the sector
            && (s[20] & 0x70) == 0                                    // not "scrambled" to libdvdcss
            && s[21..].IndexOfAnyExcept((byte)0xFF) < 0
            && PsBlock.Classify(s).Kind == PsBlockKind.Other;
        Assert.True(valid, $"Sector {sector} is not a valid padding pack: {System.Convert.ToHexString(s[..24])}");
    }

    private void AssertSameVmLog(string disc, string name, Action<DvdVm, VmRecorder> script)
    {
        if (_folders.Get(disc) is not { } built)
        {
            return;
        }

        var watch = Stopwatch.StartNew();
        VmRecorder original;
        using (var vm = new DvdVm(RealDiscs.Path(disc), "en", "en"))
        {
            original = new VmRecorder(vm);
            script(vm, original);
        }

        double isoSeconds = watch.Elapsed.TotalSeconds;
        watch.Restart();
        VmRecorder converted;
        using (var virtualDisc = new VirtualDisc(built.Folder))
        {
            using (var vm = DvdVm.OpenStream(virtualDisc, "en", "en"))
            {
                converted = new VmRecorder(vm);
                script(vm, converted);
            }

            Assert.Null(virtualDisc.LastStreamError);
        }

        if (Environment.GetEnvironmentVariable("DVDMENUS_TEST_KEEP_LOGS") is { Length: > 0 } keep)
        {
            Directory.CreateDirectory(keep);
            File.WriteAllLines(Path.Combine(keep, $"{disc}-{name}-iso.log"), original.Log);
            File.WriteAllLines(Path.Combine(keep, $"{disc}-{name}-virtual.log"), converted.Log);
        }

        _output.WriteLine(
            $"{disc} {name}: ISO {original.Events} events ({original.Blocks} data blocks, {original.NavPackets} NAV packets, {original.Cells} cell changes, " +
            $"{original.Log.Count} log lines) in {isoSeconds:F1} s; virtual disc {converted.Events} events ({converted.Blocks} data blocks, " +
            $"{converted.NavPackets} NAV packets, {converted.Cells} cell changes, {converted.Log.Count} log lines) in {watch.Elapsed.TotalSeconds:F1} s");

        int common = Math.Min(original.Log.Count, converted.Log.Count);
        for (int i = 0; i < common; i++)
        {
            if (original.Log[i] != converted.Log[i])
            {
                string before = string.Join('\n', original.Log.Skip(Math.Max(0, i - 5)).Take(Math.Min(i, 5)));
                Assert.Fail($"The VM logs differ at line {i + 1} of {original.Log.Count}/{converted.Log.Count}.\n{before}\nISO:     {original.Log[i]}\nvirtual: {converted.Log[i]}");
            }
        }

        Assert.Equal(original.Log.Count, converted.Log.Count);
        Assert.Equal(original.Events, converted.Events);
        Assert.Equal(original.Blocks, converted.Blocks);
        Assert.True(original.NavPackets > 0, "The script never reached any video.");
    }
}
