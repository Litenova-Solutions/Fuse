using System.Text.Json.Nodes;
using Fuse.Dotnet.Processes;
using Fuse.Paths;
namespace Fuse.Operations.Worktrees;

/// <summary>
///     <c>fuse worktree list|prune [--plan &lt;planId&gt;] [--force] [--json]</c>: lists the managed pool slots of a plan
///     (or of every plan) reconciled against <c>git worktree list</c>, or prunes the slots a crash left behind. Prune
///     removes orphan directories git no longer registers and drops their stale registrations; a registered slot is
///     removed only with <c>--force</c>. Every removal releases the slot's engine overlay first. The operation never
///     asks the engine: the pool is client-owned state under the local state directory.
/// </summary>
internal static class WorktreeOperation
{
    /// <summary>The usage line printed when the arguments are refused.</summary>
    internal const string Usage = "usage: fuse worktree list|prune [--plan <planId>] [--force] [--json]";

    /// <summary>What <c>fuse worktree</c> was told.</summary>
    /// <param name="Command">The subcommand (<c>list</c> or <c>prune</c>).</param>
    /// <param name="PlanId">The plan whose pool to name, or null for every plan pool.</param>
    /// <param name="Force">True to remove registered slots as well as orphans (prune only).</param>
    /// <param name="Json">True for the JSON report instead of text.</param>
    internal sealed record WorktreeArguments(string Command, string? PlanId, bool Force, bool Json);

