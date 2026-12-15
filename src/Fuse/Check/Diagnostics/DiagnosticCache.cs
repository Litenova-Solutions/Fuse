using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Fuse.Changes;
using Fuse.Check.Analyzers;
using Fuse.Check.Model;
using Fuse.Check.Pipeline;
using Fuse.Identity;
using Fuse.Paths;
using Microsoft.CodeAnalysis;
namespace Fuse.Check.Diagnostics;

/// <summary>
///     The working-tree and baseline diagnostic caches of one collector: each working-tree file's compiler and
///     per-file analyzer errors under the key they were found under, each baseline file's and project's finished
///     errors by baseline generation, and the declaration fingerprints those keys hash. Baseline results whose
///     analyzers finished stay until the baseline changes; a newer baseline generation drops only older keys.
/// </summary>
internal sealed class DiagnosticCache
{
    /// <summary>The most baseline file entries kept; past it the entry used least recently goes.</summary>
    internal const int MaxFileEntries = PlanLimits.MaxDiagnosticFileEntries;

    /// <summary>The most baseline project entries kept; past it the entry used least recently goes.</summary>
    internal const int MaxProjectEntries = PlanLimits.MaxDiagnosticProjectEntries;

    private readonly ConcurrentDictionary<(int Generation, RepoPath Path), BaselineFile> _baselineFiles = new();
    private readonly ConcurrentDictionary<(int Generation, ProjectId Project), IReadOnlyList<CompilerError>> _baselineProjects = new();

    /// <summary>Guards the use order of the kept baseline and working-tree entries, so the entry used least recently is the one that goes.</summary>
    private readonly Lock _cacheLock = new();

    private readonly List<(int Generation, RepoPath Path)> _baselineFileOrder = [];
    private readonly List<(int Generation, ProjectId Project)> _baselineProjectOrder = [];
    private readonly List<DocumentId> _currentFileOrder = [];
    private readonly CompilationAnalyses _analyses;
    private readonly Lock _baselineLock = new();

    /// <summary>How many checks pin each baseline generation; its kept results and analyzer runs go only when the last pin goes.</summary>
    private readonly Dictionary<int, int> _baselinePins = [];
    private volatile int _cachedGeneration = -1;
    private readonly Func<int> _configurationGeneration;

    /// <summary>The compiler and per-file analyzer errors of each working-tree file at the last check that bound it, by the key they were found under.</summary>
    private readonly ConcurrentDictionary<DocumentId, CachedFile> _currentFiles = new();

    /// <summary>The most projects whose declaration fingerprints are kept; past it they are read again.</summary>
    private const int MaxDeclarationFingerprints = 512;

    /// <summary>
    ///     The declaration fingerprint of a project, by the project's state: its semantic version, the version of
    ///     its most recently changed document, its additional documents' text versions and its document counts.
    ///     A project in that state again is not read again for every file of a check, so a body edit, which moves
    ///     only its own project's state, costs at most that one project's fingerprint.
    /// </summary>
    private readonly ConcurrentDictionary<FingerprintKey, string> _declarationFingerprints = new();

    /// <summary>How many declaration fingerprints were computed, counted when a project's declarations are read; a test reads it to see that a state is computed once.</summary>
    private int _fingerprintComputations;

    /// <summary>How many declaration fingerprints have been computed, as against read back from the state cache above.</summary>
    internal int DeclarationFingerprintComputations => Volatile.Read(ref _fingerprintComputations);

    private readonly Lock _configurationLock = new();
    private int _currentFilesGeneration = -1;

    /// <param name="configurationGeneration">Changes whenever project configuration may have changed.</param>
    /// <param name="analyses">The shared compilation-wide analyzer runs, stopped when a cache they belong to goes.</param>
    public DiagnosticCache(Func<int> configurationGeneration, CompilationAnalyses analyses)
    {
        _configurationGeneration = configurationGeneration;
        _analyses = analyses;
    }

