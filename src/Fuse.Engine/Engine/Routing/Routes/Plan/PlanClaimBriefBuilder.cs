using Fuse.Inspection.Brief;
using Fuse.Planning.Model;
using Fuse.Protocol.Swarm;
using Fuse.Workspace.Generations;
namespace Fuse.Engine.Routing;

/// <summary>
///     Builds the brief of a claimed slice from the warm generation, or null when no workspace serves one.
/// </summary>
internal sealed class PlanClaimBriefBuilder
{
    private readonly RepoWorkspace? _workspace;
    private readonly Action<string>? _log;

    /// <summary>Creates the builder over the warm workspace.</summary>
    /// <param name="workspace">The warm workspace, or null.</param>
    /// <param name="log">The engine log sink, or null.</param>
    public PlanClaimBriefBuilder(RepoWorkspace? workspace, Action<string>? log)
    {
        _workspace = workspace;
        _log = log;
    }

    /// <summary>The brief of a claimed slice from the warm generation, or null when no workspace serves one.</summary>
    /// <param name="slice">The claimed slice.</param>
    /// <param name="cancellationToken">Cancels the brief.</param>
    /// <returns>The brief report, or null.</returns>
    internal async Task<BriefReport?> BriefForAsync(PlannedSlice slice, CancellationToken cancellationToken)
    {
        if (_workspace is null)
            return null;
        try
        {
            if (!await _workspace.TrySyncAsync(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false))
                return null;
            var generation = _workspace.PinGeneration();
            var brief = await ContextBriefBuilder.BuildAsync(
                _workspace, generation, slice.OwnedFiles, ContextBriefBuilder.DefaultBudgetBytes, cancellationToken)
                .ConfigureAwait(false);
            return FeatureReports.ToBriefReport(brief);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log?.Invoke($"plan claim brief failed for slice '{slice.SliceId}': {e.Message}");
            return null;
        }
    }
}
