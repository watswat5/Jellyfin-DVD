using DvdMenus.Convert.Tests.Support;
using DvdMenus.Core.Disc;
using DvdMenus.Core.Dvd;
using Xunit.Abstractions;

namespace DvdMenus.Convert.Tests;

/// <summary>
/// The follower with a real VM on the virtual disc of a real disc (Whitest Kids; skipped when it
/// is not on this machine). The converted folder has no compressed files: index.json gets title
/// entries worked out from the folder's IFOs and nav.bin (<see cref="ConvertedTitles"/>), which is
/// all the follower reads. The VM is driven the way the session's pump drives it.
/// </summary>
public class ConvertedTitleFollowerTests : IClassFixture<ConvertedTitleFollowerTests.Folder>
{
    private readonly Folder _folder;
    private readonly ITestOutputHelper _output;

    public ConvertedTitleFollowerTests(Folder folder, ITestOutputHelper output)
    {
        _folder = folder;
        _output = output;
    }

    [WhitestKidsFact]
    public void EnteringATitleStartsAtItsFirstVobuAndHolds()
    {
        using var run = _folder.Open();
        var title = run.PlayTitle(8);
        Assert.Equal(8, title.Vts);
        Assert.Equal(0, run.Follower.StartMs);
        Assert.Equal(title.Cells[0].Vobus[0][0], run.Follower.VmSector);
        Assert.Equal(new FollowStep(FollowAction.Hold), run.Follower.NextStep());
    }

    [WhitestKidsFact]
    public void PositionReadsForwardToTheMatchingVobu()
    {
        using var run = _folder.Open();
        var title = run.PlayTitle(8);

        foreach (long ms in new long[] { 1_200, 9_000, 20_500, 33_000 })
        {
            run.Follower.OnPosition(ms);
            Assert.True(run.Follower.CatchingUp, "a new position is ahead of the VM until the pump reads to it");
            run.RunToHold();
            Assert.False(run.Follower.CatchingUp);
            AssertAt(run, title, ms);
            Assert.Equal(0, run.Follower.Seeks);
            Assert.True(Math.Abs(run.Vm.CurrentTimeMs - run.Follower.VmFileMs!.Value) < 1000, $"VM time {run.Vm.CurrentTimeMs} ms vs file {run.Follower.VmFileMs} ms");
        }
    }

    [WhitestKidsFact]
    public void BackwardSeeksJumpWithSectorSearch()
    {
        using var run = _folder.Open();
        var title = run.PlayTitle(8);
        run.Follower.OnPosition(30_000);
        run.RunToHold();

        run.Follower.OnPosition(4_000);
        run.RunToHold();
        AssertAt(run, title, 4_000);
        Assert.Equal(1, run.Follower.Seeks);
        Assert.True(Math.Abs(run.Vm.CurrentTimeMs - 4_000) < 1000, $"VM time {run.Vm.CurrentTimeMs} ms");
    }

    [WhitestKidsFact]
    public void LongJumpsCrossCellsAndChaptersBothWays()
    {
        using var run = _folder.Open();
        var title = run.PlayTitle(1);
        Assert.True(title.Cells.Count >= 6, "the episode has a cell per chapter");

        // Into chapter 6, then back into chapter 2, then a short read forward within it.
        foreach (int chapter in new[] { 6, 2 })
        {
            long ms = title.Chapters[chapter - 1] + 2_000;
            int seeks = run.Follower.Seeks;
            run.Follower.OnPosition(ms);
            run.RunToHold();
            AssertAt(run, title, ms);
            Assert.Equal(seeks + 1, run.Follower.Seeks);
            Assert.Equal(chapter, run.Vm.TitleInfo().Chapter);
            Assert.Equal(chapter, run.Cell);
        }

        long later = title.Chapters[1] + 12_000;
        run.Follower.OnPosition(later);
        run.RunToHold();
        AssertAt(run, title, later);
        Assert.Equal(2, run.Follower.Seeks);
    }

