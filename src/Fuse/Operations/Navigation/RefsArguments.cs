using System.Globalization;
using Fuse.Protocol.Navigation;
namespace Fuse.Operations.Navigation;

/// <summary>
///     What <c>fuse refs</c> was told: which symbol to inspect, whether to expand implementations, how many references
///     to show, and in what format.
/// </summary>
/// <param name="Target">The symbol addressed by <c>--at</c> or <c>--symbol</c>.</param>
/// <param name="IncludeImplementations">True to expand implementations, overrides, and derived types with <c>--implementations</c>.</param>
/// <param name="MaxReferences">How many references to show, from 1 to <see cref="MaxReferencesLimit"/>.</param>
/// <param name="Json">True for the <see cref="SymbolRefsReport"/> JSON object instead of text.</param>
/// <param name="Callers">True to show only call references, with <c>--callers</c>.</param>
/// <param name="Kind">The one reference kind to show, with <c>--kind</c>, or null for every kind.</param>
/// <param name="Depth">Transitive caller depth when <c>--callers</c> is set (default 1, max 8).</param>
internal sealed record RefsArguments(
    SymbolTargetSpec Target,
    bool IncludeImplementations,
    int MaxReferences,
    bool Json,
    bool Callers = false,
    string? Kind = null,
    int Depth = 1)
{
    /// <summary>The references shown when <c>--max</c> is not passed.</summary>
    internal const int DefaultMaxReferences = 100;

    /// <summary>The most references <c>--max</c> takes; past it the count is a typo.</summary>
    internal const int MaxReferencesLimit = 10000;

    /// <summary>The largest <c>--depth</c> accepted for transitive <c>--callers</c> lookups.</summary>
    internal const int MaxDepthLimit = 8;

    /// <summary>
    ///     Parses <paramref name="args"/>. Help tokens are dropped: the command prints help before parsing, so one here
    ///     never reaches a refs lookup.
    /// </summary>
    /// <param name="args">The command line after <c>fuse refs</c>.</param>
    /// <returns>The parsed arguments, or the refusal to print when they do not parse.</returns>
    public static ParseResult<RefsArguments> Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        SymbolTargetSpec? target = null;
        var implementations = false;
        var maxReferences = DefaultMaxReferences;
        var json = false;
        var callers = false;
        string? kind = null;
        var depth = 1;
        var depthGiven = false;
        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (IsHelp(token))
                continue;
            if (token == "--implementations")
            {
                implementations = true;
                continue;
            }

            if (token == "--json")
            {
                json = true;
                continue;
            }

            if (token == "--callers")
            {
                callers = true;
                continue;
            }

            if (token == "--depth" || token.StartsWith("--depth=", StringComparison.Ordinal))
            {
                var text = TakeValue(token, "--depth", args, ref i);
                if (text is null || !int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out depth) || depth < 1 || depth > MaxDepthLimit)
                    return Refused(text is null ? "fuse: --depth takes a count of 1 to 8" : $"fuse: --depth takes a count of 1 to 8, not '{text}'");
                depthGiven = true;
                continue;
            }

            if (token == "--kind" || token.StartsWith("--kind=", StringComparison.Ordinal))
            {
                var text = TakeValue(token, "--kind", args, ref i);
                if (string.IsNullOrWhiteSpace(text))
                    return Refused("fuse: --kind takes a reference kind such as call, read, write, type, base, attribute, using, or cref");
                kind = text.Trim();
                continue;
            }

            if (token == "--at" || token.StartsWith("--at=", StringComparison.Ordinal))
            {
                var text = TakeValue(token, "--at", args, ref i);
                if (text is null)
                    return Refused("fuse: --at takes <path:line:col> with a 1-based line and column");
                var refusal = ReadAt(text, out var location);
                if (refusal is not null)
                    return Refused(refusal);
                if (target is not null)
                    return Refused("fuse: refs takes one target; give --at or --symbol, not both");
                target = location;
                continue;
            }

            if (token == "--symbol" || token.StartsWith("--symbol=", StringComparison.Ordinal))
            {
                var text = TakeValue(token, "--symbol", args, ref i);
                if (string.IsNullOrWhiteSpace(text))
                    return Refused("fuse: --symbol takes a qualified type or member name");
                if (target is not null)
                    return Refused("fuse: refs takes one target; give --at or --symbol, not both");
                target = new SymbolTargetSpec.BySymbol(text);
                continue;
            }

            if (token == "--max" || token.StartsWith("--max=", StringComparison.Ordinal))
            {
                var text = TakeValue(token, "--max", args, ref i);
                if (text is null || !int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out maxReferences) || maxReferences < 1 || maxReferences > MaxReferencesLimit)
                    return Refused(text is null ? "fuse: --max takes a count of 1 to 10000" : $"fuse: --max takes a count of 1 to 10000, not '{text}'");
                continue;
            }

            if (token.StartsWith('-'))
                return Refused($"fuse: refs takes (--at <path:line:col> | --symbol <qualified-name>) [--implementations] [--max <n>] [--json]; '{token}' is not one");
            return Refused($"fuse: refs takes no paths; '{token}' is not one");
        }

        if (target is null)
            return Refused("fuse: refs takes --at <path:line:col> or --symbol <qualified-name>; give one to name the symbol");
        if (callers && kind is not null)
            return Refused("fuse: refs takes --callers or --kind, not both; --callers already asks for the call kind");
        if (depthGiven && !callers)
            return Refused("fuse: --depth requires --callers; pass --callers --depth <n> for transitive callers");
        return new ParseResult<RefsArguments>.Parsed(new RefsArguments(target, implementations, maxReferences, json, callers, kind, depth));
    }

    /// <summary>Whether <paramref name="token"/> asks for help, which the command answers before parsing.</summary>
    private static bool IsHelp(string token) => token is "--help" or "-h";

    /// <summary>The value after <paramref name="option"/>, from its <c>=</c> form or the token after it, or null when it takes none.</summary>
    private static string? TakeValue(string token, string option, string[] args, ref int index) =>
        token.Length > option.Length ? token[(option.Length + 1)..] : ++index < args.Length ? args[index] : null;

    /// <summary>
    ///     Reads <paramref name="text"/> as <c>path:line:column</c>, splitting the two trailing colons so a Windows drive
    ///     letter stays part of the path.
    /// </summary>
    /// <returns>The refusal to print, or null when <paramref name="location"/> is set.</returns>
    private static string? ReadAt(string text, out SymbolTargetSpec.AtLocation? location)
    {
        location = null;
        var columnColon = text.LastIndexOf(':');
        var lineColon = columnColon > 0 ? text.LastIndexOf(':', columnColon - 1) : -1;
        if (lineColon <= 0)
            return $"fuse: --at takes <path:line:col> with a 1-based line and column, not '{text}'";
        var path = text[..lineColon];
        if (string.IsNullOrWhiteSpace(path)
            || !int.TryParse(text[(lineColon + 1)..columnColon], NumberStyles.None, CultureInfo.InvariantCulture, out var line)
            || !int.TryParse(text[(columnColon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var column)
            || line < 1
            || column < 1)
            return $"fuse: --at takes <path:line:col> with a 1-based line and column, not '{text}'";
        location = new SymbolTargetSpec.AtLocation(path, line, column);
        return null;
    }

    /// <summary>The refusal that ends parsing.</summary>
    private static ParseResult<RefsArguments> Refused(string message) => new ParseResult<RefsArguments>.Refused(message);
}