    /// <summary>
    ///     Prepares the shared caches for <paramref name="context"/>'s configuration. Projects that loaded again have
    ///     new document ids, so what was kept for the old ones is dropped with them once, however many checks at the
    ///     same time see the new configuration, and the analyzer runs over their old compilations stop when no
    ///     pinned check waits on them.
    /// </summary>
    internal void BeginConfiguration(CheckContext context)
    {
        _ = context;
        var generation = _configurationGeneration();
        lock (_configurationLock)
        {
            if (generation == _currentFilesGeneration)
                return;
            lock (_cacheLock)
            {
                _currentFiles.Clear();
                _currentFileOrder.Clear();
            }

            _declarationFingerprints.Clear();
            _currentFilesGeneration = generation;
            _analyses.StopAll(baseline: false);
            _analyses.StopAll(baseline: true);
        }
    }

    /// <summary>
    ///     Drops the baseline results of generations older than <paramref name="generation"/>, and stops the analyzer
    ///     runs over the baseline when no pinned check waits on them. A generation older than the cached one is a warm
    ///     that started before HEAD moved again, which must not drop what a newer baseline already holds or stop its
    ///     runs. Results are keyed by their generation, so a check pinned to an older baseline computes its own again
    ///     after a drop instead of taking the newer baseline's.
    /// </summary>
    internal void ForgetOlderBaseline(int generation)
    {
        if (generation <= _cachedGeneration)
            return;
        lock (_baselineLock)
        {
            if (generation <= _cachedGeneration)
                return;
            // A generation a check still pins keeps its results and runs: another check ending must not drop
            // what a pinned check is still reading.
            var pinnedOlder = _baselinePins.Keys.Any(g => g < generation);
            lock (_cacheLock)
            {
                foreach (var key in _baselineFiles.Keys.Where(k => k.Generation < generation && !_baselinePins.ContainsKey(k.Generation)).ToList())
                    RemoveBaselineFileLocked(key);
                foreach (var key in _baselineProjects.Keys.Where(k => k.Generation < generation && !_baselinePins.ContainsKey(k.Generation)).ToList())
                    RemoveBaselineProjectLocked(key);
            }
            if (!pinnedOlder)
                _analyses.StopAll(baseline: true);
            _cachedGeneration = generation;
        }
    }

    /// <summary>Counts one check more pinning the baseline of <paramref name="generation"/>.</summary>
    internal void PinBaseline(int generation)
    {
        lock (_baselineLock)
            _baselinePins[generation] = _baselinePins.GetValueOrDefault(generation) + 1;
    }

    /// <summary>
    ///     Drops one check's pin on <paramref name="generation"/>. When its last pin goes, its kept baseline
    ///     results are dropped and, when no generation stays pinned, its baseline analyzer runs stop. The
    ///     stored results on disk stay, so a later check reads HEAD's errors from the store.
    /// </summary>
    internal void ReleaseBaselinePin(int generation)
    {
        lock (_baselineLock)
        {
            if (!_baselinePins.TryGetValue(generation, out var pins))
                return;
            if (pins > 1)
            {
                _baselinePins[generation] = pins - 1;
                return;
            }

            _baselinePins.Remove(generation);
            lock (_cacheLock)
            {
                foreach (var key in _baselineFiles.Keys.Where(k => k.Generation == generation).ToList())
                    RemoveBaselineFileLocked(key);
                foreach (var key in _baselineProjects.Keys.Where(k => k.Generation == generation).ToList())
                    RemoveBaselineProjectLocked(key);
            }
            if (_baselinePins.Count == 0)
                _analyses.StopAll(baseline: true);
        }
    }

    /// <summary>How many checks pin <paramref name="generation"/>'s baseline now; tests read it to see a release is refcounted.</summary>
    internal int BaselinePinCount(int generation)
    {
        lock (_baselineLock)
            return _baselinePins.GetValueOrDefault(generation);
    }

    /// <summary>True when any check pins a baseline generation now.</summary>
    internal bool HasBaselinePins
    {
        get
        {
            lock (_baselineLock)
                return _baselinePins.Count > 0;
        }
    }

    /// <summary>True when <paramref name="generation"/> is the cached baseline generation.</summary>
    internal bool IsCachedGeneration(int generation) => generation == _cachedGeneration;

