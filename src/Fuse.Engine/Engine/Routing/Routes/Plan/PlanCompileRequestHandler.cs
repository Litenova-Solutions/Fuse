using Fuse.Graph;
using Fuse.Identity;
using Fuse.Planning;
using Fuse.Planning.Model;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
using Fuse.Telemetry;
using Fuse.Workspace.Generations;
namespace Fuse.Engine.Routing;

/// <summary>
///     Compiles and persists a plan: syncs and pins the generation, reads the scoped tracked files, filters
///     generated files out of scope unless asked to keep them, compiles by granularity, and writes the
///     immutable plan through the store.
/// </summary>
internal sealed class PlanCompileRequestHandler : IEngineRequestHandler
{
    private readonly PlanRouteContext _context;

    /// <summary>Creates the handler over the shared plan context.</summary>
    /// <param name="context">The shared plan context.</param>
    public PlanCompileRequestHandler(PlanRouteContext context)
    {
        _context = context;
    }

    /// <inheritdoc />
    public bool CanHandle(EngineRequest request) => request is EngineRequest.PlanCompile;

    /// <inheritdoc />
    public async Task<EngineResponse> HandleAsync(EngineRequest request, PhaseTimes phases, CancellationToken cancellationToken) =>
        await CompileAsync((EngineRequest.PlanCompile)request, phases, cancellationToken).ConfigureAwait(false);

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
    internal async Task<EngineResponse> CompileAsync(
        EngineRequest.PlanCompile request,
        PhaseTimes phases,
        CancellationToken cancellationToken)
    {
        try
        {
            if (_context.Workspace is null)
                return PlanRouteContext.Refused($"internal error: plan compile needs the warm workspace (details recorded)");
            if (request.Workers < 1 || request.Workers > PlanLimits.MaxWorkers)
                return PlanRouteContext.Refused($"workers must be between 1 and {PlanLimits.MaxWorkers}, got {request.Workers}");
            if (!string.IsNullOrWhiteSpace(request.PlanId) && !PlanLedgerStore.IsValidPlanId(request.PlanId))
                return PlanRouteContext.Refused($"'{request.PlanId}' is not a valid plan id: use 1 to 64 lowercase letters, digits, and hyphens");
            var granularity = string.IsNullOrWhiteSpace(request.Granularity)
                ? "file"
                : request.Granularity.Trim().ToLowerInvariant();
            if (granularity is not ("file" or "project" or "folder"))
                return PlanRouteContext.Refused($"granularity must be 'file', 'project' or 'folder', got '{request.Granularity}'");

            var syncing = phases.Start();
            PlanCompiler.AuthoredSlice[]? authored = null;
            if (request.AuthoredSliceJson.Length > 0)
            {
                authored = PlanScopeFilter.ParseAuthored(request.AuthoredSliceJson, out var parseError);
                if (parseError is not null)
                    return PlanRouteContext.Refused(parseError);
            }

            var fastGroupCompile = authored is null && granularity is "project" or "folder";
            Generation? generation = null;
            RepoGraph? groupGraph = null;
            string headOid;
            if (fastGroupCompile)
            {
                var pinned = _context.Workspace.PinGeneration();
                groupGraph = pinned.Graph.Projects.Count > 0
                    ? pinned.Graph
                    : await RepoGraph.EvaluateAsync(_context.Root, cancellationToken).ConfigureAwait(false);
                headOid = !string.IsNullOrEmpty(pinned.Head)
                    ? pinned.Head
                    : await _context.Queries.HeadOidAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                generation = await _context.Workspace.SyncAndPinAsync([], cancellationToken).ConfigureAwait(false);
                headOid = generation.Head ?? "";
            }

            phases.Add(Phase.Sync, syncing);
            var selecting = phases.Start();
            var tracked = await _context.Queries.TrackedFilesAsync(cancellationToken).ConfigureAwait(false);
            var scoped = _context.Scopes.ScopedTracked(tracked, request.Scopes, out var scopeError);
            if (scopeError is not null)
                return PlanRouteContext.Refused(scopeError);

            var caseSensitive = !_context.Root.VolumeIsCaseInsensitive;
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
                var nodes = await _context.Nodes.PlanNodesAsync(generation ?? throw new InvalidOperationException("the plan generation was not pinned"), effectiveScoped, cancellationToken).ConfigureAwait(false);
                plan = PlanCompiler.CompileAuthored(
                    nodes, effectiveScoped, authored, headOid, request.Workers,
                    resolvedPlanId, request.AuthoredSpecHash, caseSensitive);
            }
            else if (fastGroupCompile)
            {
                var projects = (groupGraph ?? throw new InvalidOperationException("the plan graph was not evaluated")).Projects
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
                var nodes = await _context.Nodes.PlanNodesAsync(generation ?? throw new InvalidOperationException("the plan generation was not pinned"), effectiveScoped, cancellationToken).ConfigureAwait(false);
                plan = PlanCompiler.Compile(
                    nodes, effectiveScoped, headOid, request.Workers,
                    resolvedPlanId, request.AuthoredSpecHash);
            }

            phases.Add(Phase.Selection, selecting);
            var stored = await _context.Store.WriteNewPlanAsync(plan, cancellationToken).ConfigureAwait(false);
            var replay = await _context.Store.ReplayAsync(stored.PlanId, cancellationToken).ConfigureAwait(false);
            return new EngineResponse.PlanReportAnswered(PlanReportMapper.Build("compiled", replay,
                $"{stored.Slices.Count} slice(s) in {stored.Slices.Select(s => s.Wave).Distinct().Count()} wave(s), {stored.UnownedFiles.Count} unowned file(s)"));
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException)
        {
            return PlanRouteContext.Refused(e.Message);
        }
        catch (Exception e) when (e is InvalidDataException or IOException)
        {
            _context.Log?.Invoke($"plan compile failed: {e}");
            return PlanRouteContext.InternalRefused(e);
        }
    }
}