    [WhitestKidsFact]
    public void EndedRunsThePostCommandsBackToAMenu()
    {
        using var run = _folder.Open();
        var title = run.PlayTitle(8);
        run.Follower.OnPosition(title.Cells[^1].FileEndMs - 3_000);
        run.RunToHold();

        run.Follower.OnEnded();
        Assert.True(run.RunToLeave(), "the VM should leave the title");
        _output.WriteLine($"after the end: {run.Vm.Domain}, VTS {run.Vts}, title {run.Vm.TitleInfo()}");
        Assert.Equal(DvdDomain.Menu, run.Vm.Domain);
        Assert.False(run.Follower.Active);
    }

    [WhitestKidsFact]
    public void AChainWithTheSameCellsUsesTheOtherChainsFile()
    {
        using var run = _folder.Open();
        var shared = run.Follower.Find(9, 1);
        Assert.NotNull(shared);
        Assert.Equal(99, shared.Pgc); // index.json lists it for a chain 99 with identical cells
        Assert.Null(run.Follower.Find(10, 1));
    }

    private static void AssertAt(Run run, ConvertedTitle title, long ms)
    {
        var expected = title.Cells.SelectMany(c => c.Vobus).Last(v => v[1] <= ms);
        Assert.Equal(expected[0], run.Follower.VmSector);
        Assert.Equal(expected[1], run.Follower.VmFileMs);
        Assert.True(ms - run.Follower.VmFileMs!.Value < 1100, "the VM should be within one VOBU of the player");
        Assert.Equal(0, run.Follower.DriftMs); // the player's position is inside the VM's VOBU
    }

    /// <summary>The Whitest Kids folder with title entries for VTS 1, 8 and (as chain 99) 9.</summary>
    public sealed class Folder : IDisposable
    {
        private readonly ConvertedFolders _folders = new();
        private string? _path;

        internal Run Open()
        {
            lock (_folders)
            {
                if (_path is null)
                {
                    var built = _folders.Get(RealDiscs.WhitestKidsS1D1) ?? throw new InvalidOperationException("no disc");
                    _path = built.Folder;
                    var shared = ConvertedTitles.Describe(_path, 9, 1, "vts09-shared.mkv");
                    shared.Pgc = 99;
                    ConvertedTitles.Add(
                        _path,
                        ConvertedTitles.Describe(_path, 1, 1, "vts01-pgc01.mkv"),
                        ConvertedTitles.Describe(_path, 8, 1, "vts08-pgc01.mkv"),
                        shared);
                }

                return new Run(_path);
            }
        }

        public void Dispose() => _folders.Dispose();
    }

    /// <summary>A VM on the virtual disc with a follower, pumped as DvdSession pumps it.</summary>
    internal sealed class Run : IDisposable
    {
        private const int MaxEvents = 2_000_000;
        private readonly VirtualDisc _disc;
        private readonly byte[] _block = new byte[2048];

        public Run(string folder)
        {
            _disc = new VirtualDisc(folder);
            Vm = DvdVm.OpenStream(_disc, "en", "en");
            Follower = new ConvertedTitleFollower(_disc.Index, folder);
        }

        public DvdVm Vm { get; }

        public ConvertedTitleFollower Follower { get; }

        public int Vts { get; private set; }

        public int Cell { get; private set; }

        /// <summary>Starts a title the way the viewer's jump list does, and enters its file at the first NAV pack.</summary>
        public ConvertedTitle PlayTitle(int number)
        {
            // Let the disc start (first play, into a menu) before jumping.
            Pump(() => Vm.Domain == DvdDomain.Menu);
            Assert.True(Vm.PlayChapter(number, 1));
            (ConvertedTitle Title, int Pgc)? pending = null;
            bool entered = Pump(() => Follower.Active, onCell: () =>
            {
                pending = Vm.Domain == DvdDomain.Title && Follower.Find(Vts, Vm.CurrentProgram().Pgc) is { } t ? (t, Vm.CurrentProgram().Pgc) : null;
            }, onNav: sector =>
            {
                if (pending is { } p)
                {
                    Follower.Enter(p.Title, Vts, p.Pgc, sector);
                    pending = null;
                }
            });
            Assert.True(entered, $"title {number} should have been entered");
            return Follower.Title!;
        }

