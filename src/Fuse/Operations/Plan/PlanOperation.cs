using System.ComponentModel;
using System.Diagnostics;
using Fuse.Client;
using Fuse.Dotnet.Processes;
using Fuse.Identity;
using Fuse.Operations.Worktrees;
using Fuse.Paths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
using Fuse.Protocol.Swarm;
namespace Fuse.Operations.Plan;

/// <summary>
///     <c>fuse plan compile|validate|status|next|release|teardown</c>: the client half of Fuse-native planning. Each
///     subcommand sends one <c>EngineRequest.Plan*</c> request to the engine, which owns the compiled plan and its
///     ledger under the shared state directory, and renders the <see cref="PlanReport"/> it answers with.
///     <c>next</c> runs the claim transaction in three steps: the client names the lowest free worktree slot and the
///     engine atomically claims the next ready slice into it under a fresh idempotency key with this process's pid and
///     start ticks; the client then prepares that slot at the claim's base commit (creating it, or resetting it for
///     reuse, and restoring it on a first claim); finally the client asks the engine for the slice brief against the
///     slot's own overlay. Crash recovery: before the claim lands no slot is touched and a retry is a fresh claim;
///     after the claim lands a crash leaves a ledger claim whose dead pid the engine reconciles against
///     <c>git worktree list</c>, and the slot is reset by its next claim; a provisioning failure after a landed claim
///     releases the claim at once so the slice is ready again. <c>release</c> also releases the slice slot's engine
///     overlay, and <c>teardown</c> records the teardown in the ledger before removing the pool worktrees, overlay
///     first, so a crash in between is finished by <c>fuse worktree prune --force</c>.
/// </summary>
internal static class PlanOperation
{
    /// <summary>How long a plan request may take before the client stops waiting for its answer.</summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

    /// <summary>Parses <paramref name="args"/> and runs the plan command they name.</summary>
    /// <param name="root">The repository whose engine answers.</param>
    /// <param name="args">The tokens after the command name.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The rendered report, or the refusal or engine message that ended the call.</returns>
    public static async Task<OperationResult> RunAsync(RepoRoot root, IReadOnlyList<string> args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(args);
        return PlanArguments.Parse(args) switch
        {
            ParseResult<PlanArguments>.Parsed parsed => await RunAsync(root, parsed.Value, cancellationToken).ConfigureAwait(false),
            ParseResult<PlanArguments>.Refused refused => new OperationResult(Outcome.Unanswered, refused.Message),
            _ => throw new InvalidOperationException("a parse names no other outcome"),
        };
    }

    /// <summary>Sends <paramref name="args"/> to the engine (and, for <c>next</c> and <c>teardown</c>, drives the worktree pool) and renders the answer.</summary>
    /// <param name="root">The repository whose engine answers.</param>
    /// <param name="args">The parsed arguments.</param>
    /// <param name="cancellationToken">Cancels the requests.</param>
    /// <returns>The rendered report, or the refusal or engine message that ended the call.</returns>
    public static async Task<OperationResult> RunAsync(RepoRoot root, PlanArguments args, CancellationToken cancellationToken) =>
        await RunAsync(root, args, EngineClient.Default, new WorktreePool(root, ProcessRunner.Default), cancellationToken).ConfigureAwait(false);

    /// <summary>Sends <paramref name="args"/> through <paramref name="transport"/>, driving <paramref name="pool"/> where the command manages worktrees.</summary>
    /// <param name="root">The repository whose engine answers.</param>
    /// <param name="args">The parsed arguments.</param>
    /// <param name="transport">The transport engine requests travel through.</param>
    /// <param name="pool">The worktree pool <c>next</c>, <c>release</c> and <c>teardown</c> drive.</param>
    /// <param name="cancellationToken">Cancels the requests.</param>
    /// <returns>The rendered report, or the refusal or engine message that ended the call.</returns>
    internal static async Task<OperationResult> RunAsync(
        RepoRoot root, PlanArguments args, IEngineTransport transport, WorktreePool pool, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(pool);
        return args.Command switch
        {
            "compile" => await CompileAsync(root, args, transport, cancellationToken).ConfigureAwait(false),
            "validate" => await SendOnlyAsync(root, args, transport, new EngineRequest.PlanValidate(args.PlanId!), cancellationToken).ConfigureAwait(false),
            "status" => await SendOnlyAsync(root, args, transport, new EngineRequest.PlanStatus(args.PlanId!, args.ReworkSliceId), cancellationToken).ConfigureAwait(false),
            "next" => await NextAsync(root, args, transport, pool, cancellationToken).ConfigureAwait(false),
            "release" => await ReleaseAsync(root, args, transport, pool, cancellationToken).ConfigureAwait(false),
            "teardown" => await TeardownAsync(root, args, transport, pool, cancellationToken).ConfigureAwait(false),
            _ => throw new InvalidOperationException("a parse names no other subcommand"),
        };
    }

