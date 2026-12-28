using System.Diagnostics;
using Fuse.Failures;
using Fuse.Languages;
using Fuse.Navigation.Model;
using Fuse.Navigation.Outline;
using Fuse.Paths;
using Fuse.Workspace.Generations;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
namespace Fuse.Navigation;

/// <summary>
/// Reads the syntax-only C# surface of the files an outline scope covers: namespaces, types with their modifiers,
/// generic parameters, base lists and attributes, and member signatures with bodies stripped and XML doc summaries
/// condensed. It binds nothing: types come from the parsed syntax trees of the pinned generation, falling back to
/// parsing the files on disk when their projects are not loaded. Every declaration carries its 1-based line number.
/// Frontend files the scope names (TypeScript, JavaScript, Svelte, and Svelte rune modules) are outlined through
/// the optional <see cref="IFrontendBackend"/> instead, one flat declaration per line the worker reports.
/// </summary>
internal sealed class SyntaxOutliner
{
    /// <summary>The shared outliner behind the static entry point, for callers holding no instance of their own.</summary>
    private static readonly SyntaxOutliner Shared = new();

    private readonly FileOutlineCache _cache;

    /// <summary>Creates an outliner with the standard collaborators.</summary>
    public SyntaxOutliner()
        : this(new FileOutlineCache())
    {
    }

