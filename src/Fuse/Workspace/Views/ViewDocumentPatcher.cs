using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using Fuse.Graph;
using Fuse.Paths;
using Fuse.Repo.Tracking;
using Fuse.Workspace.Blueprints;
using Fuse.Workspace.Generations;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
namespace Fuse.Workspace.Views;

/// <summary>
///     The document content of the views: reading disk text and HEAD text, patching documents and generated
///     documents into a solution, cloning solutions for transient baselines, and remembering the touched and
///     generated files a rebuild applies again. <see cref="SolutionViews"/> owns the views and calls here for
///     every file it applies.
/// </summary>
internal sealed class ViewDocumentPatcher
{
    /// <summary>
    ///     Roslyn's batched <c>WithDocumentTexts</c> on <see cref="Solution"/>. It is internal to
    ///     <c>Microsoft.CodeAnalysis.Workspaces</c>, so it is invoked by reflection once per batch; the
    ///     per-document setter is the fallback when a future Roslyn removes it.
    /// </summary>
    private static readonly MethodInfo? BatchedDocumentTexts =
        typeof(Solution).GetMethod("WithDocumentTexts", BindingFlags.NonPublic | BindingFlags.Instance);

    private readonly RepoRoot _root;
    private readonly ChangeTracker _tracker;
    private readonly ProjectLoader _projects;
    private readonly HashSet<RepoPath> _touched = [];
    private readonly Lock _touchedLock = new();

    /// <summary>
    ///     Each generated file of the views (<see cref="GeneratedFiles"/>), with the length and last write time it had when
    ///     its content was last applied to both views.
    /// </summary>
    private readonly ConcurrentDictionary<RepoPath, (long Length, DateTime WrittenUtc)> _generated = new();

    /// <summary>
    ///     The documents of the views that lie in a <c>bin</c> or <c>obj</c> folder of their project: files a build
    ///     generates, such as an API client or <c>GlobalUsings.g.cs</c>. They are found again whenever the views are
    ///     derived.
    /// </summary>
    private List<RepoPath> _generatedFiles = [];

    /// <summary>
    ///     The content of each generated file that differed from what the loader read for it, as last applied, so a view
    ///     derived again from the loader gets it back without reading the file again.
    /// </summary>
    private readonly ConcurrentDictionary<RepoPath, SourceText> _rewritten = new();

    public ViewDocumentPatcher(RepoRoot root, ChangeTracker tracker, ProjectLoader projects)
    {
        _root = root;
        _tracker = tracker;
        _projects = projects;
    }

    /// <summary>
    ///     Reads file bytes as source text: UTF-8 unless a byte order mark names another encoding, with a SHA-256
    ///     checksum. A file that looks binary is read as text rather than refused, so one odd file cannot fail a request.
    /// </summary>
    public static SourceText Decode(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        return SourceText.From(stream, Encoding.UTF8, SourceHashAlgorithm.Sha256, throwIfBinaryDetected: false);
    }

    /// <summary>Returns the file's HEAD content as source text, or null when the file is new.</summary>
    internal SourceText? HeadText(RepoPath path)
    {
        var bytes = _tracker.ReadHead(path);
        return bytes is null ? null : Decode(bytes);
    }

    /// <summary>
    ///     Returns the file's content at <paramref name="head"/> as source text, or null when the file is new
    ///     there. The read goes through the tracker's long-lived blob reader at the given head, so a pinned
    ///     generation keeps answering from the HEAD it was published at after HEAD moves.
    /// </summary>
    internal SourceText? HeadText(RepoPath path, string? head)
    {
        if (head is null)
            return null;
        if (string.Equals(head, _tracker.Head, StringComparison.Ordinal))
            return HeadText(path);
        var bytes = _tracker.ReadHeadAt(path, head);
        return bytes is null ? null : Decode(bytes);
    }

    /// <summary>The files of the documents, additional documents and analyzer config documents <paramref name="current"/> holds under <paramref name="directory"/>.</summary>
    internal IEnumerable<RepoPath> FilesUnder(Solution current, RepoPath directory) =>
        current.Projects.SelectMany(p => p.Documents.Concat<TextDocument>(p.AdditionalDocuments).Concat(p.AnalyzerConfigDocuments))
            .Select(d => d.FilePath)
            .OfType<string>()
            .Where(directory.Encloses)
            .Select(f => _root.PathOf(f));

