using System.Collections.Concurrent;
using Fuse.Failures;
using Fuse.Paths;
using Fuse.Repo.Git;
namespace Fuse.Repo.Tracking;

/// <summary>
///     Tracks which source files differ from HEAD. It seeds the set from <see cref="GitStatus"/>, then follows the
///     events <see cref="WatchedPaths"/> records, and verifies each reported path by comparing its content with the HEAD
///     blob (<see cref="HeadComparison"/>). A sync it cannot follow file by file seeds the set again, and takes the new
///     HEAD and set only once git has listed the changes.
/// </summary>
internal sealed class ChangeTracker : IDisposable
{
    /// <summary>
    ///     The default changed sources a sync patches one at a time. Past the scaled limit, reloading the projects and
    ///     reading git status again costs less than comparing and applying each file.
    /// </summary>
    internal const int MaxPatchedPaths = 300;

    private int _maxPatchedPaths = MaxPatchedPaths;

    /// <summary>The active changed-source limit before a sync reloads projects.</summary>
    internal int PatchedLimit => Volatile.Read(ref _maxPatchedPaths);

    /// <summary>Updates the changed-source limit scaled from engine memory ceiling and tree size.</summary>
    internal void UpdatePatchedLimit(int limit) => Volatile.Write(ref _maxPatchedPaths, Math.Max(MaxPatchedPaths, limit));

    /// <summary>How many changed non-sources <see cref="NonSourceSample"/> keeps: the first by sorted relative path.</summary>
    private const int MaxNonSourceSample = 6;

    /// <summary>
    ///     Past this size a binary non-source is compared by length alone, without reading it whole: a large
    ///     changed data file is counted as changed, and its bytes never enter a sync that only names it.
    /// </summary>
    private const long LargeBinaryBytes = 4 * 1024 * 1024;

    /// <summary>How much of a large non-source is read to tell binary content from text: one leading block.</summary>
    private const int BinaryProbeBytes = 4096;

    /// <summary>
    ///     How old a file's write time must be before its stamp is trusted. A file written within this window is
    ///     compared again, so a rewrite the timestamp cannot tell apart from the last comparison never answers stale.
    /// </summary>
    private static readonly TimeSpan SettledWindow = TimeSpan.FromSeconds(2);

    /// <summary>One verified comparison by stamp: the file's length and write time when it was compared, the HEAD it was compared against, and the answer.</summary>
    private sealed record VerifiedStamp(long Length, DateTime WrittenUtc, string? Head, bool Differs);

    /// <summary>The last verified stamp of each path, so a sync that reports a path again does not read it again.</summary>
    private readonly ConcurrentDictionary<RepoPath, VerifiedStamp> _verifiedStamps = new();

    private readonly RepoRoot _root;

    /// <summary>The ignore file as the current sync read it, so refreshing each path does not read it again.</summary>
    private FuseIgnore? _fuseIgnore;
    private readonly HeadResolver _head;
    private readonly WatchedPaths _watched;
    private readonly GitBlobReader _blobs;
    private readonly ConcurrentDictionary<RepoPath, byte> _changed = new();
    private readonly ConcurrentDictionary<RepoPath, byte> _nonSources = new();

    /// <summary>
    ///     What a sync took from the watcher and did not fold in because its reseed failed, or null. The next sync takes it
    ///     first, so it sees the same triggers and paths and seeds again.
    /// </summary>
    private WatchedChanges? _unfolded;
    private HashSet<RepoPath>? _unfoldedNonSources;

    public ChangeTracker(RepoRoot root)
        : this(root, new WatchedPaths(root))
    {
    }

    /// <summary>Follows the events <paramref name="watched"/> records, so a test can record them itself instead of waiting for the watcher.</summary>
    public ChangeTracker(RepoRoot root, WatchedPaths watched)
    {
        _root = root;
        _head = new HeadResolver(root);
        _watched = watched;
        _blobs = new GitBlobReader(root.Path);
    }

