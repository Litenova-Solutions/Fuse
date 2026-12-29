using System.Runtime;
using Fuse.Failures;
using Fuse.Graph;
using Fuse.Paths;
using Fuse.Repo.Tracking;
using Fuse.Workspace.Blueprints;
using Fuse.Workspace.Views;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
namespace Fuse.Workspace.Generations;

/// <summary>
///     Shared hypervisor workspace for one git repository (<see cref="RepoRoot.GitCommonDirectory"/>). Holds one
///     shared immutable HEAD base layer (<see cref="BlueprintResourceCache"/>, <see cref="SummaryCache"/>,
///     and stored HEAD baselines) and one <see cref="WorktreeOverlay"/> per registered worktree so multiple git
///     worktrees share one process and keep only per-worktree deltas in memory. Overlay registration is
///     <see cref="WorktreeOverlayRegistry"/>'s, writer-round gating and sync coalescing are
///     <see cref="WorkspaceSyncCoordinator"/>'s, and the live-instance set workers release idle memory through is
///     <see cref="LiveWorkspaceRegistry"/>'s; this type delegates to the primary overlay under those collaborators.
/// </summary>
internal sealed class RepoWorkspace : IDisposable
{
    private static readonly LiveWorkspaceRegistry LiveWorkspaces = new();

    private readonly Action<string> _log;
    private readonly WorktreeOverlayRegistry _registry;
    private readonly WorkspaceSyncCoordinator _syncCoordinator;

    /// <summary>Cancelled when the workspace is disposed, which stops a shared sync no waiter can cancel on its own.</summary>
    private readonly CancellationTokenSource _lifetime = new();

    public RepoWorkspace(RepoRoot root, Action<string> log, BlueprintResourceCache? sharedResources = null)
    {
        Root = root;
        _log = log;
        PrimaryOverlay = new WorktreeOverlay(root, log, sharedResources);
        _registry = new WorktreeOverlayRegistry(root, PrimaryOverlay, log);
        _syncCoordinator = new WorkspaceSyncCoordinator(PrimaryOverlay, _lifetime.Token);
        LiveWorkspaces.Register(this);
    }

    /// <summary>The primary worktree overlay opened when this workspace was created.</summary>
    public WorktreeOverlay PrimaryOverlay { get; }

    /// <summary>Shared immutable metadata references, analyzers, and HEAD texts shared across every worktree overlay.</summary>
    public BlueprintResourceCache ResourceCache => PrimaryOverlay.ResourceCache;

    /// <summary>Snapshot of all worktree overlays registered on this hypervisor, primary first.</summary>
    public IReadOnlyCollection<WorktreeOverlay> Worktrees => _registry.Worktrees;

    public ChangeTracker Tracker => PrimaryOverlay.Tracker;

    public RepoGraph Graph => PrimaryOverlay.Graph;

    /// <summary>The loaded projects as they are on disk.</summary>
    public Solution Current => PrimaryOverlay.Current;

    /// <summary>The loaded projects with every changed file at its HEAD content.</summary>
    public Solution Baseline => PrimaryOverlay.Baseline;

    /// <inheritdoc cref="SolutionViews.BaselineGeneration"/>
    public int BaselineGeneration => PrimaryOverlay.BaselineGeneration;

    /// <inheritdoc cref="ProjectLoader.ConfigurationGeneration"/>
    public int ConfigurationGeneration => PrimaryOverlay.ConfigurationGeneration;

    /// <summary>The summaries the views supply references to projects outside the change cone from.</summary>
    public SummaryCache Summaries => PrimaryOverlay.Summaries;

    /// <summary>How many session views the views keep now; none in a single-agent engine, so its syncs maintain none.</summary>
    public int SessionViewCount => PrimaryOverlay.SessionViewCount;

