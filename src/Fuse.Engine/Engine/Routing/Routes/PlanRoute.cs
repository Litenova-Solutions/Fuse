using Fuse.Languages;
using Fuse.Paths;
using Fuse.Planning;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
using Fuse.Telemetry;
using Fuse.Workspace.Generations;
namespace Fuse.Engine.Routing;

/// <summary>
///     Answers the <c>fuse plan</c> engine operations over the persistent plan store through one handler per
///     operation group: compile, validation, and the ledger lifecycle. This route keeps the earlier entry
///     points and delegates to the handlers, which the router also dispatches polymorphically. The ledger
///     lives in local state, never in the repository, and the engine writes nothing to the working tree here.
/// </summary>
internal sealed class PlanRoute : IDisposable
{
    private readonly PlanCompileRequestHandler _compile;
    private readonly PlanValidationRequestHandler _validation;
    private readonly PlanLifecycleRequestHandler _lifecycle;
    private readonly PlanLedgerStore _store;

    /// <summary>Builds the route for one repository over its shared plan store.</summary>
    /// <param name="root">The repository.</param>
    /// <param name="workspace">The warm workspace compile and claim briefs read; null serves ledger operations only.</param>
    /// <param name="frontend">The optional frontend backend whose scan unions frontend edges at compile.</param>
    /// <param name="log">The engine log sink, or null.</param>
    /// <param name="store">The plan store, or the repository's shared store when null.</param>
    public PlanRoute(
        RepoRoot root,
        RepoWorkspace? workspace,
        IFrontendBackend? frontend = null,
        Action<string>? log = null,
        PlanLedgerStore? store = null)
    {
        _store = store ?? PlanLedgerStore.ForRepo(root ?? throw new ArgumentNullException(nameof(root)));
        var context = new PlanRouteContext(root, workspace, frontend, log, _store);
        _compile = new PlanCompileRequestHandler(context);
        _validation = new PlanValidationRequestHandler(context);
        _lifecycle = new PlanLifecycleRequestHandler(context);
    }

    /// <summary>The plan store this route answers over, for a test that seeds a plan.</summary>
    internal PlanLedgerStore Store => _store;

    /// <summary>The handlers the router answers before the scheduler: validation and the ledger lifecycle.</summary>
    internal IReadOnlyList<IEngineRequestHandler> LifecycleHandlers => [_validation, _lifecycle];

    /// <summary>The handler the router answers behind a scheduler lease: compile.</summary>
    internal IReadOnlyList<IEngineRequestHandler> ScheduledHandlers => [_compile];

    /// <summary>Compiles and persists a plan through the compile handler.</summary>
    /// <param name="request">The compile request.</param>
    /// <param name="phases">The request phase times.</param>
    /// <param name="cancellationToken">Cancels the compile.</param>
    /// <returns>The compiled report, or an unanswered refusal.</returns>
    public Task<EngineResponse> CompileAsync(
        EngineRequest.PlanCompile request,
        PhaseTimes phases,
        CancellationToken cancellationToken) =>
        _compile.CompileAsync(request, phases, cancellationToken);

    /// <summary>Validates a stored plan through the validation handler.</summary>
    /// <param name="request">The validate request.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The validation report, or an unanswered refusal.</returns>
    public Task<EngineResponse> ValidateAsync(
        EngineRequest.PlanValidate request,
        CancellationToken cancellationToken = default) =>
        _validation.ValidateAsync(request, cancellationToken);

    /// <summary>Answers the ledger status of a plan through the lifecycle handler.</summary>
    /// <param name="request">The status request.</param>
    /// <param name="cancellationToken">Cancels the reconciliation.</param>
    /// <returns>The status report, or an unanswered refusal.</returns>
    public Task<EngineResponse> StatusAsync(
        EngineRequest.PlanStatus request,
        CancellationToken cancellationToken = default) =>
        _lifecycle.StatusAsync(request, cancellationToken);

    /// <summary>Claims the next ready slice through the lifecycle handler.</summary>
    /// <param name="request">The claim request.</param>
    /// <param name="cancellationToken">Cancels the claim and the brief.</param>
    /// <returns>The claim report, or an unanswered refusal when no slice is ready.</returns>
    public Task<EngineResponse> ClaimAsync(
        EngineRequest.PlanClaim request,
        CancellationToken cancellationToken = default) =>
        _lifecycle.ClaimAsync(request, cancellationToken);

    /// <summary>Releases a claimed slice through the lifecycle handler.</summary>
    /// <param name="request">The release request.</param>
    /// <param name="cancellationToken">Cancels the append.</param>
    /// <returns>The released report, or an unanswered refusal.</returns>
    public Task<EngineResponse> ReleaseAsync(
        EngineRequest.PlanRelease request,
        CancellationToken cancellationToken = default) =>
        _lifecycle.ReleaseAsync(request, cancellationToken);

    /// <summary>Records a verification outcome through the lifecycle handler.</summary>
    /// <param name="request">The verify request.</param>
    /// <param name="cancellationToken">Cancels the append.</param>
    /// <returns>The verified or rework report, or an unanswered refusal.</returns>
    public Task<EngineResponse> RecordVerifyAsync(
        EngineRequest.PlanRecordVerify request,
        CancellationToken cancellationToken = default) =>
        _lifecycle.RecordVerifyAsync(request, cancellationToken);

    /// <summary>Records a landed verified subset through the lifecycle handler.</summary>
    /// <param name="request">The land request.</param>
    /// <param name="cancellationToken">Cancels the append.</param>
    /// <returns>The landed report, or an unanswered refusal.</returns>
    public Task<EngineResponse> RecordLandAsync(
        EngineRequest.PlanRecordLand request,
        CancellationToken cancellationToken = default) =>
        _lifecycle.RecordLandAsync(request, cancellationToken);

    /// <summary>Marks a plan torn down through the lifecycle handler.</summary>
    /// <param name="request">The teardown request.</param>
    /// <param name="cancellationToken">Cancels the append.</param>
    /// <returns>The torn-down report, or an unanswered refusal.</returns>
    public Task<EngineResponse> TeardownAsync(
        EngineRequest.PlanTeardown request,
        CancellationToken cancellationToken = default) =>
        _lifecycle.TeardownAsync(request, cancellationToken);

    /// <summary>Releases the plan store.</summary>
    public void Dispose() => _store.Dispose();
}
