using System.Runtime;
using Fuse.Check.Pipeline;
using Fuse.Check.Sessions;
using Fuse.Contracts;
using Fuse.Contracts.Model;
using Fuse.Engine.Background;
using Fuse.Engine.Build;
using Fuse.Engine.Scheduling;
using Fuse.Engine.Server;
using Fuse.Failures;
using Fuse.Identity;
using Fuse.Inspection;
using Fuse.Inspection.Brief;
using Fuse.Judge;
using Fuse.Judge.Model;
using Fuse.Languages;
using Fuse.Navigation;
using Fuse.Paths;
using Fuse.Planning;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
using Fuse.Repo.Git;
using Fuse.Repo.Tracking;
using Fuse.Telemetry;
using Fuse.Workspace.Generations;
using Fuse.Workspace.Indexing;
using Fuse.Workspace.Indexing.Assets;
using Fuse.Workspace.Views;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
namespace Fuse.Engine.Routing;

/// <summary>
///     Watches the engine's state and memory: it answers what the engine holds without changing it, refuses the
///     requests the engine cannot run yet, sheds caches past the memory ceiling, stores the status of each
///     completed sync, and keeps the background load, warm and re-check going after each request.
/// </summary>
internal sealed class InspectionRoute : IDisposable
{
    private readonly RepoWorkspace _workspace;
    private readonly Scheduler _scheduler;
    private readonly RequestLog _requestLog;
    private readonly EngineLog _log;
    private readonly CandidateJudge _judge;
    private readonly MemoryBudget _budget;
    private readonly AnswerStore _answers;
    private readonly Checker _checker;
    private readonly BackgroundCheck _background;
    private readonly Preloader _preloader;
    private readonly BaselineWarmer _warmer;
    private readonly SpeculativeTestWarmer? _speculativeWarmer;
    private readonly SessionEdits? _sessions;
    private readonly SurfaceGuardStore? _guards;
    private readonly IFrontendBackend? _frontend;
    private readonly SymbolEdgeIndex? _edgeIndex;
    private readonly WorkspaceAssetIndex? _assetIndex;

    /// <summary>Builds contract indexes across requests, so its per-generation cache serves graph, impact, brief, and judge asks for one generation.</summary>
    private readonly ContractIndexBuilder _contractBuilder = new();

    /// <summary>Serializes the compacting collection past the ceiling, so at most one runs at a time.</summary>
    private readonly Lock _compactionLock = new();

    /// <summary>Single-flights one shed: concurrent requests past the ceiling wait for the shed in flight instead of shedding twice.</summary>
    private readonly SemaphoreSlim _shedGate = new(1, 1);

    /// <summary>The monotonic tick of the last compacting collection past the ceiling, or 0 when none has run.</summary>
    private long _lastCompactionTickMs;

    /// <summary>Guards the last completed sync's status and the distinct touched paths it counted.</summary>
    private readonly Lock _statusLock = new();
    private readonly HashSet<RepoPath> _touchedPaths = [];
    private int _touchedConfigurationGeneration;

    internal InspectionRoute(RepoWorkspace workspace, Scheduler scheduler, RequestLog requestLog, EngineLog log, CandidateJudge judge, MemoryBudget budget, AnswerStore answers, Checker checker, BackgroundCheck background, Preloader preloader, BaselineWarmer warmer, SessionEdits? sessions = null, SurfaceGuardStore? guards = null, SpeculativeTestWarmer? speculativeWarmer = null, IFrontendBackend? frontend = null, SymbolEdgeIndex? edgeIndex = null, WorkspaceAssetIndex? assetIndex = null)
    {
        _workspace = workspace;
        _scheduler = scheduler;
        _requestLog = requestLog;
        _log = log;
        _judge = judge;
        _budget = budget;
        _answers = answers;
        _checker = checker;
        _background = background;
        _preloader = preloader;
        _warmer = warmer;
        _speculativeWarmer = speculativeWarmer;
        _sessions = sessions;
        _guards = guards;
        _frontend = frontend;
        _edgeIndex = edgeIndex;
        _assetIndex = assetIndex;
    }

    /// <summary>
    ///     Lets the background load, warm and re-check continue after the newest generation, unless the memory
    ///     budget sheds background work at this boundary, which stops the re-check that is running too.
    /// </summary>
    /// <param name="shutdown">The engine's shutdown token, which the background work stops with.</param>
    internal void ScheduleBackground(CancellationToken shutdown)
    {
        if (_budget.Assess().Shed.Contains(MemoryBudget.ShedStep.Background))
        {
            _background.CancelCurrent();
            _warmer.CancelCurrent();
            _speculativeWarmer?.CancelCurrent();
            _log.Write("memory: background load and warm shed at this request boundary");
            return;
        }

        _preloader.Schedule(shutdown);
        _warmer.Schedule(shutdown);
        try
        {
            _background.Schedule(_workspace.PinGeneration().Number, shutdown);
        }
        catch (Exception e) when (e is InvalidOperationException or ObjectDisposedException)
        {
            // The workspace is going away with the router; no generation is left to re-check.
        }
    }