    /// <summary>Compiles the plan: resolves the named scopes to absolute paths, then sends them with the worker bound.</summary>
    /// <param name="root">The repository whose engine answers.</param>
    /// <param name="args">The parsed arguments.</param>
    /// <param name="transport">The transport engine requests travel through.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The rendered compiled plan, or the refusal that ended the call.</returns>
    private static async Task<OperationResult> CompileAsync(RepoRoot root, PlanArguments args, IEngineTransport transport, CancellationToken cancellationToken)
    {
        var scopes = new List<string>(args.Scopes.Count);
        foreach (var scope in args.Scopes)
        {
            try
            {
                scopes.Add(Path.GetFullPath(scope));
            }
            catch (Exception e) when (e is ArgumentException or PathTooLongException or NotSupportedException)
            {
                return new OperationResult(Outcome.Unanswered, $"fuse: \"{scope}\" named in the compile is not a valid path");
            }
        }

        var request = new EngineRequest.PlanCompile(
            PlanId: args.PlanId, Scopes: [.. scopes], Workers: args.Workers, AuthoredSpecHash: null, AuthoredSliceJson: []);
        var (report, refusal) = await SendPlanAsync(root, transport, request, cancellationToken).ConfigureAwait(false);
        return refusal ?? PlanRenderer.Render(report!, args.Json);
    }

    /// <summary>Sends one plan request and renders its report.</summary>
    /// <param name="root">The repository whose engine answers.</param>
    /// <param name="args">The parsed arguments.</param>
    /// <param name="transport">The transport engine requests travel through.</param>
    /// <param name="request">The plan request to send.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The rendered report, or the refusal that ended the call.</returns>
    private static async Task<OperationResult> SendOnlyAsync(
        RepoRoot root, PlanArguments args, IEngineTransport transport, EngineRequest request, CancellationToken cancellationToken)
    {
        var (report, refusal) = await SendPlanAsync(root, transport, request, cancellationToken).ConfigureAwait(false);
        return refusal ?? PlanRenderer.Render(report!, args.Json);
    }