    /// <summary>
    ///     Releases what a fill or a check built over the baseline of one project: its kept baseline results go, and
    ///     its analyzer runs stop when no pinned check waits on them. The stored results stay, so the next check
    ///     reads them from the store instead of binding HEAD again.
    /// </summary>
    internal void ReleaseBaselineProject(ProjectId project, IReadOnlyList<RepoPath> paths, int generation)
    {
        lock (_cacheLock)
        {
            RemoveBaselineProjectLocked((generation, project));
            foreach (var path in paths)
                RemoveBaselineFileLocked((generation, path));
        }

        _analyses.Release(project, baseline: true);
    }

    /// <summary>
    ///     Releases the kept baseline results and the baseline analyzer runs, when the check that built them ends.
    ///     Runs a pinned check waits on stop when its last pin goes (<see cref="CompilationAnalyses"/>). The stored
    ///     results stay, so a later check reads HEAD's errors from the store.
    /// </summary>
    internal void ReleaseBaseline()
    {
        lock (_cacheLock)
        {
            _baselineFiles.Clear();
            _baselineProjects.Clear();
            _baselineFileOrder.Clear();
            _baselineProjectOrder.Clear();
        }

        _analyses.StopAll(baseline: true);
    }

    /// <summary>True when the baseline file result for <paramref name="generation"/> and <paramref name="path"/> is kept and covers <paramref name="compilationWide"/>.</summary>
    internal bool TryGetBaselineFile(int generation, RepoPath path, bool compilationWide, out IReadOnlyList<CompilerError> errors)
    {
        lock (_cacheLock)
        {
            if (_baselineFiles.TryGetValue((generation, path), out var cached))
            {
                TouchBaselineFileLocked((generation, path));
                if (cached.CompilationWide || !compilationWide)
                {
                    errors = cached.Errors;
                    return true;
                }
            }
        }

        errors = [];
        return false;
    }

    /// <summary>Keeps the baseline file result for <paramref name="generation"/> and <paramref name="path"/>.</summary>
    internal void StoreBaselineFile(int generation, RepoPath path, IReadOnlyList<CompilerError> errors, bool compilationWide)
    {
        lock (_cacheLock)
        {
            var key = (generation, path);
            _baselineFiles[key] = new BaselineFile(errors, compilationWide);
            TouchBaselineFileLocked(key);
            EvictBaselineFilesLocked();
        }
    }

    /// <summary>True when the baseline project result for <paramref name="generation"/> and <paramref name="project"/> is kept.</summary>
    internal bool TryGetBaselineProject(int generation, ProjectId project, out IReadOnlyList<CompilerError> errors)
    {
        lock (_cacheLock)
        {
            if (_baselineProjects.TryGetValue((generation, project), out var cached))
            {
                TouchBaselineProjectLocked((generation, project));
                errors = cached;
                return true;
            }
        }

        errors = [];
        return false;
    }

    /// <summary>Keeps the baseline project result for <paramref name="generation"/> and <paramref name="project"/>.</summary>
    internal void StoreBaselineProject(int generation, ProjectId project, IReadOnlyList<CompilerError> errors)
    {
        lock (_cacheLock)
        {
            var key = (generation, project);
            _baselineProjects[key] = errors;
            TouchBaselineProjectLocked(key);
            EvictBaselineProjectsLocked();
        }
    }

    /// <summary>
    ///     Drops the working-tree results and declaration fingerprints of <paramref name="projects"/> and stops their
    ///     analyzer runs, so an edit to an additional file they read binds them again instead of reusing results
    ///     found under their older additional content.
    /// </summary>
    internal void InvalidateProjects(IEnumerable<ProjectId> projects)
    {
        var ids = projects as IReadOnlyCollection<ProjectId> ?? [.. projects];
        if (ids.Count == 0)
            return;
        lock (_cacheLock)
        {
            foreach (var key in _currentFiles.Keys.Where(k => ids.Contains(k.ProjectId)).ToList())
            {
                _currentFiles.TryRemove(key, out _);
                _currentFileOrder.Remove(key);
            }
        }
        foreach (var key in _declarationFingerprints.Keys.Where(k => ids.Contains(k.Project)).ToList())
            _declarationFingerprints.TryRemove(key, out _);
        foreach (var id in ids)
        {
            _analyses.Release(id, baseline: false);
            _analyses.Release(id, baseline: true);
        }
    }