    /// <summary>
    ///     Answers what the tree holds, bypassing the scheduler entirely: it tries the workspace writer for 100 ms
    ///     and, when held, answers from the current generation instead of waiting on it, naming syncing (or the
    ///     scheduler's holder) as the holder; otherwise it syncs and reads the newest generation the sync publishes,
    ///     naming the reader that runs meanwhile when one does. It never waits behind a queued check, and never
    ///     loads a project and never refuses a repository without one. Its status carries the engine's working set,
    ///     its memory ceiling and its GC memory load.
    /// </summary>
    internal async Task<EngineResponse> StatusAsync(EngineRequest request, Task? initialization, CancellationToken cancellationToken)
    {
        var waiting = initialization ?? Task.CompletedTask;
        if (!waiting.IsCompleted)
        {
            try
            {
                await waiting.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (FuseException e)
            {
                return ResponseMapper.Unanswered(e);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _log.Write($"initialization failed: {e}");
                return new EngineResponse.Unanswered(ErrorCode.LoadFailed, $"Fuse could not evaluate the repository's projects: {e.Message}");
            }

        }

        var phases = new PhaseTimes();
        phases.Add(Phase.Gate, 0);
        var gateHolder = _scheduler.CurrentHolder;
        var configurationBefore = _workspace.ConfigurationGeneration;
        var started = Environment.TickCount64;
        try
        {
            if (gateHolder is not null)
                return new EngineResponse.StatusAnswered(CaptureStatus(reloadMs: null) with { GateHolder = gateHolder });

            var syncing = phases.Start();
            // Status answers without waiting on the writer: it tries the writer for 100 ms and, when held, answers
            // from the current generation within 150 ms, naming syncing (or the scheduler's holder) as the holder.
            if (!await _workspace.TrySyncAsync(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false))
            {
                var fallback = CaptureStatus(reloadMs: null) with { GateHolder = _scheduler.CurrentHolder ?? "syncing" };
                return new EngineResponse.StatusAnswered(fallback);
            }

            phases.Add(Phase.Sync, syncing);
            long? reloadMs = _workspace.ConfigurationGeneration != configurationBefore
                ? (long)Math.Round(syncing?.Elapsed.TotalMilliseconds ?? 0)
                : null;
            return new EngineResponse.StatusAnswered(CaptureStatus(reloadMs));
        }
        catch (FuseException e)
        {
            return ResponseMapper.Unanswered(e);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.Write($"{RequestLog.KindOf(request)} failed: {e}");
            return new EngineResponse.Unanswered(ErrorCode.Internal, $"internal error: {e.Message} (details in {_log.FilePath})");
        }
        finally
        {
            _requestLog.Write(request, phases, Environment.TickCount64 - started, gateHolder);
        }
    }

    /// <summary>
    ///     Plans a build of the changed projects: it syncs like a check, then plans from the
    ///     graph and the changed files. It never loads a project.
    /// </summary>
    internal async Task<EngineResponse> PlanChangedBuildAsync(PhaseTimes phases, CancellationToken cancellationToken)
    {
        var syncing = phases.Start();
        var generation = await _workspace.SyncAndPinAsync([], cancellationToken).ConfigureAwait(false);
        phases.Add(Phase.Sync, syncing);
        var projectFiles = (await GitStatus.ChangedPathsAsync(_workspace.Root, cancellationToken).ConfigureAwait(false))
            .Where(path => PathRules.IsProjectFile(path.Absolute))
            .ToList();
        return new EngineResponse.ChangedBuildAnswered(FeatureReports.ToChangedBuildPlan(ChangedBuildPlanner.Plan(generation.Graph, generation.Changed, projectFiles)));
    }

    /// <summary>
    ///     The cross-stack contract index for one generation, built only when the repository holds a frontend package:
    ///     a .NET-only repository has no cross-stack surface to index, and the consumers answer from the graph alone.
    /// </summary>
    /// <param name="generation">The pinned generation whose graph the index answers for.</param>
    /// <param name="cancellationToken">Cancels the build.</param>
    private async Task<(Generation Generation, ContractIndex? Contracts)> ContractsForAsync(Generation generation, CancellationToken cancellationToken)
    {
        if (generation.Graph.FrontendRoots.Count == 0)
            return (generation, null);
        // Semantic ASP.NET endpoint and DTO extraction reads loaded C# projects; on a cold mixed-stack repository
        // load non-test projects first so graph, impact, and brief return complete cross-stack edges on the first ask.
        var unloaded = generation.Graph.Projects
            .Where(project => !project.IsTest && !_workspace.IsLoaded(project))
            .ToList();
        if (unloaded.Count > 0)
            generation = await _workspace.EnsureLoadedAndPinAsync(unloaded, cancellationToken).ConfigureAwait(false);
        var contracts = await _contractBuilder.BuildAsync(_workspace.Root, generation, _frontend, cancellationToken).ConfigureAwait(false);
        return (generation, contracts);
    }

    /// <summary>Answers the project graph, coupling clusters and test ownership from the generation a sync pins.</summary>
    internal async Task<EngineResponse> GraphAsync(PhaseTimes phases, CancellationToken cancellationToken)
    {
        var syncing = phases.Start();
        var generation = await _workspace.SyncAndPinAsync([], cancellationToken).ConfigureAwait(false);
        phases.Add(Phase.Sync, syncing);
        (generation, var contracts) = await ContractsForAsync(generation, cancellationToken).ConfigureAwait(false);
        return new EngineResponse.GraphAnswered(FeatureReports.ToGraphReport(GraphAnalysis.Build(generation, contracts)));
    }

    /// <summary>
    ///     Answers the projects, files and tests the named paths reach. A path that is empty or not a valid path is
    ///     answered with <see cref="Fuse.Failures.ErrorCode.InvalidPath"/>, naming it, before anything is read.
    /// </summary>
    internal async Task<EngineResponse> ImpactAsync(EngineRequest.Impact impact, PhaseTimes phases, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(impact.Symbol))
            return await SymbolImpactAsync(impact.Symbol.Trim(), phases, cancellationToken).ConfigureAwait(false);

        foreach (var spec in impact.Paths)
        {
            if (string.IsNullOrWhiteSpace(spec))
                return new EngineResponse.Unanswered(ErrorCode.InvalidPath, ErrorMessages.EmptyPath);
            try
            {
                _workspace.Root.PathOfNamed(spec);
            }
            catch (Exception e) when (e is ArgumentException or PathTooLongException)
            {
                return new EngineResponse.Unanswered(ErrorCode.InvalidPath, ErrorMessages.InvalidPath(spec));
            }
        }

        var syncing = phases.Start();
        var generation = await _workspace.SyncAndPinAsync([], cancellationToken).ConfigureAwait(false);
        phases.Add(Phase.Sync, syncing);
        var selecting = phases.Start();
        (generation, var contracts) = await ContractsForAsync(generation, cancellationToken).ConfigureAwait(false);
        var report = await ChangeImpact.BuildAsync(_workspace, generation, impact.Paths, cancellationToken, contracts).ConfigureAwait(false);
        var wire = FeatureReports.ToImpactReport(report, generation.Graph, contracts);
        var assetRefs = await CollectCrossAssetReferencesForPathsAsync(generation, report.InputPaths, cancellationToken).ConfigureAwait(false);
        if (assetRefs.Length > 0)
            wire = wire with { AssetReferences = assetRefs };
        phases.Add(Phase.Selection, selecting);
        return new EngineResponse.ImpactAnswered(wire);
    }

