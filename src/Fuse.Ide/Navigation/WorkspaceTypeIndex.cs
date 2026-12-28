using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using Fuse.Graph;
using Fuse.Ide.Support;
using Fuse.Paths;
using Fuse.Protocol.Lsp;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
namespace Fuse.Ide.Navigation;

/// <summary>
///     Persistent, syntax-only type-declaration and inheritance index covering every C# project in
///     <see cref="RepoGraph"/> (loaded or unloaded). Enables millisecond repo-wide derived-type and
///     interface-implementation lookup on large solutions (such as 80+ project monorepos) without
///     loading every project into Roslyn compilations.
/// </summary>
internal sealed class WorkspaceTypeIndex
{
    private const uint Magic = 0x58495446; // "FTIX"
    private const int BinaryVersion = 2;
    private const int MaxDiskBytesPerFile = 1024 * 1024;

    private static readonly CSharpParseOptions ParseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);

    private readonly LspRangeMapper _rangeMapper;
    private readonly Lock _gate = new();
    private Snapshot? _snapshot;
    private Task<Snapshot>? _refreshTask;
    private int _indexedProjectCount = -1;

    public WorkspaceTypeIndex(LspRangeMapper rangeMapper)
    {
        ArgumentNullException.ThrowIfNull(rangeMapper);
        _rangeMapper = rangeMapper;
    }

    internal sealed record BaseRef(string Name, int Arity);

    internal sealed record IndexedType(
        string Name,
        int Arity,
        string Kind,
        string FilePath,
        RepoPath ProjectPath,
        string ProjectName,
        int Line,
        int StartCharacter,
        int EndCharacter,
        BaseRef[] BaseRefs);

    internal sealed record FileEntry(
        string RelativePath,
        string ProjectPath,
        string ProjectName,
        long Length,
        long WrittenTicks,
        IndexedType[] Types);

    internal sealed class Snapshot
    {
        internal Snapshot(
            Dictionary<string, FileEntry> files,
            Dictionary<string, List<IndexedType>> byBaseName,
            Dictionary<string, List<IndexedType>> byTypeName)
        {
            Files = files;
            ByBaseName = byBaseName;
            ByTypeName = byTypeName;
        }

        internal Dictionary<string, FileEntry> Files { get; }

        internal Dictionary<string, List<IndexedType>> ByBaseName { get; }

        internal Dictionary<string, List<IndexedType>> ByTypeName { get; }
    }

    /// <summary>Finds indexed source declarations matching <paramref name="typeName"/> and <paramref name="arity"/>.</summary>
    internal static IReadOnlyList<LspLocation> FindTypeDeclarations(
        Snapshot snapshot,
        string typeName,
        int arity,
        string? preferredProjectName = null)
    {
        if (!snapshot.ByTypeName.TryGetValue(typeName, out var list) || list.Count == 0)
            return [];

        var matches = new List<LspLocation>();
        var preferred = new List<LspLocation>();
        foreach (var item in list)
        {
            if (item.Arity != arity)
                continue;
            var loc = new LspLocation
            {
                FilePath = item.FilePath,
                Range = new LspRange
                {
                    StartLine = item.Line,
                    StartCharacter = item.StartCharacter,
                    EndLine = item.Line,
                    EndCharacter = item.EndCharacter,
                },
            };
            if (!string.IsNullOrEmpty(preferredProjectName)
                && string.Equals(item.ProjectName, preferredProjectName, StringComparison.OrdinalIgnoreCase))
            {
                preferred.Add(loc);
            }
            else
            {
                matches.Add(loc);
            }
        }

        return preferred.Count > 0 ? preferred : matches;
    }

    /// <summary>True when at least one repo-wide snapshot is already built in memory.</summary>
    internal bool IsReady => Volatile.Read(ref _snapshot) is not null;

    /// <summary>Starts building or refreshing the syntax type index in the background without blocking the caller.</summary>
    internal void WarmInBackground(RepoRoot root, RepoGraph graph)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(graph);
        _ = GetOrStartRefresh(root, graph, CancellationToken.None);
    }

    /// <summary>Returns the cached snapshot immediately when ready, or awaits a bounded refresh up to <paramref name="waitBudget"/>.</summary>
    internal async Task<Snapshot?> TryGetSnapshotAsync(
        RepoRoot root,
        RepoGraph graph,
        TimeSpan waitBudget,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(graph);

        var current = Volatile.Read(ref _snapshot);
        var refresh = GetOrStartRefresh(root, graph, CancellationToken.None);
        if (current is not null && refresh.IsCompleted)
            return Volatile.Read(ref _snapshot) ?? current;

        if (current is not null)
            return current;

        if (waitBudget <= TimeSpan.Zero)
            return null;

        try
        {
            return await refresh.WaitAsync(waitBudget, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return Volatile.Read(ref _snapshot);
        }
    }

    /// <summary>
    ///     Finds transitive derived classes, derived interfaces, and concrete implementations of
    ///     <paramref name="targetType"/> across unloaded dependent projects in <paramref name="graph"/>.
    /// </summary>
    internal IReadOnlyList<SymbolInheritanceResolver.DerivedEntry> FindDerivedInUnloadedProjects(
        Snapshot snapshot,
        INamedTypeSymbol targetType,
        RepoGraph graph,
        RepoPath? declaringProjectPath,
        IReadOnlySet<RepoPath> loadedProjectPaths)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(targetType);
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(loadedProjectPaths);

        var allowedProjects = AllowedProjectPaths(graph, declaringProjectPath);
        var wantInterfacesOnly = false;
        var targetIsInterface = targetType.TypeKind == TypeKind.Interface;
        var results = new List<SymbolInheritanceResolver.DerivedEntry>();
        var seenTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visitedBases = new HashSet<(string Name, int Arity)>();
        var queue = new Queue<(string Name, int Arity)>();

        var rootKey = (targetType.Name, targetType.Arity);
        visitedBases.Add(rootKey);
        queue.Enqueue(rootKey);

        while (queue.Count > 0)
        {
            var (baseName, baseArity) = queue.Dequeue();
            if (!snapshot.ByBaseName.TryGetValue(baseName, out var candidates))
                continue;

            foreach (var candidate in candidates)
            {
                if (!MatchesBase(candidate.BaseRefs, baseName, baseArity))
                    continue;
                if (allowedProjects is not null && !allowedProjects.Contains(candidate.ProjectPath))
                    continue;

                // Classes cannot be derived by interfaces.
                if (!targetIsInterface && string.Equals(candidate.Kind, "interface", StringComparison.Ordinal))
                    continue;
                if (wantInterfacesOnly && !string.Equals(candidate.Kind, "interface", StringComparison.Ordinal))
                    continue;

                var candidateBaseKey = (candidate.Name, candidate.Arity);
                if (visitedBases.Add(candidateBaseKey))
                    queue.Enqueue(candidateBaseKey);

                // Loaded projects are already queried semantically by Roslyn; skip them here to avoid stale syntax entries.
                if (loadedProjectPaths.Contains(candidate.ProjectPath))
                    continue;

                var locKey = candidate.FilePath + "|" + candidate.Line + ":" + candidate.StartCharacter;
                if (!seenTypes.Add(locKey))
                    continue;

                var entryKind = targetIsInterface && !string.Equals(candidate.Kind, "interface", StringComparison.Ordinal)
                    ? "implementation"
                    : "derived";
                results.Add(new SymbolInheritanceResolver.DerivedEntry(
                    new LspLocation
                    {
                        FilePath = candidate.FilePath,
                        Range = new LspRange
                        {
                            StartLine = candidate.Line,
                            StartCharacter = candidate.StartCharacter,
                            EndLine = candidate.Line,
                            EndCharacter = candidate.EndCharacter,
                        },
                    },
                    candidate.Name,
                    entryKind));
            }
        }

        return results;
    }

    private Task<Snapshot> GetOrStartRefresh(RepoRoot root, RepoGraph graph, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_refreshTask is not null && !_refreshTask.IsCompleted)
                return _refreshTask;
            if (_snapshot is not null && _indexedProjectCount == graph.Projects.Count)
                return Task.FromResult(_snapshot);

            _indexedProjectCount = graph.Projects.Count;
            _refreshTask = Task.Run(() => BuildOrUpdateAsync(root, graph, cancellationToken), CancellationToken.None);
            return _refreshTask;
        }
    }

    private async Task<Snapshot> BuildOrUpdateAsync(RepoRoot root, RepoGraph graph, CancellationToken cancellationToken)
    {
        var cacheFile = CacheFilePath(root);
        var existing = Volatile.Read(ref _snapshot)?.Files ?? TryReadCache(root, cacheFile);

        var targets = new List<(RepoPath Source, RepoPath ProjectPath, string ProjectName)>();
        var seen = new HashSet<RepoPath>();
        foreach (var project in graph.Projects)
        {
            foreach (var source in project.Sources)
            {
                if (!source.Relative.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (seen.Add(source))
                    targets.Add((source, project.Path, project.Name));
            }
        }

        var nextFiles = new ConcurrentDictionary<string, FileEntry>(StringComparer.Ordinal);
        var toParse = new ConcurrentBag<(RepoPath Source, RepoPath ProjectPath, string ProjectName, long Length, long WrittenTicks)>();
        var dirty = false;

        Parallel.ForEach(
            targets,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 16), CancellationToken = cancellationToken },
            item =>
            {
                var info = new FileInfo(item.Source.Absolute);
                if (!info.Exists || info.Length == 0 || info.Length > MaxDiskBytesPerFile)
                    return;

                var length = info.Length;
                var ticks = info.LastWriteTimeUtc.Ticks;
                if (existing.TryGetValue(item.Source.Relative, out var kept)
                    && kept.Length == length
                    && kept.WrittenTicks == ticks
                    && string.Equals(kept.ProjectPath, item.ProjectPath.Relative, StringComparison.Ordinal))
                {
                    nextFiles[item.Source.Relative] = kept;
                    return;
                }

                toParse.Add((item.Source, item.ProjectPath, item.ProjectName, length, ticks));
            });

        if (!toParse.IsEmpty || nextFiles.Count != existing.Count)
            dirty = true;

        if (!toParse.IsEmpty)
        {
            await Parallel.ForEachAsync(
                toParse,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 16), CancellationToken = cancellationToken },
                async (item, ct) =>
                {
                    try
                    {
                        var raw = await File.ReadAllTextAsync(item.Source.Absolute, Encoding.UTF8, ct).ConfigureAwait(false);
                        var sourceText = SourceText.From(raw, Encoding.UTF8);
                        var tree = CSharpSyntaxTree.ParseText(sourceText, ParseOptions, item.Source.Absolute, ct);
                        var cu = tree.GetCompilationUnitRoot(ct);
                        var types = ExtractTypes(cu, sourceText, item.Source.Absolute, item.ProjectPath, item.ProjectName);
                        nextFiles[item.Source.Relative] = new FileEntry(
                            item.Source.Relative,
                            item.ProjectPath.Relative,
                            item.ProjectName,
                            item.Length,
                            item.WrittenTicks,
                            types);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        // Skip unreadable or vanished files cleanly.
                    }
                }).ConfigureAwait(false);
        }

        var filesMap = new Dictionary<string, FileEntry>(nextFiles.Count, StringComparer.Ordinal);
        var byBaseName = new Dictionary<string, List<IndexedType>>(StringComparer.Ordinal);
        var byTypeName = new Dictionary<string, List<IndexedType>>(StringComparer.Ordinal);
        foreach (var (rel, entry) in nextFiles)
        {
            filesMap[rel] = entry;
            foreach (var type in entry.Types)
            {
                if (!byTypeName.TryGetValue(type.Name, out var typeList))
                    byTypeName[type.Name] = typeList = [];
                typeList.Add(type);

                foreach (var baseRef in type.BaseRefs)
                {
                    if (!byBaseName.TryGetValue(baseRef.Name, out var list))
                        byBaseName[baseRef.Name] = list = [];
                    list.Add(type);
                }
            }
        }

        var built = new Snapshot(filesMap, byBaseName, byTypeName);
        Volatile.Write(ref _snapshot, built);
        if (dirty || !File.Exists(cacheFile))
            TryWriteCache(cacheFile, filesMap);
        return built;
    }

    private IndexedType[] ExtractTypes(
        CompilationUnitSyntax cu,
        SourceText text,
        string filePath,
        RepoPath projectPath,
        string projectName)
    {
        var results = new List<IndexedType>();
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        CollectAliases(cu.Usings, aliases);
        WalkMembers(cu.Members, text, filePath, projectPath, projectName, aliases, results);
        return results.Count == 0 ? [] : [.. results];
    }

    private void WalkMembers(
        SyntaxList<MemberDeclarationSyntax> members,
        SourceText text,
        string filePath,
        RepoPath projectPath,
        string projectName,
        Dictionary<string, string> aliases,
        List<IndexedType> into)
    {
        foreach (var member in members)
        {
            switch (member)
            {
                case BaseNamespaceDeclarationSyntax ns:
                    var scopedAliases = ns.Usings.Count > 0 ? new Dictionary<string, string>(aliases, StringComparer.Ordinal) : aliases;
                    if (ns.Usings.Count > 0)
                        CollectAliases(ns.Usings, scopedAliases);
                    WalkMembers(ns.Members, text, filePath, projectPath, projectName, scopedAliases, into);
                    break;

                case TypeDeclarationSyntax typeDecl when typeDecl is not ExtensionBlockDeclarationSyntax:
                    var baseRefs = ExtractBaseRefs(typeDecl.BaseList, aliases);
                    var range = _rangeMapper.FromSpan(text, typeDecl.Identifier.Span);
                    var kind = typeDecl switch
                    {
                        InterfaceDeclarationSyntax => "interface",
                        StructDeclarationSyntax => "struct",
                        RecordDeclarationSyntax r when r.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword) => "struct",
                        RecordDeclarationSyntax => "record",
                        _ => "class",
                    };
                    into.Add(new IndexedType(
                        typeDecl.Identifier.ValueText,
                        typeDecl.TypeParameterList?.Parameters.Count ?? 0,
                        kind,
                        filePath,
                        projectPath,
                        projectName,
                        range.StartLine,
                        range.StartCharacter,
                        range.EndCharacter,
                        baseRefs));

                    if (typeDecl.Members.Count > 0)
                        WalkMembers(typeDecl.Members, text, filePath, projectPath, projectName, aliases, into);
                    break;
            }
        }
    }

    private static BaseRef[] ExtractBaseRefs(BaseListSyntax? baseList, Dictionary<string, string> aliases)
    {
        if (baseList is null || baseList.Types.Count == 0)
            return [];

        var refs = new List<BaseRef>(baseList.Types.Count);
        foreach (var bt in baseList.Types)
        {
            if (ExtractSimpleBase(bt.Type) is not var (name, arity) || string.IsNullOrEmpty(name))
                continue;
            refs.Add(new BaseRef(name, arity));
            if (aliases.TryGetValue(name, out var resolved) && !string.Equals(resolved, name, StringComparison.Ordinal))
                refs.Add(new BaseRef(resolved, arity));
        }

        return refs.Count == 0 ? [] : [.. refs];
    }

    private static (string Name, int Arity)? ExtractSimpleBase(TypeSyntax type) => type switch
    {
        GenericNameSyntax generic => (generic.Identifier.ValueText, generic.TypeArgumentList.Arguments.Count),
        IdentifierNameSyntax identifier => (identifier.Identifier.ValueText, 0),
        QualifiedNameSyntax qualified => ExtractSimpleBase(qualified.Right),
        AliasQualifiedNameSyntax aliasQualified => ExtractSimpleBase(aliasQualified.Name),
        _ => null,
    };

    private static void CollectAliases(SyntaxList<UsingDirectiveSyntax> usings, Dictionary<string, string> into)
    {
        foreach (var directive in usings)
        {
            if (directive.Alias is { } alias && directive.NamespaceOrType is { } targetNode
                && ExtractSimpleBase(targetNode) is var (targetName, _)
                && !string.IsNullOrEmpty(targetName))
            {
                into[alias.Name.Identifier.ValueText] = targetName;
            }
        }
    }

    private static bool MatchesBase(BaseRef[] baseRefs, string name, int arity)
    {
        foreach (var b in baseRefs)
        {
            if (!string.Equals(b.Name, name, StringComparison.Ordinal))
                continue;
            if (b.Arity == arity || arity == 0 || b.Arity == 0)
                return true;
        }

        return false;
    }

    private static HashSet<RepoPath>? AllowedProjectPaths(RepoGraph graph, RepoPath? declaringProjectPath)
    {
        if (declaringProjectPath is not { } ownerPath || graph.Find(ownerPath) is not { } ownerNode)
            return null;
        var allowed = new HashSet<RepoPath> { ownerNode.Path };
        foreach (var dependent in graph.DependentsOf(ownerNode))
            allowed.Add(dependent.Path);
        return allowed;
    }

    private static string CacheFilePath(RepoRoot root) =>
        Path.Combine(root.SharedStateDirectory, "ide-type-index", "types.v2.zst");

    private static Dictionary<string, FileEntry> TryReadCache(RepoRoot root, string cacheFile)
    {
        var entries = new Dictionary<string, FileEntry>(StringComparer.Ordinal);
        if (!File.Exists(cacheFile))
            return entries;

        try
        {
            using var fileStream = new FileStream(cacheFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var zstd = new ZstandardStream(fileStream, CompressionMode.Decompress);
            using var buffered = new BufferedStream(zstd, 65536);
            using var reader = new BinaryReader(buffered, Encoding.UTF8);
            if (reader.ReadUInt32() != Magic || reader.ReadInt32() != BinaryVersion)
                return entries;

            var fileCount = reader.ReadInt32();
            for (var i = 0; i < fileCount; i++)
            {
                var relPath = reader.ReadString();
                var projRel = reader.ReadString();
                var projName = reader.ReadString();
                var length = reader.ReadInt64();
                var ticks = reader.ReadInt64();
                var typeCount = reader.ReadInt32();
                var projPath = root.PathOf(projRel);
                var absPath = root.PathOf(relPath).Absolute;

                var types = typeCount == 0 ? [] : new IndexedType[typeCount];
                for (var t = 0; t < typeCount; t++)
                {
                    var name = reader.ReadString();
                    var arity = reader.ReadInt32();
                    var kind = reader.ReadString();
                    var line = reader.ReadInt32();
                    var startCol = reader.ReadInt32();
                    var endCol = reader.ReadInt32();
                    var baseCount = reader.ReadInt32();
                    var bases = baseCount == 0 ? [] : new BaseRef[baseCount];
                    for (var b = 0; b < baseCount; b++)
                        bases[b] = new BaseRef(reader.ReadString(), reader.ReadInt32());

                    types[t] = new IndexedType(name, arity, kind, absPath, projPath, projName, line, startCol, endCol, bases);
                }

                entries[relPath] = new FileEntry(relPath, projRel, projName, length, ticks, types);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or EndOfStreamException or ArgumentException)
        {
            entries.Clear();
        }

        return entries;
    }

    private static void TryWriteCache(string cacheFile, Dictionary<string, FileEntry> entries)
    {
        var staging = cacheFile + ".tmp-" + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var dir = Path.GetDirectoryName(cacheFile);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            using (var fileStream = new FileStream(staging, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
            using (var zstd = new ZstandardStream(fileStream, CompressionLevel.Fastest))
            using (var buffered = new BufferedStream(zstd, 65536))
            using (var writer = new BinaryWriter(buffered, Encoding.UTF8))
            {
                writer.Write(Magic);
                writer.Write(BinaryVersion);
                writer.Write(entries.Count);
                foreach (var entry in entries.Values)
                {
                    writer.Write(entry.RelativePath);
                    writer.Write(entry.ProjectPath);
                    writer.Write(entry.ProjectName);
                    writer.Write(entry.Length);
                    writer.Write(entry.WrittenTicks);
                    writer.Write(entry.Types.Length);
                    foreach (var type in entry.Types)
                    {
                        writer.Write(type.Name);
                        writer.Write(type.Arity);
                        writer.Write(type.Kind);
                        writer.Write(type.Line);
                        writer.Write(type.StartCharacter);
                        writer.Write(type.EndCharacter);
                        writer.Write(type.BaseRefs.Length);
                        foreach (var b in type.BaseRefs)
                        {
                            writer.Write(b.Name);
                            writer.Write(b.Arity);
                        }
                    }
                }
            }

            File.Move(staging, cacheFile, overwrite: true);
            var legacyUncompressed = Path.Combine(Path.GetDirectoryName(cacheFile) ?? "", "types.v1.bin");
            if (File.Exists(legacyUncompressed))
                File.Delete(legacyUncompressed);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try
            {
                if (File.Exists(staging))
                    File.Delete(staging);
            }
            catch (Exception)
            {
            }
        }
    }
}
