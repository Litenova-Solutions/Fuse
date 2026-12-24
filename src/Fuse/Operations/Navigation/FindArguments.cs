using System.Globalization;
namespace Fuse.Operations.Navigation;

/// <summary>
///     What <c>fuse find</c> was told: the query or base type to search for, the project to narrow to, whether to search
///     only type names, how many matches to show, and in what format.
/// </summary>
/// <param name="Query">Case-insensitive substring or <c>*</c> wildcard matching declared symbol names, or null when only <paramref name="Derived"/> is given.</param>
/// <param name="Derived">Optional base type simple name or wildcard naming the declared types to return.</param>
/// <param name="Project">Optional project name or project file path restricting the search.</param>
/// <param name="TypesOnly">True to return only declared types, with <c>--types</c>.</param>
/// <param name="Max">How many matches to show, from 1 to <see cref="MaxLimit"/>.</param>
/// <param name="Json">True for the <see cref="Fuse.Protocol.Navigation.FindReport"/> JSON object instead of text.</param>
/// <param name="IncludeAll">True to search both C# and non-C# repository assets (<c>--all</c>).</param>
/// <param name="AssetKinds">Optional non-C# asset filters (<c>--assets</c>, <c>--docs</c>, <c>--specs</c>, <c>--sql</c>, <c>--frontend</c>).</param>
internal sealed record FindArguments(
    string? Query,
    string? Derived,
    string? Project,
    bool TypesOnly,
    int Max,
    bool Json,
    bool IncludeAll = false,
    string[]? AssetKinds = null)
{
    /// <summary>The usage line printed when the arguments are refused.</summary>
    internal const string Usage = "usage: fuse find [<query>] [--types] [--derived <baseType>] [--project <name>] [--all | --assets <kind> | --docs | --specs | --sql | --frontend] [--max <n>] [--json]";

    private static readonly HashSet<string> ValidAssetKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "ts", "typescript", "svelte", "frontend", "yaml", "specs", "markdown", "docs", "sql",
    };

    /// <summary>The matches shown when <c>--max</c> is not passed.</summary>
    internal const int DefaultMax = 50;

    /// <summary>The most matches <c>--max</c> takes; past it the count is a typo.</summary>
    internal const int MaxLimit = 500;

    /// <summary>
    ///     Parses <paramref name="args"/>. Help tokens are dropped: the command prints help before parsing, so one here
    ///     never reaches a search. After <c>--</c> every token is the query, even one that looks like an option.
    /// </summary>
    /// <param name="args">The tokens after the command name.</param>
    /// <returns>The parsed arguments, or the refusal to print when they do not parse.</returns>
    public static ParseResult<FindArguments> Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        string? query = null;
        string? derived = null;
        string? project = null;
        var typesOnly = false;
        var max = DefaultMax;
        var json = false;
        var includeAll = false;
        List<string>? assetKinds = null;
        var options = true;
        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (token == "--" && options)
            {
                options = false;
                continue;
            }

            if (!options)
            {
                if (query is not null)
                    return Refused($"fuse: find takes one query; '{token}' is a second one");
                query = token;
                continue;
            }

            if (token is "--help" or "-h")
                continue;
            if (token == "--types")
            {
                typesOnly = true;
                continue;
            }

            if (token == "--json")
            {
                json = true;
                continue;
            }

            if (token == "--all")
            {
                includeAll = true;
                continue;
            }

            if (token == "--docs")
            {
                (assetKinds ??= []).Add("markdown");
                continue;
            }

            if (token == "--specs")
            {
                (assetKinds ??= []).Add("yaml");
                continue;
            }

            if (token == "--sql")
            {
                (assetKinds ??= []).Add("sql");
                continue;
            }

            if (token == "--frontend")
            {
                (assetKinds ??= []).Add("frontend");
                continue;
            }

            if (token == "--assets" || token.StartsWith("--assets=", StringComparison.Ordinal))
            {
                var value = TakeValue(token, "--assets", args, ref i);
                if (string.IsNullOrWhiteSpace(value))
                    return Refused($"fuse: --assets takes one or more of ts, svelte, frontend, yaml, specs, markdown, docs, or sql\n{Usage}");
                assetKinds ??= [];
                foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!ValidAssetKinds.Contains(part))
                        return Refused($"fuse: --assets does not recognize '{part}'; use ts, svelte, frontend, yaml, specs, markdown, docs, or sql\n{Usage}");
                    assetKinds.Add(part.ToLowerInvariant());
                }

                continue;
            }

            if (token == "--derived" || token.StartsWith("--derived=", StringComparison.Ordinal))
            {
                var value = TakeValue(token, "--derived", args, ref i);
                if (string.IsNullOrWhiteSpace(value))
                    return Refused($"fuse: --derived takes a base type name or wildcard\n{Usage}");
                derived = value.Trim();
                continue;
            }

            if (token == "--project" || token.StartsWith("--project=", StringComparison.Ordinal))
            {
                var value = TakeValue(token, "--project", args, ref i);
                if (string.IsNullOrWhiteSpace(value))
                    return Refused($"fuse: --project takes a project name or .csproj path\n{Usage}");
                project = value.Trim();
                continue;
            }

            if (token == "--max" || token.StartsWith("--max=", StringComparison.Ordinal))
            {
                var value = TakeValue(token, "--max", args, ref i);
                if (value is null || !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out max) || max < 1 || max > MaxLimit)
                    return Refused(value is null ? $"fuse: --max takes a count of 1 to {MaxLimit}\n{Usage}" : $"fuse: --max takes a count of 1 to {MaxLimit}, not '{value}'");
                continue;
            }

            if (token.StartsWith("--", StringComparison.Ordinal))
                return Refused($"fuse: '{token}' is not a fuse find option\n{Usage}");
            if (query is not null)
                return Refused($"fuse: find takes one query; '{token}' is a second one");
            query = token;
        }

        query = string.IsNullOrWhiteSpace(query) ? null : query.Trim();
        if (query is null && derived is null)
            return Refused(Usage);
        var kindArray = assetKinds is { Count: > 0 } ? assetKinds.Distinct(StringComparer.Ordinal).ToArray() : null;
        return new ParseResult<FindArguments>.Parsed(new FindArguments(query, derived, project, typesOnly, max, json, includeAll, kindArray));
    }

    /// <summary>The value after <paramref name="option"/>, from its <c>=</c> form or the token after it, or null when it takes none.</summary>
    private static string? TakeValue(string token, string option, string[] args, ref int index) =>
        token.Length > option.Length ? token[(option.Length + 1)..] : ++index < args.Length ? args[index] : null;

    /// <summary>The refusal that ends parsing.</summary>
    private static ParseResult<FindArguments> Refused(string message) => new ParseResult<FindArguments>.Refused(message);
}