        /// <summary>Follows until the follower holds.</summary>
        public void RunToHold()
        {
            for (int i = 0; i < MaxEvents; i++)
            {
                var step = Follower.NextStep();
                if (step.Action == FollowAction.Hold)
                {
                    return;
                }

                if (step.Action == FollowAction.Seek)
                {
                    Assert.True(Vm.SeekPgcSector(step.PgcOffset), Vm.LastError);
                    continue;
                }

                Assert.True(ReadOne(), "the VM left the title while following");
            }

            Assert.Fail("the follower never held");
        }

        /// <summary>Follows until the VM leaves the chain (true) or the events run out.</summary>
        public bool RunToLeave()
        {
            for (int i = 0; i < MaxEvents && Follower.Active; i++)
            {
                var step = Follower.NextStep();
                if (step.Action == FollowAction.Seek)
                {
                    Vm.SeekPgcSector(step.PgcOffset);
                    continue;
                }

                if (step.Action == FollowAction.Hold)
                {
                    return false;
                }

                ReadOne();
            }

            return !Follower.Active;
        }

        public void Dispose()
        {
            Vm.Dispose();
            _disc.Dispose();
        }

        /// <summary>Reads one event as the session does while following; false if the VM left the chain.</summary>
        private bool ReadOne()
        {
            Assert.True(Vm.NextBlock(_block, out int evt, out int len), Vm.LastError);
            switch (evt)
            {
                case 2: // still
                    Vm.StillSkip();
                    break;
                case 13: // wait
                    Vm.WaitSkip();
                    break;
                case 5: // VTS change
                    Vts = BitConverter.ToInt32(_block, 8);
                    Follower.Leave();
                    return false;
                case 6: // cell change
                    Cell = BitConverter.ToInt32(_block, 0);
                    if (Vm.Domain != DvdDomain.Title || Vts != Follower.Vts || Vm.CurrentProgram().Pgc != Follower.Pgc)
                    {
                        Follower.Leave();
                        return false;
                    }

                    break;
                case 7: // NAV packet
                    if (NavPacket.TryParse(_block.AsSpan(0, len)) is { } nav)
                    {
                        Follower.OnNav(nav.Sector);
                    }

                    break;
                case 8: // stop
                    Follower.Leave();
                    return false;
            }

            return true;
        }

        private bool Pump(Func<bool> until, Action? onCell = null, Action<long>? onNav = null)
        {
            for (int i = 0; i < MaxEvents; i++)
            {
                if (until())
                {
                    return true;
                }

                Assert.True(Vm.NextBlock(_block, out int evt, out int len), Vm.LastError);
                switch (evt)
                {
                    case 2:
                        Vm.StillSkip();
                        break;
                    case 13:
                        Vm.WaitSkip();
                        break;
                    case 5:
                        Vts = BitConverter.ToInt32(_block, 8);
                        break;
                    case 6:
                        Cell = BitConverter.ToInt32(_block, 0);
                        onCell?.Invoke();
                        break;
                    case 7:
                        if (NavPacket.TryParse(_block.AsSpan(0, len)) is { } nav)
                        {
                            onNav?.Invoke(nav.Sector);
                        }

                        break;
                    case 8:
                        return until();
                }
            }

            return until();
        }
    }
}

/// <summary>A fact that needs the Whitest Kids disc; skipped when it is not on this machine.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class WhitestKidsFactAttribute : FactAttribute
{
    public WhitestKidsFactAttribute()
    {
        if (!TestDiscs.Has(TestDiscs.WhitestKidsS1D1))
        {
            Skip = $"{TestDiscs.WhitestKidsS1D1} is not on this machine.";
        }
    }
}