    /// <summary>
    ///     Remembers paths whose content may differ from what the loader read, so every later rebuild applies them
    ///     again. A path stays remembered after it matches HEAD again, because the loader may still hold its older
    ///     content.
    /// </summary>
    internal void Touch(IEnumerable<RepoPath> paths)
    {
        lock (_touchedLock)
            _touched.UnionWith(paths);
    }

    /// <summary>
    ///     How many touched paths are churn: touched once but no longer changed from HEAD. A changed path is applied
    ///     again by every rebuild whether or not it is touched, so only churn grows what a rebuild re-applies beyond the
    ///     changed set, and only churn counts against <see cref="SolutionViews.MaxTouchedPaths"/>.
    /// </summary>
    internal int ChurnCount
    {
        get
        {
            lock (_touchedLock)
                return _touched.Count(path => !_tracker.IsChanged(path));
        }
    }

    /// <summary>Empties the touched set. Called only when the projects are evaluated again, which reopens them from disk.</summary>
    internal void ResetTouched()
    {
        lock (_touchedLock)
            _touched.Clear();
    }

    internal List<RepoPath> TouchedAndChangedPaths()
    {
        List<RepoPath> touched;
        lock (_touchedLock)
            touched = [.. _touched];
        // A changed additional file is no source, so the tracker changed set leaves it out; a rebuild still gives the
        // baseline its HEAD text, or a project loaded after the edit would hold the edited text in both views.
        var additional = _projects.Graph is { } graph ? _tracker.NonSources.Where(graph.IsAdditionalFile) : [];
        return [.. touched.Concat(_tracker.Changed).Concat(additional).Concat(ChangedAnalyzerConfigPaths()).Distinct()];
    }

    /// <summary>The custom analyzer config documents of the loaded projects that differ from HEAD.</summary>
    internal List<RepoPath> ChangedAnalyzerConfigPaths()
    {
        if (_projects.Solution is not { } solution)
            return [];
        var paths = new HashSet<RepoPath>();
        foreach (var project in solution.Projects)
        {
            foreach (var doc in project.AnalyzerConfigDocuments)
            {
                if (doc.FilePath is { } file && _root.Contains(file) && !PathRules.IsBuildOutput(_root.Path, file))
                    paths.Add(_root.PathOf(file));
            }
        }

        // A custom config the load never surfaced as a document (such as one named by an
        // EditorConfigFiles item) is still patched from the graph's list, so its edited
        // options reach the analyzers on a rebuild like the view documents do.
        foreach (var config in _projects.Graph.Projects.SelectMany(p => p.AnalyzerConfigFiles))
            paths.Add(config);

        return [.. paths.Where(AnalyzerConfigDiffersFromHead)];
    }

