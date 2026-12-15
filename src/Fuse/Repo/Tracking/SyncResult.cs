using System.Diagnostics;
using Fuse.Paths;
namespace Fuse.Repo.Tracking;

/// <summary>
///     How the workspace follows the changes one <see cref="ChangeTracker.SyncAsync"/> found: it evaluates the projects
///     again and reloads them, reloads them, patches the changed files into the loaded projects, patches only the
///     analyzer configuration files that changed, or reloads only the frontend shards the changed frontend files
///     belong to while the loaded projects stay open.
/// </summary>
/// <remarks>
///     There is one case per response, so a combination that never happens cannot be written. HEAD moving always
///     re-evaluates, because the commit it moved to can have other project files, so no case says whether HEAD moved; a
///     reload that has to evaluate the projects again is a <see cref="Reevaluate"/>.
/// </remarks>
internal abstract record SyncResult
{
    private SyncResult(IReadOnlyCollection<RepoPath> paths) => Paths = paths;

    /// <summary>
    ///     The C# and Razor files whose content may differ from what the workspace last saw. After a reload the workspace
    ///     applies them again, because the loader reads each file as it was when its project opened.
    /// </summary>
    public IReadOnlyCollection<RepoPath> Paths { get; }

    /// <summary>
    ///     This result followed by <paramref name="later"/>, as one result that does the work of both when acted on once:
    ///     the case that does more wins (<see cref="Reevaluate"/>, then <see cref="FrontendReevaluate"/>, then
    ///     <see cref="Reload"/>, then <see cref="ConfigReload"/>, then <see cref="Patch"/>), with the paths of both and,
    ///     when both are patches, the vanished directories of both. A frontend result that wins over a reload, a
    ///     configuration reload or a patch carries the paths of both, so the work the lesser case asked for still
    ///     happens beside the shard reload.
    /// </summary>
    /// <remarks>
    ///     The workspace uses it to finish a result it did not finish acting on, such as a re-evaluation after HEAD moved
    ///     that was cancelled: the tracker has already taken the new HEAD, so it will not report the move again. When
    ///     both are of the winning case, the later trigger is kept, because it names the latest reason.
    /// </remarks>
    public SyncResult Then(SyncResult later)
    {
        var paths = new HashSet<RepoPath>(Paths);
        paths.UnionWith(later.Paths);
        var frontendPaths = FrontendPathsOf(this);
        frontendPaths.UnionWith(FrontendPathsOf(later));
        return (this, later) switch
        {
            (_, Reevaluate reevaluate) => new Reevaluate(paths, reevaluate.Trigger),
            (Reevaluate reevaluate, _) => new Reevaluate(paths, reevaluate.Trigger),
            (FrontendReevaluate earlier, FrontendReevaluate next) => new FrontendReevaluate(paths, frontendPaths, next.Trigger),
            (FrontendReevaluate earlier, _) => new FrontendReevaluate(paths, frontendPaths, earlier.Trigger),
            (_, FrontendReevaluate next) => new FrontendReevaluate(paths, frontendPaths, next.Trigger),
            (_, Reload reload) => new Reload(paths, reload.Trigger),
            (Reload reload, _) => new Reload(paths, reload.Trigger),
            (_, ConfigReload configReload) => new ConfigReload(paths, configReload.Trigger),
            (ConfigReload configReload, _) => new ConfigReload(paths, configReload.Trigger),
            (Patch earlier, Patch patch) => new Patch(paths, [.. earlier.VanishedDirectories.Union(patch.VanishedDirectories)]),
            _ => throw new UnreachableException($"a sync result is a re-evaluation, a frontend re-evaluation, a reload, a config reload or a patch, not {GetType().Name} and {later.GetType().Name}"),
        };
    }

    /// <summary>The frontend files a result reloads shards for, or none when it reloads no shard.</summary>
    private static HashSet<RepoPath> FrontendPathsOf(SyncResult result) =>
        result is FrontendReevaluate frontend ? new HashSet<RepoPath>(frontend.FrontendPaths) : [];

    /// <summary>
    ///     Project configuration may have changed: HEAD moved, a project, props, targets, editorconfig or global.json file
    ///     changed, or the file watcher lost events, one of which could have been such a file. The workspace evaluates
    ///     every project again, closes them all, and reopens the ones that were loaded.
    /// </summary>
    /// <param name="Paths">The files to apply again after the reload.</param>
    /// <param name="Trigger">
    ///     Why the projects are evaluated again, for the engine log: the commit HEAD moved to (or that HEAD has none), the
    ///     watcher's error, or the project file whose event arrived last.
    /// </param>
    public sealed record Reevaluate(IReadOnlyCollection<RepoPath> Paths, string Trigger) : SyncResult(Paths);

    /// <summary>
    ///     More source files changed at once than patching one at a time is worth, and project configuration did not
    ///     change. The workspace closes every project and reopens the ones that were loaded, without evaluating them again.
    /// </summary>
    /// <param name="Paths">The files to apply again after the reload.</param>
    /// <param name="Trigger">How many changed files the sync collected, for the engine log.</param>
    public sealed record Reload(IReadOnlyCollection<RepoPath> Paths, string Trigger) : SyncResult(Paths);

    /// <summary>
    ///     Only analyzer configuration files (<c>.editorconfig</c> and <c>.globalconfig</c>) changed, beside any
    ///     sources in <see cref="SyncResult.Paths"/>. The workspace patches the configuration files into both views,
    ///     so the analyzers read the new options, without evaluating the projects again: a configuration file names
    ///     no project, import or package, so no evaluation can change because of it.
    /// </summary>
    /// <param name="Paths">The files to apply again, configuration files included.</param>
    /// <param name="Trigger">The configuration file whose change was taken last, for the engine log.</param>
    public sealed record ConfigReload(IReadOnlyCollection<RepoPath> Paths, string Trigger) : SyncResult(Paths);

    /// <summary>
    ///     Frontend files changed and no project configuration did: the workspace reloads only the frontend shards
    ///     the <paramref name="FrontendPaths"/> belong to, without closing any loaded Roslyn project. The
    ///     <paramref name="Paths"/> beside them are patched into both views as a <see cref="Patch"/> would patch them,
    ///     so a sync that changed C# sources and frontend files together still applies both.
    /// </summary>
    /// <param name="Paths">The files to apply to both views, beside the shard reload.</param>
    /// <param name="FrontendPaths">The frontend sources and project files that differ from HEAD and whose shards reload.</param>
    /// <param name="Trigger">The frontend file whose change was taken last, for the engine log.</param>
    public sealed record FrontendReevaluate(IReadOnlyCollection<RepoPath> Paths, IReadOnlyCollection<RepoPath> FrontendPaths, string Trigger) : SyncResult(Paths);

    /// <summary>Only source files changed, and few enough to apply one at a time to both views.</summary>
    /// <param name="Paths">The files to apply to both views.</param>
    /// <param name="VanishedDirectories">
    ///     Directories that are missing from disk (deleted or renamed away). Every source the workspace holds under one is
    ///     gone, although no event named those files.
    /// </param>
    public sealed record Patch(IReadOnlyCollection<RepoPath> Paths, IReadOnlyCollection<RepoPath> VanishedDirectories) : SyncResult(Paths);
}