    /// <summary>Creates an outliner from its collaborators.</summary>
    public SyntaxOutliner(FileOutlineCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);
        _cache = cache;
    }

    /// <summary>Drops all cached per-file outlines, called when the engine sheds caches.</summary>
    internal static void ClearCache() => Shared._cache.Clear();

    /// <summary>The syntax-only outline of the files <paramref name="scope"/> covers, sorted by repository-relative path.</summary>
    /// <param name="generation">The pinned generation whose documents are outlined.</param>
    /// <param name="root">The repository owning the files.</param>
    /// <param name="scope">The files and mode to outline.</param>
    /// <param name="cancellationToken">Cancels the outline.</param>
    /// <param name="innerParallelism">The degree of parallelism the multi-file outline runs at, or null for one loop per logical core. The engine passes its scheduler's inner parallelism here.</param>
    /// <param name="frontend">The frontend backend outlining the frontend files the scope names, or null for C# only.</param>
    /// <exception cref="FuseException">The scope names nothing, matches no C# or frontend file, or matches more than its mode covers.</exception>
    public static Task<OutlineResult> OutlineAsync(Generation generation, RepoRoot root, OutlineScope scope, CancellationToken cancellationToken, Func<int>? innerParallelism = null, IFrontendBackend? frontend = null) =>
        Shared.OutlineCoreAsync(generation, root, scope, cancellationToken, innerParallelism, frontend);

    /// <summary>The syntax-only outline of the files <paramref name="scope"/> covers, sorted by repository-relative path.</summary>
    internal async Task<OutlineResult> OutlineCoreAsync(Generation generation, RepoRoot root, OutlineScope scope, CancellationToken cancellationToken, Func<int>? innerParallelism = null, IFrontendBackend? frontend = null)
    {
        ArgumentNullException.ThrowIfNull(generation);
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(scope);
        var timer = Stopwatch.StartNew();
        var typesOnly = scope.Mode == OutlineMode.TypesOnly;
        var frontendFiles = frontend is null
            ? []
            : FrontendOutlineFileCollector.CollectFrontendFiles(root, scope, cancellationToken);
        var files = ResolveCSharpFiles(generation, root, scope, frontendFiles, cancellationToken);
        var total = files.Count + frontendFiles.Count;
        var limit = typesOnly ? OutlineTargetResolver.MaxFilesTypesOnly : OutlineTargetResolver.MaxFiles;
        if (total > limit)
        {
            throw new FuseException(
                ErrorCode.InvalidPath,
                typesOnly
                    ? $"outline matches {total} files, more than the {limit} a --types outline covers; name a narrower path"
                    : $"outline matches {total} files, more than the {limit} one outline covers; name a narrower path or pass --types");
        }

        var documentsByPath = BuildDocumentMap(generation.Current, root, files.Count);
        var outlined = await OutlineFilesAsync(documentsByPath is null ? null : document => documentsByPath.TryGetValue(document, out var found) ? found : null, generation, files, typesOnly, innerParallelism, cancellationToken).ConfigureAwait(false);
        var types = 0;
        foreach (var outlinedFile in outlined)
            types += CSharpTypeOutliner.CountTypes(outlinedFile.Declarations);

        if (frontend is not null && frontendFiles.Count > 0)
        {
            var text = await frontend.OutlineAsync(root, generation.Graph, frontendFiles, typesOnly, cancellationToken).ConfigureAwait(false);
            var (frontendOutlined, frontendTypes) = FrontendOutlineTextParser.ParseFrontendOutline(root, text);
            var merged = new List<OutlinedFileResult>(outlined);
            merged.AddRange(frontendOutlined);
            types += frontendTypes;
            merged.Sort((left, right) => string.Compare(left.Path.Relative, right.Path.Relative, StringComparison.Ordinal));
            return new OutlineResult(scope.Mode, merged.Count, types, timer.ElapsedMilliseconds, merged);
        }

        return new OutlineResult(scope.Mode, outlined.Count, types, timer.ElapsedMilliseconds, outlined);
    }

    /// <summary>Outlines each file in <paramref name="files"/> from its loaded document or disk file, in input order.</summary>
    internal async Task<IReadOnlyList<OutlinedFileResult>> OutlineSolutionFilesAsync(Solution solution, RepoRoot root, IReadOnlyList<RepoPath> files, bool typesOnly, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(solution);
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(files);
        var documentsByPath = BuildDocumentMap(solution, root, files.Count);
        var outlined = await OutlineFilesAsync(
            documentsByPath is null ? null : document => documentsByPath.TryGetValue(document, out var found) ? found : null,
            null,
            files,
            typesOnly,
            null,
            cancellationToken).ConfigureAwait(false);
        return outlined;
    }

    /// <summary>Outlines every file through the document lookup, sequentially for few files and in parallel past that.</summary>
    private async Task<List<OutlinedFileResult>> OutlineFilesAsync(
        Func<RepoPath, Document?>? documentOf,
        Generation? generation,
        IReadOnlyList<RepoPath> files,
        bool typesOnly,
        Func<int>? innerParallelism,
        CancellationToken cancellationToken)
    {
        var outlinedSlots = new OutlinedFileResult?[files.Count];
        if (files.Count <= 2)
        {
            for (var i = 0; i < files.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                outlinedSlots[i] = await OutlineOneAsync(generation, documentOf, files[i], typesOnly, cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            await Parallel.ForEachAsync(
                Enumerable.Range(0, files.Count),
                new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(innerParallelism?.Invoke() ?? Environment.ProcessorCount, 1, Math.Max(1, Environment.ProcessorCount)), CancellationToken = cancellationToken },
                async (i, ct) =>
                {
                    outlinedSlots[i] = await OutlineOneAsync(generation, documentOf, files[i], typesOnly, ct).ConfigureAwait(false);
                }).ConfigureAwait(false);
        }

        var outlined = new List<OutlinedFileResult>(files.Count);
        foreach (var slot in outlinedSlots)
        {
            if (slot is not null)
                outlined.Add(slot);
        }

        return outlined;
    }

    /// <summary>Outlines one file using its loaded document or disk file, reusing the bounded cache when unchanged.</summary>
    private async Task<OutlinedFileResult?> OutlineOneAsync(
        Generation? generation,
        Func<RepoPath, Document?>? documentOf,
        RepoPath file,
        bool typesOnly,
        CancellationToken cancellationToken)
    {
        Document? document = null;
        if (documentOf is not null)
            document = documentOf(file);
        if (document is null && generation is not null)
        {
            foreach (var id in generation.Current.GetDocumentIdsWithFilePath(file.Absolute))
            {
                document = generation.Current.GetDocument(id);
                if (document is not null)
                    break;
            }
        }

        if (document is not null)
        {
            var version = await document.GetTextVersionAsync(cancellationToken).ConfigureAwait(false);
            if (_cache.TryGetLoaded(document.Id, version, typesOnly, out var cachedLoaded) && cachedLoaded is not null)
                return cachedLoaded;
            var tree = await document.GetSyntaxTreeAsync(cancellationToken).ConfigureAwait(false);
            if (tree is null)
                return null;
            var outlined = CSharpTypeOutliner.OutlineTree(file, tree, typesOnly, cancellationToken);
            _cache.StoreLoaded(document.Id, version, typesOnly, outlined);
            return outlined;
        }

        FileInfo info;
        try
        {
            info = new FileInfo(file.Absolute);
            if (!info.Exists)
                return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }

        var writeTicks = info.LastWriteTimeUtc.Ticks;
        var length = info.Length;
        var cacheable = (DateTime.UtcNow - info.LastWriteTimeUtc) >= TimeSpan.FromSeconds(2);
        if (cacheable && _cache.TryGetDisk(file.Absolute, writeTicks, length, typesOnly, out var cachedDisk) && cachedDisk is not null)
            return cachedDisk;

        string text;
        try
        {
            text = await File.ReadAllTextAsync(file.Absolute, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }

        var parsed = CSharpSyntaxTree.ParseText(text, path: file.Absolute, cancellationToken: cancellationToken);
        var result = CSharpTypeOutliner.OutlineTree(file, parsed, typesOnly, cancellationToken);
        if (cacheable)
            _cache.StoreDisk(file.Absolute, writeTicks, length, typesOnly, result);
        return result;
    }

    /// <summary>The C# files <paramref name="scope"/> covers beside its frontend files, refusing as the resolver refuses.</summary>
    private static IReadOnlyList<RepoPath> ResolveCSharpFiles(
        Generation generation,
        RepoRoot root,
        OutlineScope scope,
        IReadOnlyList<RepoPath> frontendFiles,
        CancellationToken cancellationToken)
    {
        var frontendAbsolute = frontendFiles.Select(file => file.Absolute).ToHashSet(StringComparer.Ordinal);
        var csharpPaths = new List<string>();
        foreach (var spec in scope.Paths)
        {
            if (!string.IsNullOrWhiteSpace(spec)
                && !spec.Contains('*') && !spec.Contains('?')
                && FrontendOutlineFileCollector.AbsoluteOf(root, spec) is { } absolute
                && frontendAbsolute.Contains(absolute))
            {
                continue;
            }

            csharpPaths.Add(spec);
        }

        if (csharpPaths.Count == 0 && string.IsNullOrWhiteSpace(scope.Project) && frontendFiles.Count > 0)
            return [];

        try
        {
            return new OutlineTargetResolver(root, generation.Graph)
                .Resolve(new OutlineScope(csharpPaths, scope.Project, scope.Mode), cancellationToken);
        }
        catch (FuseException e) when (frontendFiles.Count > 0 && IsNoCSharpMatch(e))
        {
            return [];
        }
    }

    /// <summary>True when <paramref name="error"/> refuses a scope for holding no C# file, which frontend files can satisfy.</summary>
    private static bool IsNoCSharpMatch(FuseException error) =>
        error.Message.Contains("matches no C# file", StringComparison.Ordinal)
        || error.Message.Contains("is a C# file", StringComparison.Ordinal)
        || error.Message.Contains("has no C# file", StringComparison.Ordinal);

    /// <summary>O(1) lookup from repository path to loaded Roslyn document when outlining multiple files.</summary>
    private static Dictionary<RepoPath, Document>? BuildDocumentMap(Solution solution, RepoRoot root, int fileCount)
    {
        if (fileCount <= 4)
            return null;
        var map = new Dictionary<RepoPath, Document>();
        foreach (var project in solution.Projects)
        {
            if (project.Language != LanguageNames.CSharp)
                continue;
            foreach (var document in project.Documents)
            {
                if (document.FilePath is not null)
                    map.TryAdd(root.PathOf(document.FilePath), document);
            }
        }

        return map.Count == 0 ? null : map;
    }
}