    /// <summary>
    ///     True when an analyzer config file differs from HEAD: non-source files tracked by the change tracker,
    ///     or project-extension config files (<c>.editorconfig</c>, <c>.globalconfig</c>) whose disk bytes differ from HEAD.
    /// </summary>
    internal bool AnalyzerConfigDiffersFromHead(RepoPath path)
    {
        if (PathRules.IsBuildOutputPath(path))
            return false;
        if (_tracker.NonSources.Contains(path))
            return true;
        var head = _tracker.ReadHead(path);
        var exists = File.Exists(path.Absolute);
        if (!exists)
            return head is not null;
        if (head is null)
            return true;
        try
        {
            return !SharedRead.AllBytes(path.Absolute).AsSpan().SequenceEqual(head);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal Task<Solution> WithDiskContentAsync(Solution solution, RepoPath path, CancellationToken cancellationToken)
    {
        SourceText? text = null;
        try
        {
            if (File.Exists(path.Absolute))
                text = Decode(SharedRead.AllBytes(path.Absolute));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Task.FromResult(solution);
        }

        return WithContentAsync(solution, path, text, cancellationToken);
    }

    internal Task<Solution> WithHeadContentAsync(Solution solution, RepoPath path, CancellationToken cancellationToken) =>
        WithContentAsync(solution, path, HeadText(path), cancellationToken);

    /// <summary>Makes every document for <paramref name="path"/> hold its content at <paramref name="head"/>.</summary>
    internal Task<Solution> WithHeadContentAsync(Solution solution, RepoPath path, string? head, CancellationToken cancellationToken) =>
        WithContentAsync(solution, path, HeadText(path, head), cancellationToken);

    /// <summary>
    ///     Makes every document for <paramref name="path"/> hold <paramref name="text"/>, adding or removing
    ///     documents as needed. Documents, additional documents and custom analyzer config documents are all
    ///     patched, each with its own text setter, so an edit to a file a project passes to its analyzers as an
    ///     <c>EditorConfigFiles</c> item reaches the analyzers in both views.
    /// </summary>
    /// <remarks>A document that already holds the same content is left alone, so its compilation stays cached.</remarks>
    internal async Task<Solution> WithContentAsync(Solution solution, RepoPath path, SourceText? text, CancellationToken cancellationToken)
    {
        // GetDocumentIdsWithFilePath does not promise analyzer config documents, so their ids are unioned in.
        var analyzerIds = solution.Projects
            .SelectMany(p => p.AnalyzerConfigDocuments)
            .Where(d => d.FilePath is not null && path.Matches(d.FilePath))
            .Select(d => d.Id)
            .ToList();
        var ids = solution.GetDocumentIdsWithFilePath(path.Absolute).Concat(analyzerIds).Distinct().ToList();
        if (text is null)
        {
            foreach (var id in ids)
            {
                solution = solution.GetDocument(id) is not null ? solution.RemoveDocument(id)
                    : solution.GetAdditionalDocument(id) is not null ? solution.RemoveAdditionalDocument(id)
                    : solution.GetAnalyzerConfigDocument(id) is not null ? solution.RemoveAnalyzerConfigDocument(id)
                    : solution;
            }

            return solution;
        }

        if (ids.Count > 0)
        {
            // The regular documents change in one batched WithDocumentTexts, so a path several projects own
            // builds one new solution instead of one per owning project; the additional and analyzer config
            // documents have no batched setter and change one at a time.
            var documentUpdates = new List<(DocumentId, SourceText)>();
            foreach (var id in ids)
            {
                TextDocument? existing = solution.GetDocument(id) ?? solution.GetAdditionalDocument(id) ?? solution.GetAnalyzerConfigDocument(id);
                if (existing is null)
                    continue;
                var existingText = await existing.GetTextAsync(cancellationToken).ConfigureAwait(false);
                if (existingText.ContentEquals(text))
                    continue;
                if (solution.GetDocument(id) is not null)
                    documentUpdates.Add((id, text));
                else if (solution.GetAdditionalDocument(id) is not null)
                    solution = solution.WithAdditionalDocumentText(id, text, PreservationMode.PreserveIdentity);
                else if (solution.GetAnalyzerConfigDocument(id) is not null)
                    solution = solution.WithAnalyzerConfigDocumentText(id, text, PreservationMode.PreserveIdentity);
            }

            return documentUpdates.Count == 0 ? solution : WithDocumentsBatched(solution, documentUpdates);
        }

        return AddDocuments(solution, path, text);
    }

    /// <summary>Adds a document for a path <paramref name="solution"/> holds none for, in every project that owns it.</summary>
    private Solution AddDocuments(Solution solution, RepoPath path, SourceText text)
    {
        var isCSharp = path.Absolute.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);
        // A new additional file is owned only as an additional file, which OwnersOf leaves out.
        var graph = _projects.Graph;
        IReadOnlyList<ProjectNode> owners = graph.OwnersOf(path);
        if (graph.IsAdditionalFile(path))
            owners = [.. owners.Concat(graph.AdditionalFileOwnersOf(path)).DistinctBy(p => p.Path)];
        var isAnalyzerConfig = IsAnalyzerConfigPath(path);
        if (isAnalyzerConfig && owners.Count == 0)
            owners = [.. graph.Projects.Where(p => p.AnalyzerConfigFiles.Contains(path))];
        foreach (var owner in owners)
        {
            foreach (var project in RepoWorkspace.ProjectsFor(solution, owner).ToList())
            {
                var directory = Path.GetDirectoryName(path.Absolute);
                if (directory is null)
                    throw new InvalidOperationException("A document path has no directory: " + path.Absolute + ".");
                var folders = Path.GetRelativePath(owner.Directory.Absolute, directory)
                    .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries)
                    .Where(f => f != ".")
                    .ToArray();
                if (isCSharp)
                {
                    solution = solution.AddDocument(DocumentId.CreateNewId(project.Id, path.Absolute), path.FileName, text, folders, path.Absolute);
                }
                else if (isAnalyzerConfig)
                {
                    solution = solution.AddAnalyzerConfigDocument(DocumentId.CreateNewId(project.Id, path.Absolute), path.FileName, text, folders, path.Absolute);
                }
                else
                {
                    solution = solution.AddAdditionalDocument(DocumentId.CreateNewId(project.Id, path.Absolute), path.FileName, text, folders, path.Absolute);
                }
            }
        }

        return solution;
    }