    /// <inheritdoc cref="SolutionViews.EmitSummaryAsync"/>
    /// <remarks>It takes no writer lock and changes neither view, so the background warm runs it after a request, never inside one.</remarks>
    public Task<bool> EmitSummaryAsync(ProjectNode node, CancellationToken cancellationToken) =>
        PrimaryOverlay.EmitSummaryAsync(node, cancellationToken);

    /// <inheritdoc cref="SolutionViews.UseSummaries"/>
    public bool UseSummaries
    {
        get => PrimaryOverlay.UseSummaries;
        set => PrimaryOverlay.UseSummaries = value;
    }

    public RepoRoot Root { get; }

    public void Log(string message) => _log(message);

    /// <summary>
    ///     Registers or retrieves the <see cref="WorktreeOverlay"/> for <paramref name="worktreeRoot"/>, sharing this
    ///     hypervisor's immutable HEAD resources. Rejects roots from a different repository.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="worktreeRoot"/> belongs to a different repository pipe.</exception>
    public Task<WorktreeOverlay> RegisterWorktreeAsync(RepoRoot worktreeRoot, CancellationToken cancellationToken) =>
        _registry.RegisterWorktreeAsync(worktreeRoot, cancellationToken);

    /// <summary>Returns the registered <see cref="WorktreeOverlay"/> for <paramref name="worktreeRoot"/>, or null when unregistered.</summary>
    public WorktreeOverlay? GetWorktree(RepoRoot worktreeRoot) => _registry.GetWorktree(worktreeRoot);

    /// <summary>Attempts to retrieve the registered overlay for <paramref name="worktreeRoot"/>.</summary>
    public bool TryGetWorktree(RepoRoot worktreeRoot, out WorktreeOverlay? overlay) =>
        _registry.TryGetWorktree(worktreeRoot, out overlay);

    /// <summary>Unregisters and disposes a secondary worktree overlay when its session ends or worktree is deleted.</summary>
    /// <returns>True when a secondary overlay was removed; false for the primary overlay or unknown roots.</returns>
    public bool UnregisterWorktree(RepoRoot worktreeRoot) => _registry.UnregisterWorktree(worktreeRoot);

    /// <summary>
    ///     The newest published generation. A check pins it when it starts work and holds it to the end, so the
    ///     views, graph and changed set it reads belong at one instant.
    /// </summary>
    public Generation PinGeneration() => PrimaryOverlay.PinGeneration();

    /// <summary>How many pathless sync rounds ran, for a test that sends concurrent pathless syncs.</summary>
    internal long PathlessSyncRounds => _syncCoordinator.PathlessSyncRounds;

    /// <summary>How many known-path sync rounds ran, for a test that sends concurrent known-path syncs.</summary>
    internal long KnownSyncRounds => _syncCoordinator.KnownSyncRounds;

    /// <summary>
    ///     Holds the writer gate until the returned value is disposed, for a test that answers status while the
    ///     writer is held. The overlay writer itself stays free; every writer round takes this gate first, so holding
    ///     it holds every writer round the same way.
    /// </summary>
    internal Task<IDisposable> HoldWriterForTestAsync(CancellationToken cancellationToken) =>
        _syncCoordinator.HoldWriterForTestAsync(cancellationToken);

    /// <summary>Evaluates the project graph and starts tracking changes. Compiles nothing.</summary>
    public Task InitializeAsync(CancellationToken cancellationToken) =>
        _syncCoordinator.RunUnderWriterGateAsync(token => PrimaryOverlay.InitializeAsync(token), cancellationToken);

    /// <inheritdoc cref="WorkspaceSync.SyncAsync"/>
    public Task SyncAsync(IEnumerable<RepoPath> knownPaths, CancellationToken cancellationToken) =>
        _syncCoordinator.RunUnderWriterGateAsync(token => PrimaryOverlay.SyncAsync(knownPaths, token), cancellationToken);

