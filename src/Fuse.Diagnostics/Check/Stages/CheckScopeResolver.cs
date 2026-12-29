using System.Collections.Concurrent;
using Fuse.Check.Analyzers;
using Fuse.Check.Model;
using Fuse.Check.Sessions;
using Fuse.Failures;
using Fuse.Graph;
using Fuse.Languages;
using Fuse.Paths;
using Fuse.Telemetry;
using Fuse.Workspace.Generations;
using Fuse.Workspace.Views;
using Microsoft.CodeAnalysis;
namespace Fuse.Check.Pipeline;

/// <summary>
///     Stage one of a check: turns the scope into its targets before anything binds. It pins the generation (or
///     answers over the caller's pinned one), forgets sessions whose files match HEAD again, narrows a check of
///     every change answered to a registered session to that session's files, resolves the targets and the changed
///     additional files, refuses a named scope with nothing checkable, patches any changed file whose view is
///     stale against disk, and keys the kept answer the check may reuse. A scope with nothing to bind but frontend
///     files stays frontend-only; a scope with nothing at all answers empty here.
/// </summary>
internal sealed class CheckScopeResolver
{
    private static readonly CheckResult NoTargets = new([], 0, [], [], 0, false, 0, 0, 0);

    private readonly RepoWorkspace _workspace;
    private readonly TargetResolver _targets;
    private readonly SessionEdits _sessions;
    private readonly IFrontendBackend? _frontend;
    private readonly Func<int> _innerParallelism;

    /// <param name="workspace">The repository's projects and views.</param>
    /// <param name="targets">Resolves named files and every-change scopes to their targets.</param>
    /// <param name="sessions">Which sessions wrote each changed file; a check answered to a session reads it.</param>
    /// <param name="frontend">The frontend backend whose roots name the frontend files in scope, or null for C# only.</param>
    /// <param name="innerParallelism">The degree of parallelism the freshness scan runs at.</param>
    public CheckScopeResolver(RepoWorkspace workspace, TargetResolver targets, SessionEdits sessions, IFrontendBackend? frontend, Func<int> innerParallelism)
    {
        _workspace = workspace;
        _targets = targets;
        _sessions = sessions;
        _frontend = frontend;
        _innerParallelism = innerParallelism;
    }

