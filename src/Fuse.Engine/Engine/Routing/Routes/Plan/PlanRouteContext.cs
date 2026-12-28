using Fuse.Failures;
using Fuse.Languages;
using Fuse.Paths;
using Fuse.Planning;
using Fuse.Protocol.Analysis;
using Fuse.Workspace.Generations;
namespace Fuse.Engine.Routing;

/// <summary>
///     The shared state of the plan handlers: the repository, the warm workspace, the plan store, and the
///     collaborators compile and lifecycle operations read through. One context per route keeps each handler
///     to a single constructor dependency.
/// </summary>
internal sealed class PlanRouteContext
{
    private readonly PlanLedgerStore _store;

    /// <summary>Creates the context over one repository's plan store.</summary>
    /// <param name="root">The repository.</param>
    /// <param name="workspace">The warm workspace compile and claim briefs read; null serves ledger operations only.</param>
    /// <param name="frontend">The optional frontend backend whose scan unions frontend edges at compile.</param>
    /// <param name="log">The engine log sink, or null.</param>
    /// <param name="store">The plan store.</param>
    public PlanRouteContext(
        RepoRoot root,
        RepoWorkspace? workspace,
        IFrontendBackend? frontend,
        Action<string>? log,
        PlanLedgerStore store)
    {
        Root = root;
        Workspace = workspace;
        Frontend = frontend;
        Log = log;
        _store = store;
        Nodes = new PlanNodeBuilder(root, frontend, log);
        Scopes = new PlanScopeFilter(root);
        Queries = new PlanRepositoryQueries(root);
        Briefs = new PlanClaimBriefBuilder(workspace, log);
    }

    /// <summary>The repository.</summary>
    public RepoRoot Root { get; }

    /// <summary>The warm workspace, or null when only ledger operations serve.</summary>
    public RepoWorkspace? Workspace { get; }

    /// <summary>The optional frontend backend.</summary>
    public IFrontendBackend? Frontend { get; }

    /// <summary>The engine log sink, or null.</summary>
    public Action<string>? Log { get; }

    /// <summary>The plan store.</summary>
    public PlanLedgerStore Store => _store;

    /// <summary>The node builder compile reads.</summary>
    public PlanNodeBuilder Nodes { get; }

    /// <summary>The scope filter compile reads.</summary>
    public PlanScopeFilter Scopes { get; }

    /// <summary>The git queries compile and lifecycle operations read.</summary>
    public PlanRepositoryQueries Queries { get; }

    /// <summary>The claim brief builder.</summary>
    public PlanClaimBriefBuilder Briefs { get; }

    /// <summary>The replay of a plan, or null when no plan holds the id or the id is invalid.</summary>
    /// <param name="planId">The plan identifier.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The replay, or null.</returns>
    internal async Task<PlanLedgerStore.PlanReplay?> ReplayOrRefuseAsync(
        string planId,
        CancellationToken cancellationToken)
    {
        if (!PlanLedgerStore.IsValidPlanId(planId))
            return null;
        return await _store.ReadPlanAsync(planId, cancellationToken).ConfigureAwait(false) is null
            ? null
            : await _store.ReplayAsync(planId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The refusal message for a plan id no stored plan holds.</summary>
    /// <param name="planId">The plan identifier.</param>
    /// <returns>The message.</returns>
    internal static string PlanMissingMessage(string planId) =>
        PlanLedgerStore.IsValidPlanId(planId)
            ? $"plan '{planId}' has not been compiled; run fuse plan compile first"
            : $"'{planId}' is not a valid plan id: use 1 to 64 lowercase letters, digits, and hyphens";

    /// <summary>An unanswered refusal carrying <paramref name="message"/> as an invalid path, the plan operations' refusal kind.</summary>
    /// <param name="message">The one-line refusal.</param>
    /// <returns>The unanswered response.</returns>
    internal static EngineResponse.Unanswered Refused(string message) =>
        new EngineResponse.Unanswered(ErrorCode.InvalidPath, message);

    /// <summary>An unanswered internal-error response for a store failure, naming the log.</summary>
    /// <param name="error">The failure.</param>
    /// <returns>The unanswered response.</returns>
    internal static EngineResponse.Unanswered InternalRefused(Exception error) =>
        new EngineResponse.Unanswered(ErrorCode.Internal, $"internal error: {error.Message} (plan ledger in local state)");

    /// <summary>Releases the plan store.</summary>
    public void Dispose() => _store.Dispose();
}
