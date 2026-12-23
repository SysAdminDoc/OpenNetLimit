namespace OpenNetLimit.CLI;

/// <summary>
/// The options and plain arguments a command was given, read strictly. An option the command
/// doesn't have, one with no value after it, or an argument it has no use for is an error: a
/// dropped --port or --ip would otherwise leave a rule that covers far more than was asked for.
/// </summary>
internal sealed class CommandOptions
{
    private readonly Dictionary<string, List<string>> _values = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _switches = new(StringComparer.OrdinalIgnoreCase);

    private CommandOptions()
    {
    }

    /// <summary>The arguments that aren't options or an option's value, in order.</summary>
    public List<string> Arguments { get; } = [];

    /// <summary>
    /// Reads <paramref name="args"/>. Null, with why on <paramref name="error"/>, when one of them
    /// doesn't belong.
    /// </summary>
    /// <param name="valued">Options that take a value, given once.</param>
    /// <param name="repeated">Options that take a value and can be given again.</param>
    /// <param name="switches">Options without a value.</param>
    /// <param name="maxArguments">How many plain arguments the command takes.</param>
    public static CommandOptions? Parse(
        string[] args,
        TextWriter error,
        string[]? valued = null,
        string[]? repeated = null,
        string[]? switches = null,
        int maxArguments = 0)
    {
        var options = new CommandOptions();
        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (Contains(switches, arg))
            {
                options._switches.Add(arg);
                continue;
            }
            bool once = Contains(valued, arg);
            if (once || Contains(repeated, arg))
            {
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1])
                    || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    error.WriteLine($"Error: {arg} needs a value after it");
                    return null;
                }
                if (!options._values.TryGetValue(arg, out var values))
                    options._values[arg] = values = [];
                else if (once)
                {
                    error.WriteLine($"Error: {arg} was given twice");
                    return null;
                }
                values.Add(args[++i]);
                continue;
            }
            if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                error.WriteLine($"Error: there's no {arg} option here. Run `onl help` for the ones there are.");
                return null;
            }
            if (options.Arguments.Count >= maxArguments)
            {
                error.WriteLine($"Error: '{arg}' isn't expected here. A value with spaces in it needs quotes around it.");
                return null;
            }
            options.Arguments.Add(arg);
        }
        return options;
    }

    /// <summary>The option's value, or null when it wasn't given.</summary>
    public string? Value(string option) =>
        _values.TryGetValue(option, out var values) ? values[0] : null;

    /// <summary>Every value the option was given, in order.</summary>
    public IReadOnlyList<string> Values(string option) =>
        _values.TryGetValue(option, out var values) ? values : [];

    /// <summary>True when a switch was given.</summary>
    public bool Has(string option) => _switches.Contains(option);

    private static bool Contains(string[]? options, string arg) =>
        options is not null && options.Contains(arg, StringComparer.OrdinalIgnoreCase);
}