    /// <summary>Settles <paramref name="scope"/> into the work the runner binds, or an empty answer when nothing binds.</summary>
    /// <param name="scope">The files to check, or every change since HEAD.</param>
    /// <param name="session">The session the answer is for, or null to answer with every error.</param>
    /// <param name="analyzers">How analyzers run on the working tree; keys the kept answer.</param>
    /// <param name="phases">Collects how long the sync took.</param>
    /// <param name="options">Fast-path and repair-packet controls; key the kept answer.</param>
    /// <param name="maxReported">How many errors the answer holds at most; keys the kept answer.</param>
    /// <param name="pinned">The generation the caller just synced for this request, or null to sync here.</param>
    /// <param name="keptMaxChangedFiles">Past this many changed files the kept answer is skipped.</param>
    /// <param name="cancellationToken">Cancels the sync and the freshness scan.</param>
    /// <returns>The resolved scope.</returns>
    /// <exception cref="FuseException">The scope names nothing checkable.</exception>
    public async Task<ResolvedScope> ResolveAsync(CheckScope scope, string? session, AnalyzerRun analyzers, PhaseTimes phases, CheckOptions options, int maxReported, Generation? pinned, int keptMaxChangedFiles, CancellationToken cancellationToken)
    {
        var syncing = phases.Start();
        IReadOnlyList<RepoPath> known = scope is CheckScope.NamedPaths scoped ? ScopeExpansion.RecentlyWritten(_workspace.Root, scoped.Named) : TargetResolver.NamedPaths(scope);
        // The caller may hand the generation it just synced for this request (pinned), and the check then answers
        // over it instead of syncing again. Without one, a check of every change confirms the changed set against
        // git here: a write the watcher has not reported yet is otherwise in no set, and the check answers over
        // files it never saw.
        var generation = pinned ?? await _workspace.SyncAndPinAsync(known, cancellationToken, confirmWithDisk: scope is CheckScope.AllChanges).ConfigureAwait(false);
        phases.Add(Phase.Sync, syncing);
        // A file that matches HEAD again is no longer credited to the sessions that wrote it, whichever check sees it first.
        _sessions.Forget(generation.Changed);

        IReadOnlyList<string> scopedPaths = scope is CheckScope.NamedPaths namedPaths ? ScopeExpansion.DisplaySpecs(_workspace.Root, namedPaths.Named) : [];
        // A check of every change answered to a registered session starts from that session's files alone: the
        // changed files under its registration's patterns and the files the writers record credits it with. The
        // reach of declaration changes in those files into the rest of the repository stays whole, so a break the
        // session caused elsewhere is still reported. With none of its own files changed, the answer is clean.
        // The frontend files this scope covers: every changed frontend source for a check of every change, the
        // named frontend files for a file scope. Empty without a frontend backend or frontend roots, so a .NET
        // repository's check runs exactly as it did before frontend checking existed.
        var frontendFiles = FrontendFilesOf(scope, generation);
        HashSet<RepoPath>? sessionKeep = null;
        if (scope is CheckScope.AllChanges && session is not null && _sessions.RegistrationFor(session) is { } registration)
        {
            sessionKeep = SessionKeep(generation, session, registration);
            foreach (var file in frontendFiles)
            {
                if (registration.Patterns.Any(pattern => PathPattern.Matches(pattern, file.Relative)))
                    sessionKeep.Add(file);
            }

            foreach (var (path, writers) in _sessions.WritersOf(frontendFiles))
            {
                if (writers.Any(writer => _sessions.IsOwnEdit(writer, session)))
                    sessionKeep.Add(path);
            }

            if (sessionKeep.Count == 0)
            {
                return new ResolvedScope
                {
                    Generation = generation,
                    ScopedPaths = scopedPaths,
                    Targets = [],
                    ScopedFrontendFiles = [],
                    AdditionalFiles = [],
                    AdditionalOwners = [],
                    EarlyResult = NoTargets with { NonCSharpChanged = generation.NonSourceChanged, NonCSharpSample = [.. generation.NonSourceSample.Select(p => p.Relative)] },
                };
            }
        }

        var scopedFrontendFiles = sessionKeep is null
            ? frontendFiles
            : [.. frontendFiles.Where(file => sessionKeep.Contains(file))];

        var targets = scope is CheckScope.NamedPaths pathScope
            ? ScopeExpansion.Expand(_workspace, generation, pathScope.Named)
            : _targets.Resolve(scope, generation, scope is CheckScope.AllChanges && session is not null ? SessionExcluded(generation, session, sessionKeep) : null);
        // An additional file an analyzer reads is no target, so a check of every change binds its owning
        // projects whole below, and an edit to one is analyzed without a restart.
        var additionalFiles = ChangedAdditionalFiles(generation);
        var additionalOwners = scope is CheckScope.AllChanges ? ChangedAdditionalOwners(generation, additionalFiles) : [];
        // Named files that are all outside every project, or not C# sources, would check nothing and read as a pass.
        // A named frontend file checks through the frontend backend instead, so it is not refused here.
        if (targets.Count == 0 && scopedFrontendFiles.Count == 0 && scope is CheckScope.Files { Paths.Count: > 0 } named)
            throw new FuseException(ErrorCode.InvalidPath, ErrorMessages.NothingToCheck([.. named.Paths.Select(p => p.Relative)]));
        if (targets.Count == 0 && scopedFrontendFiles.Count == 0 && scope is CheckScope.NamedPaths)
            throw new FuseException(ErrorCode.InvalidPath, ErrorMessages.NothingToCheck([.. scopedPaths]));
        if (targets.Count == 0 && additionalOwners.Count == 0 && scopedFrontendFiles.Count == 0)
        {
            return new ResolvedScope
            {
                Generation = generation,
                ScopedPaths = scopedPaths,
                Targets = targets,
                ScopedFrontendFiles = scopedFrontendFiles,
                SessionKeep = sessionKeep,
                AdditionalFiles = additionalFiles,
                AdditionalOwners = additionalOwners,
                EarlyResult = NoTargets with { NonCSharpChanged = generation.NonSourceChanged, NonCSharpSample = [.. generation.NonSourceSample.Select(p => p.Relative)] },
            };
        }

        var isFrontendOnly = targets.Count == 0 && additionalOwners.Count == 0;
        string? keptKey = null;
        if (!isFrontendOnly)
        {
            // The sync above has folded in every edit, so what the pinned generation holds keys the answer a repeat of
            // this check gets. A check of every change answers from a kept answer only when its views hold the tree on
            // disk; an answer bound from older text is never kept under the current tree's key. Only paths whose view
            // disagrees with disk are re-patched under the writer lock.
            var fresh = true;
            if (scope is CheckScope.AllChanges && generation.Changed.Count > 0)
            {
                var (stale, unreadable) = await FindStaleChangedAsync(generation, cancellationToken).ConfigureAwait(false);
                if (stale.Count > 0)
                {
                    generation = await _workspace.PatchAndPinAsync(stale, cancellationToken).ConfigureAwait(false);
                    var (remainingStale, afterUnreadable) = await FindStaleChangedAsync(generation, stale, cancellationToken).ConfigureAwait(false);
                    unreadable += afterUnreadable + remainingStale.Count;
                }

                if (unreadable > 0)
                {
                    fresh = false;
                    _workspace.Log($"check: {unreadable} changed file(s) could not be read from disk, so this answer is not kept");
                }
            }

            // Past the bound the kept answer costs more hashing than it saves; the check runs as usual. A check answered
            // to a registered session keys only by its kept files and their dependency closure, so an edit in an
            // unrelated sibling project does not stale the answer a swarm of sessions on one tree keeps re-asking for.
            List<RepoPath> changedForLimit = sessionKeep is not null
                ? KeptFilesFor(generation, sessionKeep, additionalFiles)
                : [.. generation.Changed.Concat(additionalFiles).Distinct()];
            // A changed frontend file is in neither Changed nor the analyzer configs, so the kept key hashes it
            // explicitly: editing it must stale a kept answer that carries its frontend errors.
            if (scopedFrontendFiles.Count > 0)
                changedForLimit = [.. changedForLimit.Concat(scopedFrontendFiles).Distinct()];
            if (changedForLimit.Count > keptMaxChangedFiles)
                _workspace.Log($"check: kept answer skipped, {changedForLimit.Count} changed file(s) past {keptMaxChangedFiles}");
            else if (fresh)
            {
                List<RepoPath> keptFiles = sessionKeep is not null
                    ? changedForLimit
                    : [.. changedForLimit.Concat(AnalyzerConfigFilesOf(generation)).Distinct()];
                keptKey = KeptKeyFor(scope, session, analyzers, options, maxReported, generation, keptFiles);
            }
        }

        return new ResolvedScope
        {
            Generation = generation,
            ScopedPaths = scopedPaths,
            Targets = targets,
            ScopedFrontendFiles = scopedFrontendFiles,
            SessionKeep = sessionKeep,
            AdditionalFiles = additionalFiles,
            AdditionalOwners = additionalOwners,
            KeptKey = keptKey,
            IsFrontendOnly = isFrontendOnly,
        };
    }