    /// <summary>The commit the baseline is taken from, or null in a repository without commits.</summary>
    public string? Head { get; private set; }

    /// <summary>The C# and Razor files that differ from HEAD, including deleted ones, as a snapshot a reader can enumerate while a sync folds.</summary>
    public IReadOnlyCollection<RepoPath> Changed => [.. _changed.Keys.OrderBy(p => p.Relative, StringComparer.Ordinal)];

    /// <summary>True when <paramref name="path"/> differs from HEAD now, without copying the changed set.</summary>
    public bool IsChanged(RepoPath path) => _changed.ContainsKey(path);

    /// <summary>How many changed files are not sources; the check names them instead of reading them.</summary>
    public int NonSourceChanged { get; private set; }

    /// <summary>The first changed non-sources by sorted relative path.</summary>
    public IReadOnlyList<RepoPath> NonSourceSample { get; private set; } = [];

    /// <summary>The files that differ from HEAD and are not sources, including deleted ones.</summary>
    public IReadOnlyCollection<RepoPath> NonSources => [.. _nonSources.Keys.OrderBy(p => p.Relative, StringComparer.Ordinal)];

    /// <summary>
    ///     The frontend sources and frontend project files that differ from HEAD, including deleted ones. They are
    ///     not in <see cref="Changed"/>, which stays the C# and Razor set the workspace patches into its views; a
    ///     sync answers for these with a <see cref="SyncResult.FrontendReevaluate"/> instead.
    /// </summary>
    public IReadOnlyCollection<RepoPath> FrontendChanged =>
        [.. _nonSources.Keys.Where(IsFrontendFile).OrderBy(p => p.Relative, StringComparer.Ordinal)];