    private async Task<EngineResponse> SymbolImpactAsync(string symbolName, PhaseTimes phases, CancellationToken cancellationToken)
    {
        if (_edgeIndex is null)
            return new EngineResponse.Unanswered(ErrorCode.Internal, "fuse: symbol edge index is unavailable");

        var syncing = phases.Start();
        var generation = await _workspace.SyncAndPinAsync([], cancellationToken).ConfigureAwait(false);
        phases.Add(Phase.Sync, syncing);

        var selecting = phases.Start();
        generation = await NavigationRoute.EnsureEdgeIndexReadyAsync(_workspace, _edgeIndex, generation, cancellationToken).ConfigureAwait(false);
        var seedIds = _edgeIndex.FindNodeIds(symbolName);
        if (seedIds.Count == 0)
        {
            var working = ViewSummaryApplicator.UnsummarizeForProjects(
                generation.Current,
                generation.SourceCurrent,
                generation.SourceCurrent.Projects.Select(p => p.Id).ToHashSet());
            var resolved = await SymbolLocator.ResolveAsync(working, _workspace.Root, generation.Graph, new Fuse.Navigation.Model.NavigationTarget.BySymbol(symbolName), cancellationToken).ConfigureAwait(false);
            if (resolved is ResolvedSymbol.Found found)
                seedIds = [SymbolEdgeIndex.CanonicalIdOf(found.Symbol)];
        }

        if (seedIds.Count == 0)
            return new EngineResponse.Unanswered(ErrorCode.SymbolNotFound, $"fuse: no indexed symbol matches '{symbolName}'");

        var radius = SymbolPathFinder.FindBlastRadius(_edgeIndex, seedIds);
        var seedFiles = seedIds
            .Select(_edgeIndex.GetNode)
            .Where(n => n is { FilePath.Length: > 0 })
            .Select(n => n!.FilePath)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToArray();

        var graph = generation.Graph;
        var owningProjects = seedFiles
            .SelectMany(f => graph.OwnersOf(_workspace.Root.PathOf(f)))
            .Select(p => p.Name)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();
        var affectedProjects = radius.Files
            .SelectMany(f => graph.OwnersOf(_workspace.Root.PathOf(f)))
            .Select(p => p.Name)
            .Concat(owningProjects)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();
        var affectedTestProjects = radius.Files
            .SelectMany(f => graph.OwnersOf(_workspace.Root.PathOf(f)))
            .Where(p => p.IsTest)
            .Select(p => p.Name)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        if (affectedTestProjects.Length == 0 && seedFiles.Length > 0)
        {
            var testNodes = seedFiles
                .SelectMany(f => graph.OwnersOf(_workspace.Root.PathOf(f)))
                .SelectMany(p => graph.DependentsOf(p))
                .Where(p => p.IsTest)
                .Select(p => p.Name)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToArray();
            affectedTestProjects = testNodes;
        }

        var symbolLabel = _edgeIndex.GetNode(seedIds[0])?.DisplayName ?? symbolName;
        var affectedSymbols = radius.Symbols.Select(s => s.DisplayName).Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal).ToArray();
        (generation, var contracts) = await ContractsForAsync(generation, cancellationToken).ConfigureAwait(false);
        var assessment = new ImpactAssessment(
            InputPaths: seedFiles,
            OwningProjects: owningProjects,
            AffectedProjects: affectedProjects,
            AffectedFiles: [.. radius.Files],
            AffectedTestProjects: affectedTestProjects,
            BroadReach: false,
            Summary: $"{affectedSymbols.Length} affected symbol(s), {radius.Files.Count} file(s), {affectedProjects.Length} project(s), {affectedTestProjects.Length} test project(s)");
        var report = FeatureReports.ToImpactReport(assessment, generation.Graph, contracts) with
        {
            Symbol = symbolLabel,
            AffectedSymbols = affectedSymbols,
        };
        var symbolIdentifiers = new List<string> { symbolLabel };
        var dot = symbolLabel.LastIndexOf('.');
        if (dot > 0 && dot + 1 < symbolLabel.Length)
            symbolIdentifiers.Add(symbolLabel[(dot + 1)..]);
        var symbolAssetRefs = await CollectCrossAssetReferencesForIdentifiersAsync(generation, symbolIdentifiers, seedFiles, cancellationToken).ConfigureAwait(false);
        if (symbolAssetRefs.Length > 0)
            report = report with { AssetReferences = symbolAssetRefs };
        phases.Add(Phase.Selection, selecting);
        return new EngineResponse.ImpactAnswered(report);
    }

    private async Task<ImpactReport.AssetReferenceEntry[]> CollectCrossAssetReferencesForPathsAsync(
        Generation generation,
        string[] inputPaths,
        CancellationToken cancellationToken)
    {
        if (_assetIndex is null || inputPaths.Length == 0)
            return [];
        var identifiers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sqlScanner = new SqlAssetScanner();
        foreach (var rel in inputPaths)
        {
            var abs = _workspace.Root.PathOf(rel).Absolute;
            if (!File.Exists(abs))
                continue;
            string text;
            try
            {
                text = await File.ReadAllTextAsync(abs, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                continue;
            }

            if (rel.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                var tree = CSharpSyntaxTree.ParseText(text, path: abs, cancellationToken: cancellationToken);
                var root = await tree.GetRootAsync(cancellationToken).ConfigureAwait(false);
                foreach (var typeDecl in root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
                {
                    var name = typeDecl.Identifier.ValueText;
                    if (name.Length >= 3)
                        identifiers.Add(name);
                }
            }
            else if (sqlScanner.CanScan(rel))
            {
                var scanned = sqlScanner.Scan(rel, text);
                foreach (var entry in scanned.Entries)
                {
                    if (entry.Symbol.Length >= 3)
                        identifiers.Add(entry.Symbol);
                }
            }
        }

        if (identifiers.Count == 0)
            return [];
        return await CollectCrossAssetReferencesForIdentifiersAsync(generation, identifiers, inputPaths, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ImpactReport.AssetReferenceEntry[]> CollectCrossAssetReferencesForIdentifiersAsync(
        Generation generation,
        IEnumerable<string> identifiers,
        string[] excludedPaths,
        CancellationToken cancellationToken)
    {
        if (_assetIndex is null)
            return [];
        var cacheKey = generation.Head is { Length: >= 12 } head ? head[..12] : "workspace";
        await _assetIndex.RefreshAsync(cacheKey, cancellationToken).ConfigureAwait(false);
        var excluded = new HashSet<string>(excludedPaths, StringComparer.OrdinalIgnoreCase);
        var refs = _assetIndex.FindReferencingAssets(identifiers, excluded);
        return [.. refs.Select(r => new ImpactReport.AssetReferenceEntry(
            r.Path,
            r.Line,
            WorkspaceAssetIndex.CategoryOf(r.AssetKind),
            r.Target,
            "text-ref"))];
    }

    /// <summary>Answers a slice context brief request from the warm solution without writing disk.</summary>
    internal async Task<EngineResponse> BriefAsync(EngineRequest.ContextBrief brief, PhaseTimes phases, CancellationToken cancellationToken)
    {
        var syncing = phases.Start();
        var generation = await _workspace.SyncAndPinAsync([], cancellationToken).ConfigureAwait(false);
        phases.Add(Phase.Sync, syncing);
        var selecting = phases.Start();
        var guardPatterns = _guards?.ActivePatterns();
        (generation, var contracts) = await ContractsForAsync(generation, cancellationToken).ConfigureAwait(false);
        var result = await ContextBriefBuilder.BuildAsync(_workspace, generation, brief.Spec.Paths, brief.Spec.BudgetBytes, guardPatterns, cancellationToken, contracts).ConfigureAwait(false);
        phases.Add(Phase.Selection, selecting);
        return new EngineResponse.BriefAnswered(FeatureReports.ToBriefReport(result));
    }

    /// <summary>Answers a semantic wave partition request from the warm solution without writing disk.</summary>
    internal async Task<EngineResponse> PartitionAsync(EngineRequest.Partition partition, PhaseTimes phases, CancellationToken cancellationToken)
    {
        var spec = partition.Spec;
        if (spec.Workers is < WavePartitioner.MinWorkers or > WavePartitioner.MaxWorkers)
            return new EngineResponse.Unanswered(ErrorCode.InvalidPath, $"workers must be between {WavePartitioner.MinWorkers} and {WavePartitioner.MaxWorkers}");
        foreach (var path in spec.Paths)
        {
            if (string.IsNullOrWhiteSpace(path))
                return new EngineResponse.Unanswered(ErrorCode.InvalidPath, ErrorMessages.EmptyPath);
        }

        var syncing = phases.Start();
        var generation = await _workspace.SyncAndPinAsync([], cancellationToken).ConfigureAwait(false);
        phases.Add(Phase.Sync, syncing);
        var selecting = phases.Start();
        PartitionPlan plan;
        try
        {
            plan = await WavePartitioner.BuildAsync(generation, spec.Paths, spec.Workers, cancellationToken, _frontend).ConfigureAwait(false);
        }
        catch (ArgumentException e)
        {
            return new EngineResponse.Unanswered(ErrorCode.InvalidPath, e.Message);
        }

        phases.Add(Phase.Selection, selecting);
        return new EngineResponse.PartitionAnswered(FeatureReports.ToPartitionReport(plan));
    }

    /// <summary>
    ///     Answers a judge request: the verdicts of its candidate patches, ranked. In combine mode the judge
    ///     also isolates the candidates behind introduced errors when <see cref="JudgeRequest.Bisect"/> asks,
    ///     and a <see cref="JudgeRequest.RunTests"/> request shadow-tests the combined fork inside the engine
    ///     before the answer goes back, so the client reports the test summary without touching the tree.
    /// </summary>
    internal async Task<EngineResponse> JudgeAsync(EngineRequest.Judge judge, CancellationToken cancellationToken)
    {
        var candidates = judge.Spec.Candidates.Select(candidate => new JudgeCandidate(candidate.Name, candidate.Diff)).ToList();
        var budget = new JudgeBudget(JudgeLimits.MaxCandidates, JudgeLimits.MaxDiffBytes, JudgeLimits.MaxTotalDiffBytes);
        var mode = judge.Spec.Mode == JudgeRequest.JudgeMode.Combine ? JudgeMode.Combine : JudgeMode.Race;
        // Only an asked-for bisect runs one; a test run on a clean combine must not force a bisect, and the
        // judge still bisects on its own when combining introduces errors over at least two candidates.
        (_, var contracts) = await ContractsForAsync(_workspace.PinGeneration(), cancellationToken).ConfigureAwait(false);
        var verdict = await _judge.RunAsync(
            candidates,
            mode,
            budget,
            judge.Spec.Bisect,
            worktreeRoots: [.. judge.Spec.Candidates.Select(candidate => candidate.WorktreeRoot)],
            cancellationToken,
            contracts).ConfigureAwait(false);

        JudgeShadowTester.Outcome? outcome = null;
        if (judge.Spec.RunTests)
        {
            // Shadow-test against the generation the verdict was judged with, not a fresh pin. When a bisect
            // split off a proper green subset, its fork is the fork the tests run over: it compiled cleanly
            // in the bisect, so it stands in as the clean combined fork for the shadow run.
            var extras = _judge.JudgedExtrasOf(verdict);
            var generation = extras.Generation ?? _workspace.PinGeneration();
            var shadowVerdict = extras.GreenSubsetSolution is { } greenFork
                ? verdict with
                {
                    Clean = true,
                    CombinedSolution = greenFork,
                    CombinedTouched = extras.GreenSubsetTouched ?? verdict.GreenSubsetTouched ?? verdict.CombinedTouched,
                }
                : verdict;
            outcome = await new JudgeShadowTester(_workspace)
                .RunAsync(shadowVerdict, generation, cancellationToken).ConfigureAwait(false);
            _log.Write($"judge: shadow tests: {outcome.TestOutput.Split('\n')[0]}");
        }

        return new EngineResponse.JudgeAnswered(FeatureReports.ToJudgeReport(verdict, outcome));
    }

    /// <summary>
    ///     Sheds the transient caches and compacts the heap, answering how many bytes of working set that reclaimed
    ///     and what it is after. It holds no reader: shedding is the answer to memory pressure, never another waiter
    ///     for it. The router sheds every worktree below this one first, and schedules the background work after.
    /// </summary>
    internal async Task<EngineResponse> YieldMemoryAsync(EngineRequest request, IReadOnlyList<RequestRouter> worktrees, CancellationToken cancellationToken)
    {
        var phases = new PhaseTimes();
        phases.Add(Phase.Gate, 0);
        var started = Environment.TickCount64;
        try
        {
            var before = Environment.WorkingSet;
            await YieldCachesAsync(worktrees, cancellationToken).ConfigureAwait(false);
            _workspace.YieldMemory();
            var after = Environment.WorkingSet;
            return new EngineResponse.MemoryYielded(Math.Max(0, before - after), after);
        }
        finally
        {
            _requestLog.Write(request, phases, Environment.TickCount64 - started, _scheduler.CurrentHolder);
        }
    }

    /// <summary>
    ///     Stores the status of the sync that just completed, counted the way the code counts each threshold: changed
    ///     sources a project owns, and distinct touched paths against the limit past which projects re-evaluate. The
    ///     distinct count is the router's count of the paths each completed sync held; the views hold the same paths.
    /// </summary>
    /// <param name="reloadMs">How long that sync's reload took, or null when it patched without reloading.</param>
    internal EngineStatus CaptureStatus(long? reloadMs)
    {
        var generation = _workspace.PinGeneration();
        var changed = generation.Changed;
        lock (_statusLock)
        {
            var totalCsFiles = TotalSourceCount(generation);
            var reloadAt = PlanLimits.ReloadAt(_budget.CeilingBytes, totalCsFiles);
            var keptAt = PlanLimits.KeptAnswerAt(_budget.CeilingBytes, totalCsFiles);
            var wholeAt = PlanLimits.WholeProjectAt(_budget.CeilingBytes, totalCsFiles);
            var touchedLimit = PlanLimits.TouchedLimit(_budget.CeilingBytes, totalCsFiles);
            _workspace.Tracker.UpdatePatchedLimit(reloadAt);
            _workspace.PrimaryOverlay.Sync.UpdateMaxChurn(touchedLimit);
            _checker.UpdateLimits(_budget.CeilingBytes, totalCsFiles);
            if (generation.ConfigurationGeneration != _touchedConfigurationGeneration)
            {
                // The touched set resets only when it passed its limit and the next sync re-evaluated; a reload that
                // did not pass it keeps the paths it already held.
                if (_touchedPaths.Count > touchedLimit)
                    _touchedPaths.Clear();
                _touchedConfigurationGeneration = generation.ConfigurationGeneration;
            }

            _touchedPaths.UnionWith(changed);
            var status = new EngineStatus(
                Environment.ProcessId,
                Environment.WorkingSet,
                changed.Count,
                generation.Head,
                TreeStamp.Of(CheckRoute.ChangedPairs(changed)),
                LiveSessions())
            {
                ChangedSourcesInReach = changed.Count(path => generation.Graph.OwnersOf(path).Count > 0),
                GateHolder = _scheduler.CurrentHolder,
                MemoryCeilingBytes = _budget.CeilingBytes,
                MemoryLoadBytes = _budget.Assess().MemoryLoadBytes,
                TouchedCount = _touchedPaths.Count,
                ReloadMs = reloadMs,
                Limits = new EngineLimits(reloadAt, keptAt, wholeAt, touchedLimit),
                ProjectsEvaluated = generation.Graph.Projects.Count,
                ProjectsLoaded = generation.Graph.Projects.Count(p => _workspace.IsLoaded(p)),
            };
            return status;
        }
    }

    /// <summary>Counts C# source files known to the graph or loaded workspace projects for tree-size scaling.</summary>
    internal static int TotalSourceCount(Generation generation)
    {
        var loadedCount = 0;
        foreach (var project in generation.Current.Projects)
            loadedCount += project.Documents.Count();
        var graphCount = 0;
        foreach (var node in generation.Graph.Projects)
            graphCount += node.Sources.Count;
        return Math.Max(loadedCount, graphCount);
    }

    /// <summary>
    ///     The live session registrations, named without the stored prefix, after pruning those that have ended.
    ///     Empty when this route was built without the sessions, as a test builds it.
    /// </summary>
    private ReportedSession[] LiveSessions()
    {
        if (_sessions is null)
            return [];
        return [.. _sessions.LiveRegistrations()
            .Select(r => new ReportedSession(SessionId.DisplayNameOf(r.Session), [.. r.Patterns], r.Pid, r.Expires))];
    }

    /// <summary>Stores the status after a sync, naming its reload when the configuration generation moved during it.</summary>
    internal void RememberStatus(int configurationBefore, PhaseTimes phases)
    {
        long? reloadMs = null;
        if (_workspace.ConfigurationGeneration != configurationBefore)
        {
            var sync = phases.All.FirstOrDefault(phase => phase.Phase == Phase.Sync);
            reloadMs = sync.Phase is null ? 0 : (long)Math.Round(sync.Ms);
        }

        CaptureStatus(reloadMs);
        _scheduler.PublishGeneration(_workspace.PinGeneration().Number);
    }

    /// <summary>
    ///     Answers the refusal while the workspace is still loading or holds no project, or null when the request may run.
    /// </summary>
    /// <param name="request">The request to refuse while the engine is not ready.</param>
    /// <param name="initialization">The router's initialization, or null when it never started one.</param>
    /// <param name="cancellationToken">The token that stops waiting for initialization.</param>
    internal async Task<EngineResponse?> RefusalBeforeReadyAsync(EngineRequest request, Task? initialization, CancellationToken cancellationToken)
    {
        var waiting = initialization ?? Task.CompletedTask;
        if (!waiting.IsCompleted && request is EngineRequest.CheckChanges { WaitForLoad: false } or EngineRequest.CheckFiles { WaitForLoad: false } or EngineRequest.CheckPaths { WaitForLoad: false })
            return new EngineResponse.Unanswered(ErrorCode.Loading, "Fuse is still loading this repository; the next check will include these changes");
        try
        {
            await waiting.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (FuseException e)
        {
            return ResponseMapper.Unanswered(e);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.Write($"initialization failed: {e}");
            return new EngineResponse.Unanswered(ErrorCode.LoadFailed, $"Fuse could not evaluate the repository's projects: {e.Message}");
        }

        if (_workspace.Graph.Projects.Count == 0 && _workspace.Graph.FrontendRoots.Count == 0)
            return new EngineResponse.Unanswered(ErrorCode.NoProjects, _workspace.Graph.Failures.Count > 0
                ? $"no C# project could be evaluated: {_workspace.Graph.Failures[0]}"
                : ErrorMessages.NoProjects);

        return null;
    }

    /// <summary>
    ///     Sheds what the memory budget sheds at this pressure, in its order, and answers Busy past the ceiling with
    ///     the lane's queue position and estimate; null when the request may run. Concurrent calls shed once: the
    ///     others wait for that shed and then assess again.
    /// </summary>
    /// <param name="lane">The scheduler lane the request waits in.</param>
    /// <param name="shutdown">The engine's shutdown token, which stops the background shed of session views.</param>
    internal async Task<EngineResponse?> ShedAsync(SchedulerLane lane, CancellationToken shutdown)
    {
        await _shedGate.WaitAsync(shutdown).ConfigureAwait(false);
        try
        {
            return await ShedCoreAsync(lane, shutdown).ConfigureAwait(false);
        }
        finally
        {
            _shedGate.Release();
        }
    }

    private async Task<EngineResponse?> ShedCoreAsync(SchedulerLane lane, CancellationToken shutdown)
    {
        var budget = _budget.Assess();
        if (budget.Shed.Count > 0)
            _log.Write($"memory: working set {budget.WorkingSetBytes / (1024 * 1024)} MB of {budget.CeilingBytes / (1024 * 1024)} MB, shedding {string.Join(", ", budget.Shed)}");
        if (budget.Shed.Contains(MemoryBudget.ShedStep.KeptAnswersAndCaches))
        {
            _answers.Clear();
            _checker.ClearKeptAnswers();
            SyntaxOutliner.ClearCache();
            _edgeIndex?.ReleaseIdle();
            _assetIndex?.ReleaseIdle();
        }

        if (budget.Shed.Contains(MemoryBudget.ShedStep.SessionViews))
            await _workspace.ClearSessionViewsAsync(shutdown).ConfigureAwait(false);
        if (budget.Shed.Contains(MemoryBudget.ShedStep.FrontendWorkers) && _frontend is not null)
            await _frontend.ShedAsync(shutdown).ConfigureAwait(false);
        if (budget.Shed.Contains(MemoryBudget.ShedStep.HeadCompilations))
            await _workspace.ClearHeadCompilationsAsync(shutdown).ConfigureAwait(false);
        if (budget.Shed.Contains(MemoryBudget.ShedStep.IdleConeProjects))
            await _workspace.ClearIdleConeProjectsAsync(shutdown).ConfigureAwait(false);
        if (budget.IsPastCeiling)
        {
            CompactOnceIfDue();
            budget = _budget.Assess();
            if (budget.IsPastCeiling)
            {
                var (position, estimate) = _scheduler.EstimateFor(lane);
                return new EngineResponse.Busy(Math.Max(1, position), Math.Max(estimate, 1000));
            }
        }

        return null;
    }

    /// <summary>
    ///     Runs one bounded compacting collection when at least 5 seconds have passed since the last one, so the
    ///     objects freed by the shed above return to the operating system instead of holding the working set past
    ///     the ceiling on every request.
    /// </summary>
    private void CompactOnceIfDue()
    {
        lock (_compactionLock)
        {
            if (!ClaimCompaction(ref _lastCompactionTickMs, Environment.TickCount64))
                return;
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            _log.Write("memory: compacted the heap past the ceiling");
        }
    }

    /// <summary>
    ///     Claims a compacting collection at <paramref name="nowTickMs"/> when none has run or at least 5 seconds
    ///     have passed since <paramref name="lastCompactionTickMs"/>, recording <paramref name="nowTickMs"/> as the
    ///     last compaction tick when claimed.
    /// </summary>
    /// <param name="lastCompactionTickMs">The monotonic tick of the last compacting collection, or 0 when none has run.</param>
    /// <param name="nowTickMs">The current monotonic tick in milliseconds.</param>
    internal static bool ClaimCompaction(ref long lastCompactionTickMs, long nowTickMs)
    {
        if (lastCompactionTickMs != 0 && nowTickMs - lastCompactionTickMs < 5000)
            return false;
        lastCompactionTickMs = nowTickMs;
        return true;
    }

    public void Dispose() => _shedGate.Dispose();

    /// <summary>Sheds this workspace's caches and every worktree's below it, without collecting: the yield collects once after this returns.</summary>
    private async Task YieldCachesAsync(IReadOnlyList<RequestRouter> worktrees, CancellationToken cancellationToken)
    {
        foreach (var child in worktrees)
            await child.Inspection.YieldCachesAsync(child.WorktreeSnapshot(), cancellationToken).ConfigureAwait(false);
        SyntaxOutliner.ClearCache();
        _edgeIndex?.ReleaseIdle();
        _assetIndex?.ReleaseIdle();
        await _workspace.ClearSessionViewsAsync(cancellationToken).ConfigureAwait(false);
        await _workspace.ClearHeadCompilationsAsync(cancellationToken).ConfigureAwait(false);
        await _workspace.ClearIdleConeProjectsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var overlay in _workspace.Worktrees)
            overlay.TrimTransientCaches(clearSessionViews: true, dropCompiledBaseline: true);
    }
}