    /// <summary>Parses <paramref name="args"/> and runs the worktree command they name, against a pool over the real process runner.</summary>
    /// <param name="root">The repository whose pool is listed or pruned.</param>
    /// <param name="args">The tokens after the command name.</param>
    /// <param name="cancellationToken">Cancels the git processes.</param>
    /// <returns>The rendered list or prune result, or the refusal that ended the call.</returns>
    public static async Task<OperationResult> RunAsync(RepoRoot root, IReadOnlyList<string> args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(args);
        return await RunAsync(root, args, new WorktreePool(root, ProcessRunner.Default), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Parses <paramref name="args"/> and runs the worktree command they name against <paramref name="pool"/>.</summary>
    /// <param name="root">The repository whose pool is listed or pruned.</param>
    /// <param name="args">The tokens after the command name.</param>
    /// <param name="pool">The pool to list or prune.</param>
    /// <param name="cancellationToken">Cancels the git processes.</param>
    /// <returns>The rendered list or prune result, or the refusal that ended the call.</returns>
    internal static async Task<OperationResult> RunAsync(RepoRoot root, IReadOnlyList<string> args, WorktreePool pool, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(pool);
        return Parse(args) switch
        {
            ParseResult<WorktreeArguments>.Parsed parsed => parsed.Value.Command == "list"
                ? await ListAsync(parsed.Value, pool, cancellationToken).ConfigureAwait(false)
                : await PruneAsync(parsed.Value, pool, cancellationToken).ConfigureAwait(false),
            ParseResult<WorktreeArguments>.Refused refused => new OperationResult(Outcome.Unanswered, refused.Message),
            _ => throw new InvalidOperationException("a parse names no other outcome"),
        };
    }

    /// <summary>
    ///     Parses <paramref name="args"/>. Help tokens are dropped: the command prints help before parsing, so one here
    ///     never reaches a worktree command. After <c>--</c> no token is a valid subcommand or option, so a stray token
    ///     there is refused like any other unexpected argument.
    /// </summary>
    /// <param name="args">The tokens after the command name.</param>
    /// <returns>The parsed arguments, or the refusal to print when they do not parse.</returns>
    internal static ParseResult<WorktreeArguments> Parse(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        string? command = null;
        string? planId = null;
        var force = false;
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
                return Refused($"fuse: '{token}' is not a fuse worktree argument\n{Usage}");

            if (token is "--help" or "-h")
                continue;
            if (token == "--json")
            {
                json = true;
                continue;
            }

            if (token == "--force")
            {
                force = true;
                continue;
            }

            if (token == "--plan" || token.StartsWith("--plan=", StringComparison.Ordinal))
            {
                var prefix = "--plan=";
                var text = token.StartsWith(prefix, StringComparison.Ordinal) ? token[prefix.Length..] : ++i < args.Count ? args[i] : null;
                if (string.IsNullOrWhiteSpace(text))
                    return Refused($"fuse: --plan takes a plan id\n{Usage}");
                planId = text;
                continue;
            }

            if (token.StartsWith("--", StringComparison.Ordinal))
                return Refused($"fuse: '{token}' is not a fuse worktree option\n{Usage}");
            if (command is not null)
                return Refused($"fuse: '{token}' is not a fuse worktree argument\n{Usage}");
            if (token is not ("list" or "prune"))
                return Refused($"fuse: '{token}' is not a fuse worktree subcommand; name list or prune\n{Usage}");
            command = token;
        }

        if (command is null)
            return Refused($"fuse: fuse worktree takes a subcommand; name list or prune\n{Usage}");
        if (force && command == "list")
            return Refused($"fuse: --force is a fuse worktree prune option\n{Usage}");
        if (planId is not null && !WorktreePool.IsValidPlanId(planId))
            return Refused($"fuse: plan id '{planId}' is not valid; use letters, digits, '-' or '_' (1 to {WorktreePool.MaxPlanIdLength} characters)\n{Usage}");
        return new ParseResult<WorktreeArguments>.Parsed(new WorktreeArguments(command, planId, force, json));
    }

    /// <summary>The refusal for <paramref name="message"/>.</summary>
    /// <param name="message">The line to print, starting with <c>fuse:</c>.</param>
    /// <returns>The refused parse.</returns>
    private static ParseResult<WorktreeArguments> Refused(string message) => new ParseResult<WorktreeArguments>.Refused(message);

    /// <summary>Lists the slots of the named plan, or of every plan pool, reconciled against git.</summary>
    /// <param name="args">The parsed arguments.</param>
    /// <param name="pool">The pool to list.</param>
    /// <param name="cancellationToken">Cancels the git processes.</param>
    /// <returns>The rendered slot list, or the refusal when git could not be asked.</returns>
    private static async Task<OperationResult> ListAsync(WorktreeArguments args, WorktreePool pool, CancellationToken cancellationToken)
    {
        var plans = args.PlanId is not null ? new[] { args.PlanId } : pool.ListPlanIds();
        var rendered = new List<(string PlanId, IReadOnlyList<WorktreeSlot> Slots)>();
        foreach (var planId in plans)
        {
            var (slots, error) = await pool.ListSlotsAsync(planId, cancellationToken).ConfigureAwait(false);
            if (error is not null)
                return new OperationResult(Outcome.Unanswered, $"fuse: {error}");
            rendered.Add((planId, slots));
        }

        if (args.Json)
            return new OperationResult(Outcome.Clean, ListJson(rendered).ToJsonString());
        var lines = new List<string>();
        var total = rendered.Sum(plan => plan.Slots.Count);
        lines.Add($"fuse: {total} worktree slot(s) in {rendered.Count} plan pool(s)");
        foreach (var (planId, slots) in rendered)
        {
            lines.Add($"plan {planId}:");
            if (slots.Count == 0)
            {
                lines.Add("  (no slots)");
                continue;
            }

            foreach (var slot in slots)
                lines.Add($"  {slot.SlotName} {slot.Path} ({StateOf(slot)})");
        }

        return new OperationResult(Outcome.Clean, string.Join("\n", lines));
    }

    /// <summary>
    ///     Removes orphan slots git no longer registers (and, with <c>--force</c>, registered slots too), then drops
    ///     stale registrations. A failure to remove one slot is reported and the rest are still attempted.
    /// </summary>
    /// <param name="args">The parsed arguments.</param>
    /// <param name="pool">The pool to prune.</param>
    /// <param name="cancellationToken">Cancels the git processes.</param>
    /// <returns>The removed slots and any failures.</returns>
    private static async Task<OperationResult> PruneAsync(WorktreeArguments args, WorktreePool pool, CancellationToken cancellationToken)
    {
        var plans = args.PlanId is not null ? new[] { args.PlanId } : pool.ListPlanIds();
        var removed = new List<(string PlanId, WorktreeSlot Slot)>();
        var errors = new List<string>();
        foreach (var planId in plans)
        {
            var (slots, error) = await pool.ListSlotsAsync(planId, cancellationToken).ConfigureAwait(false);
            if (error is not null)
            {
                // Without git's registrations no slot can be told from a live one, so nothing is removed.
                errors.Add($"plan {planId}: {error}");
                continue;
            }

            foreach (var slot in slots)
            {
                var removable = slot.IsOrphan || (args.Force && slot.Exists);
                if (!removable)
                    continue;
                var removeError = slot.SlotName == WorktreePool.IntegrationSlotName
                    ? await pool.RemoveIntegrationAsync(planId, cancellationToken).ConfigureAwait(false)
                    : await pool.RemoveSlotAsync(planId, slot.SlotName, cancellationToken).ConfigureAwait(false);
                if (removeError is not null)
                    errors.Add($"plan {planId} {slot.SlotName}: {removeError}");
                else
                    removed.Add((planId, slot));
            }
        }

        if (await pool.PruneStaleRegistrationsAsync(cancellationToken).ConfigureAwait(false) is { } pruneError)
            errors.Add(pruneError);
        if (args.Json)
        {
            var report = new JsonObject
            {
                ["removed"] = new JsonArray([.. removed.Select(entry => (JsonNode)new JsonObject
                {
                    ["planId"] = entry.PlanId,
                    ["slot"] = entry.Slot.SlotName,
                    ["path"] = entry.Slot.Path,
                })]),
                ["errors"] = new JsonArray([.. errors.Select(error => (JsonNode)JsonValue.Create(error)!)]),
            };
            return new OperationResult(errors.Count == 0 ? Outcome.Clean : Outcome.Unanswered, report.ToJsonString());
        }

        var lines = new List<string> { $"fuse: pruned {removed.Count} worktree slot(s)" };
        foreach (var (planId, slot) in removed)
            lines.Add($"  removed plan {planId} {slot.SlotName} at {slot.Path}");
        foreach (var error in errors)
            lines.Add($"fuse: {error}");
        return new OperationResult(errors.Count == 0 ? Outcome.Clean : Outcome.Unanswered, string.Join("\n", lines));
    }

    /// <summary>The listing state of one slot.</summary>
    /// <param name="slot">The slot to name.</param>
    /// <returns><c>registered</c>, <c>not registered</c> or <c>directory missing</c>.</returns>
    private static string StateOf(WorktreeSlot slot) =>
        slot.Exists ? slot.Registered ? "registered" : "not registered" : "directory missing";

    /// <summary>The JSON form of a slot list: one object per plan with its slots and their states.</summary>
    /// <param name="plans">The plans and their reconciled slots.</param>
    /// <returns>The JSON object.</returns>
    private static JsonObject ListJson(IReadOnlyList<(string PlanId, IReadOnlyList<WorktreeSlot> Slots)> plans)
    {
        var planArray = new JsonArray();
        foreach (var (planId, slots) in plans)
        {
            var slotArray = new JsonArray();
            foreach (var slot in slots)
            {
                slotArray.Add((JsonNode)new JsonObject
                {
                    ["slot"] = slot.SlotName,
                    ["path"] = slot.Path,
                    ["registered"] = slot.Registered,
                    ["exists"] = slot.Exists,
                });
            }

            planArray.Add((JsonNode)new JsonObject { ["planId"] = planId, ["slots"] = slotArray });
        }

        return new JsonObject { ["plans"] = planArray };
    }
}
