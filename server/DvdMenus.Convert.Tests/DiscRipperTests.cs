using DvdMenus.Convert.Ripping;

namespace DvdMenus.Convert.Tests;

public class DiscRipperTests
{
    [Fact]
    public void RipsAnImageFileToIdenticalBytes()
    {
        string source = TestDiscs.GirlHappy;
        if (!TestDiscs.Has(source))
        {
            return; // no test disc on this machine
        }

        string dir = Path.Combine(Path.GetTempPath(), "dvdmenus-rip-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string output = Path.Combine(dir, "out.iso");
            var result = new DiscRipper().Rip(source, output, resume: false, progress: null, CancellationToken.None);

            Assert.Empty(result.BadSectors);
            Assert.False(File.Exists(output + ".part"));
            Assert.Equal(new FileInfo(source).Length, new FileInfo(output).Length);
            Assert.True(FilesEqual(source, output));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ResumeContinuesFromPartFile()
    {
        string source = TestDiscs.GirlHappy;
        if (!TestDiscs.Has(source))
        {
            return;
        }

        string dir = Path.Combine(Path.GetTempPath(), "dvdmenus-rip-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string output = Path.Combine(dir, "out.iso");
            using var cts = new CancellationTokenSource();
            var stop = new Progress0(p =>
            {
                if (p.SectorsDone > 5000)
                {
                    cts.Cancel();
                }
            });
            Assert.ThrowsAny<OperationCanceledException>(() =>
                new DiscRipper().Rip(source, output, false, stop, cts.Token));
            Assert.True(File.Exists(output + ".part"));

            // A torn last sector must be redone.
            using (var f = new FileStream(output + ".part", FileMode.Append))
            {
                f.Write(new byte[100]);
            }

            new DiscRipper().Rip(source, output, resume: true, progress: null, CancellationToken.None);
            Assert.True(FilesEqual(source, output));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static bool FilesEqual(string a, string b)
    {
        using var fa = File.OpenRead(a);
        using var fb = File.OpenRead(b);
        var ba = new byte[1 << 20];
        var bb = new byte[1 << 20];
        while (true)
        {
            int na = fa.ReadAtLeast(ba, ba.Length, throwOnEndOfStream: false);
            int nb = fb.ReadAtLeast(bb, bb.Length, throwOnEndOfStream: false);
            if (na != nb || !ba.AsSpan(0, na).SequenceEqual(bb.AsSpan(0, nb)))
            {
                return false;
            }

            if (na == 0)
            {
                return true;
            }
        }
    }

    private sealed class Progress0(Action<RipProgress> action) : IProgress<RipProgress>
    {
        public void Report(RipProgress value) => action(value);
    }
}
