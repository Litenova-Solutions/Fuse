namespace Fuse.Operations.Navigation;

/// <summary>What <c>fuse outline</c> was told: which paths or project to read, and in what form.</summary>
/// <param name="Paths">The files, directories, and glob patterns as named, or empty when only <paramref name="Project"/> was given.</param>
/// <param name="Project">The project name or project file path to outline, or null when none was named.</param>
/// <param name="TypesOnly">True for one compact line per declared type instead of the full skeleton.</param>
/// <param name="Json">True for the JSON report instead of text.</param>
internal sealed record OutlineArguments(IReadOnlyList<string> Paths, string? Project, bool TypesOnly, bool Json)
{
    /// <summary>The usage line printed when the arguments are refused.</summary>
    internal const string Usage = "usage: fuse outline <paths...> [--project <name-or-path>] [--types] [--json]";

    /// <summary>How many paths one skeleton outline accepts before it asks for a narrower path.</summary>
    internal const int MaxFiles = 200;

    /// <summary>How many paths one types-only outline accepts, which is higher because each line costs fewer tokens.</summary>
    internal const int MaxTypesOnlyFiles = 1000;

    /// <summary>
    ///     Parses <paramref name="args"/>. Help tokens are dropped: the command prints help before parsing, so one here
    ///     never reaches an outline. After <c>--</c> every token is a path, even one that looks like an option.
    /// </summary>
    /// <param name="args">The tokens after the command name.</param>
    /// <returns>The parsed arguments, or the refusal to print when they do not parse.</returns>
    public static ParseResult<OutlineArguments> Parse(string[] args)
    {
        var paths = new List<string>();
        string? project = null;
        var typesOnly = false;
        var json = false;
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
                paths.Add(token);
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

            if (token == "--project" || token.StartsWith("--project=", StringComparison.Ordinal))
            {
                var value = token.StartsWith("--project=", StringComparison.Ordinal) ? token["--project=".Length..] : ++i < args.Length ? args[i] : null;
                if (string.IsNullOrWhiteSpace(value))
                    return new ParseResult<OutlineArguments>.Refused($"fuse: --project takes a project name or .csproj path\n{Usage}");
                project = value;
                continue;
            }

            if (token.StartsWith("--", StringComparison.Ordinal))
                return new ParseResult<OutlineArguments>.Refused($"fuse: '{token}' is not a fuse outline option\n{Usage}");
            // A single dash that is not help starts a path, such as -Notes.cs.
            paths.Add(token);
        }

        if (paths.Count == 0 && project is null)
            return new ParseResult<OutlineArguments>.Refused(Usage);
        return new ParseResult<OutlineArguments>.Parsed(new OutlineArguments(paths, project, typesOnly, json));
    }
}