    /// <summary>Syncs the workspace under the writer lock and pins the generation that sync published.</summary>
    /// <param name="knownPaths">Files just written by the agent, checked even before their watcher event arrives.</param>
    /// <param name="cancellationToken">Cancels re-evaluation.</param>
    /// <param name="confirmWithDisk">True to confirm the changed set against disk when the watcher reported nothing, for a check of every change.</param>
    /// <remarks>
    ///     A pathless sync (no known paths) coalesces with the pathless sync that runs now: a caller that arrives
    ///     while one runs waits for that sync, or for one queued next sync, instead of running its own. A sync with
    ///     known paths coalesces by confirmation kind the same way: while one such sync runs, a caller adds its
    ///     paths to the one queued sync and waits for that sync, so the queued round confirms every accumulated
    ///     file on disk.
    /// </remarks>
    public Task<Generation> SyncAndPinAsync(IEnumerable<RepoPath> knownPaths, CancellationToken cancellationToken, bool confirmWithDisk = false) =>
        _syncCoordinator.SyncAndPinAsync(knownPaths, cancellationToken, confirmWithDisk);

    /// <summary>
    ///     Syncs under the writer gate when it is free within <paramref name="timeout"/>, for a status answer that
    ///     must not wait behind a sync. False when the writer is held; the caller then answers from the current
    ///     generation instead.
    /// </summary>
    internal Task<bool> TrySyncAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        _syncCoordinator.TrySyncAsync(timeout, cancellationToken);

    /// <summary>Loads <paramref name="projects"/> and everything they reference, and makes them part of both views.</summary>
    /// <exception cref="FuseException">A project has not been restored or failed to load.</exception>
    public Task EnsureLoadedAsync(IEnumerable<ProjectNode> projects, CancellationToken cancellationToken) =>
        _syncCoordinator.RunUnderWriterGateAsync(token => PrimaryOverlay.EnsureLoadedAsync(projects, token), cancellationToken);

    /// <summary>Loads <paramref name="projects"/> under the writer lock and pins the generation that load published.</summary>
    /// <exception cref="FuseException">A project has not been restored or failed to load.</exception>
    public Task<Generation> EnsureLoadedAndPinAsync(IEnumerable<ProjectNode> projects, CancellationToken cancellationToken) =>
        _syncCoordinator.RunUnderWriterGateAsync(token => PrimaryOverlay.EnsureLoadedAndPinAsync(projects, token), cancellationToken);

    /// <summary>Applies each of <paramref name="paths"/> to both views again: its disk content to <see cref="Current"/> and its HEAD content to <see cref="Baseline"/>.</summary>
    /// <param name="paths">The files to apply; each is also touched.</param>
    /// <param name="cancellationToken">Cancels reading file contents.</param>
    public Task PatchViewsAsync(IReadOnlyCollection<RepoPath> paths, CancellationToken cancellationToken) =>
        _syncCoordinator.RunUnderWriterGateAsync(token => PrimaryOverlay.PatchViewsAsync(paths, token), cancellationToken);

    /// <summary>Applies each of <paramref name="paths"/> under the writer lock and pins the generation it published.</summary>
    /// <param name="paths">The files to apply; each is also touched.</param>
    /// <param name="cancellationToken">Cancels reading file contents.</param>
    public Task<Generation> PatchAndPinAsync(IReadOnlyCollection<RepoPath> paths, CancellationToken cancellationToken) =>
        _syncCoordinator.RunUnderWriterGateAsync(token => PrimaryOverlay.PatchAndPinAsync(paths, token), cancellationToken);

    /// <summary>Derives both views from the loader's solution again, re-applying every touched and every changed file.</summary>
    /// <param name="cancellationToken">Cancels reading file contents.</param>
    public Task RebuildViewsAsync(CancellationToken cancellationToken) =>
        _syncCoordinator.RunUnderWriterGateAsync(token => PrimaryOverlay.RebuildViewsAsync(token), cancellationToken);

