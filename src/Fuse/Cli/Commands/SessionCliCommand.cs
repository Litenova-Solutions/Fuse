using Fuse.Operations;
using Fuse.Operations.Session;
namespace Fuse.Cli;

/// <summary>The session commands: registration, contract guard, and the watch stream.</summary>
internal static class SessionCliCommand
{
    /// <summary>
    ///     Runs <c>fuse session</c>: registers an external writer, or freezes contract patterns for a guard. The
    ///     subcommand is parsed before the repository is found (<see cref="ParseSession"/>), so a usage failure never
    ///     depends on being inside a repository; the subcommand's own arguments are read by the session operation.
    /// </summary>
    internal static async Task<int> SessionAsync(string[] args, CancellationToken cancellationToken)
    {
        var parsed = ParseSession(args);
        if (parsed is ParseResult<SessionArguments>.Refused refused)
        {
            Console.Error.WriteLine(refused.Message);
            Console.Error.WriteLine(CommandUsage.Session);
            return 2;
        }

        var root = CommandDispatcher.RequireRoot();
        if (root is null)
            return 2;
        var result = await SessionOperation.RunAsync(root, args, cancellationToken).ConfigureAwait(false);
        return CommandDispatcher.Print(result);
    }

    /// <summary>
    ///     Parses <c>fuse session</c>'s subcommand before any repository lookup: no subcommand, or one this build does
    ///     not have, is refused here. The subcommand's own arguments stay with the session operation, which reads them
    ///     under the root it was given.
    /// </summary>
    internal static ParseResult<SessionArguments> ParseSession(string[] args)
    {
        if (args.Length == 0)
            return new ParseResult<SessionArguments>.Refused("fuse: session takes begin, list, end or guard");
        return args[0] switch
        {
            "begin" or "list" or "end" or "guard" => new ParseResult<SessionArguments>.Parsed(new SessionArguments(args[0], [.. args.Skip(1)])),
            var other => new ParseResult<SessionArguments>.Refused($"fuse: '{other}' is not a session command"),
        };
    }

    /// <summary><c>fuse watch (--session &lt;name&gt; | --all) [--json]</c>: streams answers and guard violations until cancelled.</summary>
    internal static async Task<int> WatchAsync(string[] args, CancellationToken cancellationToken)
    {
        var parsed = ParseWatch(args);
        if (parsed is ParseResult<WatchArguments>.Refused refused)
        {
            Console.Error.WriteLine(refused.Message);
            return 2;
        }

        var arguments = ((ParseResult<WatchArguments>.Parsed)parsed).Value;
        var root = CommandDispatcher.RequireRoot();
        if (root is null)
            return 2;
        var result = await WatchOperation.RunAsync(root, arguments.Session, arguments.All, arguments.Json, Console.Out, cancellationToken).ConfigureAwait(false);
        if (result.Outcome == Outcome.Unanswered)
        {
            Console.Error.WriteLine(result.Text);
            return 2;
        }

        return result.ExitCode;
    }

    /// <summary>
    ///     Parses <c>fuse watch</c>'s arguments before any repository lookup: exactly one of <c>--session &lt;name&gt;</c>
    ///     or <c>--all</c>, each at most once, and <c>--json</c> at most once. Anything else, a <c>--session</c> without
    ///     its name, or a name no session can be recorded under, is refused with the usage line.
    /// </summary>
    internal static ParseResult<WatchArguments> ParseWatch(string[] args)
    {
        string? session = null;
        var all = false;
        var json = false;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--session" && session is null && i + 1 < args.Length)
                session = args[++i];
            else if (args[i].StartsWith("--session=", StringComparison.Ordinal) && session is null && args[i].Length > "--session=".Length)
                session = args[i]["--session=".Length..];
            else if (args[i] == "--all" && !all)
                all = true;
            else if (args[i] == "--json" && !json)
                json = true;
            else
                return new ParseResult<WatchArguments>.Refused(WatchOperation.Usage);
        }

        if ((all && session is not null) || (!all && session is null) || (!all && SessionOperation.SessionFromValue(session) is null))
            return new ParseResult<WatchArguments>.Refused(WatchOperation.Usage);

        return new ParseResult<WatchArguments>.Parsed(new WatchArguments(session, all, json));
    }

    /// <summary>What <c>fuse session</c> runs: its subcommand and the words after it, which the session operation reads.</summary>
    /// <param name="Subcommand">One of <c>begin</c>, <c>list</c>, <c>end</c>, or <c>guard</c>.</param>
    /// <param name="Rest">The words after the subcommand.</param>
    internal sealed record SessionArguments(string Subcommand, string[] Rest);

    /// <summary>What <c>fuse watch</c> streams: one session or every session, as text or as NDJSON lines.</summary>
    /// <param name="Session">The session to stream, or null when <paramref name="All"/> holds.</param>
    /// <param name="All">True to watch every session, worktree, and guard violation.</param>
    /// <param name="Json">True to emit one NDJSON line per event.</param>
    internal sealed record WatchArguments(string? Session, bool All, bool Json);
}
