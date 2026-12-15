using System.Globalization;
using Fuse.Identity;
using Fuse.Operations;
using Fuse.Operations.Check;
using Fuse.Operations.Session;
using Fuse.Operations.Test;
namespace Fuse.Cli;

/// <summary>The test command, which runs the tests the working tree affects.</summary>
internal static class TestCliCommand
{
    /// <summary>Fuse's own options of <c>fuse test</c>: a near miss of one is refused, and every other token goes to <c>dotnet test</c>.</summary>
    internal static readonly string[] TestFuseOptions = ["--all", "--failed", "--clean", "--no-cache", "--max-failures", "--help"];

    /// <summary>
    ///     <c>fuse test</c>. <c>--all</c>, <c>--failed</c> and <c>dotnet test</c> arguments each choose the scope, so two
    ///     together are a usage failure rather than one of them quietly winning. A near miss of a Fuse option is refused;
    ///     every other token goes to <c>dotnet test</c>. The arguments are parsed before the repository is found
    ///     (<see cref="ParseTest"/>), and an invalid <c>FUSE_SESSION</c> in the environment is refused there too: the
    ///     command line is an explicit caller, unlike a hook, which stays fail-open.
    /// </summary>
    internal static async Task<int> TestAsync(string[] args, CancellationToken cancellationToken)
    {
        var parsed = ParseTest(args, Environment.GetEnvironmentVariable(SessionOperation.SessionVariable));
        if (parsed is ParseResult<TestArguments>.Refused refused)
        {
            Console.Error.WriteLine(refused.Message);
            return 2;
        }

        var arguments = ((ParseResult<TestArguments>.Parsed)parsed).Value;
        var root = CommandDispatcher.RequireRoot();
        if (root is null)
            return 2;
        if (arguments.FromRewrite)
            Console.Error.WriteLine("fuse: dotnet test routed to fuse test (tests affected by your changes; fuse test --all runs every test)");
        var invocation = new TestInvocation(root, Environment.CurrentDirectory, arguments.Passthrough, arguments.All, arguments.Session, Console.Out, arguments.Failed, arguments.Clean, arguments.NoCache, ErrorLimit.FromCount(arguments.MaxFailures));
        var result = await TestOperation.RunAsync(invocation, cancellationToken).ConfigureAwait(false);
        return CommandDispatcher.Print(result);
    }

    /// <summary>
    ///     Parses <c>fuse test</c>'s arguments before any repository lookup. <paramref name="environmentSessionRaw"/>
    ///     is the <c>FUSE_SESSION</c> value in the caller's environment, passed in so the parse stays pure: when no
    ///     <c>--session</c> names the session and the environment value names none a session can be recorded under,
    ///     the parse is refused instead of quietly running unattributed.
    /// </summary>
    /// <param name="args">The words after <c>test</c>.</param>
    /// <param name="environmentSessionRaw">The raw <c>FUSE_SESSION</c> environment value, or null when unset.</param>
    internal static ParseResult<TestArguments> ParseTest(string[] args, string? environmentSessionRaw)
    {
        // After the first -- every token goes to dotnet test unchanged, even one that reads as a Fuse option.
        var dash = Array.IndexOf(args, "--");
        string[] tail = dash < 0 ? [] : args[(dash + 1)..];
        args = dash < 0 ? args : args[..dash];

        // --session is the pre-shell hook's, which names the session whose command it rewrote; it is never passed on.
        string? session = null;
        var index = Array.IndexOf(args, "--session");
        if (index >= 0)
        {
            if (index + 1 >= args.Length || !SessionId.IsValid(args[index + 1]))
                return new ParseResult<TestArguments>.Refused("fuse: --session takes the session's id");

            session = args[index + 1];
            args = [.. args[..index], .. args[(index + 2)..]];
        }

        // With no --session, FUSE_SESSION in the environment names the session, as it does for fuse check. A value
        // this build cannot record a session under is refused on the command line, where the caller can fix it;
        // hooks keep failing open instead.
        if (session is null && environmentSessionRaw is { Length: > 0 })
        {
            if (SessionOperation.SessionFromValue(environmentSessionRaw) is null)
                return new ParseResult<TestArguments>.Refused("fuse: FUSE_SESSION names no session this build can record; unset FUSE_SESSION or set it to the session's name");
            session = environmentSessionRaw;
        }

        // --from-rewrite is the pre-shell hook's too: the command ran through Fuse, which the notice says.
        var fromRewrite = args.Contains("--from-rewrite");
        if (fromRewrite)
            args = [.. args.Where(a => a != "--from-rewrite")];

        var clean = false;
        var noCache = false;
        var maxFailures = TestOperation.DefaultMaxFailures;
        var remaining = new List<string>(args.Length);
        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (token == "--clean")
            {
                clean = true;
                continue;
            }

            if (token == "--no-cache")
            {
                noCache = true;
                continue;
            }

            if (token == "--max-failures" || token.StartsWith("--max-failures=", StringComparison.Ordinal))
            {
                var value = token.StartsWith("--max-failures=", StringComparison.Ordinal)
                    ? token["--max-failures=".Length..]
                    : ++i < args.Length ? args[i] : null;
                if (value is null || !int.TryParse(value, CultureInfo.InvariantCulture, out maxFailures) || maxFailures < 1 || maxFailures > CheckArguments.MaxErrorsLimit)
                    return new ParseResult<TestArguments>.Refused($"fuse: --max-failures takes a count of 1 to {CheckArguments.MaxErrorsLimit}, not '{value ?? ""}'");

                continue;
            }

            remaining.Add(token);
        }