    /// <summary>Derives both views again under the writer lock and pins the generation it published, for a reader whose pinned generation lacks a reached project.</summary>
    /// <param name="cancellationToken">Cancels reading file contents.</param>
    public Task<Generation> RebuildAndPinAsync(CancellationToken cancellationToken) =>
        _syncCoordinator.RunUnderWriterGateAsync(token => PrimaryOverlay.RebuildAndPinAsync(token), cancellationToken);

    /// <summary>
    ///     Loads <paramref name="project"/> into the loader without touching <see cref="Current"/> or
    ///     <see cref="Baseline"/>, so it can run while requests are served; the next writer round folds it into both
    ///     views.
    /// </summary>
    /// <exception cref="FuseException">The project has not been restored or failed to load.</exception>
    public Task PreloadAsync(ProjectNode project, CancellationToken cancellationToken) =>
        PrimaryOverlay.PreloadAsync(project, cancellationToken);

    /// <summary>
    ///     Loads <paramref name="projects"/> into the loader (see <see cref="PreloadAsync(ProjectNode, CancellationToken)"/>),
    ///     in one batch under one hold of the load lock.
    /// </summary>
    /// <exception cref="FuseException">A project has not been restored or failed to load.</exception>
    public Task PreloadAsync(IReadOnlyCollection<ProjectNode> projects, CancellationToken cancellationToken) =>
        PrimaryOverlay.PreloadAsync(projects, cancellationToken);

    /// <summary>
    ///     Extracts the blueprints covering <paramref name="projects"/> and their closures into the shared cache,
    ///     without opening anything, so a later load opens from the cache without extracting again.
    /// </summary>
    /// <exception cref="FuseException">A project has not been restored and no worktree blueprint covers it.</exception>
    public Task EnsureExtractedAsync(IEnumerable<ProjectNode> projects, CancellationToken cancellationToken) =>
        PrimaryOverlay.EnsureExtractedAsync(projects, cancellationToken);

    public bool IsLoaded(ProjectNode node) => PrimaryOverlay.IsLoaded(node);

    /// <summary>Why <paramref name="node"/> did not load, or null when no load of it has failed.</summary>
    public string? LoadFailureOf(ProjectNode node) => PrimaryOverlay.LoadFailureOf(node);

    /// <summary>The loaded Roslyn projects (one per target framework) built from <paramref name="node"/>.</summary>
    /// <remarks>
    ///     A Roslyn project keeps the path MSBuild evaluated, which is the node's own spelling, so the paths are compared
    ///     as spelled; this runs once per project of the solution for each reached project, on every check.
    /// </remarks>
    public static IEnumerable<Project> ProjectsFor(Solution solution, ProjectNode node) =>
        solution.Projects.Where(p => node.Path.Matches(p.FilePath));