    /// <summary>
    ///     Applies every regular document update to <paramref name="solution"/> in one batched call, so the
    ///     updates build a single new solution. An exception the batched call throws reaches the caller as
    ///     itself, not wrapped by the reflection invoke.
    /// </summary>
    private static Solution WithDocumentsBatched(Solution solution, List<(DocumentId, SourceText)> updates)
    {
        if (BatchedDocumentTexts is null)
        {
            foreach (var (id, text) in updates)
                solution = solution.WithDocumentText(id, text, PreservationMode.PreserveIdentity);
            return solution;
        }

        try
        {
            var texts = ImmutableArray.CreateRange(updates.Select(update => (update.Item1, update.Item2)));
            return (Solution)BatchedDocumentTexts.Invoke(solution, [texts, PreservationMode.PreserveIdentity])!;
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            throw;
        }
    }

    /// <summary>
    ///     Makes every document for each entry hold its text, as <see cref="WithContentAsync"/> does for one
    ///     path, but gathers the regular document updates of every entry into one batched
    ///     <c>WithDocumentTexts</c>, so applying thousands of paths builds one new solution
    ///     instead of one per file. An entry that is skipped leaves its documents as they are. A repeated
    ///     path keeps its last entry, as applying the entries in turn would leave it.
    /// </summary>
    private async Task<Solution> WithTextsAsync(Solution solution, IReadOnlyList<(RepoPath Path, SourceText? Text, bool Skip)> entries, CancellationToken cancellationToken)
    {
        var byPath = new Dictionary<RepoPath, (SourceText? Text, bool Skip)>();
        var ordered = new List<RepoPath>();
        foreach (var (entryPath, entryText, entrySkip) in entries)
        {
            if (!byPath.ContainsKey(entryPath))
                ordered.Add(entryPath);
            byPath[entryPath] = (entryText, entrySkip);
        }

        var documentUpdates = new List<(DocumentId, SourceText)>();
        var additionalUpdates = new List<(DocumentId Id, SourceText Text)>();
        var analyzerUpdates = new List<(DocumentId Id, SourceText Text)>();
        var removals = new List<DocumentId>();
        var adds = new List<(RepoPath Path, SourceText Text)>();
        foreach (var entryPath in ordered)
        {
            var (text, skip) = byPath[entryPath];
            if (skip)
                continue;
            var analyzerIds = solution.Projects
                .SelectMany(p => p.AnalyzerConfigDocuments)
                .Where(d => d.FilePath is not null && entryPath.Matches(d.FilePath))
                .Select(d => d.Id)
                .ToList();
            var ids = solution.GetDocumentIdsWithFilePath(entryPath.Absolute).Concat(analyzerIds).Distinct().ToList();
            if (text is null)
            {
                removals.AddRange(ids);
                continue;
            }

            if (ids.Count == 0)
            {
                adds.Add((entryPath, text));
                continue;
            }

            foreach (var id in ids)
            {
                TextDocument? existing = solution.GetDocument(id) ?? solution.GetAdditionalDocument(id) ?? solution.GetAnalyzerConfigDocument(id);
                if (existing is null)
                    continue;
                var existingText = await existing.GetTextAsync(cancellationToken).ConfigureAwait(false);
                if (existingText.ContentEquals(text))
                    continue;
                if (solution.GetDocument(id) is not null)
                    documentUpdates.Add((id, text));
                else if (solution.GetAdditionalDocument(id) is not null)
                    additionalUpdates.Add((id, text));
                else if (solution.GetAnalyzerConfigDocument(id) is not null)
                    analyzerUpdates.Add((id, text));
            }
        }

        if (documentUpdates.Count > 0)
            solution = WithDocumentsBatched(solution, documentUpdates);
        foreach (var (id, text) in additionalUpdates)
            solution = solution.WithAdditionalDocumentText(id, text, PreservationMode.PreserveIdentity);
        foreach (var (id, text) in analyzerUpdates)
            solution = solution.WithAnalyzerConfigDocumentText(id, text, PreservationMode.PreserveIdentity);
        foreach (var id in removals)
        {
            solution = solution.GetDocument(id) is not null ? solution.RemoveDocument(id)
                : solution.GetAdditionalDocument(id) is not null ? solution.RemoveAdditionalDocument(id)
                : solution.GetAnalyzerConfigDocument(id) is not null ? solution.RemoveAnalyzerConfigDocument(id)
                : solution;
        }

        foreach (var (addPath, addText) in adds)
            solution = AddDocuments(solution, addPath, addText);
        return solution;
    }

