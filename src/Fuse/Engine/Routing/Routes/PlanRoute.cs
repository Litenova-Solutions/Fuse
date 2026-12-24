using System.Text.Json;
using Fuse.Dotnet.Processes;
using Fuse.Failures;
using Fuse.Graph;
using Fuse.Identity;
using Fuse.Inspection.Brief;
using Fuse.Languages;
using Fuse.Paths;
using Fuse.Planning;
using Fuse.Planning.Model;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
using Fuse.Protocol.Swarm;
using Fuse.Telemetry;
using Fuse.Workspace.Generations;
namespace Fuse.Engine.Routing;

/// <summary>
///     Answers the <c>fuse plan</c> engine operations over the persistent plan store: compiling a plan from the
///     warm generation, validating its overlaps and freshness without writing, reporting ledger status after
///     crash reconciliation, and recording claims, releases, verification outcomes, lands, and teardowns as
///     fsynced ledger events. The ledger lives in local state, never in the repository, and the engine writes
///     nothing to the working tree here. A claim answers the slice's brief built from the warm generation so the
///     claiming client registers its session and opens its worktree overlay on the same owned files.
/// </summary>
internal sealed class PlanRoute : IDisposable
{
    private readonly RepoRoot _root;
    private readonly RepoWorkspace? _workspace;
    private readonly IFrontendBackend? _frontend;
    private readonly Action<string>? _log;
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
        _root = root ?? throw new ArgumentNullException(nameof(root));
        _workspace = workspace;
        _frontend = frontend;
        _log = log;
        _store = store ?? PlanLedgerStore.ForRepo(root);
    }

    /// <summary>The plan store this route answers over, for a test that seeds a plan.</summary>
    internal PlanLedgerStore Store => _store;

    /// <summary>
    ///     Compiles and persists a plan: syncs and pins the generation, reads the scoped tracked files, filters
    ///     generated files out of scope unless asked to keep them (keeping any an authored slice names), then
    ///     compiles by granularity — file nodes through the graph partitioner for <c>file</c>, grouped slices
    ///     straight from paths and project membership for <c>project</c> and <c>folder</c>, which never extract
    ///     file nodes — and writes the immutable plan through the store.
    /// </summary>
    /// <param name="request">The compile request.</param>
    /// <param name="phases">The request phase times.</param>
    /// <param name="cancellationToken">Cancels the compile.</param>
    /// <returns>The compiled report, or an unanswered refusal.</returns>
    public async Task<EngineResponse> CompileAsync(
        EngineRequest.PlanCompile request,
        PhaseTimes phases,
        CancellationToken cancellationToken)
    {
        try
        {
            if (_workspace is null)
                return Refused($"internal error: plan compile needs the warm workspace (details recorded)");
            if (request.Workers < 1 || request.Workers > PlanLimits.MaxWorkers)
                return Refused($"workers must be between 1 and {PlanLimits.MaxWorkers}, got {request.Workers}");
            if (!string.IsNullOrWhiteSpace(request.PlanId) && !PlanLedgerStore.IsValidPlanId(request.PlanId))
                return Refused($"'{request.PlanId}' is not a valid plan id: use 1 to 64 lowercase letters, digits, and hyphens");
            var granularity = string.IsNullOrWhiteSpace(request.Granularity)
                ? "file"
                : request.Granularity.Trim().ToLowerInvariant();
            if (granularity is not ("file" or "project" or "folder"))
                return Refused($"granularity must be 'file', 'project' or 'folder', got '{request.Granularity}'");

            var syncing = phases.Start();
            PlanCompiler.AuthoredSlice[]? authored = null;
            if (request.AuthoredSliceJson.Length > 0)
            {
                authored = ParseAuthored(request.AuthoredSliceJson, out var parseError);
                if (parseError is not null)
                    return Refused(parseError);
            }

            var fastGroupCompile = authored is null && granularity is "project" or "folder";
            Generation? generation = null;
            RepoGraph? groupGraph = null;
            string headOid;
            if (fastGroupCompile)
            {
                var pinned = _workspace.PinGeneration();
                groupGraph = pinned.Graph.Projects.Count > 0
                    ? pinned.Graph
                    : await RepoGraph.EvaluateAsync(_root, cancellationToken).ConfigureAwait(false);
                headOid = !string.IsNullOrEmpty(pinned.Head)
                    ? pinned.Head
                    : await HeadOidAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                generation = await _workspace.SyncAndPinAsync([], cancellationToken).ConfigureAwait(false);
                headOid = generation.Head ?? "";
            }

            phases.Add(Phase.Sync, syncing);
            var selecting = phases.Start();
            var tracked = await TrackedFilesAsync(cancellationToken).ConfigureAwait(false);
            var scoped = ScopedTracked(tracked, request.Scopes, out var scopeError);
            if (scopeError is not null)
                return Refused(scopeError);

            var caseSensitive = !_root.VolumeIsCaseInsensitive;
            var resolvedPlanId = string.IsNullOrWhiteSpace(request.PlanId) ? null : request.PlanId;

            var authoredFiles = authored is null
                ? new HashSet<string>(StringComparer.Ordinal)
                : authored.SelectMany(slice => slice.OwnedFiles.Select(WavePartitioner.NormalizePath))
                    .ToHashSet(StringComparer.Ordinal);
            var effectiveScoped = request.IncludeGenerated
                ? scoped
                : scoped.Where(path => !GroupPlanCompiler.IsGeneratedPath(path) || authoredFiles.Contains(path)).ToArray();
            CompiledPlan plan;
            if (authored is not null)
            {
                var nodes = await PlanNodesAsync(generation!, effectiveScoped, cancellationToken).ConfigureAwait(false);
                plan = PlanCompiler.CompileAuthored(
                    nodes, effectiveScoped, authored, headOid, request.Workers,
                    resolvedPlanId, request.AuthoredSpecHash, caseSensitive);
            }
            else if (fastGroupCompile)
            {
                var projects = groupGraph!.Projects
                    .Select(project => new GroupPlanCompiler.ProjectInfo(
                        project.Name,
                        project.Directory.Relative,
                        project.Path.Relative,
                        [.. project.References.Select(reference => reference.Relative)]))
                    .ToArray();
                plan = granularity == "project"
                    ? GroupPlanCompiler.CompileProject(
                        effectiveScoped, projects, headOid, request.Workers,
                        resolvedPlanId, request.AuthoredSpecHash, includeGenerated: true)
                    : GroupPlanCompiler.CompileFolder(
                        effectiveScoped, projects, headOid, request.Workers,
                        resolvedPlanId, request.AuthoredSpecHash, includeGenerated: true);
            }
            else
            {
                var nodes = await PlanNodesAsync(generation!, effectiveScoped, cancellationToken).ConfigureAwait(false);
                plan = PlanCompiler.Compile(
                    nodes, effectiveScoped, headOid, request.Workers,
                    resolvedPlanId, request.AuthoredSpecHash);
            }

            phases.Add(Phase.Selection, selecting);
            var stored = await _store.WriteNewPlanAsync(plan, cancellationToken).ConfigureAwait(false);
            var replay = await _store.ReplayAsync(stored.PlanId, cancellationToken).ConfigureAwait(false);
            return new EngineResponse.PlanReportAnswered(Report("compiled", replay,
                $"{stored.Slices.Count} slice(s) in {stored.Slices.Select(s => s.Wave).Distinct().Count()} wave(s), {stored.UnownedFiles.Count} unowned file(s)"));
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException)
        {
            return Refused(e.Message);
        }
        catch (Exception e) when (e is InvalidDataException or IOException)
        {
            _log?.Invoke($"plan compile failed: {e}");
            return InternalRefused(e);
        }
    }

    /// <summary>
    ///     Validates a stored plan without writing: slice ownership is disjoint, dependencies name earlier
    ///     waves, compressed patterns of different slices never overlap under the filesystem case rule and
    ///     never claim a file outside their slice, pattern counts fit the decided maximum, and the plan's base
    ///     still reads as the current HEAD. A torn final ledger line is recovered, not an error.
    /// </summary>
    /// <param name="request">The validate request.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The validation report, or an unanswered refusal.</returns>
    public async Task<EngineResponse> ValidateAsync(
        EngineRequest.PlanValidate request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var replay = await ReplayOrRefuseAsync(request.PlanId, cancellationToken).ConfigureAwait(false);
            if (replay is null)
                return Refused(PlanMissingMessage(request.PlanId));
            var plan = replay.Plan;
            var errors = new List<string>();
            var caseSensitive = !_root.VolumeIsCaseInsensitive;
            var comparer = caseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
            var ownedBy = new Dictionary<string, string>(comparer);
            foreach (var slice in plan.Slices)
            {
                foreach (var file in slice.OwnedFiles)
                {
                    if (ownedBy.TryGetValue(file, out var owner))
                        errors.Add($"file '{file}' is owned by both '{owner}' and '{slice.SliceId}'");
                    else
                        ownedBy[file] = slice.SliceId;
                }

                if (slice.CompressedPatterns.Count > PatternCompressor.MaxPatterns)
                    errors.Add($"slice '{slice.SliceId}' carries {slice.CompressedPatterns.Count} compressed patterns, more than the decided maximum of {PatternCompressor.MaxPatterns}");
            }

            var waveById = plan.Slices.ToDictionary(slice => slice.SliceId, slice => slice.Wave, StringComparer.Ordinal);
            foreach (var slice in plan.Slices)
            {
                foreach (var dependency in slice.Dependencies)
                {
                    if (!waveById.TryGetValue(dependency, out var dependencyWave))
                        errors.Add($"slice '{slice.SliceId}' depends on '{dependency}', which is not in the plan");
                    else if (dependencyWave >= slice.Wave)
                        errors.Add($"slice '{slice.SliceId}' in wave {slice.Wave} depends on '{dependency}' in wave {dependencyWave}, which is not an earlier wave");
                }
            }

            var universe = plan.Slices.SelectMany(slice => slice.OwnedFiles)
                .Concat(plan.UnownedFiles)
                .Distinct(comparer)
                .ToArray();
            foreach (var slice in plan.Slices)
            {
                foreach (var pattern in slice.CompressedPatterns)
                {
                    if (!GlobOverlapProver.Validate(pattern, out var patternError))
                    {
                        errors.Add($"slice '{slice.SliceId}': {patternError}");
                        continue;
                    }

                    foreach (var file in universe)
                    {
                        if (ownedBy.TryGetValue(file, out var owner)
                            && owner != slice.SliceId
                            && PathPattern.Matches(pattern, file))
                            errors.Add($"pattern '{pattern}' of slice '{slice.SliceId}' claims '{file}', which slice '{owner}' owns");
                    }
                }
            }

            for (var i = 0; i < plan.Slices.Count; i++)
            {
                for (var j = i + 1; j < plan.Slices.Count; j++)
                {
                    var overlap = GlobOverlapProver.FindOverlap(
                        plan.Slices[i].CompressedPatterns, plan.Slices[j].CompressedPatterns, caseSensitive);
                    if (overlap is { } pair)
                        errors.Add($"slices '{plan.Slices[i].SliceId}' and '{plan.Slices[j].SliceId}' overlap on patterns '{pair.First}' and '{pair.Second}'");
                }
            }

            if (_workspace is not null
                && !string.IsNullOrEmpty(plan.BaseHeadOid)
                && _workspace.PinGeneration().Head is { } head
                && !string.Equals(head, plan.BaseHeadOid, StringComparison.Ordinal))
                errors.Add($"plan '{plan.PlanId}' was compiled at {plan.BaseHeadOid} but HEAD is now {head}");

            var message = errors.Count == 0
                ? $"plan '{plan.PlanId}' is valid: {plan.Slices.Count} slice(s), {plan.UnownedFiles.Count} unowned file(s)"
                : $"plan '{plan.PlanId}' has {errors.Count} validation error(s)";
            if (replay.TornTailBytes > 0)
                message += "; recovered a torn final ledger line";
            return new EngineResponse.PlanReportAnswered(Report(
                "validated", replay, message, valid: errors.Count == 0, errors: [.. errors]));
        }
        catch (Exception e) when (e is InvalidDataException or IOException)
        {
            _log?.Invoke($"plan validate failed: {e}");
            return InternalRefused(e);
        }
    }

    /// <summary>
    ///     Answers the ledger status of a plan after crash reconciliation against <c>git worktree list</c>:
    ///     expired claims and claims whose worker process or worktree is gone return to ready before the status
    ///     reads. When <see cref="EngineRequest.PlanStatus.ReworkSliceId"/> names a slice, its rework detail is
    ///     already part of its slice entry; an unknown rework slice is named in the message.
    /// </summary>
    /// <param name="request">The status request.</param>
    /// <param name="cancellationToken">Cancels the reconciliation.</param>
    /// <returns>The status report, or an unanswered refusal.</returns>
    public async Task<EngineResponse> StatusAsync(
        EngineRequest.PlanStatus request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (await ReplayOrRefuseAsync(request.PlanId, cancellationToken).ConfigureAwait(false) is null)
                return Refused(PlanMissingMessage(request.PlanId));
            var live = await LiveWorktreesAsync(cancellationToken).ConfigureAwait(false);
            var replay = await _store.ReconcileAsync(request.PlanId, live, cancellationToken).ConfigureAwait(false);
            var message = replay.TornDown
                ? $"plan '{request.PlanId}' is torn down"
                : $"{replay.Plan.Slices.Count} slice(s), {replay.States.Values.Count(state => state.Status == "landed")} landed, integration at {replay.IntegrationOid}";
            if (!string.IsNullOrWhiteSpace(request.ReworkSliceId) && !replay.States.ContainsKey(request.ReworkSliceId))
                message += $"; slice '{request.ReworkSliceId}' is not in this plan";
            return new EngineResponse.PlanReportAnswered(Report("status", replay, message));
        }
        catch (Exception e) when (e is InvalidDataException or IOException)
        {
            _log?.Invoke($"plan status failed: {e}");
            return InternalRefused(e);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException)
        {
            return Refused(e.Message);
        }
    }

    /// <summary>
    ///     Claims the next ready slice for the client transaction: the client already created the slot worktree
    ///     it names, the store records the claim under its idempotency key, and the answer carries the claimed
    ///     slice, its slot and worktree, its session name, its owned files, and its brief from the warm
    ///     generation. A slot the client did not name is the first free one and its worktree path follows the
    ///     pool convention under the shared state directory.
    /// </summary>
    /// <param name="request">The claim request.</param>
    /// <param name="cancellationToken">Cancels the claim and the brief.</param>
    /// <returns>The claim report, or an unanswered refusal when no slice is ready.</returns>
    public async Task<EngineResponse> ClaimAsync(
        EngineRequest.PlanClaim request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(request.IdempotencyKey))
                return Refused("a claim needs an idempotency key so a retry answers the same claim");
            if (await ReplayOrRefuseAsync(request.PlanId, cancellationToken).ConfigureAwait(false) is null)
                return Refused(PlanMissingMessage(request.PlanId));
            var live = await LiveWorktreesAsync(cancellationToken).ConfigureAwait(false);
            var worktreePath = request.WorktreePath;
            if (string.IsNullOrWhiteSpace(worktreePath) && !string.IsNullOrWhiteSpace(request.SlotName))
                worktreePath = PoolWorktreePath(request.PlanId, request.SlotName);
            var outcome = await _store.ClaimNextAsync(
                request.PlanId,
                request.IdempotencyKey,
                string.IsNullOrWhiteSpace(request.SlotName) ? null : request.SlotName,
                string.IsNullOrWhiteSpace(worktreePath) ? null : worktreePath,
                request.Pid,
                request.ProcessStartTicks,
                live,
                cancellationToken).ConfigureAwait(false);
            if (!outcome.Claimed || outcome.State is null || outcome.Slice is null)
                return Refused(outcome.RefusalReason ?? $"no ready slice in plan '{request.PlanId}'");

            var state = outcome.State;
            var slice = outcome.Slice;
            var resolvedWorktree = string.IsNullOrWhiteSpace(state.WorktreePath)
                ? PoolWorktreePath(request.PlanId, state.SlotName ?? "")
                : state.WorktreePath;
            var brief = request.SkipBrief ? null : await BriefForAsync(slice, cancellationToken).ConfigureAwait(false);
            var claim = new PlanReport.ClaimEntry(
                slice.SliceId,
                slice.Wave,
                slice.Role,
                state.SlotName ?? "",
                resolvedWorktree,
                state.SessionName ?? "",
                state.ClaimBaseOid ?? "",
                [.. slice.OwnedFiles],
                [.. slice.CompressedPatterns],
                brief);
            var replay = await _store.ReplayAsync(request.PlanId, cancellationToken).ConfigureAwait(false);
            var message = outcome.IdempotentReplay
                ? $"slice '{slice.SliceId}' was already claimed under this idempotency key"
                : $"claimed slice '{slice.SliceId}' in slot '{state.SlotName}'";
            return new EngineResponse.PlanReportAnswered(Report("claimed", replay, message, claim: claim));
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException)
        {
            return Refused(e.Message);
        }
        catch (Exception e) when (e is InvalidDataException or IOException)
        {
            _log?.Invoke($"plan claim failed: {e}");
            return InternalRefused(e);
        }
    }

    /// <summary>Releases a claimed slice back to ready.</summary>
    /// <param name="request">The release request.</param>
    /// <param name="cancellationToken">Cancels the append.</param>
    /// <returns>The released report, or an unanswered refusal.</returns>
    public async Task<EngineResponse> ReleaseAsync(
        EngineRequest.PlanRelease request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var replay = await _store.ReleaseAsync(request.PlanId, request.SliceId, request.Reason, cancellationToken).ConfigureAwait(false);
            return new EngineResponse.PlanReportAnswered(Report(
                "released", replay, $"released slice '{request.SliceId}' in plan '{request.PlanId}'"));
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException)
        {
            return Refused(e.Message);
        }
        catch (Exception e) when (e is InvalidDataException or IOException)
        {
            _log?.Invoke($"plan release failed: {e}");
            return InternalRefused(e);
        }
    }

    /// <summary>Records a verification outcome: <c>Verified</c>, or queued rework carrying its errors.</summary>
    /// <param name="request">The verify request.</param>
    /// <param name="cancellationToken">Cancels the append.</param>
    /// <returns>The verified or rework report, or an unanswered refusal.</returns>
    public async Task<EngineResponse> RecordVerifyAsync(
        EngineRequest.PlanRecordVerify request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var replay = await _store.RecordVerifyAsync(
                request.PlanId, request.SliceId, request.Passed,
                request.Errors, request.ConflictPartners, request.LandedDeps,
                cancellationToken).ConfigureAwait(false);
            return request.Passed
                ? new EngineResponse.PlanReportAnswered(Report(
                    "verified", replay, $"slice '{request.SliceId}' verified in plan '{request.PlanId}'"))
                : new EngineResponse.PlanReportAnswered(Report(
                    "rework_queued", replay,
                    $"slice '{request.SliceId}' needs rework: {string.Join("; ", request.Errors)}",
                    valid: false, errors: [.. request.Errors]));
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException)
        {
            return Refused(e.Message);
        }
        catch (Exception e) when (e is InvalidDataException or IOException)
        {
            _log?.Invoke($"plan verify failed: {e}");
            return InternalRefused(e);
        }
    }

    /// <summary>Records a landed verified subset and its new integration commit.</summary>
    /// <param name="request">The land request.</param>
    /// <param name="cancellationToken">Cancels the append.</param>
    /// <returns>The landed report, or an unanswered refusal.</returns>
    public async Task<EngineResponse> RecordLandAsync(
        EngineRequest.PlanRecordLand request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var replay = await _store.LandAsync(
                request.PlanId, request.SliceIds, request.NewIntegrationOid, request.SubsetLabel,
                cancellationToken).ConfigureAwait(false);
            return new EngineResponse.PlanReportAnswered(Report(
                "landed", replay,
                $"landed {string.Join(", ", request.SliceIds)} at {request.NewIntegrationOid}"));
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException)
        {
            return Refused(e.Message);
        }
        catch (Exception e) when (e is InvalidDataException or IOException)
        {
            _log?.Invoke($"plan land failed: {e}");
            return InternalRefused(e);
        }
    }

    /// <summary>Marks a plan torn down in its ledger.</summary>
    /// <param name="request">The teardown request.</param>
    /// <param name="cancellationToken">Cancels the append.</param>
    /// <returns>The torn-down report, or an unanswered refusal.</returns>
    public async Task<EngineResponse> TeardownAsync(
        EngineRequest.PlanTeardown request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var replay = await _store.TeardownAsync(request.PlanId, request.Reason, cancellationToken).ConfigureAwait(false);
            return new EngineResponse.PlanReportAnswered(Report(
                "torn_down", replay, $"plan '{request.PlanId}' is torn down"));
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException)
        {
            return Refused(e.Message);
        }
        catch (Exception e) when (e is InvalidDataException or IOException)
        {
            _log?.Invoke($"plan teardown failed: {e}");
            return InternalRefused(e);
        }
    }

    /// <summary>The report for <paramref name="replay"/> under <paramref name="kind"/>, with effective slice statuses.</summary>
    /// <param name="kind">The report kind.</param>
    /// <param name="replay">The replayed plan.</param>
    /// <param name="message">The one-line summary.</param>
    /// <param name="valid">Whether the report validates clean.</param>
    /// <param name="errors">Validation or rework errors to carry.</param>
    /// <param name="claim">The claim entry for a claimed report.</param>
    /// <returns>The wire report.</returns>
    private static PlanReport Report(
        string kind,
        PlanLedgerStore.PlanReplay replay,
        string message,
        bool valid = true,
        string[]? errors = null,
        PlanReport.ClaimEntry? claim = null)
    {
        var plan = replay.Plan;
        return new PlanReport(
            kind,
            plan.PlanId,
            plan.BaseHeadOid,
            replay.IntegrationOid,
            plan.TreeHash,
            plan.Workers,
            valid,
            [.. plan.Slices.Select(slice =>
            {
                var state = replay.States[slice.SliceId];
                var status = state.Status == "pending" && PlanLedgerStore.DependenciesLanded(replay, slice)
                    ? "ready"
                    : state.Status;
                return new PlanReport.SliceEntry(
                    slice.SliceId,
                    slice.StableKey,
                    slice.Wave,
                    slice.Role,
                    slice.Cost,
                    status,
                    [.. slice.Dependencies],
                    [.. slice.OwnedFiles],
                    [.. slice.CompressedPatterns],
                    [.. slice.Projects],
                    state.SlotName,
                    state.WorktreePath,
                    state.SessionName,
                    state.Pid,
                    [.. state.ReworkErrors],
                    [.. state.ConflictPartners],
                    [.. state.LandedDeps]);
            })],
            [.. plan.CutEdges.Select(edge => new PlanReport.CutEdgeEntry(edge.FromPath, edge.ToPath, edge.Reason))],
            [.. plan.UnownedFiles],
            errors ?? [],
            claim,
            message);
    }

    /// <summary>The brief of a claimed slice from the warm generation, or null when no workspace serves one.</summary>
    /// <param name="slice">The claimed slice.</param>
    /// <param name="cancellationToken">Cancels the brief.</param>
    /// <returns>The brief report, or null.</returns>
    private async Task<BriefReport?> BriefForAsync(PlannedSlice slice, CancellationToken cancellationToken)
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

    /// <summary>The graph nodes of the scoped files: C# extraction and the frontend scan run in parallel and union.</summary>
    /// <param name="generation">The pinned generation.</param>
    /// <param name="scoped">The scoped tracked files, relative.</param>
    /// <param name="cancellationToken">Cancels the extraction.</param>
    /// <returns>The unioned nodes.</returns>
    private async Task<IReadOnlyList<WavePartitioner.FileNode>> PlanNodesAsync(
        Generation generation,
        string[] scoped,
        CancellationToken cancellationToken)
    {
        var relative = scoped.Select(path => WavePartitioner.NormalizePath(path)).ToHashSet(StringComparer.Ordinal);
        var csFiles = scoped
            .Where(path => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            .Select(_root.PathOf)
            .Distinct()
            .OrderBy(path => path.Relative, StringComparer.Ordinal)
            .ToArray();
        var csTask = WavePartitioner.FileNodesAsync(generation.SourceCurrent, csFiles, generation.Graph, cancellationToken);
        var frontendTask = _frontend is null || generation.Graph.FrontendRoots.Count == 0
            ? null
            : FrontendPlanNodesAsync(generation, relative, cancellationToken);
        var nodes = await csTask.ConfigureAwait(false);
        if (frontendTask is not null)
        {
            try
            {
                var frontendNodes = await frontendTask.ConfigureAwait(false);
                var merged = new Dictionary<string, WavePartitioner.FileNode>(StringComparer.Ordinal);
                foreach (var node in nodes.Concat(frontendNodes))
                {
                    var path = WavePartitioner.NormalizePath(node.Path);
                    if (!merged.TryGetValue(path, out var existing))
                    {
                        merged[path] = node with { Path = path };
                        continue;
                    }

                    merged[path] = existing with
                    {
                        Project = existing.Project ?? node.Project,
                        DeclaresContract = existing.DeclaresContract || node.DeclaresContract,
                        References = [.. existing.References.Concat(node.References).Distinct(StringComparer.Ordinal)],
                        Lines = Math.Max(existing.Lines, node.Lines),
                        SyntaxOnlyReferences = [.. existing.SyntaxOnlyReferences.Concat(node.SyntaxOnlyReferences).Distinct(StringComparer.Ordinal)],
                    };
                }

                nodes = [.. merged.Values.OrderBy(node => node.Path, StringComparer.Ordinal)];
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _log?.Invoke($"plan compile frontend scan skipped: {e.Message}");
            }
        }

        return nodes;
    }

    /// <summary>The frontend nodes of the scoped frontend files under the generation's frontend roots.</summary>
    /// <param name="generation">The pinned generation.</param>
    /// <param name="scopedRelative">The scoped tracked files, relative.</param>
    /// <param name="cancellationToken">Cancels the scan.</param>
    /// <returns>The frontend nodes.</returns>
    private async Task<IReadOnlyList<WavePartitioner.FileNode>> FrontendPlanNodesAsync(
        Generation generation,
        HashSet<string> scopedRelative,
        CancellationToken cancellationToken)
    {
        string[] extensions = [".ts", ".tsx", ".mts", ".cts", ".js", ".jsx", ".mjs", ".cjs", ".svelte"];
        var files = new List<RepoPath>();
        foreach (var package in generation.Graph.FrontendRoots)
        {
            var prefix = package.RootDirectory.Relative.TrimEnd('/') + "/";
            foreach (var relative in scopedRelative)
            {
                if (relative.StartsWith(prefix, StringComparison.Ordinal)
                    && extensions.Any(ext => relative.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                    && !relative.Contains("/node_modules/", StringComparison.Ordinal))
                    files.Add(_root.PathOf(relative));
            }
        }

        return await WavePartitioner.FrontendNodesAsync(
            _frontend!, _root, generation.Graph, files, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     Parses authored slice JSON objects: <c>sliceId</c> and <c>ownedFiles</c> required, <c>wave</c>,
    ///     <c>role</c>, and <c>dependencies</c> optional with wave 0 and role <c>backend</c> as defaults.
    /// </summary>
    /// <param name="authoredJson">One JSON object per authored slice.</param>
    /// <param name="error">Why parsing refused, or null.</param>
    /// <returns>The authored slices, or null with <paramref name="error"/>.</returns>
    private static PlanCompiler.AuthoredSlice[]? ParseAuthored(string[] authoredJson, out string? error)
    {
        error = null;
        var slices = new List<PlanCompiler.AuthoredSlice>();
        for (var i = 0; i < authoredJson.Length; i++)
        {
            try
            {
                using var document = JsonDocument.Parse(authoredJson[i]);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    error = $"authored slice {i + 1} is not a JSON object";
                    return null;
                }

                var sliceId = GetString(root, "sliceId") ?? "";
                var wave = root.TryGetProperty("wave", out var waveElement) && waveElement.ValueKind == JsonValueKind.Number
                    ? waveElement.GetInt32()
                    : 0;
                var role = GetString(root, "role") ?? "backend";
                var owned = GetStringArray(root, "ownedFiles");
                if (owned is null)
                {
                    error = $"authored slice {i + 1} needs an ownedFiles array";
                    return null;
                }

                slices.Add(new PlanCompiler.AuthoredSlice(
                    sliceId, wave, role, owned, GetStringArray(root, "dependencies") ?? []));
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
            {
                error = $"authored slice {i + 1} does not read: {e.Message}";
                return null;
            }
        }

        return [.. slices];
    }

    /// <summary>One string property of <paramref name="element"/>, or null.</summary>
    /// <param name="element">The JSON object.</param>
    /// <param name="name">The property name.</param>
    /// <returns>The string value, or null.</returns>
    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>One string array property of <paramref name="element"/>, or null when absent or not strings.</summary>
    /// <param name="element">The JSON object.</param>
    /// <param name="name">The property name.</param>
    /// <returns>The strings, or null.</returns>
    private static string[]? GetStringArray(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array)
            return null;
        var items = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                return null;
            items.Add(item.GetString()!);
        }

        return [.. items];
    }

    /// <summary>The scoped tracked files, refusing a scope that names no tracked file.</summary>
    /// <param name="tracked">Every tracked repository-relative file.</param>
    /// <param name="scopes">The named scopes, or empty for the whole repository.</param>
    /// <param name="error">Why a scope refused, or null.</param>
    /// <returns>The scoped files.</returns>
    private string[] ScopedTracked(string[] tracked, string[] scopes, out string? error)
    {
        error = null;
        if (scopes.Length == 0)
            return tracked;
        var scoped = new HashSet<string>(StringComparer.Ordinal);
        foreach (var scope in scopes)
        {
            var matches = tracked.Where(path => MatchesTracked(_root, path, scope)).ToArray();
            if (matches.Length == 0)
            {
                error = $"scope '{scope}' matches no files in this repository";
                return [];
            }

            scoped.UnionWith(matches);
        }

        return [.. scoped.OrderBy(path => path, StringComparer.Ordinal)];
    }

    /// <summary>True when <paramref name="spec"/> names the tracked file <paramref name="relative"/>.</summary>
    /// <param name="root">The repository root, for rooted specifications.</param>
    /// <param name="relative">The tracked repository-relative path.</param>
    /// <param name="spec">The path specification as named.</param>
    /// <returns>True when the specification covers the file.</returns>
    private static bool MatchesTracked(RepoRoot root, string relative, string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec))
            return false;
        var text = spec.Trim().Replace('\\', '/');
        if (text is "." or "./")
            return true;
        var rooted = text.StartsWith('/') || (text.Length > 1 && char.IsLetter(text[0]) && text[1] == ':');
        if (rooted)
        {
            var wanted = text.TrimEnd('/');
            var full = Path.GetFullPath(Path.Combine(root.Path, relative)).Replace('\\', '/');
            return string.Equals(full, wanted, root.PathComparison)
                   || full.StartsWith(wanted + "/", root.PathComparison);
        }

        return PathPattern.Matches(text.TrimEnd('/'), relative);
    }

    /// <summary>Current HEAD commit OID from <c>git rev-parse HEAD</c>, or empty when git cannot answer.</summary>
    /// <param name="cancellationToken">Cancels git.</param>
    /// <returns>The trimmed HEAD OID, or empty.</returns>
    private async Task<string> HeadOidAsync(CancellationToken cancellationToken)
    {
        var result = await ProcessRunner.RunAsync(
            "git",
            ["--no-optional-locks", "rev-parse", "HEAD"],
            _root.Path,
            cancellationToken).ConfigureAwait(false);
        return result.ExitCode == 0 ? result.Output.Trim() : "";
    }

    /// <summary>Every tracked file from <c>git ls-files</c>, sorted; empty when git cannot answer.</summary>
    /// <param name="cancellationToken">Cancels git.</param>
    /// <returns>The tracked repository-relative paths.</returns>
    private async Task<string[]> TrackedFilesAsync(CancellationToken cancellationToken)
    {
        var result = await ProcessRunner.RunAsync(
            "git",
            ["--no-optional-locks", "-c", "core.quotepath=off", "ls-files", "-z"],
            _root.Path,
            cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
            return [];
        return [.. result.Output.Split('\0')
            .Select(path => WavePartitioner.NormalizePath(path))
            .Where(path => path.Length > 0)
            .OrderBy(path => path, StringComparer.Ordinal)];
    }

    /// <summary>Every live worktree path from <c>git worktree list --porcelain</c>, or null when git cannot answer.</summary>
    /// <param name="cancellationToken">Cancels git.</param>
    /// <returns>The worktree paths, or null.</returns>
    private async Task<IReadOnlyCollection<string>?> LiveWorktreesAsync(CancellationToken cancellationToken)
    {
        try
        {
            var result = await ProcessRunner.RunAsync(
                "git",
                ["--no-optional-locks", "worktree", "list", "--porcelain"],
                _root.Path,
                cancellationToken).ConfigureAwait(false);
            if (result.ExitCode != 0)
                return null;
            var paths = new List<string>();
            foreach (var line in result.Output.Split('\n'))
            {
                if (line.StartsWith("worktree ", StringComparison.Ordinal))
                    paths.Add(line["worktree ".Length..].Trim());
            }

            return paths;
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    /// <summary>The pool worktree path of a slot under the shared state directory.</summary>
    /// <param name="planId">The plan identifier.</param>
    /// <param name="slotName">The slot name.</param>
    /// <returns>The pool worktree path.</returns>
    private string PoolWorktreePath(string planId, string slotName) =>
        Path.Combine(_root.SharedStateDirectory, "pool", planId, slotName);

    /// <summary>The replay of a plan, or null when no plan holds the id or the id is invalid.</summary>
    /// <param name="planId">The plan identifier.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The replay, or null.</returns>
    private async Task<PlanLedgerStore.PlanReplay?> ReplayOrRefuseAsync(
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
    private static string PlanMissingMessage(string planId) =>
        PlanLedgerStore.IsValidPlanId(planId)
            ? $"plan '{planId}' has not been compiled; run fuse plan compile first"
            : $"'{planId}' is not a valid plan id: use 1 to 64 lowercase letters, digits, and hyphens";

    /// <summary>An unanswered refusal carrying <paramref name="message"/> as an invalid path, the plan operations' refusal kind.</summary>
    /// <param name="message">The one-line refusal.</param>
    /// <returns>The unanswered response.</returns>
    private static EngineResponse.Unanswered Refused(string message) =>
        new EngineResponse.Unanswered(ErrorCode.InvalidPath, message);

    /// <summary>An unanswered internal-error response for a store failure, naming the log.</summary>
    /// <param name="error">The failure.</param>
    /// <returns>The unanswered response.</returns>
    private static EngineResponse.Unanswered InternalRefused(Exception error) =>
        new EngineResponse.Unanswered(ErrorCode.Internal, $"internal error: {error.Message} (plan ledger in local state)");

    /// <summary>Releases the plan store.</summary>
    public void Dispose() => _store.Dispose();

}