    /// <summary>True when the working-tree file <paramref name="id"/> is kept under <paramref name="key"/>.</summary>
    internal bool TryGetCurrentFile(DocumentId id, FileKey key, out IReadOnlyList<CompilerError> errors)
    {
        lock (_cacheLock)
        {
            if (_currentFiles.TryGetValue(id, out var cached))
            {
                TouchCurrentFileLocked(id);
                if (cached.Key == key)
                {
                    errors = cached.Errors;
                    return true;
                }
            }
        }

        errors = [];
        return false;
    }

    /// <summary>Keeps the working-tree file <paramref name="id"/>'s errors under <paramref name="key"/>.</summary>
    internal void StoreCurrentFile(DocumentId id, FileKey key, IReadOnlyList<CompilerError> errors)
    {
        lock (_cacheLock)
        {
            _currentFiles[id] = new CachedFile(key, errors);
            TouchCurrentFileLocked(id);
            EvictCurrentFilesLocked();
        }
    }

    /// <summary>Moves a baseline file entry to most recently used. The caller holds <see cref="_cacheLock"/>.</summary>
    private void TouchBaselineFileLocked((int Generation, RepoPath Path) key)
    {
        _baselineFileOrder.Remove(key);
        _baselineFileOrder.Add(key);
    }

    /// <summary>Drops the baseline file entries used least recently past <see cref="MaxFileEntries"/>. The caller holds <see cref="_cacheLock"/>.</summary>
    private void EvictBaselineFilesLocked()
    {
        while (_baselineFiles.Count > MaxFileEntries && _baselineFileOrder.Count > 0)
        {
            var oldest = _baselineFileOrder[0];
            _baselineFileOrder.RemoveAt(0);
            _baselineFiles.TryRemove(oldest, out _);
        }
    }

    /// <summary>Removes one baseline file entry and its place in the use order. The caller holds <see cref="_cacheLock"/>.</summary>
    private void RemoveBaselineFileLocked((int Generation, RepoPath Path) key)
    {
        _baselineFiles.TryRemove(key, out _);
        _baselineFileOrder.Remove(key);
    }

    /// <summary>Moves a baseline project entry to most recently used. The caller holds <see cref="_cacheLock"/>.</summary>
    private void TouchBaselineProjectLocked((int Generation, ProjectId Project) key)
    {
        _baselineProjectOrder.Remove(key);
        _baselineProjectOrder.Add(key);
    }

    /// <summary>Drops the baseline project entries used least recently past <see cref="MaxProjectEntries"/>. The caller holds <see cref="_cacheLock"/>.</summary>
    private void EvictBaselineProjectsLocked()
    {
        while (_baselineProjects.Count > MaxProjectEntries && _baselineProjectOrder.Count > 0)
        {
            var oldest = _baselineProjectOrder[0];
            _baselineProjectOrder.RemoveAt(0);
            _baselineProjects.TryRemove(oldest, out _);
        }
    }

    /// <summary>Removes one baseline project entry and its place in the use order. The caller holds <see cref="_cacheLock"/>.</summary>
    private void RemoveBaselineProjectLocked((int Generation, ProjectId Project) key)
    {
        _baselineProjects.TryRemove(key, out _);
        _baselineProjectOrder.Remove(key);
    }

    /// <summary>Moves a working-tree file entry to most recently used. The caller holds <see cref="_cacheLock"/>.</summary>
    private void TouchCurrentFileLocked(DocumentId id)
    {
        _currentFileOrder.Remove(id);
        _currentFileOrder.Add(id);
    }

    /// <summary>Drops the working-tree file entries used least recently past <see cref="MaxFileEntries"/>. The caller holds <see cref="_cacheLock"/>.</summary>
    private void EvictCurrentFilesLocked()
    {
        while (_currentFiles.Count > MaxFileEntries && _currentFileOrder.Count > 0)
        {
            var oldest = _currentFileOrder[0];
            _currentFileOrder.RemoveAt(0);
            _currentFiles.TryRemove(oldest, out _);
        }
    }

