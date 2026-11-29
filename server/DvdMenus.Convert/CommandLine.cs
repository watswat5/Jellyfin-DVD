namespace DvdMenus.Convert;

/// <summary>Positional arguments and --name value / --flag options.</summary>
public sealed class CommandLine
{
    private static readonly HashSet<string> Flags = ["json", "resume", "keep-work", "dry-run", "no-browser", "verbose"];

    private readonly Dictionary<string, string> _options = new(StringComparer.Ordinal);

    public List<string> Positional { get; } = [];

    public static CommandLine Parse(IEnumerable<string> args)
    {
        var result = new CommandLine();
        using var e = args.GetEnumerator();
        while (e.MoveNext())
        {
            string arg = e.Current;
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                result.Positional.Add(arg);
                continue;
            }

            string name = arg[2..];
            if (Flags.Contains(name))
            {
                result._options[name] = "true";
            }
            else if (e.MoveNext())
            {
                result._options[name] = e.Current;
            }
            else
            {
                throw new CommandLineException($"--{name} needs a value");
            }
        }

        return result;
    }

    public bool Flag(string name) => _options.ContainsKey(name);

    public string? Value(string name) => _options.GetValueOrDefault(name);

    public int? Int(string name) =>
        Value(name) is { } v ? int.TryParse(v, out int n) ? n : throw new CommandLineException($"--{name} must be a number") : null;

    public string Require(int position, string what) =>
        position < Positional.Count ? Positional[position] : throw new CommandLineException($"missing {what}");
}

public sealed class CommandLineException(string message) : Exception(message);