    /// <summary>The entries that hold each path's HEAD text, for <see cref="WithTextsAsync"/>.</summary>
    private List<(RepoPath Path, SourceText? Text, bool Skip)> HeadEntries(IEnumerable<RepoPath> paths)
    {
        var entries = new List<(RepoPath Path, SourceText? Text, bool Skip)>();
        foreach (var path in paths)
            entries.Add((path, HeadText(path), false));
        return entries;
    }

    /// <summary>
    ///     The text of the file at <paramref name="path"/> on disk, or null when it does not exist.
    ///     <paramref name="readable"/> is false when the file could not be read, so the caller leaves its
    ///     documents as they are instead of removing them.
    /// </summary>
    private static SourceText? DiskText(RepoPath path, out bool readable)
    {
        readable = true;
        try
        {
            return File.Exists(path.Absolute) ? Decode(SharedRead.AllBytes(path.Absolute)) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            readable = false;
            return null;
        }
    }

    /// <summary>True when <paramref name="path"/> names an option file a project can pass as an <c>EditorConfigFiles</c> item.</summary>
    private static bool IsAnalyzerConfigPath(RepoPath path) =>
        path.FileName.EndsWith(".editorconfig", StringComparison.OrdinalIgnoreCase)
        || path.FileName.EndsWith(".globalconfig", StringComparison.OrdinalIgnoreCase);

    /// <summary>The documents of <paramref name="solution"/> that lie in a <c>bin</c> or <c>obj</c> folder of their project.</summary>
    internal List<RepoPath> GeneratedFiles(Solution solution)
    {
        var result = new HashSet<RepoPath>();
        foreach (var project in solution.Projects)
        {
            if (Path.GetDirectoryName(project.FilePath) is not { } directory)
                continue;
            foreach (var document in project.Documents)
            {
                if (document.FilePath is { } file && Path.IsPathRooted(file) && PathRules.IsBuildOutput(directory, file))
                    result.Add(_root.PathOf(file));
            }
        }

        return [.. result];
    }

    /// <summary>Remembers the generated files found in <paramref name="solution"/> and returns them.</summary>
    internal List<RepoPath> RefreshGeneratedFiles(Solution solution)
    {
        _generatedFiles = GeneratedFiles(solution);
        return _generatedFiles;
    }

    /// <summary>Empties the generated file stamps and contents, but keeps the touched set.</summary>
    internal void ClearDocumentState()
    {
        _generatedFiles = [];
        _generated.Clear();
        _rewritten.Clear();
    }

