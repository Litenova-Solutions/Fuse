using System.Globalization;
using Fuse.Identity;
namespace Fuse.Operations.Swarm.Runner;

/// <summary>
///     What <c>fuse swarm run</c> was told: the plan whose ready slices the runner claims, the worker runners tried
///     in order, how wide it may fan out, the brief it prepends to every prompt, the rework budget, the hook it runs in
///     each slice worktree, the timeouts of one worker attempt, whether verified slices land as soon as they pass, and
///     in what form to print.
/// </summary>
/// <param name="PlanId">Plan identifier naming the compiled plan in the plan ledger.</param>
/// <param name="Runners">Worker runners tried in order, each a preset name or <c>cmd:&lt;executable&gt;</c>.</param>
/// <param name="Workers">Maximum parallel workers, or null to use the plan's compiled worker count.</param>
/// <param name="BriefPath">Markdown brief file prepended to every slice's prompt, or null.</param>
/// <param name="MaxRework">Maximum automatic rework attempts per blamed slice.</param>
/// <param name="PostHook">Command run inside the slice worktree after the worker exits and before verify, or null.</param>
/// <param name="StallSeconds">How long a worker may write no output before its tree is killed.</param>
/// <param name="TimeoutSeconds">Hard wall-clock limit of one worker attempt.</param>
/// <param name="Land">True to land each verified slice on the integration ref as soon as it passes.</param>
/// <param name="Apply">True to also write landed slices to the main working tree; needs <paramref name="Land"/>.</param>
/// <param name="NoTests">True to verify with the compile and analyzer gates only, skipping the shadow tests.</param>
/// <param name="Json">True to emit the structured JSON report instead of text.</param>
internal sealed record SwarmRunArguments(
    string PlanId,
    IReadOnlyList<string> Runners,
    int? Workers,
    string? BriefPath,
    int MaxRework,
    string? PostHook,
    int StallSeconds,
    int TimeoutSeconds,
    bool Land,
    bool Apply,
    bool NoTests,
    bool Json)
{
    /// <summary>The usage line printed when the arguments are refused.</summary>
    internal const string Usage =
        "usage: fuse swarm run <planId> --runner <spec> [--workers <n>] [--brief <path>] [--rework <n>] [--post-hook <cmd>] [--stall-seconds <n>] [--timeout-seconds <n>] [--land] [--apply] [--no-tests] [--json]";

    /// <summary>The least parallel workers a run takes.</summary>
    internal const int MinWorkers = 1;

    /// <summary>The most parallel workers a run takes.</summary>
    internal const int MaxWorkers = PlanLimits.MaxWorkers;

    /// <summary>The automatic rework attempts per blamed slice when <c>--rework</c> is not named.</summary>
    internal const int DefaultRework = 2;

    /// <summary>The most automatic rework attempts <c>--rework</c> takes.</summary>
    internal const int MaxReworkLimit = 5;

    /// <summary>The least inactivity timeout <c>--stall-seconds</c> takes, in seconds.</summary>
    internal const int MinStallSeconds = 30;

    /// <summary>The most inactivity timeout <c>--stall-seconds</c> takes, in seconds.</summary>
    internal const int MaxStallSeconds = 3600;

    /// <summary>The inactivity timeout when <c>--stall-seconds</c> is not named, in seconds.</summary>
    internal const int DefaultStallSeconds = 300;

    /// <summary>The least hard timeout <c>--timeout-seconds</c> takes, in seconds.</summary>
    internal const int MinTimeoutSeconds = 60;

    /// <summary>The most hard timeout <c>--timeout-seconds</c> takes, in seconds.</summary>
    internal const int MaxTimeoutSeconds = 7200;

    /// <summary>The hard timeout when <c>--timeout-seconds</c> is not named, in seconds.</summary>
    internal const int DefaultTimeoutSeconds = 1200;

    /// <summary>The preset runner names a run takes beside <c>cmd:&lt;executable&gt;</c>.</summary>
    internal static readonly string[] PresetRunners = ["agentastic", "muse", "opencode"];

    /// <summary>The prefix that names an arbitrary executable as a runner.</summary>
    internal const string CommandRunnerPrefix = "cmd:";

    /// <summary>
    ///     Parses <paramref name="args"/>. Help tokens are dropped: the command prints help before parsing. After
    ///     <c>--</c> every token is the plan identifier. A plan identifier outside the slug shape every compiled plan
    ///     carries is refused, and so is a runner token or a bound the runner cannot honour.
    /// </summary>
    /// <param name="args">The tokens after <c>fuse swarm run</c>.</param>
    /// <returns>The parsed arguments, or the refusal to print when they do not parse.</returns>
    internal static ParseResult<SwarmRunArguments> Parse(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        string? planId = null;
        var runners = new List<string>();
        int? workers = null;
        string? briefPath = null;
        var maxRework = DefaultRework;
        string? postHook = null;
        var stallSeconds = DefaultStallSeconds;
        var timeoutSeconds = DefaultTimeoutSeconds;
        var land = false;
        var apply = false;
        var noTests = false;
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
                if (planId is not null)
                    return Refused($"fuse: name one plan id\n{Usage}");
                planId = token;
                continue;
            }

            if (token is "--help" or "-h")
                continue;
            if (token == "--json")
            {
                json = true;
                continue;
            }

            if (token == "--land")
            {
                land = true;
                continue;
            }

            if (token == "--apply")
            {
                apply = true;
                continue;
            }

            if (token == "--no-tests")
            {
                noTests = true;
                continue;
            }

            if (token == "--runner" || token.StartsWith("--runner=", StringComparison.Ordinal))
            {
                var text = TakeValue(token, args, ref i, "--runner");
                if (string.IsNullOrWhiteSpace(text))
                    return Refused($"fuse: --runner takes a comma-separated runner list such as agentastic,muse or cmd:my-agent\n{Usage}");
                var added = 0;
                foreach (var part in text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!IsValidRunner(part))
                        return Refused($"fuse: '{part}' is not a runner; name {string.Join(", ", PresetRunners)} or {CommandRunnerPrefix}<executable>\n{Usage}");
                    runners.Add(part);
                    added++;
                }

                if (added == 0)
                    return Refused($"fuse: --runner takes a comma-separated runner list such as agentastic,muse or cmd:my-agent\n{Usage}");
                continue;
            }

            if (token == "--workers" || token.StartsWith("--workers=", StringComparison.Ordinal))
            {
                var text = TakeValue(token, args, ref i, "--workers");
                if (!TryParseInt(text, MinWorkers, MaxWorkers, out var value))
                    return Refused($"fuse: --workers takes a count of {MinWorkers} to {MaxWorkers}, not '{text ?? ""}'\n{Usage}");
                workers = value;
                continue;
            }

            if (token == "--brief" || token.StartsWith("--brief=", StringComparison.Ordinal))
            {
                var text = TakeValue(token, args, ref i, "--brief");
                if (string.IsNullOrWhiteSpace(text))
                    return Refused($"fuse: --brief takes a path to a markdown brief\n{Usage}");
                briefPath = text;
                continue;
            }

            if (token == "--rework" || token.StartsWith("--rework=", StringComparison.Ordinal))
            {
                var text = TakeValue(token, args, ref i, "--rework");
                if (!TryParseInt(text, 0, MaxReworkLimit, out var value))
                    return Refused($"fuse: --rework takes a count of 0 to {MaxReworkLimit}, not '{text ?? ""}'\n{Usage}");
                maxRework = value;
                continue;
            }

            if (token == "--post-hook" || token.StartsWith("--post-hook=", StringComparison.Ordinal))
            {
                var text = TakeValue(token, args, ref i, "--post-hook");
                if (string.IsNullOrWhiteSpace(text))
                    return Refused($"fuse: --post-hook takes a command\n{Usage}");
                postHook = text;
                continue;
            }

            if (token == "--stall-seconds" || token.StartsWith("--stall-seconds=", StringComparison.Ordinal))
            {
                var text = TakeValue(token, args, ref i, "--stall-seconds");
                if (!TryParseInt(text, MinStallSeconds, MaxStallSeconds, out var value))
                    return Refused($"fuse: --stall-seconds takes a count of {MinStallSeconds} to {MaxStallSeconds}, not '{text ?? ""}'\n{Usage}");
                stallSeconds = value;
                continue;
            }

            if (token == "--timeout-seconds" || token.StartsWith("--timeout-seconds=", StringComparison.Ordinal))
            {
                var text = TakeValue(token, args, ref i, "--timeout-seconds");
                if (!TryParseInt(text, MinTimeoutSeconds, MaxTimeoutSeconds, out var value))
                    return Refused($"fuse: --timeout-seconds takes a count of {MinTimeoutSeconds} to {MaxTimeoutSeconds}, not '{text ?? ""}'\n{Usage}");
                timeoutSeconds = value;
                continue;
            }

            if (token.StartsWith("--", StringComparison.Ordinal))
                return Refused($"fuse: '{token}' is not a fuse swarm run option\n{Usage}");
            if (planId is not null)
                return Refused($"fuse: name one plan id\n{Usage}");
            planId = token;
        }

        if (planId is null)
            return Refused(Usage);
        if (!SwarmArguments.IsValidPlanId(planId))
            return Refused($"fuse: '{planId}' is not a plan id; name the lowercase plan identifier from fuse plan compile\n{Usage}");
        if (runners.Count == 0)
            return Refused($"fuse: fuse swarm run needs at least one runner with --runner\n{Usage}");
        if (apply && !land)
            return Refused($"fuse: --apply writes landed slices to the main working tree, so it needs --land\n{Usage}");
        return new ParseResult<SwarmRunArguments>.Parsed(
            new SwarmRunArguments(planId, runners, workers, briefPath, maxRework, postHook, stallSeconds, timeoutSeconds, land, apply, noTests, json));
    }

    /// <summary>True when <paramref name="token"/> names a preset runner or a <c>cmd:&lt;executable&gt;</c> runner.</summary>
    /// <param name="token">One runner token from <c>--runner</c>.</param>
    /// <returns>True when the runner token is one the runner resolves.</returns>
    internal static bool IsValidRunner(string token) =>
        PresetRunners.Contains(token, StringComparer.Ordinal)
        || (token.StartsWith(CommandRunnerPrefix, StringComparison.Ordinal) && token.Length > CommandRunnerPrefix.Length && !token[CommandRunnerPrefix.Length..].Any(char.IsWhiteSpace));

    /// <summary>Parses <paramref name="text"/> as a whole number within <paramref name="min"/> and <paramref name="max"/>.</summary>
    /// <param name="text">The option value, or null when none followed.</param>
    /// <param name="min">The least accepted value.</param>
    /// <param name="max">The most accepted value.</param>
    /// <param name="value">The parsed value when the method returns true.</param>
    /// <returns>True when the text parses within the bounds.</returns>
    private static bool TryParseInt(string? text, int min, int max, out int value)
    {
        value = 0;
        return text is not null
            && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value)
            && value >= min
            && value <= max;
    }

    /// <summary>The refusal for <paramref name="message"/>.</summary>
    /// <param name="message">The line to print, starting with <c>fuse:</c>.</param>
    /// <returns>The refused parse.</returns>
    private static ParseResult<SwarmRunArguments> Refused(string message) => new ParseResult<SwarmRunArguments>.Refused(message);

    /// <summary>The value <paramref name="option"/> takes, from the token after it or after <c>=</c>, or null when it takes none.</summary>
    /// <param name="token">The option token as named.</param>
    /// <param name="args">The tokens being parsed.</param>
    /// <param name="i">The index of <paramref name="token"/>, advanced past a separate value token.</param>
    /// <param name="option">The option name.</param>
    /// <returns>The value, or null when none follows.</returns>
    private static string? TakeValue(string token, IReadOnlyList<string> args, ref int i, string option)
    {
        var prefix = option + "=";
        if (token.StartsWith(prefix, StringComparison.Ordinal))
            return token[prefix.Length..];
        return ++i < args.Count ? args[i] : null;
    }
}
