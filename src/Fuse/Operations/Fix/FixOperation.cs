using System.Diagnostics;
using Fuse.Client;
using Fuse.Operations.Refactor;
using Fuse.Operations.Session;
using Fuse.Paths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Refactor;
using Fuse.Protocol.Requests;
using Fuse.Protocol.Swarm;
namespace Fuse.Operations.Fix;

/// <summary>
///     <c>fuse fix</c>: plans deterministic compiler-verified auto-fixes in the engine without touching disk, then
///     previews them or applies them on the client side. Preview is the default; <c>--apply</c> writes through
///     <c>RefactorApplier</c> with SHA-256 verification and rollback. <c>fuse gate --autofix</c> reuses the same
///     plan-and-apply pair once for a session's files.
/// </summary>
internal static class FixOperation
{
    /// <summary>How long planning waits for the engine before the command reports it did not answer.</summary>
    private static readonly TimeSpan PlanTimeout = TimeSpan.FromMinutes(10);

    /// <summary>Sends one request to the repository's engine; a test replaces it to capture the plan request.</summary>
    internal static Func<RepoRoot, EngineRequest, TimeSpan, CancellationToken, Task<EngineResponse>> Transport { get; set; } =
        (root, request, timeout, cancellationToken) => EngineClient.SendAsync(root, request, timeout, cancellationToken);

    /// <summary>
    ///     Runs <c>fuse fix</c>: sends the auto-fix plan to the engine, then previews the verified plan, prints it as
    ///     JSON, or applies it to the working tree.
    /// </summary>
    /// <param name="root">The repository whose engine plans and whose working tree the apply changes.</param>
    /// <param name="args">What <c>fuse fix</c> was told.</param>
    /// <param name="cancellationToken">Cancels the wait for the answer.</param>
    /// <returns>The preview, the applied summary, or the refusal or engine message that ended the call.</returns>
    public static async Task<OperationResult> RunAsync(RepoRoot root, FixArguments args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(args);

        var request = new EngineRequest.PlanAutoFix(args.ToRequest(SessionOperation.EnvironmentSession));
        var response = await Transport(root, request, PlanTimeout, cancellationToken).ConfigureAwait(false);
        if (response is not EngineResponse.RefactorPlanned planned)
            return OperationResult.Unanswered(response, "auto-fix plan");

        if (args.Apply)
            return Applied(root, planned.Plan, args.Json, args.Diff);
        if (args.Json)
            return Json(planned.Plan);
        return Preview(planned.Plan, args.Diff);
    }

    /// <summary>
    ///     Plans auto-fixes for every changed file of <paramref name="session"/> and applies the verified plan once,
    ///     for <c>fuse gate --autofix</c>. The gate re-checks afterwards, so its answer carries only the errors that
    ///     remain after this apply.
    /// </summary>
    /// <param name="root">The repository whose engine plans and whose working tree the apply changes.</param>
    /// <param name="session">The session whose files to fix, or null for every changed file in the working tree.</param>
    /// <param name="cancellationToken">Cancels the wait for the answer.</param>
    /// <returns>The applied summary, the refusal that stopped the apply, or the engine message when no plan arrived.</returns>
    internal static async Task<OperationResult> ApplyAutoFixAsync(RepoRoot root, string? session, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);

        var request = new EngineRequest.PlanAutoFix(new AutoFixRequest(session));
        var response = await Transport(root, request, PlanTimeout, cancellationToken).ConfigureAwait(false);
        if (response is not EngineResponse.RefactorPlanned planned)
            return OperationResult.Unanswered(response, "auto-fix plan");

        return Applied(root, planned.Plan, json: false, includeDiff: false);
    }

    /// <summary>
    ///     The preview of <paramref name="plan"/>: the compact summary of its moves, edits, deletes, conflicts,
    ///     introduced errors, and non-C# advisories, or the unified diff alone when it was asked for.
    /// </summary>
    /// <param name="plan">The engine's verified auto-fix plan.</param>
    /// <param name="includeDiff">True to carry the unified diff after the summary.</param>
    /// <returns>A clean result for a clean plan, and problems found for one with conflicts or introduced errors.</returns>
    internal static OperationResult Preview(RefactorPlanReport plan, bool includeDiff) =>
        new(plan.IsClean ? Outcome.Clean : Outcome.ProblemsFound, FixRenderer.Render(plan, includeDiff, applied: false));

    /// <summary>The plan as its JSON object, for <c>--json</c>.</summary>
    /// <param name="plan">The engine's verified auto-fix plan.</param>
    /// <returns>A clean result for a clean plan, and problems found for one with conflicts or introduced errors.</returns>
    internal static OperationResult Json(RefactorPlanReport plan) =>
        new(plan.IsClean ? Outcome.Clean : Outcome.ProblemsFound, FixRenderer.RenderJson(plan));

    /// <summary>
    ///     Applies <paramref name="plan"/> to the working tree through <c>RefactorApplier</c>, which verifies every
    ///     base hash and rolls back on failure. A plan that is not clean is never applied: <c>fuse fix</c> has no
    ///     flag that permits introduced errors.
    /// </summary>
    /// <param name="root">The repository whose working tree the plan changes.</param>
    /// <param name="plan">The engine's verified auto-fix plan.</param>
    /// <param name="json">True for the plan's JSON object instead of the applied summary.</param>
    /// <param name="includeDiff">True to carry the unified diff after the applied summary.</param>
    /// <returns>The applied summary, or the refusal that stopped the apply before any file was written.</returns>
    internal static OperationResult Applied(RepoRoot root, RefactorPlanReport plan, bool json, bool includeDiff)
    {
        var outcome = RefactorApplier.Apply(root, plan, allowErrors: false);
        switch (outcome)
        {
            case ApplyOutcome.Applied:
                return json ? Json(plan) : new OperationResult(Outcome.Clean, FixRenderer.Render(plan, includeDiff, applied: true));
            case ApplyOutcome.Refused refused when refused.ExitCode == 1:
                return json
                    ? new OperationResult(Outcome.ProblemsFound, FixRenderer.RenderJson(plan))
                    : new OperationResult(Outcome.ProblemsFound, $"{refused.Message}{Environment.NewLine}{FixRenderer.Render(plan, includeDiff, applied: false)}");
            case ApplyOutcome.Refused refused:
                return new OperationResult(Outcome.Unanswered, refused.Message);
            default:
                throw new UnreachableException($"a fix apply is applied or refused, not {outcome.GetType().Name}");
        }
    }
}