    /// <summary>
    ///     What a working-tree file's compiler and per-file analyzer errors depend on: its text, the declarations of
    ///     its project's reference closure (the project and every project it references, transitively), its
    ///     analyzer configuration, and the project configuration generation. A declaration change in an unrelated
    ///     sibling project this file cannot see does not move the key, so in a swarm many sessions editing one
    ///     solution do not stale each other's reused results. Each closure project's fingerprint is computed once
    ///     for its state (<see cref="DeclarationFingerprintAsync"/>), so this reads only Roslyn's versions for
    ///     the projects whose state an earlier file already fingerprinted. The declarations are read from syntax, as a
    ///     fingerprint of each declaration's identity, surface and parameter lists, because a version taken from
    ///     Roslyn changes when a reference outside the change cone stops being supplied by a summary and becomes
    ///     source again, although no declaration changed: that switch forks the project, and its semantic version
    ///     is the newer of its declarations' version and the forked project's own version. A change inside a
    ///     method body leaves the fingerprint as it is, and a declaration change inside the closure moves it.
    ///     Null when a closure project's declarations cannot be read, so its files are bound rather than reused.
    /// </summary>
    /// <param name="document">The file to key.</param>
    /// <param name="context">The check asking; its shared solution hash is not used, because the closure hash is per document.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    internal async Task<FileKey?> KeyAsync(Document document, CheckContext context, CancellationToken cancellationToken)
    {
        _ = context;
        var text = await document.GetTextAsync(cancellationToken).ConfigureAwait(false);
        var hash = new HashCode();
        foreach (var project in ClosureProjects(document.Project).OrderBy(p => p.Id.Id.ToString("N"), StringComparer.Ordinal))
        {
            hash.Add(project.Id);
            if (await DeclarationFingerprintAsync(project, cancellationToken).ConfigureAwait(false) is not { } fingerprint)
                return null;
            hash.Add(fingerprint, StringComparer.Ordinal);
        }

        // The analyzer configuration of this file's own project for this file's tree: the per-file options an
        // editorconfig raises or lowers severities through, which no project reference carries.
        if (await document.GetSyntaxTreeAsync(cancellationToken).ConfigureAwait(false) is { } tree)
        {
            var options = document.Project.AnalyzerOptions.AnalyzerConfigOptionsProvider.GetOptions(tree);
            foreach (var key in options.Keys.Order(StringComparer.Ordinal))
            {
                hash.Add(key, StringComparer.Ordinal);
                hash.Add(options.TryGetValue(key, out var value) ? value : "", StringComparer.Ordinal);
            }
        }

        return new FileKey(Convert.ToHexString(text.GetChecksum().AsSpan()), hash.ToHashCode(), _configurationGeneration());
    }

    /// <summary><paramref name="root"/> and every project it references, transitively, in the solution held.</summary>
    private static List<Project> ClosureProjects(Project root)
    {
        var solution = root.Solution;
        var seen = new HashSet<ProjectId>();
        var projects = new List<Project>();
        var pending = new Stack<Project>([root]);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (!seen.Add(current.Id))
                continue;
            projects.Add(current);
            foreach (var reference in current.ProjectReferences)
            {
                if (solution.GetProject(reference.ProjectId) is { } referenced)
                    pending.Push(referenced);
            }
        }