    /// <summary>Sheds the session views under the writer lock across every registered overlay.</summary>
    /// <param name="cancellationToken">Cancels waiting for the writer lock.</param>
    public Task ClearSessionViewsAsync(CancellationToken cancellationToken) =>
        _syncCoordinator.RunUnderWriterGateAsync(async token =>
        {
            foreach (var overlay in Worktrees)
                await overlay.ClearSessionViewsAsync(token).ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>Sheds the HEAD compilations under the writer lock across every registered overlay.</summary>
    /// <param name="cancellationToken">Cancels waiting for the writer lock.</param>
    public Task ClearHeadCompilationsAsync(CancellationToken cancellationToken) =>
        _syncCoordinator.RunUnderWriterGateAsync(async token =>
        {
            foreach (var overlay in Worktrees)
                await overlay.ClearHeadCompilationsAsync(token).ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>Sheds idle cone projects under the writer lock across every registered overlay.</summary>
    /// <param name="cancellationToken">Cancels waiting for the writer lock.</param>
    public Task ClearIdleConeProjectsAsync(CancellationToken cancellationToken) =>
        _syncCoordinator.RunUnderWriterGateAsync(async token =>
        {
            foreach (var overlay in Worktrees)
                await overlay.ClearIdleConeProjectsAsync(token).ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>
    ///     Builds a transient HEAD compilation view for <paramref name="projects"/> and their dependencies directly from
    ///     git HEAD blobs so BaselineStore misses release 100% of baseline Roslyn compilations on disposal.
    /// </summary>
    public Task<TransientBaseline> BuildTransientBaselineAsync(IReadOnlyCollection<ProjectNode> projects, CancellationToken cancellationToken) =>
        PrimaryOverlay.BuildTransientBaselineAsync(projects, cancellationToken);

    /// <summary>
    ///     Drops transient caches across every worktree overlay, requests large-object-heap compaction, and runs
    ///     blocking compacting Gen2 garbage collection to immediately return unused managed heap back to the OS.
    /// </summary>
    public void YieldMemory(bool clearSessionViews = true, bool dropCompiledBaseline = true)
    {
        foreach (var overlay in Worktrees)
            overlay.TrimTransientCaches(clearSessionViews, dropCompiledBaseline);

        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    /// <summary>
    ///     Sheds optional resident views across all worktrees under their writer locks and then runs
    ///     <see cref="YieldMemory"/> to compact heaps back to the OS (for <c>fuse slim</c> and pressure relief).
    /// </summary>
    public async Task YieldMemoryAsync(bool shedHeadCompilations = true, bool shedIdleConeProjects = true, CancellationToken cancellationToken = default)
    {
        await _syncCoordinator.RunUnderWriterGateAsync(async token =>
        {
            foreach (var overlay in Worktrees)
            {
                await overlay.ClearSessionViewsAsync(token).ConfigureAwait(false);
                if (shedHeadCompilations)
                    await overlay.ClearHeadCompilationsAsync(token).ConfigureAwait(false);
                if (shedIdleConeProjects)
                    await overlay.ClearIdleConeProjectsAsync(token).ConfigureAwait(false);
            }
        }, cancellationToken).ConfigureAwait(false);
        YieldMemory(clearSessionViews: true, dropCompiledBaseline: true);
    }

    /// <summary>
    ///     Drops the cheaply rebuilt caches of every overlay of this workspace, the shared HEAD texts and the
    ///     metadata references no live project holds, so an idle engine returns that memory; the views and their
    ///     compilations stay warm for the next request.
    /// </summary>
    public void ReleaseIdle()
    {
        foreach (var overlay in Worktrees)
            overlay.ReleaseIdle();
    }

    /// <summary>Releases every live workspace's cheaply rebuilt caches, so an idle engine returns that memory.</summary>
    public static void ReleaseIdleAll() => LiveWorkspaces.ReleaseIdleAll();

    /// <inheritdoc cref="SolutionViews.HeadText"/>
    public SourceText? HeadText(RepoPath path) => PrimaryOverlay.HeadText(path);

    /// <inheritdoc cref="SolutionViews.CurrentWithHeadContentAsync(IEnumerable{RepoPath}, CancellationToken)"/>
    public Task<Solution> CurrentWithHeadContentAsync(IEnumerable<RepoPath> paths, CancellationToken cancellationToken) =>
        PrimaryOverlay.CurrentWithHeadContentAsync(paths, cancellationToken);

    /// <summary>
    ///     <paramref name="generation"/>'s current view with each of <paramref name="paths"/> at its HEAD content, for a
    ///     reader that pinned that generation. Neither published view changes.
    /// </summary>
    public Task<Solution> CurrentWithHeadContentAsync(Generation generation, IEnumerable<RepoPath> paths, CancellationToken cancellationToken) =>
        PrimaryOverlay.CurrentWithHeadContentAsync(generation, paths, cancellationToken);

    public void Dispose()
    {
        _lifetime.Cancel();
        _registry.Dispose();
        _syncCoordinator.Dispose();
        _lifetime.Dispose();
        LiveWorkspaces.Unregister(this);
    }
}