    /// <summary>True when generated files were found in the views and their contents are applied on every sync.</summary>
    internal bool HasGeneratedFiles => _generatedFiles.Count > 0;

    /// <summary>
    ///     Applies the rewritten contents kept for the generated files to <paramref name="current"/> and
    ///     <paramref name="baseline"/>, so a view derived again from the loader gets them back without reading
    ///     the files again.
    /// </summary>
    internal async Task<(Solution Current, Solution Baseline)> ApplyRewrittenAsync(Solution current, Solution baseline, CancellationToken cancellationToken)
    {
        var entries = new List<(RepoPath Path, SourceText? Text, bool Skip)>();
        foreach (var path in _generatedFiles)
        {
            if (_rewritten.TryGetValue(path, out var text))
                entries.Add((path, text, false));
        }

        if (entries.Count == 0)
            return (current, baseline);
        current = await WithTextsAsync(current, entries, cancellationToken).ConfigureAwait(false);
        baseline = await WithTextsAsync(baseline, entries, cancellationToken).ConfigureAwait(false);
        return (current, baseline);
    }

    /// <summary>
    ///     Applies each path's disk content to <paramref name="sourceCurrent"/> and its HEAD content to
    ///     <paramref name="sourceBaseline"/>, remembering each path as touched. The baseline is returned unchanged
    ///     when <paramref name="baselineShed"/> holds.
    /// </summary>
    internal async Task<(Solution Current, Solution Baseline, bool BaselineChanged)> ApplyPatchAsync(Solution sourceCurrent, Solution sourceBaseline, bool baselineShed, IReadOnlyCollection<RepoPath> paths, CancellationToken cancellationToken)
    {
        var currentEntries = new List<(RepoPath Path, SourceText? Text, bool Skip)>(paths.Count);
        foreach (var path in paths)
        {
            lock (_touchedLock)
                _touched.Add(path);
            var diskText = DiskText(path, out var readable);
            currentEntries.Add((path, diskText, !readable));
        }

        var current = await WithTextsAsync(sourceCurrent, currentEntries, cancellationToken).ConfigureAwait(false);
        var baseline = baselineShed
            ? sourceBaseline
            : await WithTextsAsync(sourceBaseline, HeadEntries(paths), cancellationToken).ConfigureAwait(false);
        return (current, baseline, !baselineShed && !ReferenceEquals(baseline, sourceBaseline));
    }