        return projects;
    }

    /// <summary>
    ///     The declaration fingerprint of <paramref name="project"/> in its current state, computed once for that
    ///     state and read back for every later file keyed while the project stays in it. Null when its
    ///     declarations cannot be read, which the caller treats as no reuse for its files.
    /// </summary>
    private async Task<string?> DeclarationFingerprintAsync(Project project, CancellationToken cancellationToken)
    {
        try
        {
            // The project's state, read from Roslyn's versions alone: no document text is read and no syntax is
            // walked for a project whose state an earlier file of this or an earlier check already fingerprinted.
            var key = new FingerprintKey(
                project.Id,
                await project.GetSemanticVersionAsync(cancellationToken).ConfigureAwait(false),
                await project.GetLatestDocumentVersionAsync(cancellationToken).ConfigureAwait(false),
                await AdditionalStampAsync(project, cancellationToken).ConfigureAwait(false));
            if (_declarationFingerprints.TryGetValue(key, out var kept))
                return kept;
            var fingerprint = await DeclarationFingerprintCoreAsync(project, cancellationToken).ConfigureAwait(false);
            if (fingerprint is null)
                return null;
            Interlocked.Increment(ref _fingerprintComputations);
            if (_declarationFingerprints.Count > MaxDeclarationFingerprints)
                _declarationFingerprints.Clear();
            _declarationFingerprints[key] = fingerprint;
            return fingerprint;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    ///     What a project's additional documents and analyzer configuration add to its state: their ids and text
    ///     versions, which a source generator reads, the document counts, which an added or removed file moves
    ///     even when its text declares nothing, and the global analyzer config options, which an editorconfig or
    ///     globalconfig edit moves.
    /// </summary>
    private static async Task<int> AdditionalStampAsync(Project project, CancellationToken cancellationToken)
    {
        var stamp = new HashCode();
        stamp.Add(project.Documents.Count());
        stamp.Add(project.AdditionalDocuments.Count());
        foreach (var document in project.AdditionalDocuments)
        {
            stamp.Add(document.Id);
            stamp.Add(await document.GetTextVersionAsync(cancellationToken).ConfigureAwait(false));
        }

        var global = project.AnalyzerOptions.AnalyzerConfigOptionsProvider.GlobalOptions;
        foreach (var key in global.Keys.Order(StringComparer.Ordinal))
        {
            stamp.Add(key, StringComparer.Ordinal);
            stamp.Add(global.TryGetValue(key, out var value) ? value : "", StringComparer.Ordinal);
        }

        foreach (var additional in project.AnalyzerOptions.AdditionalFiles)
            stamp.Add(additional.Path, StringComparer.Ordinal);

        return stamp.ToHashCode();
    }

    /// <summary>
    ///     The declarations <paramref name="project"/> holds now: every declaration's identity, surface and
    ///     parameter lists, over its documents and its source-generated documents in path order, hashed. A
    ///     default value or a constant is part of it, because callers inline them. Null when a document has no
    ///     path or its declarations cannot be read.
    /// </summary>
    private static async Task<string?> DeclarationFingerprintCoreAsync(Project project, CancellationToken cancellationToken)
    {
        var documents = project.Documents.ToList();
        documents.AddRange(await project.GetSourceGeneratedDocumentsAsync(cancellationToken).ConfigureAwait(false));
        if (documents.Any(d => d.FilePath is null))
            return null;
        documents = [.. documents.OrderBy(d => d.FilePath, StringComparer.Ordinal)];
        var builder = new StringBuilder();
        foreach (var document in documents)
        {
            if (await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false) is not { } root)
                return null;
            foreach (var declaration in FileDeclarations.Of(root).All)
            {
                builder.Append(declaration.Key).Append('\n');
                builder.Append(declaration.Surface ?? "<none>").Append('\n');
                foreach (var part in declaration.Parts)
                    builder.Append(FileDeclarations.FlatParameters(part)).Append('\n');
            }

            builder.Append('\0');
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    /// <summary>HEAD's errors in one file from a run whose analyzers finished, and whether that run included the compilation-wide analyzers.</summary>
    private sealed record BaselineFile(IReadOnlyList<CompilerError> Errors, bool CompilationWide);

    /// <summary>What a working-tree file's errors were found under: its text's checksum, a hash of its project closure's declaration fingerprints and analyzer configuration, and the configuration generation.</summary>
    internal sealed record FileKey(string Checksum, int Declarations, int Configuration);

    /// <summary>One project's state, which its declaration fingerprint is computed once for: the project, its semantic version, the version of its most recently changed document and a stamp of its additional documents and document counts.</summary>
    private readonly record struct FingerprintKey(ProjectId Project, VersionStamp Semantic, VersionStamp Latest, int Additional);

    /// <summary>A working-tree file's compiler and per-file analyzer errors, and the key they were found under.</summary>
    private sealed record CachedFile(FileKey Key, IReadOnlyList<CompilerError> Errors);
}