    /// <summary>
    ///     Releases a claimed slice in the ledger, then releases its slot's engine overlay so no engine holds the slot
    ///     files when the next claim resets them. The slice's slot comes from the release report when it names one.
    /// </summary>
    /// <param name="root">The repository whose engine answers.</param>
    /// <param name="args">The parsed arguments.</param>
    /// <param name="transport">The transport engine requests travel through.</param>
    /// <param name="pool">The worktree pool whose slot overlay is released.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The rendered release, or the refusal that ended the call.</returns>
    private static async Task<OperationResult> ReleaseAsync(
        RepoRoot root, PlanArguments args, IEngineTransport transport, WorktreePool pool, CancellationToken cancellationToken)
    {
        var request = new EngineRequest.PlanRelease(args.PlanId!, args.SliceId!, args.Reason);
        var (report, refusal) = await SendPlanAsync(root, transport, request, cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
            return refusal;
        var released = report!.Slices.FirstOrDefault(slice => string.Equals(slice.SliceId, args.SliceId, StringComparison.Ordinal));
        var worktreePath = released?.WorktreePath is { Length: > 0 } path
            ? path
            : released?.SlotName is { Length: > 0 } slotName && WorktreePool.TrySlotNumber(slotName, out _)
                ? pool.SlotPath(args.PlanId!, slotName)
                : null;
        if (worktreePath is not null)
            await pool.ReleaseOverlayAsync(worktreePath, cancellationToken).ConfigureAwait(false);
        return PlanRenderer.Render(report, args.Json);
    }

    /// <summary>
    ///     Tears the plan down: the ledger records it first, then every pool worktree is removed, overlay first. A
    ///     removal failure is reported with the ledger outcome intact, so <c>fuse worktree prune --force</c> can finish.
    /// </summary>
    /// <param name="root">The repository whose engine answers.</param>
    /// <param name="args">The parsed arguments.</param>
    /// <param name="transport">The transport engine requests travel through.</param>
    /// <param name="pool">The worktree pool to remove.</param>
    /// <param name="cancellationToken">Cancels the requests.</param>
    /// <returns>The rendered teardown, or the refusal that ended the call.</returns>
    private static async Task<OperationResult> TeardownAsync(
        RepoRoot root, PlanArguments args, IEngineTransport transport, WorktreePool pool, CancellationToken cancellationToken)
    {
        var request = new EngineRequest.PlanTeardown(args.PlanId!, args.Reason);
        var (report, refusal) = await SendPlanAsync(root, transport, request, cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
            return refusal;
        var rendered = PlanRenderer.Render(report!, args.Json);
        if (await pool.TeardownPlanAsync(args.PlanId!, cancellationToken).ConfigureAwait(false) is { } poolError)
        {
            var note = $"fuse: plan {args.PlanId} is torn down in the ledger, but its worktrees were not fully removed ({poolError}); run `fuse worktree prune --force --plan {args.PlanId}`";
            return new OperationResult(Outcome.Unanswered, rendered.Text + "\n" + note);
        }

        return args.Json
            ? rendered
            : new OperationResult(rendered.Outcome, rendered.Text + $"\nremoved pool worktrees under {pool.PoolRoot(args.PlanId!)}");
    }

    /// <summary>
    ///     Claims the next ready slice: status names the lowest free slot, the engine claims atomically into it, the
    ///     pool prepares that slot at the claim base, and the brief is derived from the slot overlay. A provisioning
    ///     failure releases the claim again, so the slice is ready for the next attempt.
    /// </summary>
    /// <param name="root">The repository whose engine answers.</param>
    /// <param name="args">The parsed arguments.</param>
    /// <param name="transport">The transport engine requests travel through.</param>
    /// <param name="pool">The worktree pool that prepares the claimed slot.</param>
    /// <param name="cancellationToken">Cancels the requests.</param>
    /// <returns>The claim with its brief, a no-claim answer when nothing is ready, or the refusal that ended the call.</returns>
    private static async Task<OperationResult> NextAsync(
        RepoRoot root, PlanArguments args, IEngineTransport transport, WorktreePool pool, CancellationToken cancellationToken)
    {
        var planId = args.PlanId!;
        var (status, statusRefusal) = await SendPlanAsync(root, transport, new EngineRequest.PlanStatus(planId), cancellationToken).ConfigureAwait(false);
        if (statusRefusal is not null)
            return statusRefusal;
        var workers = status!.Workers <= 0 ? PlanArguments.DefaultWorkers : Math.Min(status.Workers, PlanLimits.MaxWorkers);
        var occupied = new HashSet<string>(StringComparer.Ordinal);
        foreach (var slice in status.Slices)
        {
            if (slice.SlotName is { Length: > 0 } slotName && slice.Status is "claimed" or "verified")
                occupied.Add(slotName);
        }

        string? freeSlot = null;
        for (var number = 1; number <= workers; number++)
        {
            var candidate = WorktreePool.SlotNameFor(number);
            if (!occupied.Contains(candidate))
            {
                freeSlot = candidate;
                break;
            }
        }

        if (freeSlot is null)
            return PlanRenderer.RenderNoClaim(planId, $"no free worktree slot ({workers} worker(s) claimed); release a slice or land a verified slice first", args.Json);

        var slotPath = pool.SlotPath(planId, freeSlot);
        var (pid, startTicks) = CurrentProcessIdentity();
        var claimRequest = new EngineRequest.PlanClaim(
            planId, Guid.NewGuid().ToString("N"), freeSlot, slotPath, pid, startTicks);
        var (claimReport, claimRefusal) = await SendPlanAsync(root, transport, claimRequest, cancellationToken).ConfigureAwait(false);
        if (claimRefusal is not null)
            return claimRefusal;
        var claim = claimReport!.Claim;
        if (claim is null)
        {
            var message = claimReport.Message is { Length: > 0 } text
                ? text
                : "no ready slice; land the slices it depends on, then run fuse plan next again";
            return PlanRenderer.RenderNoClaim(planId, message, args.Json);
        }

        var baseOid = claim.ClaimBaseOid.Length > 0 ? claim.ClaimBaseOid : claimReport.IntegrationOid;
        var provision = await pool.EnsureSlotAsync(planId, claim.SlotName, baseOid, cancellationToken).ConfigureAwait(false);
        if (provision.Error is not null)
        {
            var releaseNote = await CompensatingReleaseAsync(root, args, transport, claim, cancellationToken).ConfigureAwait(false);
            return new OperationResult(
                Outcome.Unanswered,
                $"fuse: claimed slice {claim.SliceId} in {claim.SlotName}, but its worktree slot could not be prepared: {provision.Error}\n{releaseNote}");
        }

        return await BriefForClaimAsync(root, args, transport, claim, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Releases a claim whose slot provisioning failed, and words what the caller should do next.</summary>
    /// <param name="root">The repository whose engine answers.</param>
    /// <param name="args">The parsed arguments.</param>
    /// <param name="transport">The transport engine requests travel through.</param>
    /// <param name="claim">The claim to release.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The recovery note for the refusal being built.</returns>
    private static async Task<string> CompensatingReleaseAsync(
        RepoRoot root, PlanArguments args, IEngineTransport transport, PlanReport.ClaimEntry claim, CancellationToken cancellationToken)
    {
        var (report, refusal) = await SendPlanAsync(
            root, transport, new EngineRequest.PlanRelease(args.PlanId!, claim.SliceId, "worktree slot provisioning failed"), cancellationToken).ConfigureAwait(false);
        return refusal is null
            ? $"the claim was released; fix the cause and run `fuse plan next {args.PlanId}` again (the released report names {report!.Slices.Length} slice(s))"
            : $"the claim could not be released ({refusal.Text}); run `fuse plan release {args.PlanId} {claim.SliceId}`";
    }

    /// <summary>
    ///     Derives the claimed slice's brief from its slot overlay: the owned files are named under the slot and the
    ///     request carries the slot as its worktree root, so the shared engine answers for that overlay. Returns the
    ///     finished claim result, or, when the brief could not be answered, the refusal carrying the claim details.
    /// </summary>
    /// <param name="root">The repository whose engine answers.</param>
    /// <param name="args">The parsed arguments.</param>
    /// <param name="transport">The transport engine requests travel through.</param>
    /// <param name="claim">The claimed slice lease.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The claim result, or the brief refusal with the claim details.</returns>
    private static async Task<OperationResult> BriefForClaimAsync(
        RepoRoot root, PlanArguments args, IEngineTransport transport, PlanReport.ClaimEntry claim, CancellationToken cancellationToken)
    {
        var owned = new List<string>(claim.OwnedFiles.Length);
        foreach (var file in claim.OwnedFiles)
        {
            try
            {
                owned.Add(Path.IsPathRooted(file) ? Path.GetFullPath(file) : Path.GetFullPath(Path.Combine(claim.WorktreePath, file)));
            }
            catch (Exception e) when (e is ArgumentException or PathTooLongException or NotSupportedException)
            {
                return ClaimWithBriefFailure(claim, args.PlanId!, $"fuse: owned file \"{file}\" of slice {claim.SliceId} is not a valid path under {claim.WorktreePath}");
            }
        }

        var request = new EngineRequest.ContextBrief(new BriefRequest([.. owned], args.BudgetBytes)) { WorktreeRoot = claim.WorktreePath };
        var response = await transport.SendAsync(root, request, Timeout, null, cancellationToken).ConfigureAwait(false);
        if (response is EngineResponse.BriefAnswered answered)
            return PlanRenderer.RenderClaim(claim, answered.Report, args.Json);
        var refusal = OperationResult.Unanswered(response, "brief report");
        return ClaimWithBriefFailure(claim, args.PlanId!, refusal.Text);
    }

    /// <summary>The refusal for a claim whose brief step failed: the claim lines, so the caller can still use the slot.</summary>
    /// <param name="claim">The claimed slice lease.</param>
    /// <param name="planId">The plan identifier the claim belongs to.</param>
    /// <param name="briefFailure">The brief failure line.</param>
    /// <returns>The unanswered result carrying the claim.</returns>
    private static OperationResult ClaimWithBriefFailure(PlanReport.ClaimEntry claim, string planId, string briefFailure) =>
        new(Outcome.Unanswered, PlanRenderer.RenderClaim(claim, null, json: false).Text + "\n" + briefFailure + $"\nthe slice stays claimed in its slot; run `fuse plan release {planId} {claim.SliceId}` when it will not be used");

    /// <summary>Sends one plan request and pairs its report with the refusal to return when the engine answered otherwise.</summary>
    /// <param name="root">The repository whose engine answers.</param>
    /// <param name="transport">The transport engine requests travel through.</param>
    /// <param name="request">The plan request to send.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The report, or the refusal.</returns>
    private static async Task<(PlanReport? Report, OperationResult? Refusal)> SendPlanAsync(
        RepoRoot root, IEngineTransport transport, EngineRequest request, CancellationToken cancellationToken)
    {
        var response = await transport.SendAsync(root, request, Timeout, null, cancellationToken).ConfigureAwait(false);
        return response is EngineResponse.PlanReportAnswered answered && answered.Report is not null
            ? (answered.Report, null)
            : (null, OperationResult.Unanswered(response, "plan report"));
    }

    /// <summary>This process's pid and start ticks, the claim identity the ledger guards against pid reuse with.</summary>
    /// <returns>The pid, and the start ticks when the operating system names them.</returns>
    private static (int Pid, long? StartTicks) CurrentProcessIdentity()
    {
        var pid = Environment.ProcessId;
        try
        {
            using var process = Process.GetCurrentProcess();
            return (pid, process.StartTime.ToUniversalTime().Ticks);
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return (pid, null);
        }
    }
}