    /// <summary>
    ///     The changed files a registered session's kept key hashes: its kept files, every other changed file
    ///     (sources and additional files) owned by those files' projects, the projects they reference and the
    ///     projects that reference them transitively, plus the analyzer config files of those projects. An edit
    ///     outside that closure cannot change the answer.
    /// </summary>
    internal static List<RepoPath> KeptFilesFor(Generation generation, HashSet<RepoPath> sessionKeep, IReadOnlyList<RepoPath> additionalFiles)
    {
        var graph = generation.Graph;
        var closure = new HashSet<RepoPath>();
        foreach (var owner in OwnersOf(graph, sessionKeep))
        {
            closure.Add(owner.Path);
            foreach (var referenced in graph.ClosureOf(owner))
                closure.Add(referenced.Path);
            foreach (var dependent in graph.DependentsOf(owner))
                closure.Add(dependent.Path);
        }

        bool InClosure(RepoPath path) =>
            sessionKeep.Contains(path) || graph.OwnersOf(path).Any(owner => closure.Contains(owner.Path));
        var files = new HashSet<RepoPath>();
        foreach (var path in generation.Changed)
        {
            if (InClosure(path))
                files.Add(path);
        }

        foreach (var path in additionalFiles)
        {
            if (InClosure(path))
                files.Add(path);
        }

        foreach (var project in graph.Projects)
        {
            if (!closure.Contains(project.Path))
                continue;
            foreach (var config in project.AnalyzerConfigFiles)
            {
                if (!PathRules.IsBuildOutputPath(config))
                    files.Add(config);
            }
        }

        return [.. files];
    }