    /// <summary>
    ///     Applies the content of each generated file that a build wrote since its content was last applied to
    ///     <paramref name="sourceCurrent"/> and <paramref name="sourceBaseline"/>. A file that is missing or being
    ///     written stays as it was, and the next request reads it.
    /// </summary>
    internal async Task<(Solution Current, Solution Baseline, List<(RepoPath Path, SourceText Text)> Applied, bool BaselineChanged)> ApplyGeneratedAsync(Solution sourceCurrent, Solution sourceBaseline, bool baselineShed, CancellationToken cancellationToken)
    {
        var applied = new List<(RepoPath Path, SourceText Text)>();
        if (_generatedFiles.Count == 0)
            return (sourceCurrent, sourceBaseline, applied, false);
        var current = sourceCurrent;
        var baseline = sourceBaseline;
        foreach (var path in _generatedFiles)
        {
            SourceText text;
            (long, DateTime) stamp;
            try
            {
                var file = new FileInfo(path.Absolute);
                if (!file.Exists)
                    continue;
                stamp = (file.Length, file.LastWriteTimeUtc);
                if (_generated.TryGetValue(path, out var known) && known == stamp)
                    continue;
                text = Decode(SharedRead.AllBytes(path.Absolute));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            _generated[path] = stamp;
            var previous = current;
            current = await WithContentAsync(current, path, text, cancellationToken).ConfigureAwait(false);
            if (!baselineShed)
                baseline = await WithContentAsync(baseline, path, text, cancellationToken).ConfigureAwait(false);
            if (!ReferenceEquals(previous, current))
                _rewritten[path] = text;
            applied.Add((path, text));
        }

        return (current, baseline, applied, !baselineShed && !ReferenceEquals(baseline, sourceBaseline));
    }

    internal static Solution CloneUncompiled(Solution source)
    {
        var workspace = new AdhocWorkspace();
        var projects = new List<ProjectInfo>(source.ProjectIds.Count);
        foreach (var project in source.Projects)
            projects.Add(CopyProjectInfoSync(project));
        return workspace.AddSolution(SolutionInfo.Create(SolutionId.CreateNewId(), VersionStamp.Create(), projects: projects));
    }

    internal async Task<Solution> CloneSolutionAsync(Solution source, bool applyHeadTexts, CancellationToken cancellationToken)
    {
        var workspace = new AdhocWorkspace();
        var projects = new List<ProjectInfo>(source.ProjectIds.Count);
        foreach (var project in source.Projects)
            projects.Add(await CopyProjectInfoAsync(project, cancellationToken).ConfigureAwait(false));
        var cloned = workspace.AddSolution(SolutionInfo.Create(SolutionId.CreateNewId(), VersionStamp.Create(), projects: projects));
        if (applyHeadTexts)
            cloned = await WithTextsAsync(cloned, HeadEntries(TouchedAndChangedPaths()), cancellationToken).ConfigureAwait(false);

        return cloned;
    }

    internal async Task<TransientBaseline> CloneClosureIntoTransientAsync(
        Solution source,
        IReadOnlyCollection<ProjectId> roots,
        bool applyHeadTexts,
        CancellationToken cancellationToken)
    {
        var closure = new HashSet<ProjectId>();
        var queue = new Queue<ProjectId>(roots);
        while (queue.Count > 0)
        {
            var id = queue.Dequeue();
            if (!closure.Add(id) || source.GetProject(id) is not { } project)
                continue;
            foreach (var reference in project.ProjectReferences)
                queue.Enqueue(reference.ProjectId);
        }

        var workspace = new AdhocWorkspace();
        try
        {
            var projects = new List<ProjectInfo>(closure.Count);
            foreach (var id in closure)
            {
                if (source.GetProject(id) is { } project)
                    projects.Add(await CopyProjectInfoAsync(project, cancellationToken).ConfigureAwait(false));
            }

            var cloned = workspace.AddSolution(SolutionInfo.Create(SolutionId.CreateNewId(), VersionStamp.Create(), projects: projects));
            if (applyHeadTexts)
                cloned = await WithTextsAsync(cloned, HeadEntries(TouchedAndChangedPaths()), cancellationToken).ConfigureAwait(false);

            return new TransientBaseline(workspace, cloned);
        }
        catch
        {
            workspace.Dispose();
            throw;
        }
    }

    /// <summary>
    ///     Builds a transient HEAD compilation view for <paramref name="projects"/> and their transitive dependencies
    ///     directly from git HEAD blobs so a BaselineStore miss can compile on demand and release 100% of baseline
    ///     Roslyn compilations on disposal.
    /// </summary>
    internal async Task<TransientBaseline> BuildTransientBaselineAsync(Solution? sourceCurrent, IReadOnlyCollection<ProjectNode> projects, CancellationToken cancellationToken)
    {
        if (_projects.Graph is { } graph && _projects.ActiveBlueprint is { } blueprint && _projects.IsLoadedFromBlueprint)
        {
            var closure = projects.SelectMany(graph.ClosureOf).DistinctBy(p => p.Path).ToList();
            if (closure.Count > 0 && blueprint.Covers(_root, closure, allowZeroRestore: _projects.IsUsingZeroRestoreBlueprint))
            {
                var transient = new BlueprintWorkspace(_projects.ResourceCache);
                try
                {
                    var changedSet = new HashSet<RepoPath>(_tracker.Changed);
                    transient.LoadProjects(_root, graph, blueprint, closure, _tracker.Head, changedSet);
                    var solution = transient.Solution;
                    solution = await WithTextsAsync(solution, HeadEntries(TouchedAndChangedPaths()), cancellationToken).ConfigureAwait(false);
                    return new TransientBaseline(transient, solution);
                }
                catch
                {
                    transient.Dispose();
                    throw;
                }
            }
        }

        if (sourceCurrent is { } source && _projects.Graph is { } activeGraph)
        {
            var projectIds = projects
                .SelectMany(activeGraph.ClosureOf)
                .SelectMany(node => RepoWorkspace.ProjectsFor(source, node))
                .Select(p => p.Id)
                .Distinct()
                .ToList();
            return await CloneClosureIntoTransientAsync(source, projectIds, applyHeadTexts: true, cancellationToken).ConfigureAwait(false);
        }

        var empty = new AdhocWorkspace();
        return new TransientBaseline(empty, empty.CurrentSolution);
    }

    private static ProjectInfo CopyProjectInfoSync(Project project) =>
        CreateProjectInfo(
            project,
            CopyTextDocumentsSync(project.Documents, isSource: true),
            CopyTextDocumentsSync(project.AdditionalDocuments, isSource: false),
            CopyTextDocumentsSync(project.AnalyzerConfigDocuments, isSource: false));

    private static async Task<ProjectInfo> CopyProjectInfoAsync(Project project, CancellationToken cancellationToken) =>
        CreateProjectInfo(
            project,
            await CopyTextDocumentsAsync(project.Documents, isSource: true, cancellationToken).ConfigureAwait(false),
            await CopyTextDocumentsAsync(project.AdditionalDocuments, isSource: false, cancellationToken).ConfigureAwait(false),
            await CopyTextDocumentsAsync(project.AnalyzerConfigDocuments, isSource: false, cancellationToken).ConfigureAwait(false));

    private static List<DocumentInfo> CopyTextDocumentsSync(IEnumerable<TextDocument> documents, bool isSource)
    {
        var result = new List<DocumentInfo>();
        foreach (var doc in documents)
        {
            var text = doc.TryGetText(out var loaded) ? loaded : doc.GetTextAsync().GetAwaiter().GetResult();
            var version = doc.GetTextVersionAsync().GetAwaiter().GetResult();
            result.Add(ToDocumentInfo(doc, isSource && doc is Document source ? source.SourceCodeKind : SourceCodeKind.Regular, text, version));
        }

        return result;
    }

    private static async Task<List<DocumentInfo>> CopyTextDocumentsAsync(IEnumerable<TextDocument> documents, bool isSource, CancellationToken cancellationToken)
    {
        var result = new List<DocumentInfo>();
        foreach (var doc in documents)
        {
            var text = doc.TryGetText(out var loaded) ? loaded : await doc.GetTextAsync(cancellationToken).ConfigureAwait(false);
            var version = await doc.GetTextVersionAsync(cancellationToken).ConfigureAwait(false);
            result.Add(ToDocumentInfo(doc, isSource && doc is Document source ? source.SourceCodeKind : SourceCodeKind.Regular, text, version));
        }

        return result;
    }

    private static DocumentInfo ToDocumentInfo(TextDocument doc, SourceCodeKind kind, SourceText text, VersionStamp version) =>
        DocumentInfo.Create(
            doc.Id,
            doc.Name,
            doc.Folders,
            kind,
            TextLoader.From(TextAndVersion.Create(text, version, doc.FilePath)),
            doc.FilePath);

    private static ProjectInfo CreateProjectInfo(
        Project project,
        List<DocumentInfo> documents,
        List<DocumentInfo> additional,
        List<DocumentInfo> analyzerConfigs) =>
        ProjectInfo.Create(
                project.Id,
                project.Version,
                project.Name,
                project.AssemblyName,
                project.Language,
                filePath: project.FilePath,
                outputFilePath: project.OutputFilePath,
                compilationOptions: project.CompilationOptions,
                parseOptions: project.ParseOptions,
                documents: documents,
                projectReferences: project.ProjectReferences,
                metadataReferences: project.MetadataReferences,
                analyzerReferences: project.AnalyzerReferences,
                additionalDocuments: additional)
            .WithOutputRefFilePath(project.OutputRefFilePath)
            .WithAnalyzerConfigDocuments(analyzerConfigs);
}