    /// <summary>Reads git state and starts watching. Call once before <see cref="SyncAsync"/>.</summary>
    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        var head = await _head.ResolveAsync(Head, cancellationToken).ConfigureAwait(false);
        var (seeded, nonSources) = await SeedAsync(cancellationToken).ConfigureAwait(false);
        Head = head;
        foreach (var seededPath in seeded) _changed[seededPath] = 0;
        SetNonSources(nonSources);
        _watched.Start();
    }

    /// <summary>Folds every change seen since the last call into <see cref="Changed"/> and says how the workspace follows it.</summary>
    /// <param name="knownPaths">Files a hook reports as written, checked even if their watcher event has not arrived.</param>
    /// <param name="cancellationToken">Cancels a reseed from git.</param>
    /// <param name="confirmWithDisk">True to confirm the changed set against git when the watcher reported nothing.</param>
    /// <exception cref="FuseException">
    ///     git cannot resolve HEAD, list the changes or read a file at HEAD. When listing the changes for a reseed fails,
    ///     <see cref="Head"/> and <see cref="Changed"/> stay as they were and the next call seeds again.
    /// </exception>
    public async Task<SyncResult> SyncAsync(IEnumerable<RepoPath> knownPaths, CancellationToken cancellationToken, bool confirmWithDisk = false)
    {
        var head = await _head.ResolveAsync(Head, cancellationToken).ConfigureAwait(false);
        var headMoved = !string.Equals(head, Head, StringComparison.Ordinal);
        _fuseIgnore = FuseIgnore.Read(_root);
        var watched = Drain();
        var watchedNonSources = DrainNonSources();
        var paths = new HashSet<RepoPath>(watched.Sources);
        // The sources a hook names, kept apart from the watcher reports: after a watcher error only these
        // join the reseed membership diff, because a watcher report that arrives late names a file a sync
        // already applied, and counting it again would report the whole dirty tree as changed.
        var knownSources = new HashSet<RepoPath>();
        // Analyzer configuration files a hook names arrive before their watcher event, like any other written
        // file, so they are taken here and answered below as a config reload rather than by re-evaluating.
        var knownConfigs = new HashSet<RepoPath>();
        // Frontend project files a hook names are taken the same way, and answered below as a frontend
        // re-evaluation: they shard the frontend check without evaluating any Roslyn project again.
        var knownFrontendProjects = new HashSet<RepoPath>();
        // A hook names what the agent wrote, which can be a file the build generated or one outside the repository. The
        // watcher ignores the first, and git has no HEAD for the second, so neither is patched.
        foreach (var path in knownPaths)
        {
            if (_root.Contains(path.Absolute) && !_watched.IsIgnored(path))
                if (PathRules.IsSource(path.Absolute))
                {
                    paths.Add(path);
                    knownSources.Add(path);
                }
                else if (IsAnalyzerConfigFile(path))
                    knownConfigs.Add(path);
                else if (PathRules.IsFrontendProjectFile(path.Absolute))
                    knownFrontendProjects.Add(path);
                else if (!PathRules.IsProjectFile(path.Absolute))
                    watchedNonSources.Add(path);
        }

        // A source .fuseignore lists is not a change Fuse follows, through the watcher, a hook or a reseed alike, so
        // the reported paths drop it and a stale entry leaves the changed set. The ignore file itself still counts.
        var fuseIgnore = _fuseIgnore!;
        foreach (var path in paths.Where(fuseIgnore.Ignores).ToList())
        {
            paths.Remove(path);
            _changed.TryRemove(path, out _);
        }

        foreach (var path in watchedNonSources.Where(p => !FuseIgnore.IsFile(p) && fuseIgnore.Ignores(p)).ToList())
        {
            watchedNonSources.Remove(path);
            _nonSources.TryRemove(path, out _);
        }

        // Git-ignored files the watcher reports are not changes: one batched check-ignore call per sync names
        // them, project files included, so a git-ignored project file never evaluates the projects again.
        if (watchedNonSources.Count > 0 || watched.ProjectFiles.Count > 0 || knownConfigs.Count > 0 || knownFrontendProjects.Count > 0)
        {
            var candidates = new HashSet<RepoPath>(watchedNonSources);
            foreach (var projectFile in watched.ProjectFiles)
                candidates.Add(projectFile);
            foreach (var config in knownConfigs)
                candidates.Add(config);
            foreach (var frontendProject in knownFrontendProjects)
                candidates.Add(frontendProject);
            var ignored = await GitStatus.IgnoredPathsAsync(_root, candidates, cancellationToken).ConfigureAwait(false);
            if (ignored.Count > 0)
            {
                watchedNonSources.ExceptWith(ignored);
                knownConfigs.ExceptWith(ignored);
                knownFrontendProjects.ExceptWith(ignored);
                foreach (var ignoredPath in ignored) _nonSources.TryRemove(ignoredPath, out _);
                var kept = watched.ProjectFiles.Where(p => !ignored.Contains(p)).ToList();
                if (kept.Count != watched.ProjectFiles.Count)
                    watched = watched with { ProjectFiles = kept };
            }
        }

        // A project file under a path .fuseignore lists is out of discovery, so its edit evaluates nothing again; an
        // edit to .fuseignore itself is a project input and still does.
        if (watched.ProjectFiles.Count > 0)
        {
            var kept = watched.ProjectFiles.Where(p => FuseIgnore.IsFile(p) || !fuseIgnore.Ignores(p)).ToList();
            if (kept.Count != watched.ProjectFiles.Count)
                watched = watched with { ProjectFiles = kept };
        }

        knownConfigs = [.. knownConfigs.Where(p => !fuseIgnore.Ignores(p))];
        knownFrontendProjects = [.. knownFrontendProjects.Where(p => !fuseIgnore.Ignores(p))];

        // A check of every change asks for the changed set to be confirmed against disk: a write the watcher has not
        // reported yet, as a shell command's write on macOS can be late, is in no set. git lists what differs from
        // HEAD, and every source whose membership differs from what the tracker holds joins the reported paths, which
        // the sync below verifies against disk and HEAD like any other. Other syncs never pay for git.
        if (confirmWithDisk && !headMoved && watched.WatcherErrors.Count == 0)
        {
            HashSet<RepoPath> seeded;
            List<RepoPath> seededNonSources;
            try
            {
                (seeded, seededNonSources) = await SeedAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Nothing is folded in, so the next sync takes what this one drained and confirms again.
                _unfolded = watched with { Sources = new HashSet<RepoPath>(paths) };
                _unfoldedNonSources = watchedNonSources;
                throw;
            }

            // The seed already leaves .fuseignore paths out; the copies the tracker holds join the union through the
            // same filter, so a path the ignore file lists is never confirmed back in.
            paths.UnionWith(seeded.Where(p => !_changed.ContainsKey(p)));
            paths.UnionWith(_changed.Keys.Where(p => !seeded.Contains(p) && !fuseIgnore.Ignores(p)));
            // A non-source the watcher has not reported, such as an AdditionalFiles item an analyzer reads, is
            // confirmed the same way, so the check binds its content.
            var seededNonSourceSet = seededNonSources.ToHashSet();
            watchedNonSources.UnionWith(seededNonSources.Where(p => !_nonSources.ContainsKey(p)));
            watchedNonSources.UnionWith(_nonSources.Keys.Where(p => !seededNonSourceSet.Contains(p) && (FuseIgnore.IsFile(p) || !fuseIgnore.Ignores(p))));
        }

        // After HEAD moves or the watcher loses events, the reported paths are not the whole change, and past the limit
        // comparing them one at a time costs more than asking git again, so git lists the changed set again. The paths
        // that go back are the incremental diff: what the reseed found entered or left the changed set, plus what was
        // reported, except after a watcher error, where a late watcher report names a file an earlier sync
        // already applied and only the membership diff and the paths a hook named join it. A dirty tree of
        // thousands of files therefore re-applies only its diff, and a file that still
        // differs from HEAD keeps the content the workspace already holds. Frontend files among the changes answer
        // as a frontend re-evaluation beside the diff. Only a moved HEAD, or a structural project
        // file among the changes (one that names a project, an import or a package, as opposed to an analyzer
        // configuration file), still evaluates the projects again: either can mean a watcher-lost project change.
        if (headMoved || watched.WatcherErrors.Count > 0 || paths.Count > PatchedLimit)
        {
            var reported = paths.Count;
            var beforeChanged = new HashSet<RepoPath>(_changed.Keys);
            var beforeNonSources = new HashSet<RepoPath>(_nonSources.Keys);
            HashSet<RepoPath> seeded;
            List<RepoPath> nonSources;
            try
            {
                (seeded, nonSources) = await SeedAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Nothing is folded in, so HEAD and the set stay as they were, and the next sync takes what this one
                // drained and reseeds again.
                _unfolded = watched with { Sources = new HashSet<RepoPath>(paths) };
                _unfoldedNonSources = watchedNonSources;
                throw;
            }

            var reportedPaths = new HashSet<RepoPath>(paths);
            paths.UnionWith(_changed.Keys);
            Head = head;
            _changed.Clear();
            foreach (var seededPath in seeded) _changed[seededPath] = 0;
            SetNonSources(nonSources);
            paths.UnionWith(_changed.Keys);
            var membershipDiff = new HashSet<RepoPath>(seeded.Where(p => !beforeChanged.Contains(p)));
            membershipDiff.UnionWith(beforeChanged.Where(p => !seeded.Contains(p)));
            var diff = new HashSet<RepoPath>(reportedPaths);
            diff.UnionWith(membershipDiff);
            var structural = watched.ProjectFiles.Where(p => !IsAnalyzerConfigFile(p) && !PathRules.IsFrontendProjectFile(p.Absolute)).ToList();
            var frontendProjects = watched.ProjectFiles.Where(p => PathRules.IsFrontendProjectFile(p.Absolute))
                .Concat(knownFrontendProjects)
                .Distinct()
                .ToList();
            var configs = watched.ProjectFiles.Where(IsAnalyzerConfigFile)
                .Concat(knownConfigs)
                .Concat(nonSources.Where(IsAnalyzerConfigFile))
                .Distinct()
                .ToList();
            foreach (var config in configs)
                RefreshNonSource(config);
            var seededConfigs = configs.Where(c => _nonSources.ContainsKey(c) || beforeNonSources.Contains(c)).ToList();
            diff.UnionWith(seededConfigs);
            foreach (var frontendProject in frontendProjects)
                RefreshNonSource(frontendProject);
            var seededChangedFrontendProjects = frontendProjects.Where(p => _nonSources.ContainsKey(p) || beforeNonSources.Contains(p)).ToList();
            var seededNonSourceSet = nonSources.ToHashSet();
            // The frontend membership diff, against the non-source sets before and after the reseed: a frontend
            // file that entered or left the changed set is affected, one already dirty is not reported again.
            var frontendDiff = new HashSet<RepoPath>(seededChangedFrontendProjects);
            frontendDiff.UnionWith(nonSources.Where(p => IsFrontendFile(p) && !beforeNonSources.Contains(p)));
            frontendDiff.UnionWith(beforeNonSources.Where(p => IsFrontendFile(p) && !seededNonSourceSet.Contains(p)));
            if (headMoved)
                return new SyncResult.Reevaluate(paths, head is null ? "HEAD has no commit" : $"HEAD moved to {head[..Math.Min(12, head.Length)]}");
            if (watched.WatcherErrors.Count > 0)
            {
                var structuralInSeed = nonSources.Any(p => PathRules.IsProjectFile(p.Absolute) && !IsAnalyzerConfigFile(p));
                if (structural.Count > 0 || structuralInSeed)
                    return new SyncResult.Reevaluate(paths, "watcher error: " + watched.WatcherErrors[^1]);
                var watcherDiff = new HashSet<RepoPath>(membershipDiff);
                watcherDiff.UnionWith(knownSources.Where(reportedPaths.Contains));
                watcherDiff.UnionWith(seededConfigs);
                if (frontendDiff.Count > 0)
                    return new SyncResult.FrontendReevaluate(watcherDiff, [.. frontendDiff], LastFrontendTrigger(frontendDiff));
                if (seededConfigs.Count > 0)
                    return new SyncResult.ConfigReload(watcherDiff, seededConfigs[^1].Absolute);
                return new SyncResult.Reload(watcherDiff, $"watcher error: {watched.WatcherErrors[^1]} ({watcherDiff.Count} changed files)");
            }

            if (structural.Count > 0)
                return new SyncResult.Reevaluate(paths, structural[^1].Absolute);
            if (frontendDiff.Count > 0)
                return new SyncResult.FrontendReevaluate(diff, [.. frontendDiff], LastFrontendTrigger(frontendDiff));
            if (seededConfigs.Count > 0 && reported <= PatchedLimit)
                return new SyncResult.ConfigReload(diff, seededConfigs[^1].Absolute);
            return new SyncResult.Reload(diff, $"{reported} changed files");
        }

        foreach (var directory in watched.VanishedDirectories)
        {
            watchedNonSources.UnionWith(_nonSources.Keys.Where(c => c.IsUnder(directory)));
            paths.UnionWith(_changed.Keys.Where(c => c.IsUnder(directory)));
        }

        foreach (var path in paths)
            Refresh(path);
        foreach (var nonSource in watchedNonSources)
            RefreshNonSource(nonSource);
        NoteNonSources();
        // Analyzer configuration files arrive as project files, but they name no project, import or package, so an
        // edit to one patches the configuration into the views instead of evaluating the projects again. Every other
        // project file still re-evaluates. A configuration file that only now matters again (it differs from HEAD, or
        // it left the non-source set by matching HEAD again) is taken; one whose content already matched HEAD when
        // reported changes no option and is left out.
        var structuralFiles = watched.ProjectFiles.Where(p => !IsAnalyzerConfigFile(p) && !PathRules.IsFrontendProjectFile(p.Absolute)).ToList();
        var frontendProjectFiles = watched.ProjectFiles.Where(p => PathRules.IsFrontendProjectFile(p.Absolute))
            .Concat(knownFrontendProjects)
            .Distinct()
            .ToList();
        var configFiles = watched.ProjectFiles.Where(IsAnalyzerConfigFile)
            .Concat(knownConfigs)
            .Distinct()
            .ToList();
        var changedConfigs = new List<RepoPath>();
        foreach (var config in configFiles)
        {
            var wasNonSource = _nonSources.ContainsKey(config);
            RefreshNonSource(config);
            if (_nonSources.ContainsKey(config) || wasNonSource)
                changedConfigs.Add(config);
        }

        // Frontend project files are verified against HEAD like analyzer configurations: one whose content already
        // matched HEAD when reported changes no shard and is left out, and a frontend source the watcher reported
        // counts only when it still differs from HEAD after its refresh above.
        var changedFrontendProjects = new List<RepoPath>();
        foreach (var frontendProject in frontendProjectFiles)
        {
            var wasNonSource = _nonSources.ContainsKey(frontendProject);
            RefreshNonSource(frontendProject);
            if (_nonSources.ContainsKey(frontendProject) || wasNonSource)
                changedFrontendProjects.Add(frontendProject);
        }

        var changedFrontendSources = watchedNonSources
            .Where(p => PathRules.IsFrontendSource(p.Absolute) && _nonSources.ContainsKey(p))
            .OrderBy(p => p.Relative, StringComparer.Ordinal)
            .ToList();
        NoteNonSources();
        if (structuralFiles.Count > 0)
            return new SyncResult.Reevaluate(paths, structuralFiles[^1].Absolute);
        var changedFrontend = changedFrontendProjects.Concat(changedFrontendSources).Distinct().ToList();
        if (changedFrontend.Count > 0)
        {
            paths.UnionWith(changedConfigs);
            return new SyncResult.FrontendReevaluate(paths, changedFrontend, LastFrontendTrigger(changedFrontend));
        }

        if (changedConfigs.Count > 0)
        {
            paths.UnionWith(changedConfigs);
            return new SyncResult.ConfigReload(paths, changedConfigs[^1].Absolute);
        }

        return new SyncResult.Patch(paths, watched.VanishedDirectories);
    }

    /// <summary>
    ///     Reads a file as it is at HEAD, or null when it does not exist there. A file outside the repository, such as a
    ///     source a project links from a sibling folder, has no HEAD, and asking git for one makes it exit.
    /// </summary>
    public byte[]? ReadHead(RepoPath path) => Head is null || !_root.Contains(path.Absolute) ? null : _blobs.Read(Head, path.Relative);

    /// <summary>
    ///     Reads a file as it is at <paramref name="head"/>, or null when it does not exist there or <paramref name="head"/>
    ///     names no commit, through the tracker's long-lived blob reader. A pinned generation keeps answering from the
    ///     HEAD it was published at after HEAD moves, without starting a reader per call. Named apart from
    ///     <see cref="ReadHead(RepoPath)"/>: an overload pair would make a bare ReadHead cref ambiguous, and an optional
    ///     head parameter would break the method-group use of <see cref="ReadHead(RepoPath)"/>.
    /// </summary>
    public byte[]? ReadHeadAt(RepoPath path, string? head) =>
        string.IsNullOrEmpty(head) || !_root.Contains(path.Absolute) ? null : _blobs.Read(head, path.Relative);

    /// <summary>
    /// Counts the non-sources <see cref="SeedAsync"/> read and keeps the first by sorted relative path.
    /// </summary>
    private void SetNonSources(List<RepoPath> nonSources)
    {
        _nonSources.Clear();
        foreach (var nonSourcePath in nonSources) _nonSources[nonSourcePath] = 0;
        NoteNonSources();
    }

    /// <summary>
    ///     The sources git reports as changed, with the non-sources beside them. It changes no state, so a failure
    ///     leaves the tracker as it was.
    /// </summary>
    /// <exception cref="FuseException">git status fails.</exception>
    private async Task<(HashSet<RepoPath> Sources, List<RepoPath> NonSources)> SeedAsync(CancellationToken cancellationToken)
    {
        var seeded = new HashSet<RepoPath>();
        var nonSources = new List<RepoPath>();
        var fuseIgnore = FuseIgnore.Read(_root);
        foreach (var path in await GitStatus.ChangedPathsAsync(_root, cancellationToken).ConfigureAwait(false))
        {
            if (_watched.IsIgnored(path) || (!FuseIgnore.IsFile(path) && fuseIgnore.Ignores(path)))
                continue;
            if (PathRules.IsSource(path.Absolute))
                seeded.Add(path);
            else
                nonSources.Add(path);
        }

        return (seeded, nonSources);
    }

    /// <summary>What the watcher recorded since the last sync, after what a failed reseed took and did not fold in.</summary>
    private WatchedChanges Drain()
    {
        var drained = _watched.Drain();
        if (_unfolded is not { } unfolded)
            return drained;
        _unfolded = null;
        return new WatchedChanges(
            new HashSet<RepoPath>([.. unfolded.Sources, .. drained.Sources]),
            [.. unfolded.VanishedDirectories, .. drained.VanishedDirectories],
            [.. unfolded.ProjectFiles, .. drained.ProjectFiles],
            [.. unfolded.WatcherErrors, .. drained.WatcherErrors]);
    }

    /// <summary>What the watcher recorded for non-sources since the last sync, after what a failed reseed took and did not fold in.</summary>
    private HashSet<RepoPath> DrainNonSources()
    {
        var drained = _watched.DrainNonSources();
        if (_unfoldedNonSources is not { } unfolded)
            return drained;
        _unfoldedNonSources = null;
        unfolded.UnionWith(drained);
        return unfolded;
    }

    /// <summary>Counts the non-sources that differ from HEAD and keeps the first by sorted relative path.</summary>
    private void NoteNonSources()
    {
        NonSourceChanged = _nonSources.Count;
        NonSourceSample = [.. _nonSources.Keys.OrderBy(p => p.Relative, StringComparer.Ordinal).Take(MaxNonSourceSample)];
    }

    /// <summary>True when the ignore file as this sync read it lists <paramref name="path"/>; the ignore file itself never counts.</summary>
    private bool IsFuseIgnored(RepoPath path) => _fuseIgnore is { } ignore && !FuseIgnore.IsFile(path) && ignore.Ignores(path);

    private void RefreshNonSource(RepoPath path)
    {
        if (_watched.IsIgnored(path) || IsFuseIgnored(path))
        {
            _nonSources.TryRemove(path, out _);
            return;
        }
        // The watcher reports a change on a directory when its listing changes; the directory is not a changed file.
        if (Directory.Exists(path.Absolute))
        {
            _nonSources.TryRemove(path, out _);
            return;
        }

        if (DiffersFromHead(path))
            _nonSources[path] = 0;
        else
            _nonSources.TryRemove(path, out _);
    }

    private void Refresh(RepoPath path)
    {
        if (_watched.IsIgnored(path) || IsFuseIgnored(path))
        {
            _changed.TryRemove(path, out _);
            return;
        }
        if (DiffersFromHead(path))
            _changed[path] = 0;
        else
            _changed.TryRemove(path, out _);
    }

    /// <summary>
    ///     True when <paramref name="path"/> is an analyzer configuration file: the <c>.editorconfig</c> that sets
    ///     options for every source beneath it, or a <c>.globalconfig</c> named for the compiler. Such a file sets
    ///     options without naming a project, so its change needs no re-evaluation.
    /// </summary>
    /// <summary>True when <paramref name="path"/> is a frontend source or a frontend project file.</summary>
    private static bool IsFrontendFile(RepoPath path) =>
        PathRules.IsFrontendSource(path.Absolute) || PathRules.IsFrontendProjectFile(path.Absolute);

    /// <summary>The last changed frontend file by relative path, named as a frontend result's trigger.</summary>
    private static string LastFrontendTrigger(IEnumerable<RepoPath> frontendFiles) =>
        frontendFiles.MaxBy(p => p.Relative, StringComparer.Ordinal)!.Absolute;

    internal static bool IsAnalyzerConfigFile(RepoPath path)
    {
        var name = path.FileName;
        return name.Equals(".editorconfig", StringComparison.OrdinalIgnoreCase)
               || name.EndsWith(".globalconfig", StringComparison.OrdinalIgnoreCase);
    }

    private bool DiffersFromHead(RepoPath path)
    {
        // A settled stamp from the last comparison of this path against this HEAD answers without reading the
        // file or its HEAD blob again. The stamp is the file's length and write time when it was compared, so a
        // rewrite changes it, and a file inside the settled window is always compared in full.
        FileInfo? info = null;
        try
        {
            info = new FileInfo(path.Absolute);
            if (info.Exists
                && _verifiedStamps.TryGetValue(path, out var verified)
                && verified.Length == info.Length
                && verified.WrittenUtc == info.LastWriteTimeUtc
                && string.Equals(verified.Head, Head, StringComparison.Ordinal)
                && DateTime.UtcNow - info.LastWriteTimeUtc >= SettledWindow)
                return verified.Differs;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            info = null;
        }

        var atHead = ReadHead(path);
        byte[]? onDisk = null;
        long verifiedLength = -1;
        DateTime verifiedWritten = default;
        try
        {
            if (info is { Exists: true })
            {
                verifiedLength = info.Length;
                verifiedWritten = info.LastWriteTimeUtc;
                // A large binary non-source is counted by length alone, without reading it whole into the sync.
                // Text that large is still compared in full, because a same-length edit to it is a real change.
                if (verifiedLength > LargeBinaryBytes && !PathRules.IsSource(path.Absolute) && IsBinaryPrefix(path.Absolute))
                {
                    var differsByLength = atHead is null || atHead.Length != verifiedLength;
                    RememberStamp(path, verifiedLength, verifiedWritten, differsByLength);
                    return differsByLength;
                }

                onDisk = SharedRead.AllBytes(path.Absolute);
            }
            else if (File.Exists(path.Absolute))
            {
                onDisk = SharedRead.AllBytes(path.Absolute);
            }
        }
        catch (IOException)
        {
            // Still being written: treat it as changed and look again at the next sync.
            _watched.MarkDirty(path);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }

        var differs = HeadComparison.Differs(atHead, onDisk);
        if (onDisk is not null && verifiedLength >= 0)
        {
            // The stamp is remembered only when the file stood still across the read, at the length it had when
            // the comparison began.
            try
            {
                var after = new FileInfo(path.Absolute);
                if (after.Exists && after.Length == verifiedLength && after.LastWriteTimeUtc == verifiedWritten)
                    RememberStamp(path, verifiedLength, verifiedWritten, differs);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
            }
        }

        return differs;
    }

    private void RememberStamp(RepoPath path, long length, DateTime writtenUtc, bool differs) =>
        _verifiedStamps[path] = new VerifiedStamp(length, writtenUtc, Head, differs);

    /// <summary>True when the leading block of the file at <paramref name="absolute"/> holds a NUL byte, as binary content does and text does not.</summary>
    private static bool IsBinaryPrefix(string absolute)
    {
        try
        {
            using var stream = new FileStream(absolute, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[BinaryProbeBytes];
            var read = stream.Read(buffer, 0, buffer.Length);
            return buffer.AsSpan(0, read).IndexOf((byte)0) >= 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    ///     Reports <paramref name="paths"/> as written, as the watcher would, so the next sync verifies them whichever
    ///     request runs it. A hook that credits a session with a file calls this.
    /// </summary>
    public void ReportWritten(IEnumerable<RepoPath> paths)
    {
        foreach (var path in paths)
            _watched.Record(path.Absolute, appearedOrVanished: false);
    }

    public void Dispose()
    {
        _watched.Dispose();
        _blobs.Dispose();
    }
}
