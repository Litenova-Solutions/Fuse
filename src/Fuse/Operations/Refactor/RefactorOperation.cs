using System.Diagnostics;
using Fuse.Client;
using Fuse.Operations.Session;
using Fuse.Paths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Refactor;
using Fuse.Protocol.Requests;
namespace Fuse.Operations.Refactor;

/// <summary>
///     <c>fuse refactor</c>: plans a semantic C# refactoring in the engine without touching disk, then previews it
///     or applies it on the client side. A batch operation reads its manifest from <c>--file</c> or standard input.
/// </summary>
internal static class RefactorOperation
{
    /// <summary>How long planning waits for the engine before the command reports it did not answer.</summary>
    private static readonly TimeSpan PlanTimeout = TimeSpan.FromMinutes(10);

    /// <summary>
    ///     Runs <c>fuse refactor</c>: sends the operation to the engine, then previews the verified plan or applies it
    ///     to the working tree.
    /// </summary>
    /// <param name="root">The repository whose engine plans and whose working tree the apply changes.</param>
    /// <param name="args">The parsed operation and the flags every operation shares.</param>
    /// <param name="cancellationToken">Cancels the wait for the answer.</param>
    /// <returns>The preview, the applied summary, or the refusal or engine message that ended the call.</returns>
    public static async Task<OperationResult> RunAsync(RepoRoot root, RefactorArguments args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(args);

        RefactorOpSpec spec;
        if (args.Operation is RefactorArguments.Command.Batch batch)
        {
            var manifest = await ReadBatchAsync(batch.ManifestFile, cancellationToken).ConfigureAwait(false);
            switch (manifest)
            {
                case ParseResult<RefactorOpSpec[]>.Parsed parsed:
                    spec = args.ToSpec(parsed.Value);
                    break;
                case ParseResult<RefactorOpSpec[]>.Refused refused:
                    return new OperationResult(Outcome.Unanswered, refused.Message);
                default:
                    throw new UnreachableException($"a batch manifest read is parsed or refused, not {manifest.GetType().Name}");
            }
        }
        else
        {
            spec = args.ToSpec([]);
        }

        var request = new EngineRequest.PlanRefactor(new RefactorPlanRequest(spec, SessionOperation.EnvironmentSession, args.Diff));
        var response = await EngineClient.SendAsync(root, request, PlanTimeout, cancellationToken).ConfigureAwait(false);
        if (response is not EngineResponse.RefactorPlanned planned)
            return OperationResult.Unanswered(response, "refactor plan");

        if (args.Apply)
            return Applied(root, planned.Plan, args.AllowErrors, args.Json, args.Diff);
        if (args.Json)
            return Json(planned.Plan);
        return Preview(planned.Plan, args.Diff);
    }

    /// <summary>
    ///     Reads the batch manifest from <paramref name="manifestFile"/>, or from standard input when it names none,
    ///     and parses it into the ordered operations the batch runs as one transaction.
    /// </summary>
    /// <param name="manifestFile">The manifest path, or null to read standard input.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The operations in order, or the refusal to print when the manifest cannot be read or parsed.</returns>
    internal static async Task<ParseResult<RefactorOpSpec[]>> ReadBatchAsync(string? manifestFile, CancellationToken cancellationToken)
    {
        string input;
        if (manifestFile is null)
        {
            try
            {
                input = await Console.In.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return new ParseResult<RefactorOpSpec[]>.Refused($"fuse: could not read the refactor batch manifest from standard input ({e.Message})");
            }
        }
        else
        {
            try
            {
                input = await File.ReadAllTextAsync(manifestFile, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return new ParseResult<RefactorOpSpec[]>.Refused($"fuse: could not read the refactor batch manifest '{manifestFile}' ({e.Message})");
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException)
            {
                return new ParseResult<RefactorOpSpec[]>.Refused($"fuse: '{manifestFile}' named in the refactor batch is not a valid path ({e.Message})");
            }
        }

        return RefactorManifestParser.Parse(input);
    }

    /// <summary>
    ///     The preview of <paramref name="plan"/>: the compact summary of its moves, edits, deletes, conflicts,
    ///     introduced errors, and non-C# advisories, or the unified diff alone when it was asked for.
    /// </summary>
    /// <param name="plan">The engine's verified plan.</param>
    /// <param name="includeDiff">True to carry the unified diff after the summary.</param>
    /// <returns>A clean result for a clean plan, and problems found for one with conflicts or introduced errors.</returns>
    internal static OperationResult Preview(RefactorPlanReport plan, bool includeDiff) =>
        new(plan.IsClean ? Outcome.Clean : Outcome.ProblemsFound, RefactorRenderer.Render(plan, includeDiff, applied: false));

    /// <summary>The plan as its JSON object, for <c>--json</c>.</summary>
    /// <param name="plan">The engine's verified plan.</param>
    /// <returns>A clean result for a clean plan, and problems found for one with conflicts or introduced errors.</returns>
    internal static OperationResult Json(RefactorPlanReport plan) =>
        new(plan.IsClean ? Outcome.Clean : Outcome.ProblemsFound, RefactorRenderer.RenderJson(plan));

    /// <summary>
    ///     Applies <paramref name="plan"/> to the working tree, refusing to write when it is not clean unless
    ///     <paramref name="allowErrors"/> permits a plan with introduced errors but no conflicts.
    /// </summary>
    /// <param name="root">The repository whose working tree the plan changes.</param>
    /// <param name="plan">The engine's verified plan.</param>
    /// <param name="allowErrors">True to apply a plan with introduced errors but no conflicts.</param>
    /// <param name="json">True for the plan's JSON object instead of the applied summary.</param>
    /// <param name="includeDiff">True to carry the unified diff after the applied summary.</param>
    /// <returns>The applied summary, or the refusal that stopped the apply before any file was written.</returns>
    internal static OperationResult Applied(RepoRoot root, RefactorPlanReport plan, bool allowErrors, bool json, bool includeDiff)
    {
        var outcome = RefactorApplier.Apply(root, plan, allowErrors);
        switch (outcome)
        {
            case ApplyOutcome.Applied:
                return json ? Json(plan) : new OperationResult(Outcome.Clean, RefactorRenderer.Render(plan, includeDiff, applied: true));
            case ApplyOutcome.Refused refused when refused.ExitCode == 1:
                return json
                    ? new OperationResult(Outcome.ProblemsFound, RefactorRenderer.RenderJson(plan))
                    : new OperationResult(Outcome.ProblemsFound, $"{refused.Message}{Environment.NewLine}{RefactorRenderer.Render(plan, includeDiff, applied: false)}");
            case ApplyOutcome.Refused refused:
                return new OperationResult(Outcome.Unanswered, refused.Message);
            default:
                throw new UnreachableException($"a refactor apply is applied or refused, not {outcome.GetType().Name}");
        }
    }
}
