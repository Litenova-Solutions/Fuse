using System.Globalization;
namespace Fuse.Operations.Navigation.SymbolPaths;

/// <summary>
///     Parsed arguments for <c>fuse path &lt;from-symbol&gt; &lt;to-symbol&gt; [--max-depth &lt;n&gt;] [--max-paths &lt;n&gt;] [--kinds &lt;list&gt;] [--json]</c>.
/// </summary>
/// <param name="FromSymbol">Starting symbol name or canonical id.</param>
/// <param name="ToSymbol">Destination symbol name or canonical id.</param>
/// <param name="MaxDepth">Maximum edges per path, from 1 to <see cref="MaxDepthLimit"/>.</param>
/// <param name="MaxPaths">Maximum paths returned, from 1 to <see cref="MaxPathsLimit"/>.</param>
/// <param name="Kinds">Optional edge kinds filter, or null for all kinds.</param>
/// <param name="Json">True to emit the <c>SymbolPathReport</c> JSON object.</param>
internal sealed record PathArguments(
    string FromSymbol,
    string ToSymbol,
    int MaxDepth,
    int MaxPaths,
    string[]? Kinds,
    bool Json)
{
    /// <summary>Default hop cap when <c>--max-depth</c> is omitted.</summary>
    internal const int DefaultMaxDepth = 6;

    /// <summary>Largest accepted <c>--max-depth</c> value.</summary>
    internal const int MaxDepthLimit = 16;

    /// <summary>Default path count when <c>--max-paths</c> is omitted.</summary>
    internal const int DefaultMaxPaths = 5;

    /// <summary>Largest accepted <c>--max-paths</c> value.</summary>
    internal const int MaxPathsLimit = 25;

    private static readonly HashSet<string> ValidKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "call", "implementation", "override", "type", "read", "write", "attribute",
    };

    /// <summary>Parses the command line tokens after <c>fuse path</c>.</summary>
    /// <param name="args">The tokens after <c>path</c>.</param>
    /// <returns>The parsed arguments, or a refusal message explaining what failed to parse.</returns>
    public static ParseResult<PathArguments> Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var positional = new List<string>(2);
        var maxDepth = DefaultMaxDepth;
        var maxPaths = DefaultMaxPaths;
        List<string>? kinds = null;
        var json = false;
        var options = true;

        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (options && token is "--help" or "-h")
                continue;
            if (options && token == "--")
            {
                options = false;
                continue;
            }

            if (options && token == "--json")
            {
                json = true;
                continue;
            }

            if (options && (token == "--max-depth" || token.StartsWith("--max-depth=", StringComparison.Ordinal)))
            {
                var value = TakeValue(token, "--max-depth", args, ref i);
                if (value is null || !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out maxDepth) || maxDepth < 1 || maxDepth > MaxDepthLimit)
                    return Refused(value is null ? "fuse: --max-depth takes a count of 1 to 16" : $"fuse: --max-depth takes a count of 1 to 16, not '{value}'");
                continue;
            }

            if (options && (token == "--max-paths" || token.StartsWith("--max-paths=", StringComparison.Ordinal)))
            {
                var value = TakeValue(token, "--max-paths", args, ref i);
                if (value is null || !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out maxPaths) || maxPaths < 1 || maxPaths > MaxPathsLimit)
                    return Refused(value is null ? "fuse: --max-paths takes a count of 1 to 25" : $"fuse: --max-paths takes a count of 1 to 25, not '{value}'");
                continue;
            }

            if (options && (token == "--kinds" || token.StartsWith("--kinds=", StringComparison.Ordinal)))
            {
                var value = TakeValue(token, "--kinds", args, ref i);
                if (string.IsNullOrWhiteSpace(value))
                    return Refused("fuse: --kinds takes a comma-separated list of call, implementation, override, type, read, write, or attribute");
                kinds ??= [];
                foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!ValidKinds.Contains(part))
                        return Refused($"fuse: --kinds does not recognize '{part}'; use call, implementation, override, type, read, write, or attribute");
                    kinds.Add(part.ToLowerInvariant());
                }

                continue;
            }

            if (options && token.StartsWith('-'))
                return Refused($"fuse: path takes <from-symbol> <to-symbol> [--max-depth <n>] [--max-paths <n>] [--kinds <list>] [--json]; '{token}' is not one");

            positional.Add(token);
        }

        if (positional.Count != 2 || string.IsNullOrWhiteSpace(positional[0]) || string.IsNullOrWhiteSpace(positional[1]))
            return Refused("fuse: path takes <from-symbol> <to-symbol> [--max-depth <n>] [--max-paths <n>] [--kinds <list>] [--json]");

        var kindArray = kinds is { Count: > 0 } ? kinds.Distinct(StringComparer.Ordinal).ToArray() : null;
        return new ParseResult<PathArguments>.Parsed(new PathArguments(positional[0].Trim(), positional[1].Trim(), maxDepth, maxPaths, kindArray, json));
    }

    private static string? TakeValue(string token, string option, string[] args, ref int index) =>
        token.Length > option.Length ? token[(option.Length + 1)..] : ++index < args.Length ? args[index] : null;

    private static ParseResult<PathArguments> Refused(string message) => new ParseResult<PathArguments>.Refused(message);
}
