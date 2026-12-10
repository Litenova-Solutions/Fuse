using System.Globalization;
namespace Fuse.Operations.Swarm;

/// <summary>What <c>fuse partition</c> was told: which paths to partition, how many worker slices a wave may hold, where to write the sessions and guards lines, and in what format to print.</summary>
/// <param name="Paths">The files, directories, and glob patterns as named, or empty for the full repository.</param>
/// <param name="Workers">Maximum parallel worker slices per wave (1 to 64; default 8).</param>
/// <param name="EmitSessions">The file to write <c>name&lt;TAB&gt;pattern</c> session lines to, or null to write none.</param>
/// <param name="EmitGuards">The file to write <c>guard&lt;TAB&gt;pattern</c> freeze lines to, or null to write none.</param>
/// <param name="Json">True for the JSON report instead of text.</param>
internal sealed record PartitionArguments(
    IReadOnlyList<string> Paths,
    int Workers,
    string? EmitSessions,
    string? EmitGuards,
    bool Json)
{
    /// <summary>The usage line printed when the arguments are refused.</summary>
    internal const string Usage = "usage: fuse partition [paths...] [--workers <n>] [--emit-sessions <file>] [--emit-guards <file>] [--json]";

    /// <summary>The parallel worker slices per wave when <c>--workers</c> is not named.</summary>
    internal const int DefaultWorkers = 8;

    /// <summary>The least parallel worker slices per wave <c>--workers</c> takes.</summary>
    internal const int MinWorkers = 1;

    /// <summary>The most parallel worker slices per wave <c>--workers</c> takes.</summary>
    internal const int MaxWorkers = 64;

    /// <summary>
    ///     Parses <paramref name="args"/>. Help tokens are dropped: the command prints help before parsing, so one here
    ///     never reaches a partition. After <c>--</c> every token is a path, even one that looks like an option.
    /// </summary>
    /// <param name="args">The tokens after the command name.</param>
    /// <returns>The parsed arguments, or the refusal to print when they do not parse.</returns>
    public static ParseResult<PartitionArguments> Parse(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var paths = new List<string>();
        var workers = DefaultWorkers;
        string? emitSessions = null;
        string? emitGuards = null;
        var json = false;
        var options = true;
        for (var i = 0; i < args.Count; i++)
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
            if (token == "--json")
            {
                json = true;
                continue;
            }

            if (token == "--workers" || token.StartsWith("--workers=", StringComparison.Ordinal))
            {
                var refusal = TakeWorkers(token, args, ref i, out workers);
                if (refusal is not null)
                    return Refused(refusal);
                continue;
            }

            if (token == "--emit-sessions" || token.StartsWith("--emit-sessions=", StringComparison.Ordinal))
            {
                var refusal = TakeFile(token, args, ref i, "--emit-sessions", out emitSessions);
                if (refusal is not null)
                    return Refused(refusal);
                continue;
            }

            if (token == "--emit-guards" || token.StartsWith("--emit-guards=", StringComparison.Ordinal))
            {
                var refusal = TakeFile(token, args, ref i, "--emit-guards", out emitGuards);
                if (refusal is not null)
                    return Refused(refusal);
                continue;
            }

            if (token.StartsWith("--", StringComparison.Ordinal))
                return Refused($"fuse: '{token}' is not a fuse partition option\n{Usage}");
            // A single dash that is not help starts a path, such as -Notes.cs.
            paths.Add(token);
        }

        return new ParseResult<PartitionArguments>.Parsed(new PartitionArguments(paths, workers, emitSessions, emitGuards, json));
    }

    /// <summary>The refusal for <paramref name="message"/>.</summary>
    /// <param name="message">The line to print, starting with <c>fuse:</c>.</param>
    /// <returns>The refused parse.</returns>
    private static ParseResult<PartitionArguments> Refused(string message) => new ParseResult<PartitionArguments>.Refused(message);

    /// <summary>The count <c>--workers</c> takes, from the token after it or after <c>=</c>, or the refusal when it takes none in range.</summary>
    /// <param name="token">The option token as named.</param>
    /// <param name="args">The tokens being parsed.</param>
    /// <param name="i">The index of <paramref name="token"/>, advanced past a separate value token.</param>
    /// <param name="workers">The parsed count when the refusal is null.</param>
    /// <returns>The refusal to print, or null when the count parses.</returns>
    private static string? TakeWorkers(string token, IReadOnlyList<string> args, ref int i, out int workers)
    {
        workers = DefaultWorkers;
        var text = token.StartsWith("--workers=", StringComparison.Ordinal) ? token["--workers=".Length..] : ++i < args.Count ? args[i] : null;
        if (text is null)
            return $"fuse: --workers takes a count of {MinWorkers} to {MaxWorkers}\n{Usage}";
        if (!int.TryParse(text, CultureInfo.InvariantCulture, out workers) || workers < MinWorkers || workers > MaxWorkers)
            return $"fuse: --workers takes a count of {MinWorkers} to {MaxWorkers}, not '{text}'";
        return null;
    }

    /// <summary>The file <paramref name="option"/> takes, from the token after it or after <c>=</c>, or the refusal when it takes none.</summary>
    /// <param name="token">The option token as named.</param>
    /// <param name="args">The tokens being parsed.</param>
    /// <param name="i">The index of <paramref name="token"/>, advanced past a separate value token.</param>
    /// <param name="option">The option name the refusal names.</param>
    /// <param name="file">The parsed file when the refusal is null.</param>
    /// <returns>The refusal to print, or null when a file was named.</returns>
    private static string? TakeFile(string token, IReadOnlyList<string> args, ref int i, string option, out string? file)
    {
        file = null;
        var prefix = option + "=";
        var text = token.StartsWith(prefix, StringComparison.Ordinal) ? token[prefix.Length..] : ++i < args.Count ? args[i] : null;
        if (string.IsNullOrWhiteSpace(text))
            return $"fuse: {option} takes a file path\n{Usage}";
        file = text;
        return null;
    }
}
