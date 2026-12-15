using System.Globalization;
using System.Text.Json;
using Fuse.Identity;
using Fuse.Operations;
using Fuse.Operations.Plan;
using Fuse.Operations.Swarm;
using Fuse.Paths;
namespace Fuse.Mcp;

/// <summary>
///     <c>fuse_plan</c> and <c>fuse_swarm</c>: the MCP tools over a plan's ledger, split by effect. <c>fuse_plan</c>
///     reads the ledger through <see cref="PlanOperation"/> (<c>compile</c>, <c>validate</c>, <c>status</c>) and never
///     claims, records, verifies, lands, or tears down, so a host can auto-approve it. <c>fuse_swarm</c> is the
///     mutating side: <c>next</c>, <c>release</c>, and <c>teardown</c> through <see cref="PlanOperation"/> (the claim
///     transaction and the worktree pool included), <c>verify</c> through <see cref="SwarmVerifyOperation"/>, and
///     <c>land</c> through <see cref="SwarmLandOperation"/>, which previews the main tree unless <c>apply</c> is true.
///     Each handler reads the tool's JSON arguments as the command line reads its tokens and calls the operation, so
///     the text and the refusals are the command's.
/// </summary>
internal static class McpSwarmHandler
{
    /// <summary>Answers one <c>fuse_plan</c> call for the repository at <paramref name="root"/>.</summary>
    /// <param name="arguments">The tool call's JSON arguments, keyed by name.</param>
    /// <param name="root">The repository whose plan the call reads.</param>
    /// <param name="cancellationToken">Cancels the wait for the engine.</param>
    /// <returns>The plan text, or the refusal that names the arguments it cannot read.</returns>
    internal static async Task<OperationResult> CallPlanAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        RepoRoot root,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(root);
        var mode = StringArgument(arguments, "mode")?.Trim();
        switch (mode)
        {
            case "compile":
                {
                    var workers = IntArgument(arguments, "workers") ?? PlanArguments.DefaultWorkers;
                    if (workers < PlanArguments.MinWorkers || workers > PlanLimits.MaxWorkers)
                        return Refused($"fuse: workers takes a count of {PlanArguments.MinWorkers} to {PlanLimits.MaxWorkers}");
                    var tokens = new List<string> { "compile", "--workers", workers.ToString(CultureInfo.InvariantCulture) };
                    if (StringArgument(arguments, "plan_id") is { } planId)
                    {
                        tokens.Add("--plan");
                        tokens.Add(planId);
                    }

                    var scopes = StringListArgument(arguments, "scopes").Select(scope => FromRoot(scope, root)).ToList();
                    if (scopes.Count > 0)
                    {
                        // Everything after -- is a scope, even a token that looks like an option.
                        tokens.Add("--");
                        tokens.AddRange(scopes);
                    }

                    return await PlanOperation.RunAsync(root, tokens, cancellationToken).ConfigureAwait(false);
                }

            case "validate":
                {
                    if (Required(arguments, "plan_id") is not { } validateId)
                        return Refused("fuse: plan_id takes a plan id; give the plan to validate");
                    return await PlanOperation.RunAsync(root, ["validate", validateId], cancellationToken).ConfigureAwait(false);
                }

            case "status":
                {
                    if (Required(arguments, "plan_id") is not { } statusId)
                        return Refused("fuse: plan_id takes a plan id; give the plan to read");
                    var tokens = new List<string> { "status", statusId };
                    if (StringArgument(arguments, "rework_slice_id") is { } reworkSliceId)
                    {
                        tokens.Add("--rework");
                        tokens.Add(reworkSliceId);
                    }

                    return await PlanOperation.RunAsync(root, tokens, cancellationToken).ConfigureAwait(false);
                }

            case null:
                return Refused("fuse: mode takes \"compile\", \"validate\" or \"status\"; give one to choose what fuse_plan reads");
            default:
                return Refused($"fuse: mode takes \"compile\", \"validate\" or \"status\", not \"{mode}\"");
        }
    }

    /// <summary>Answers one <c>fuse_swarm</c> call for the repository at <paramref name="root"/>.</summary>
    /// <param name="arguments">The tool call's JSON arguments, keyed by name.</param>
    /// <param name="root">The repository whose plan the call mutates in its ledger and pool.</param>
    /// <param name="cancellationToken">Cancels the wait for the engine.</param>
    /// <returns>The plan text, or the refusal that names the arguments it cannot read.</returns>
    internal static async Task<OperationResult> CallSwarmAsync(
        IReadOnlyDictionary<string, JsonElement> arguments,
        RepoRoot root,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(root);
        var mode = StringArgument(arguments, "mode")?.Trim();
        switch (mode)
        {
            case "next":
                {
                    if (Required(arguments, "plan_id") is not { } nextId)
                        return Refused("fuse: plan_id takes a plan id; give the plan to claim from");
                    var tokens = new List<string> { "next", nextId };
                    if (IntArgument(arguments, "budget") is { } budget)
                    {
                        tokens.Add("--budget");
                        tokens.Add(budget.ToString(CultureInfo.InvariantCulture));
                    }

                    return await PlanOperation.RunAsync(root, tokens, cancellationToken).ConfigureAwait(false);
                }

            case "release":
                {
                    if (Required(arguments, "plan_id") is not { } releaseId)
                        return Refused("fuse: plan_id takes a plan id; give the plan to release from");
                    if (Required(arguments, "slice_id") is not { } sliceId)
                        return Refused("fuse: slice_id takes a slice id; give the slice to release");
                    var tokens = new List<string> { "release", releaseId, sliceId };
                    if (StringArgument(arguments, "reason") is { } reason)
                    {
                        tokens.Add("--reason");
                        tokens.Add(reason);
                    }

                    return await PlanOperation.RunAsync(root, tokens, cancellationToken).ConfigureAwait(false);
                }

            case "verify":
                {
                    if (Required(arguments, "plan_id") is not { } verifyId)
                        return Refused("fuse: plan_id takes a plan id; give the plan to verify");
                    var tokens = new List<string> { "verify", verifyId };
                    if (IntArgument(arguments, "wave") is { } wave)
                    {
                        tokens.Add("--wave");
                        tokens.Add(wave.ToString(CultureInfo.InvariantCulture));
                    }

                    if (IsTrue(arguments, "json"))
                        tokens.Add("--json");
                    return await SwarmVerifyOperation.RunAsync(root, [.. tokens], cancellationToken).ConfigureAwait(false);
                }

            case "land":
                {
                    if (Required(arguments, "plan_id") is not { } landId)
                        return Refused("fuse: plan_id takes a plan id; give the plan to land");
                    var tokens = new List<string> { "land", landId };
                    if (IsTrue(arguments, "apply"))
                        tokens.Add("--apply");
                    if (IsTrue(arguments, "json"))
                        tokens.Add("--json");
                    return await SwarmLandOperation.RunAsync(root, [.. tokens], cancellationToken).ConfigureAwait(false);
                }

            case "teardown":
                {
                    if (Required(arguments, "plan_id") is not { } teardownId)
                        return Refused("fuse: plan_id takes a plan id; give the plan to tear down");
                    var tokens = new List<string> { "teardown", teardownId };
                    if (StringArgument(arguments, "reason") is { } teardownReason)
                    {
                        tokens.Add("--reason");
                        tokens.Add(teardownReason);
                    }

                    return await PlanOperation.RunAsync(root, tokens, cancellationToken).ConfigureAwait(false);
                }

            case null:
                return Refused("fuse: mode takes \"next\", \"release\", \"verify\", \"land\" or \"teardown\"; give one to choose what fuse_swarm does");
            default:
                return Refused($"fuse: mode takes \"next\", \"release\", \"verify\", \"land\" or \"teardown\", not \"{mode}\"");
        }
    }

    /// <summary>The string value of the argument <paramref name="name"/>, trimmed of surrounding whitespace, or null when it is absent, not a string, or blank.</summary>
    /// <param name="arguments">The tool call's JSON arguments.</param>
    /// <param name="name">The argument's name.</param>
    /// <returns>The string, or null.</returns>
    private static string? Required(IReadOnlyDictionary<string, JsonElement> arguments, string name)
    {
        var value = StringArgument(arguments, name)?.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    /// <summary>The string value of the argument <paramref name="name"/>, or null when it is absent or not a string.</summary>
    /// <param name="arguments">The tool call's JSON arguments.</param>
    /// <param name="name">The argument's name.</param>
    /// <returns>The string, or null.</returns>
    private static string? StringArgument(IReadOnlyDictionary<string, JsonElement> arguments, string name) =>
        arguments.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>The string elements of the array argument <paramref name="name"/>, or an empty list when it is absent or no array.</summary>
    /// <param name="arguments">The tool call's JSON arguments.</param>
    /// <param name="name">The argument's name.</param>
    /// <returns>The strings the call named.</returns>
    private static List<string> StringListArgument(IReadOnlyDictionary<string, JsonElement> arguments, string name)
    {
        if (!arguments.TryGetValue(name, out var value) || value.ValueKind != JsonValueKind.Array)
            return [];
        return [.. value.EnumerateArray()
            .Select(element => element.ValueKind == JsonValueKind.String ? element.GetString() ?? "" : "")];
    }

    /// <summary>The integer value of the argument <paramref name="name"/>, or null when it is absent or no integer.</summary>
    /// <param name="arguments">The tool call's JSON arguments.</param>
    /// <param name="name">The argument's name.</param>
    /// <returns>The count, or null.</returns>
    private static int? IntArgument(IReadOnlyDictionary<string, JsonElement> arguments, string name) =>
        arguments.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var count)
            ? count
            : null;

    /// <summary>Whether the argument <paramref name="name"/> is the JSON boolean true; any other value, or none, is false.</summary>
    /// <param name="arguments">The tool call's JSON arguments.</param>
    /// <param name="name">The argument's name.</param>
    /// <returns>True only for the JSON boolean true.</returns>
    private static bool IsTrue(IReadOnlyDictionary<string, JsonElement> arguments, string name) =>
        arguments.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.True;

    /// <summary>
    ///     <paramref name="path"/> as an absolute path under <paramref name="root"/>, which is what the tool means by a
    ///     relative path, since the MCP host may start the server in a folder below the root. A path that is empty or
    ///     cannot be made absolute is returned unchanged, so the operation refuses it with its own message.
    /// </summary>
    /// <param name="path">The path as the tool call named it.</param>
    /// <param name="root">The repository the path is relative to.</param>
    /// <returns>The absolute path, or <paramref name="path"/> unchanged when it names none.</returns>
    private static string FromRoot(string path, RepoRoot root)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0'))
            return path;
        try
        {
            return root.PathOf(path).Absolute;
        }
        catch (Exception e) when (e is ArgumentException or PathTooLongException or NotSupportedException)
        {
            return path;
        }
    }

    /// <summary>The result for arguments Fuse cannot read: the message, marked as an error by its Unanswered outcome.</summary>
    /// <param name="message">The line to print, starting with <c>fuse:</c>.</param>
    /// <returns>An unanswered result carrying <paramref name="message"/>.</returns>
    private static OperationResult Refused(string message) => new(Outcome.Unanswered, message);
}