    /// <summary>Every non-generated analyzer config file named by any project in <paramref name="generation"/>, in path order.</summary>
    internal static IEnumerable<RepoPath> AnalyzerConfigFilesOf(Generation generation) =>
        generation.Graph.Projects.SelectMany(p => p.AnalyzerConfigFiles).Where(config => !PathRules.IsBuildOutputPath(config)).Distinct();

    /// <summary>The additional files that differ from HEAD, in path order, which the analyzers of their owning projects read.</summary>
    internal static List<RepoPath> ChangedAdditionalFiles(Generation generation) =>
        [.. generation.NonSources.Where(generation.Graph.IsAdditionalFile).OrderBy(p => p.Relative, StringComparer.Ordinal)];

    /// <summary>
    ///     The changed files a check of every change answered to <paramref name="session"/> starts from: the changed
    ///     files under <paramref name="registration"/>'s patterns and the changed files <paramref name="sessions"/>
    ///     credits the session with, by either spelling of its name. Shared with the router's coalesce key, which
    ///     scopes by the same files.
    /// </summary>
    internal static HashSet<RepoPath> SessionKeepFiles(Generation generation, string session, RegisteredSession registration, SessionEdits sessions)
    {
        var keep = new HashSet<RepoPath>();
        foreach (var path in generation.Changed)
        {
            if (registration.Patterns.Any(pattern => PathPattern.Matches(pattern, path.Relative)))
                keep.Add(path);
        }

        foreach (var (path, writers) in sessions.WritersOf(generation.Changed))
        {
            if (writers.Any(writer => sessions.IsOwnEdit(writer, session)))
                keep.Add(path);
        }

        return keep;
    }

    /// <summary>The projects that own any of <paramref name="paths"/>, each once, in first-named order.</summary>
    internal static List<ProjectNode> OwnersOf(RepoGraph graph, IEnumerable<RepoPath> paths) =>
        paths.SelectMany(graph.OwnersOf).DistinctBy(p => p.Path).ToList();

    private string? KeptKeyFor(CheckScope scope, string? session, AnalyzerRun analyzers, CheckOptions options, int maxReported, Generation generation, IReadOnlyList<RepoPath> keptFiles)
    {
        var scopeKey = scope switch
        {
            CheckScope.Files files => "files:" + string.Join(",", files.Paths.Select(p => p.Relative).Order(StringComparer.Ordinal)),
            CheckScope.NamedPaths paths => "paths:" + string.Join(",", ScopeExpansion.DisplaySpecs(_workspace.Root, paths.Named).Order(StringComparer.Ordinal)),
            _ => "all",
        };
        if (options.InteractiveFast)
            scopeKey += "|fast";
        if (options.IncludeRepairBrief)
            scopeKey += "|brief";
        // A paths scope keys by its display specs, distinct from all changes and from any file list.
        // The changed additional files key it too, so an edit to one invalidates the kept answer.
        return KeptCheck.KeyFor(
            scopeKey,
            maxReported,
            session,
            analyzers.CompilationWide,
            generation.Head ?? "",
            generation.ConfigurationGeneration,
            generation.BaselineGeneration,
            _sessions.RecordsHash(),
            keptFiles.Select(path => (path.Relative, path.Absolute)));
    }

    /// <summary>The frontend files <paramref name="scope"/> covers, or none without a backend or frontend roots.</summary>
    private List<RepoPath> FrontendFilesOf(CheckScope scope, Generation generation)
    {
        if (_frontend is null || generation.Graph.FrontendRoots.Count == 0)
            return [];

        return scope switch
        {
            CheckScope.AllChanges => [.. generation.NonSources.Where(path => PathRules.IsFrontendSource(path.Absolute))],
            CheckScope.Files files => [.. files.Paths.Where(path => PathRules.IsFrontendSource(path.Absolute) && File.Exists(path.Absolute))],
            CheckScope.NamedPaths named => NamedFrontendFiles(named.Named),
            _ => [],
        };
    }

