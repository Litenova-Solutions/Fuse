using System.Globalization;
using Fuse.Identity;
using Fuse.Operations.Swarm;
using Fuse.Operations.Worktrees;
namespace Fuse.Operations.Plan;

/// <summary>
///     What <c>fuse plan</c> was told: the subcommand (<c>compile</c>, <c>validate</c>, <c>status</c>, <c>next</c>,
///     <c>release</c> or <c>teardown</c>), the plan it names, the slice a release or a rework lookup names, where a
///     compile scopes and how wide it may fan out, the brief budget a claim carries, and in what form to print.
/// </summary>
/// <param name="Command">The subcommand.</param>
/// <param name="PlanId">The plan identifier, or null for a compile that lets the engine name the plan.</param>
/// <param name="SliceId">The slice identifier a release names, or null.</param>
/// <param name="ReworkSliceId">The slice whose rework detail a status names, or null.</param>
/// <param name="Reason">The reason a release or teardown records, or null.</param>
/// <param name="Workers">Maximum parallel worker slices a compile may plan (1 to 256; default 4).</param>
/// <param name="Scopes">The path scopes a compile partitions, or empty for the whole repository.</param>
/// <param name="BudgetBytes">Maximum brief size in bytes a claim requests, from the brief limits.</param>
/// <param name="Json">True for the JSON report instead of text.</param>
/// <param name="Granularity">How a compile groups files into slices: <c>file</c> (default), <c>project</c>, or <c>folder</c>; compile only.</param>
/// <param name="IncludeGenerated">True for a compile to keep generated files in scope; false (default) filters them out; compile only.</param>
/// <param name="SkipBrief">True for <c>next</c> to return the claim without requesting a Roslyn context brief from the engine.</param>
internal sealed record PlanArguments(
    string Command,
    string? PlanId,
    string? SliceId,
    string? ReworkSliceId,
    string? Reason,
    int Workers,
    IReadOnlyList<string> Scopes,
    int BudgetBytes,
    bool Json,
    string Granularity = "file",
    bool IncludeGenerated = false,
    bool SkipBrief = false)
{
    /// <summary>The usage line printed when the arguments are refused.</summary>
    internal const string Usage = "usage: fuse plan compile|validate|status|next|release|teardown <planId> [--json]";

    /// <summary>The parallel worker slices per wave when <c>--workers</c> is not named.</summary>
    internal const int DefaultWorkers = 4;

    /// <summary>How slices group files when <c>--granularity</c> is not named.</summary>
    internal const string DefaultGranularity = "file";

    /// <summary>The least parallel worker slices per wave <c>--workers</c> takes.</summary>
    internal const int MinWorkers = 1;

    /// <summary>The most parallel worker slices per wave <c>--workers</c> takes.</summary>
    internal const int MaxWorkers = PlanLimits.MaxWorkers;

    /// <summary>The usage line of one subcommand, as its refusals print it.</summary>
    /// <param name="command">The subcommand.</param>
    /// <returns>The usage line.</returns>
    internal static string UsageFor(string command) => command switch
    {
        "compile" => "usage: fuse plan compile [<planId>] [scopes...] [--workers <n>] [--scope <path>] [--granularity file|project|folder] [--include-generated] [--json]",
        "validate" => "usage: fuse plan validate <planId> [--json]",
        "status" => "usage: fuse plan status <planId> [--rework <sliceId>] [--json]",
        "next" => "usage: fuse plan next <planId> [--budget <bytes>] [--json]",
        "release" => "usage: fuse plan release <planId> <sliceId> [--reason <text>] [--json]",
        "teardown" => "usage: fuse plan teardown <planId> [--reason <text>] [--json]",
        _ => Usage,
    };

    /// <summary>
    ///     Parses <paramref name="args"/>. Help tokens are dropped: the command prints help before parsing, so one here
    ///     never reaches a plan command. After <c>--</c> every token is a positional argument (a plan id, a slice id or
    ///     a compile scope), even one that looks like an option. An option a subcommand does not take is refused before
    ///     anything is sent.
    /// </summary>
    /// <param name="args">The tokens after the command name.</param>
    /// <returns>The parsed arguments, or the refusal to print when they do not parse.</returns>
    public static ParseResult<PlanArguments> Parse(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        string? command = null;
        string? planId = null;
        string? reworkSliceId = null;
        string? reason = null;
        var workers = DefaultWorkers;
        var workersNamed = false;
        var budget = BriefArguments.DefaultBudgetBytes;
        var budgetNamed = false;
        var granularity = DefaultGranularity;
        var granularityNamed = false;
        var includeGenerated = false;
        var includeGeneratedNamed = false;
        var scopes = new List<string>();
        var positionals = new List<string>();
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
                positionals.Add(token);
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
                var text = TakeValue(token, args, ref i, "--workers");
                if (text is null || !int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out workers) || workers < MinWorkers || workers > MaxWorkers)
                    return Refused($"fuse: --workers takes a count of {MinWorkers} to {MaxWorkers}, not '{text ?? ""}'\n{UsageFor(command ?? "")}");
                workersNamed = true;
                continue;
            }

            if (token == "--granularity" || token.StartsWith("--granularity=", StringComparison.Ordinal))
            {
                var text = TakeValue(token, args, ref i, "--granularity");
                var value = text?.Trim().ToLowerInvariant() ?? "";
                if (value is not ("file" or "project" or "folder"))
                    return Refused($"fuse: --granularity takes file, project or folder, not '{text ?? ""}'\n{UsageFor(command ?? "")}");
                granularity = value;
                granularityNamed = true;
                continue;
            }

            if (token == "--include-generated")
            {
                includeGenerated = true;
                includeGeneratedNamed = true;
                continue;
            }

            if (token == "--scope" || token.StartsWith("--scope=", StringComparison.Ordinal))
            {
                var text = TakeValue(token, args, ref i, "--scope");
                if (string.IsNullOrWhiteSpace(text))
                    return Refused($"fuse: --scope takes a path\n{UsageFor(command ?? "")}");
                scopes.Add(text);
                continue;
            }

            if (token == "--plan" || token.StartsWith("--plan=", StringComparison.Ordinal))
            {
                var text = TakeValue(token, args, ref i, "--plan");
                if (string.IsNullOrWhiteSpace(text))
                    return Refused($"fuse: --plan takes a plan id\n{UsageFor(command ?? "")}");
                planId = text;
                continue;
            }

            if (token == "--rework" || token.StartsWith("--rework=", StringComparison.Ordinal))
            {
                var text = TakeValue(token, args, ref i, "--rework");
                if (string.IsNullOrWhiteSpace(text) || !IsValidSliceId(text))
                    return Refused($"fuse: --rework takes a slice id\n{UsageFor(command ?? "")}");
                reworkSliceId = text;
                continue;
            }

            if (token == "--reason" || token.StartsWith("--reason=", StringComparison.Ordinal))
            {
                var text = TakeValue(token, args, ref i, "--reason");
                if (string.IsNullOrWhiteSpace(text))
                    return Refused($"fuse: --reason takes a text\n{UsageFor(command ?? "")}");
                reason = text;
                continue;
            }

            if (token == "--budget" || token.StartsWith("--budget=", StringComparison.Ordinal))
            {
                var text = TakeValue(token, args, ref i, "--budget");
                if (string.IsNullOrWhiteSpace(text) || !int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out budget))
                    return Refused($"fuse: --budget takes a byte count from {BriefArguments.MinBudgetBytes} to {BriefArguments.MaxBudgetBytes} (default {BriefArguments.DefaultBudgetBytes})\n{UsageFor(command ?? "")}");
                budgetNamed = true;
                continue;
            }

            if (token.StartsWith("--", StringComparison.Ordinal))
                return Refused($"fuse: '{token}' is not a fuse plan option\n{UsageFor(command ?? "")}");
            // A single dash that is not help starts a positional argument, such as a scope path.
            if (command is null)
            {
                if (token is not ("compile" or "validate" or "status" or "next" or "release" or "teardown"))
                    return Refused($"fuse: '{token}' is not a fuse plan subcommand; name compile, validate, status, next, release or teardown\n{Usage}");
                command = token;
            }
            else
            {
                positionals.Add(token);
            }
        }

        if (command is null)
            return Refused($"fuse: fuse plan takes a subcommand; name compile, validate, status, next, release or teardown\n{Usage}");
        if (workersNamed && command != "compile")
            return Refused($"fuse: --workers is a fuse plan compile option\n{UsageFor(command)}");
        if (granularityNamed && command != "compile")
            return Refused($"fuse: --granularity is a fuse plan compile option\n{UsageFor(command)}");
        if (includeGeneratedNamed && command != "compile")
            return Refused($"fuse: --include-generated is a fuse plan compile option\n{UsageFor(command)}");
        if (scopes.Count > 0 && command != "compile")
            return Refused($"fuse: --scope is a fuse plan compile option\n{UsageFor(command)}");
        if (reworkSliceId is not null && command != "status")
            return Refused($"fuse: --rework is a fuse plan status option\n{UsageFor(command)}");
        if (reason is not null && command is not ("release" or "teardown"))
            return Refused($"fuse: --reason is a fuse plan release or teardown option\n{UsageFor(command)}");
        if (budgetNamed && command != "next")
            return Refused($"fuse: --budget is a fuse plan next option\n{UsageFor(command)}");
        if (budgetNamed && budget is < BriefArguments.MinBudgetBytes or > BriefArguments.MaxBudgetBytes)
            return Refused($"fuse: --budget {budget} is outside the range {BriefArguments.MinBudgetBytes} to {BriefArguments.MaxBudgetBytes} bytes\n{UsageFor(command)}");

        string? sliceId = null;
        switch (command)
        {
            case "compile":
                // The first positional is the plan id when --plan did not name one; the rest are scopes.
                if (planId is null && positionals.Count > 0)
                {
                    planId = positionals[0];
                    positionals.RemoveAt(0);
                }

                scopes.InsertRange(0, positionals);
                break;
            case "release":
                if (planId is null)
                {
                    if (positionals.Count != 2)
                        return Refused($"fuse: fuse plan release takes a plan id and a slice id\n{UsageFor(command)}");
                    planId = positionals[0];
                    sliceId = positionals[1];
                }
                else
                {
                    if (positionals.Count != 1)
                        return Refused($"fuse: fuse plan release takes a plan id and a slice id\n{UsageFor(command)}");
                    sliceId = positionals[0];
                }

                break;
            default:
                if (positionals.Count > 1 || (planId is not null && positionals.Count == 1))
                    return Refused($"fuse: fuse plan {command} takes exactly one plan id\n{UsageFor(command)}");
                planId ??= positionals.Count == 1 ? positionals[0] : null;
                break;
        }

        if (command != "compile" && planId is null)
            return Refused($"fuse: fuse plan {command} takes a plan id\n{UsageFor(command)}");
        if (planId is not null && !WorktreePool.IsValidPlanId(planId))
            return Refused($"fuse: plan id '{planId}' is not valid; use letters, digits, '-' or '_' (1 to {WorktreePool.MaxPlanIdLength} characters)\n{UsageFor(command)}");
        if (sliceId is not null && !IsValidSliceId(sliceId))
            return Refused($"fuse: slice id '{sliceId}' is not valid\n{UsageFor(command)}");
        return new ParseResult<PlanArguments>.Parsed(
            new PlanArguments(command, planId, sliceId, reworkSliceId, reason, workers, scopes, budget, json, granularity, includeGenerated));
    }

    /// <summary>True when <paramref name="sliceId"/> can name a slice: not blank, at most 128 characters, no control characters and no whitespace.</summary>
    /// <param name="sliceId">The slice identifier to test.</param>
    /// <returns>True when the slice id is valid.</returns>
    internal static bool IsValidSliceId(string? sliceId) =>
        !string.IsNullOrWhiteSpace(sliceId)
        && sliceId.Length <= 128
        && !sliceId.Any(char.IsControl)
        && !sliceId.Any(char.IsWhiteSpace);

    /// <summary>The refusal for <paramref name="message"/>.</summary>
    /// <param name="message">The line to print, starting with <c>fuse:</c>.</param>
    /// <returns>The refused parse.</returns>
    private static ParseResult<PlanArguments> Refused(string message) => new ParseResult<PlanArguments>.Refused(message);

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