        var strippedArgs = remaining.ToArray();
        var all = strippedArgs.Contains("--all");
        var failed = strippedArgs.Contains("--failed");
        var head = strippedArgs.Where(a => a != "--all" && a != "--failed").ToList();
        var passthrough = head.Concat(tail).ToList();
        if (failed && (all || passthrough.Count > 0))
            return new ParseResult<TestArguments>.Refused("fuse: --failed reruns the tests that failed last time and cannot be combined with other arguments; pass the arguments without --failed to choose the scope");

        if (all && passthrough.Count > 0)
        {
            // --all takes the same scope as a plain run: project, solution and directory paths with the build
            // switches. Any other argument chooses the tests itself and cannot be combined with it.
            if (TestScopeArguments.Parse(Environment.CurrentDirectory, passthrough) is not ParseResult<TestScopeArguments?>.Parsed parsedAll || parsedAll.Value is null)
                return new ParseResult<TestArguments>.Refused("fuse: --all runs every test and cannot be combined with other arguments; pass the arguments without --all to choose the scope");
        }

        // Only what precedes -- can mistype a Fuse option; past it every token is dotnet test's.
        foreach (var token in head)
        {
            if (NearMiss.Suggest(token, TestFuseOptions) is { } suggestion)
                return new ParseResult<TestArguments>.Refused($"fuse: '{token}' is not a fuse test option; did you mean '{suggestion}'?\n{CommandUsage.Test}");
        }

        return new ParseResult<TestArguments>.Parsed(new TestArguments(passthrough, all, failed, clean, noCache, maxFailures, session, fromRewrite));
    }

    /// <summary>What <c>fuse test</c> runs: the <c>dotnet test</c> arguments and the Fuse options parsed out of them.</summary>
    /// <param name="Passthrough">The arguments for <c>dotnet test</c>, Fuse's own options removed, everything past <c>--</c> unchanged.</param>
    /// <param name="All">True when <c>--all</c> runs every test.</param>
    /// <param name="Failed">True when <c>--failed</c> reruns the last run's failures.</param>
    /// <param name="Clean">True when <c>--clean</c> clears the slice test cache and runs fresh processes.</param>
    /// <param name="NoCache">True when <c>--no-cache</c> bypasses the slice test cache and reused results.</param>
    /// <param name="MaxFailures">Maximum test failures before stopping early.</param>
    /// <param name="Session">The session the run is for, from <c>--session</c> or <c>FUSE_SESSION</c>, or null.</param>
    /// <param name="FromRewrite">True when the pre-shell hook rewrote a <c>dotnet test</c> command into this one.</param>
    internal sealed record TestArguments(
        IReadOnlyList<string> Passthrough,
        bool All,
        bool Failed,
        bool Clean,
        bool NoCache,
        int MaxFailures,
        string? Session,
        bool FromRewrite);
}
