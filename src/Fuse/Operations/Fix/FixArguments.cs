using Fuse.Protocol.Swarm;
namespace Fuse.Operations.Fix;

/// <summary>
///     What <c>fuse fix</c> was told: the paths to fix, the session to fix for, and whether to show the unified diff,
///     write the verified fixes to disk, or print the plan as JSON. Preview is the default; nothing is written unless
///     <paramref name="Apply"/> is set.
/// </summary>
/// <param name="Paths">The files, directories, or glob patterns to fix, as named; empty fixes every changed file in scope.</param>
/// <param name="Session">The session whose files to fix and whose ownership the engine checks, or null for <c>FUSE_SESSION</c>.</param>
/// <param name="Diff">True to ask the engine for a unified diff of the plan.</param>
/// <param name="Apply">True to write the verified plan to the working tree instead of previewing it.</param>
/// <param name="Json">True for the plan's JSON object instead of text.</param>
internal sealed record FixArguments(IReadOnlyList<string> Paths, string? Session, bool Diff, bool Apply, bool Json)
{
    /// <summary>The usage line printed when the command line does not parse.</summary>
    internal const string Usage = "usage: fuse fix [paths...] [--session <name>] [--diff] [--apply] [--json]";

    /// <summary>
    ///     Parses <paramref name="args"/>, the tokens after <c>fuse fix</c>. Help tokens are dropped: the command
    ///     prints help before parsing, so one here never reaches an operation. After <c>--</c> every token is a path.
    /// </summary>
    /// <param name="args">The command line after <c>fuse fix</c>.</param>
    /// <returns>The parsed arguments, or the refusal to print when they do not parse.</returns>
    public static ParseResult<FixArguments> Parse(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var paths = new List<string>();
        string? session = null;
        var diff = false;
        var apply = false;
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

            if (IsHelp(token))
                continue;
            if (token == "--diff")
            {
                diff = true;
                continue;
            }

            if (token == "--apply")
            {
                apply = true;
                continue;
            }

            if (token == "--json")
            {
                json = true;
                continue;
            }

            if (token == "--session" || token.StartsWith("--session=", StringComparison.Ordinal))
            {
                if (session is not null)
                    return new ParseResult<FixArguments>.Refused("fuse: --session is given more than once; name it once");
                var value = token.StartsWith("--session=", StringComparison.Ordinal)
                    ? token["--session=".Length..]
                    : ++i < args.Count ? args[i] : null;
                if (string.IsNullOrWhiteSpace(value))
                    return new ParseResult<FixArguments>.Refused("fuse: --session takes the session's id");
                session = value;
                continue;
            }

            if (token.StartsWith("--", StringComparison.Ordinal))
                return new ParseResult<FixArguments>.Refused($"fuse: '{token}' is not a fuse fix option\n{Usage}");
            // A single dash that is not help starts a path, such as -Notes.cs.
            paths.Add(token);
        }

        return new ParseResult<FixArguments>.Parsed(new FixArguments(paths, session, diff, apply, json));
    }

    /// <summary>The wire request the arguments describe, for the session <paramref name="environmentSession"/> names when none was given.</summary>
    /// <param name="environmentSession">The session <c>FUSE_SESSION</c> names in this process's environment, or null when it names none.</param>
    /// <returns>The auto-fix request to send to the engine.</returns>
    internal AutoFixRequest ToRequest(string? environmentSession) => new(Session ?? environmentSession, [.. Paths], Diff);

    /// <summary>Whether <paramref name="token"/> asks for help, which the command answers before parsing.</summary>
    private static bool IsHelp(string token) => token is "--help" or "-h";
}