    /// <summary>The explicit frontend files the named paths hold; directories and globs stay with the C# scope expansion.</summary>
    private List<RepoPath> NamedFrontendFiles(IReadOnlyList<string> specs)
    {
        var files = new List<RepoPath>();
        foreach (var spec in specs)
        {
            if (string.IsNullOrWhiteSpace(spec) || spec.Contains('*') || spec.Contains('?'))
                continue;
            RepoPath path;
            try
            {
                path = _workspace.Root.PathOfNamed(spec);
            }
            catch (Exception e) when (e is ArgumentException or PathTooLongException or NotSupportedException)
            {
                continue;
            }

            if (PathRules.IsFrontendSource(path.Absolute) && File.Exists(path.Absolute) && !files.Contains(path))
                files.Add(path);
        }

        return files;
    }

    /// <summary>The changed files a check of every change answered to <paramref name="session"/> starts from (see <see cref="SessionKeepFiles"/>).</summary>
    private HashSet<RepoPath> SessionKeep(Generation generation, string session, RegisteredSession registration) =>
        SessionKeepFiles(generation, session, registration, _sessions);

    /// <summary>
    ///     The files a check of every change answered to <paramref name="session"/> leaves out: with a matching
    ///     registration, every changed file outside the session's kept files; otherwise the files only other
    ///     sessions wrote.
    /// </summary>
    private HashSet<RepoPath> SessionExcluded(Generation generation, string session, HashSet<RepoPath>? sessionKeep) =>
        sessionKeep is not null
            ? generation.Changed.Where(path => !sessionKeep.Contains(path)).ToHashSet()
            : _sessions.OnlyOtherSessionsWrote(generation.Changed, session);

    private Task<(List<RepoPath> Stale, int Unreadable)> FindStaleChangedAsync(Generation generation, CancellationToken cancellationToken) =>
        FindStaleChangedAsync(generation, generation.Changed, cancellationToken);

    private async Task<(List<RepoPath> Stale, int Unreadable)> FindStaleChangedAsync(Generation generation, IReadOnlyCollection<RepoPath> paths, CancellationToken cancellationToken)
    {
        var stale = new ConcurrentBag<RepoPath>();
        var unreadable = 0;
        await Parallel.ForEachAsync(
            paths,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, _innerParallelism()), CancellationToken = cancellationToken },
            async (path, ct) =>
            {
                var status = await CheckFileFreshnessAsync(generation, path, ct).ConfigureAwait(false);
                if (status == FileFreshness.Stale)
                    stale.Add(path);
                else if (status == FileFreshness.Unreadable)
                    Interlocked.Increment(ref unreadable);
            }).ConfigureAwait(false);
        return ([.. stale], Volatile.Read(ref unreadable));
    }

    private static async Task<FileFreshness> CheckFileFreshnessAsync(Generation generation, RepoPath path, CancellationToken cancellationToken)
    {
        byte[]? bytes;
        try
        {
            bytes = File.Exists(path.Absolute) ? SharedRead.AllBytes(path.Absolute) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return FileFreshness.Unreadable;
        }

        var current = generation.Current;
        var ids = current.GetDocumentIdsWithFilePath(path.Absolute);
        // A file deleted from disk is fresh once no view holds it, and stale while one still does.
        if (bytes is null)
            return ids.IsEmpty ? FileFreshness.Fresh : FileFreshness.Stale;

        if (ids.IsEmpty)
        {
            return generation.Graph.OwnersOf(path).Any(o => RepoWorkspace.ProjectsFor(current, o).Any())
                ? FileFreshness.Stale
                : FileFreshness.Fresh;
        }

        var disk = SolutionViews.Decode(bytes);
        foreach (var id in ids)
        {
            TextDocument? document = current.GetDocument(id) ?? (TextDocument?)current.GetAdditionalDocument(id);
            if (document is not null && !(await document.GetTextAsync(cancellationToken).ConfigureAwait(false)).ContentEquals(disk))
                return FileFreshness.Stale;
        }

        return FileFreshness.Fresh;
    }

    /// <summary>How a changed file's pinned view compares with disk.</summary>
    private enum FileFreshness
    {
        Fresh,
        Stale,
        Unreadable,
    }

    /// <summary>The projects that pass a changed additional file to their analyzers, in path order.</summary>
    private static List<ProjectNode> ChangedAdditionalOwners(Generation generation, IReadOnlyList<RepoPath> additionalFiles) =>
        [.. additionalFiles.SelectMany(generation.Graph.AdditionalFileOwnersOf).DistinctBy(p => p.Path).OrderBy(p => p.Path.Relative, StringComparer.Ordinal)];
}
