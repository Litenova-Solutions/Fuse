using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using Fuse.Ide.Support;
using Fuse.Paths;
using Fuse.Protocol.Lsp;
using Fuse.Workspace.Generations;
using Fuse.Workspace.Indexing.Assets;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
namespace Fuse.Ide.Navigation;

/// <summary>
///     Zero-compile, zstd-persisted workspace symbol catalog supporting Rider-style Search Everywhere:
///     exact, prefix, CamelHumps (<c>IVRR</c> -> <c>IVatRatesRulebook</c>), substring, and subsequence matching
///     across every C# project in the repository (loaded or unloaded) plus indexed non-C# assets.
/// </summary>
internal sealed class WorkspaceSymbolCatalog
{
    private const uint Magic = 0x43535746; // "FWSC"
    private const int BinaryVersion = 1;
    private const int MaxWorkspaceSymbols = 100;
    private const int MaxDiskBytesPerFile = 512 * 1024;

    private static readonly CSharpParseOptions ParseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);

    private readonly LspRangeMapper _rangeMapper;
    private readonly IdeSymbolKindMapper _kindMapper;
    private readonly Lock _cacheLock = new();
    private int _cachedProjectCount = -1;
    private long _lastRefreshTicks;
    private Dictionary<string, CachedFile> _cachedFiles = new(StringComparer.Ordinal);
    private Entry[] _cachedEntries = [];
    private Task<Entry[]>? _refreshTask;
    private string? _lastAssetWarmHead;
    private int _assetWarmInFlight;

    public WorkspaceSymbolCatalog(LspRangeMapper rangeMapper, IdeSymbolKindMapper kindMapper)
    {
        ArgumentNullException.ThrowIfNull(rangeMapper);
        ArgumentNullException.ThrowIfNull(kindMapper);
        _rangeMapper = rangeMapper;
        _kindMapper = kindMapper;
    }

    /// <summary>Warms the persisted C# symbol catalog and optional non-C# asset index in the background.</summary>
    internal void WarmInBackground(RepoRoot root, Generation generation, WorkspaceAssetIndex? assetIndex)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(generation);

        var nowTicks = Environment.TickCount64;
        lock (_cacheLock)
        {
            var projectCount = generation.Graph.Projects.Count;
            var needsRefresh = _cachedEntries.Length == 0
                || _cachedProjectCount != projectCount
                || (nowTicks - _lastRefreshTicks) >= 15_000;
            if (needsRefresh && (_refreshTask is null || _refreshTask.IsCompleted))
            {
                _lastRefreshTicks = nowTicks;
                _refreshTask = Task.Run(() => BuildOrUpdateCatalogAsync(root, generation, CancellationToken.None), CancellationToken.None);
            }
        }

        TriggerAssetIndexRefresh(generation, assetIndex);
    }

    internal async Task<IReadOnlyList<LspSymbolItem>> SearchAsync(
        RepoRoot root,
        Generation generation,
        WorkspaceAssetIndex? assetIndex,
        string query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(generation);

        var entries = await GetOrStartBuildAsync(root, generation, cancellationToken).ConfigureAwait(false);
        var trimmed = (query ?? "").Trim();

        // Trigger background refresh for non-C# assets without ever spawning `git ls-files` on the query path.
        TriggerAssetIndexRefresh(generation, assetIndex);

        if (trimmed.Length == 0)
        {
            var initial = new List<LspSymbolItem>(MaxWorkspaceSymbols);
            foreach (var entry in entries)
            {
                if (!entry.IsType)
                    continue;
                initial.Add(entry.Item);
                if (initial.Count >= MaxWorkspaceSymbols)
                    break;
            }

            return initial;
        }

        // Maintain a bounded top-K max-heap (worst item on top) so we never allocate or sort all matches.
        var topK = new PriorityQueue<(int Rank, LspSymbolItem Item), (int Rank, int NameLen, string Name, string FilePath)>(
            MaxWorkspaceSymbols + 1,
            ReverseMatchComparer.Instance);

        static void Consider(
            PriorityQueue<(int Rank, LspSymbolItem Item), (int Rank, int NameLen, string Name, string FilePath)> heap,
            int rank,
            LspSymbolItem item)
        {
            var key = (rank, item.Name.Length, item.Name, item.FilePath ?? "");
            if (heap.Count < MaxWorkspaceSymbols)
            {
                heap.Enqueue((rank, item), key);
                return;
            }

            if (heap.TryPeek(out _, out var worst) && MatchComparer.Compare(key, worst) < 0)
            {
                heap.Dequeue();
                heap.Enqueue((rank, item), key);
            }
        }

        var q0 = trimmed[0];
        var q0Upper = ToUpperFast(q0);
        var q0Lower = (uint)(q0Upper - 'A') <= ('Z' - 'A') ? (char)(q0Upper + 32) : char.ToLowerInvariant(q0);
        var qLen = trimmed.Length;

        foreach (var entry in entries)
        {
            var name = entry.Name;
            if (name.Length < qLen || name.AsSpan().IndexOfAny(q0Lower, q0Upper) < 0)
                continue;
            var maxRank = topK.Count >= MaxWorkspaceSymbols && topK.TryPeek(out _, out var worst)
                ? worst.Rank
                : int.MaxValue;
            if (TryScore(name, trimmed, entry.IsType, out var rank, maxRank))
                Consider(topK, rank, entry.Item);
        }

        if (assetIndex is not null && assetIndex.FileCount > 0)
        {
            try
            {
                var (_, assetMatches) = assetIndex.Search(trimmed, kinds: null, max: 30);
                foreach (var asset in assetMatches)
                {
                    var abs = root.PathOf(asset.Path).Absolute;
                    var range = _rangeMapper.FromOneBasedPoint(asset.Line, 1, asset.Symbol.Length);
                    Consider(topK, asset.Rank + 3, new LspSymbolItem
                    {
                        Name = asset.Symbol,
                        Detail = asset.Kind,
                        Kind = IdeSymbolKindMapper.FunctionKind,
                        FilePath = abs,
                        Range = range,
                        SelectionRange = range,
                    });
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // Asset index search is best-effort enrichment.
            }
        }

        var count = topK.Count;
        var ordered = new LspSymbolItem[count];
        for (var i = count - 1; i >= 0; i--)
            ordered[i] = topK.Dequeue().Item;

        return ordered;
    }

    private void TriggerAssetIndexRefresh(Generation generation, WorkspaceAssetIndex? assetIndex)
    {
        if (assetIndex is null)
            return;

        var key = (generation.Head ?? "workspace") + "|" + generation.Number;
        if (string.Equals(Volatile.Read(ref _lastAssetWarmHead), key, StringComparison.Ordinal))
            return;
        if (Interlocked.CompareExchange(ref _assetWarmInFlight, 1, 0) != 0)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                await assetIndex.RefreshAsync(generation.Head ?? "workspace", CancellationToken.None).ConfigureAwait(false);
                Volatile.Write(ref _lastAssetWarmHead, key);
            }
            catch (Exception)
            {
                // Best-effort background asset refresh.
            }
            finally
            {
                Volatile.Write(ref _assetWarmInFlight, 0);
            }
        }, CancellationToken.None);
    }

    internal static bool TryScore(string name, string query, bool isType, out int rank, int maxAllowedRank = int.MaxValue)
    {
        rank = int.MaxValue;
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(query))
            return false;

        var typeBonus = isType ? 0 : 1;

        if (string.Equals(name, query, StringComparison.OrdinalIgnoreCase))
        {
            rank = typeBonus;
            return rank <= maxAllowedRank;
        }

        if (2 + typeBonus > maxAllowedRank)
            return false;

        if (name.StartsWith(query, StringComparison.OrdinalIgnoreCase))
        {
            rank = 2 + typeBonus;
            return true;
        }

        if (4 + typeBonus > maxAllowedRank)
            return false;

        if (MatchesCamelHumps(name, query))
        {
            rank = 4 + typeBonus;
            return true;
        }

        if (6 + typeBonus > maxAllowedRank)
            return false;

        if (name.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            rank = 6 + typeBonus;
            return true;
        }

        if (8 + typeBonus > maxAllowedRank)
            return false;

        if (query.Length >= 3 && MatchesOrderedSubsequence(name, query))
        {
            rank = 8 + typeBonus;
            return true;
        }

        return false;
    }

    internal static bool MatchesCamelHumps(string symbol, string query)
    {
        if (query.Length < 2 || query.Length > symbol.Length)
            return false;

        var qi = 0;
        for (var si = 0; si < symbol.Length && qi < query.Length; si++)
        {
            var c = symbol[si];
            var isBoundary = si == 0
                || char.IsUpper(c)
                || (si > 0 && symbol[si - 1] is '_' or '.');

            if (isBoundary && ToUpperFast(c) == ToUpperFast(query[qi]))
            {
                qi++;
                continue;
            }

            if (qi > 0 && ToUpperFast(c) == ToUpperFast(query[qi])
                && si > 0 && ToUpperFast(symbol[si - 1]) == ToUpperFast(query[qi - 1]))
            {
                qi++;
            }
        }

        return qi == query.Length;
    }

    private static bool MatchesOrderedSubsequence(string symbol, string query)
    {
        var qi = 0;
        for (var si = 0; si < symbol.Length && qi < query.Length; si++)
        {
            if (ToUpperFast(symbol[si]) == ToUpperFast(query[qi]))
                qi++;
        }

        return qi == query.Length;
    }

    private static char ToUpperFast(char c) =>
        (uint)(c - 'a') <= ('z' - 'a') ? (char)(c - 32) : char.ToUpperInvariant(c);

    private Task<Entry[]> GetOrStartBuildAsync(RepoRoot root, Generation generation, CancellationToken cancellationToken)
    {
        var nowTicks = Environment.TickCount64;
        lock (_cacheLock)
        {
            var projectCount = generation.Graph.Projects.Count;
            if (_cachedEntries.Length > 0)
            {
                // Serve the warm in-memory snapshot immediately; refresh stale files in the background
                // only when projects changed or the refresh cooldown has elapsed.
                var stale = _cachedProjectCount != projectCount || (nowTicks - _lastRefreshTicks) >= 15_000;
                if (stale && (_refreshTask is null || _refreshTask.IsCompleted))
                {
                    _lastRefreshTicks = nowTicks;
                    _refreshTask = Task.Run(() => BuildOrUpdateCatalogAsync(root, generation, CancellationToken.None), CancellationToken.None);
                }

                return Task.FromResult(_cachedEntries);
            }

            if (_refreshTask is not null && !_refreshTask.IsCompleted)
                return _refreshTask.WaitAsync(cancellationToken);

            // Fast cold start: hydrate from persisted symbols.v1.zst immediately if present, then
            // incrementally refresh modified files in the background without blocking Ctrl+T.
            var cacheFile = CacheFilePath(root);
            var diskFiles = TryReadCache(root, cacheFile);
            if (diskFiles.Count > 0)
            {
                var hydrated = FlattenEntries(diskFiles.Values);
                if (hydrated.Length > 0)
                {
                    _cachedFiles = diskFiles;
                    _cachedEntries = hydrated;
                    _cachedProjectCount = projectCount;
                    _lastRefreshTicks = nowTicks;
                    _refreshTask = Task.Run(() => BuildOrUpdateCatalogAsync(root, generation, CancellationToken.None), CancellationToken.None);
                    return Task.FromResult(hydrated);
                }
            }

            _lastRefreshTicks = nowTicks;
            _refreshTask = Task.Run(() => BuildOrUpdateCatalogAsync(root, generation, CancellationToken.None), CancellationToken.None);
            return _refreshTask.WaitAsync(cancellationToken);
        }
    }

    private async Task<Entry[]> BuildOrUpdateCatalogAsync(RepoRoot root, Generation generation, CancellationToken cancellationToken)
    {
        var cacheFile = CacheFilePath(root);
        Dictionary<string, CachedFile> prior;
        lock (_cacheLock)
            prior = _cachedFiles;

        if (prior.Count == 0)
            prior = TryReadCache(root, cacheFile);

        var targets = new List<(RepoPath Source, string ProjectName)>();
        var seenPaths = new HashSet<RepoPath>();
        foreach (var project in generation.Graph.Projects)
        {
            foreach (var source in project.Sources)
            {
                if (!source.Relative.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (seenPaths.Add(source))
                    targets.Add((source, project.Name));
            }
        }

        var nextFiles = new ConcurrentDictionary<string, CachedFile>(StringComparer.Ordinal);
        var toParse = new ConcurrentBag<(RepoPath Source, string ProjectName, long Length, long WrittenTicks)>();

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
                if (prior.TryGetValue(item.Source.Relative, out var kept)
                    && kept.Length == length
                    && kept.WrittenTicks == ticks
                    && string.Equals(kept.ProjectName, item.ProjectName, StringComparison.Ordinal))
                {
                    nextFiles[item.Source.Relative] = kept;
                    return;
                }

                toParse.Add((item.Source, item.ProjectName, length, ticks));
            });

        var dirty = !toParse.IsEmpty || nextFiles.Count != prior.Count;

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
                        var list = new List<Entry>();
                        CollectDeclarations(cu.Members, sourceText, item.Source.Absolute, item.ProjectName, list);
                        nextFiles[item.Source.Relative] = new CachedFile(
                            item.Source.Relative,
                            item.ProjectName,
                            item.Length,
                            item.WrittenTicks,
                            [.. list]);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                    }
                }).ConfigureAwait(false);
        }

        var snapshot = FlattenEntries(nextFiles.Values);

        var nextMap = new Dictionary<string, CachedFile>(nextFiles, StringComparer.Ordinal);
        lock (_cacheLock)
        {
            _cachedProjectCount = generation.Graph.Projects.Count;
            _lastRefreshTicks = Environment.TickCount64;
            _cachedFiles = nextMap;
            _cachedEntries = snapshot;
        }

        if (dirty || !File.Exists(cacheFile))
            TryWriteCache(cacheFile, nextMap);

        return snapshot;
    }

    private static Entry[] FlattenEntries(IEnumerable<CachedFile> files)
    {
        var totalEntries = 0;
        foreach (var file in files)
            totalEntries += file.Entries.Length;

        var snapshot = new Entry[totalEntries];
        var offset = 0;
        foreach (var file in files)
        {
            if (file.Entries.Length == 0)
                continue;
            Array.Copy(file.Entries, 0, snapshot, offset, file.Entries.Length);
            offset += file.Entries.Length;
        }

        return snapshot;
    }

    private void CollectDeclarations(
        SyntaxList<MemberDeclarationSyntax> members,
        SourceText text,
        string filePath,
        string projectName,
        List<Entry> list)
    {
        foreach (var member in members)
        {
            switch (member)
            {
                case BaseNamespaceDeclarationSyntax ns:
                    CollectDeclarations(ns.Members, text, filePath, projectName, list);
                    break;
                case TypeDeclarationSyntax typeDecl:
                    AddEntry(typeDecl.Identifier.ValueText, projectName, _kindMapper.FromDeclaration(typeDecl), isType: true, filePath, _rangeMapper.FromSpan(text, typeDecl.Span), _rangeMapper.FromSpan(text, typeDecl.Identifier.Span), list);
                    CollectDeclarations(typeDecl.Members, text, filePath, projectName, list);
                    break;
                case EnumDeclarationSyntax enumDecl:
                    AddEntry(enumDecl.Identifier.ValueText, projectName, IdeSymbolKindMapper.EnumKind, isType: true, filePath, _rangeMapper.FromSpan(text, enumDecl.Span), _rangeMapper.FromSpan(text, enumDecl.Identifier.Span), list);
                    break;
                case DelegateDeclarationSyntax del:
                    AddEntry(del.Identifier.ValueText, projectName, IdeSymbolKindMapper.ClassKind, isType: true, filePath, _rangeMapper.FromSpan(text, del.Span), _rangeMapper.FromSpan(text, del.Identifier.Span), list);
                    break;
                case MethodDeclarationSyntax method:
                    AddEntry(method.Identifier.ValueText, projectName, IdeSymbolKindMapper.MethodKind, isType: false, filePath, _rangeMapper.FromSpan(text, method.Span), _rangeMapper.FromSpan(text, method.Identifier.Span), list);
                    break;
                case PropertyDeclarationSyntax prop:
                    AddEntry(prop.Identifier.ValueText, projectName, IdeSymbolKindMapper.PropertyKind, isType: false, filePath, _rangeMapper.FromSpan(text, prop.Span), _rangeMapper.FromSpan(text, prop.Identifier.Span), list);
                    break;
            }
        }
    }

    private static void AddEntry(
        string name,
        string projectName,
        int kind,
        bool isType,
        string filePath,
        LspRange range,
        LspRange selectionRange,
        List<Entry> list)
    {
        if (string.IsNullOrEmpty(name))
            return;
        list.Add(new Entry(name, isType, new LspSymbolItem
        {
            Name = name,
            Detail = projectName,
            Kind = kind,
            FilePath = filePath,
            Range = range,
            SelectionRange = selectionRange,
        }));
    }

    private static string CacheFilePath(RepoRoot root) =>
        Path.Combine(root.SharedStateDirectory, "ide-symbol-catalog", "symbols.v1.zst");

    private static Dictionary<string, CachedFile> TryReadCache(RepoRoot root, string cacheFile)
    {
        var files = new Dictionary<string, CachedFile>(StringComparer.Ordinal);
        if (!File.Exists(cacheFile))
            return files;

        try
        {
            using var fileStream = new FileStream(cacheFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var zstd = new ZstandardStream(fileStream, CompressionMode.Decompress);
            using var buffered = new BufferedStream(zstd, 65536);
            using var reader = new BinaryReader(buffered, Encoding.UTF8);
            if (reader.ReadUInt32() != Magic || reader.ReadInt32() != BinaryVersion)
                return files;

            var fileCount = reader.ReadInt32();
            for (var i = 0; i < fileCount; i++)
            {
                var relPath = reader.ReadString();
                var projName = reader.ReadString();
                var length = reader.ReadInt64();
                var ticks = reader.ReadInt64();
                var entryCount = reader.ReadInt32();
                var absPath = root.PathOf(relPath).Absolute;

                var entries = entryCount == 0 ? [] : new Entry[entryCount];
                for (var e = 0; e < entryCount; e++)
                {
                    var name = reader.ReadString();
                    var kind = reader.ReadInt32();
                    var isType = reader.ReadBoolean();
                    var startLine = reader.ReadInt32();
                    var startChar = reader.ReadInt32();
                    var endLine = reader.ReadInt32();
                    var endChar = reader.ReadInt32();
                    var selLine = reader.ReadInt32();
                    var selStartChar = reader.ReadInt32();
                    var selEndChar = reader.ReadInt32();

                    entries[e] = new Entry(name, isType, new LspSymbolItem
                    {
                        Name = name,
                        Detail = projName,
                        Kind = kind,
                        FilePath = absPath,
                        Range = new LspRange { StartLine = startLine, StartCharacter = startChar, EndLine = endLine, EndCharacter = endChar },
                        SelectionRange = new LspRange { StartLine = selLine, StartCharacter = selStartChar, EndLine = selLine, EndCharacter = selEndChar },
                    });
                }

                files[relPath] = new CachedFile(relPath, projName, length, ticks, entries);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or EndOfStreamException or ArgumentException)
        {
            files.Clear();
        }

        return files;
    }

    private static void TryWriteCache(string cacheFile, Dictionary<string, CachedFile> files)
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
                writer.Write(files.Count);
                foreach (var file in files.Values)
                {
                    writer.Write(file.RelativePath);
                    writer.Write(file.ProjectName);
                    writer.Write(file.Length);
                    writer.Write(file.WrittenTicks);
                    writer.Write(file.Entries.Length);
                    foreach (var entry in file.Entries)
                    {
                        var item = entry.Item;
                        writer.Write(entry.Name);
                        writer.Write(item.Kind);
                        writer.Write(entry.IsType);
                        writer.Write(item.Range.StartLine);
                        writer.Write(item.Range.StartCharacter);
                        writer.Write(item.Range.EndLine);
                        writer.Write(item.Range.EndCharacter);
                        writer.Write(item.SelectionRange.StartLine);
                        writer.Write(item.SelectionRange.StartCharacter);
                        writer.Write(item.SelectionRange.EndCharacter);
                    }
                }
            }

            File.Move(staging, cacheFile, overwrite: true);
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

    private sealed record Entry(string Name, bool IsType, LspSymbolItem Item);

    private sealed record CachedFile(string RelativePath, string ProjectName, long Length, long WrittenTicks, Entry[] Entries);

    private static class MatchComparer
    {
        public static int Compare(
            (int Rank, int NameLen, string Name, string FilePath) x,
            (int Rank, int NameLen, string Name, string FilePath) y)
        {
            var cmp = x.Rank.CompareTo(y.Rank);
            if (cmp != 0)
                return cmp;
            cmp = x.NameLen.CompareTo(y.NameLen);
            if (cmp != 0)
                return cmp;
            cmp = string.Compare(x.Name, y.Name, StringComparison.OrdinalIgnoreCase);
            return cmp != 0 ? cmp : string.Compare(x.FilePath, y.FilePath, StringComparison.OrdinalIgnoreCase);
        }
    }

    private sealed class ReverseMatchComparer : IComparer<(int Rank, int NameLen, string Name, string FilePath)>
    {
        public static readonly ReverseMatchComparer Instance = new();

        public int Compare(
            (int Rank, int NameLen, string Name, string FilePath) x,
            (int Rank, int NameLen, string Name, string FilePath) y) =>
            MatchComparer.Compare(y, x);
    }
}
