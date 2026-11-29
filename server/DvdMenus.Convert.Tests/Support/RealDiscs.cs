namespace DvdMenus.Convert.Tests.Support;

/// <summary>The real discs of <see cref="TestDiscs"/> by name, so attributes can refer to them.</summary>
internal static class RealDiscs
{
    public const string GirlHappy = nameof(TestDiscs.GirlHappy);
    public const string WhitestKidsS1D1 = nameof(TestDiscs.WhitestKidsS1D1);

    public static string Path(string disc) => disc switch
    {
        GirlHappy => TestDiscs.GirlHappy,
        WhitestKidsS1D1 => TestDiscs.WhitestKidsS1D1,
        _ => throw new ArgumentOutOfRangeException(nameof(disc), disc, "Unknown test disc.")
    };
}

/// <summary>A theory whose rows name real discs (<see cref="RealDiscs"/>); skipped when none of them is on this machine.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class RealDiscTheoryAttribute : TheoryAttribute
{
    public RealDiscTheoryAttribute()
    {
        if (!TestDiscs.Has(TestDiscs.GirlHappy) && !TestDiscs.Has(TestDiscs.WhitestKidsS1D1))
        {
            Skip = $"No test discs in {TestDiscs.Folder}.";
        }
    }
}

/// <summary>
/// Builds the converted folder of a real disc once for all tests of a class and deletes it
/// afterwards. Folders go under DVDMENUS_TEST_SCRATCH, or the system's temporary folder.
/// </summary>
public sealed class ConvertedFolders : IDisposable
{
    private readonly Dictionary<string, BuiltFolder?> _built = [];
    private readonly string _root;

    public ConvertedFolders()
    {
        var parent = Environment.GetEnvironmentVariable("DVDMENUS_TEST_SCRATCH");
        if (string.IsNullOrEmpty(parent))
        {
            parent = System.IO.Path.GetTempPath();
        }

        _root = System.IO.Path.Combine(parent, "dvdmenus-virtualdisc-" + Guid.NewGuid().ToString("N")[..8]);
    }

    /// <summary>The converted folder of a disc of <see cref="RealDiscs"/>, or null when the ISO is not on this machine.</summary>
    internal BuiltFolder? Get(string disc)
    {
        lock (_built)
        {
            if (!_built.TryGetValue(disc, out var built))
            {
                var iso = RealDiscs.Path(disc);
                built = TestDiscs.Has(iso) ? ConvertedFolderBuilder.Build(iso, System.IO.Path.Combine(_root, disc)) : null;
                _built[disc] = built;
            }

            return built;
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
