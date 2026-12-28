using System.Security.Cryptography;
using System.Text;
using Fuse.Dotnet.Processes;
using Fuse.Indexing.Abstractions;
using Fuse.Paths;
namespace Fuse.Workspace.Indexing.Assets;

/// <summary>
///     Incremental persisted inverted index over non-C# repository assets (TypeScript, Svelte, YAML specs,
///     Markdown docs/ADRs, and SQL migrations). Honors <c>.gitignore</c> and <c>.fuseignore</c>, invalidates
///     per file on length/timestamp/checksum change, and releases its in-memory maps when idle via
///     <see cref="ReleaseIdleAll"/> and <see cref="ReleaseIdle"/>.
/// </summary>
internal sealed class WorkspaceAssetIndex : IWorkspaceAssetIndex
{
    private const uint BinaryMagic = 0x58414546; // "FEAX"
    private const int BinaryVersion = 1;
    private const long MaxAssetFileBytes = 2 * 1024 * 1024; // Skip giant generated blobs (> 2 MB).

    private static readonly Lock LiveLock = new();
    private static readonly List<WeakReference<WorkspaceAssetIndex>> Live = [];

    private static readonly HashSet<string> IgnoredSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".jj", "bin", "obj", "node_modules", ".svelte-kit", ".next", "dist", "build", "out",
        ".vs", ".idea", "TestResults", "coverage",
    };

    private static readonly HashSet<string> IgnoredFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "package-lock.json", "pnpm-lock.yaml", "yarn.lock", "packages.lock.json", "bun.lock", "bun.lockb",
    };

    private static readonly IAssetScanner[] Scanners =
    [
        new FrontendAssetScanner(),
        new YamlSpecAssetScanner(),
        new MarkdownAssetScanner(),
        new SqlAssetScanner(),
    ];

    private readonly RepoRoot _root;
    private readonly Action<string> _log;
    private readonly Lock _lock = new();
    private readonly Lock _reloadLock = new();

    private readonly Dictionary<string, FileEntry> _files = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _tokenToFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _refToFiles = new(StringComparer.OrdinalIgnoreCase);

    private bool _dirty;
    private bool _writeLogged;
    private string? _lastKey;
    private int _released;

    /// <summary>One matched asset declaration returned by <see cref="Search"/>.</summary>
    /// <param name="Symbol">The matched symbol, heading, table, or spec identifier.</param>
    /// <param name="Kind">Sub-kind label.</param>
    /// <param name="AssetKind">Asset category.</param>
    /// <param name="Path">Repository-relative file path.</param>
    /// <param name="Line">1-based line number.</param>
    /// <param name="Rank">Lower is a stronger match (0 = exact, 1 = prefix, 2 = substring/wildcard).</param>
    internal sealed record AssetMatch(
        string Symbol,
        string Kind,
        AssetKind AssetKind,
        string Path,
        int Line,
        int Rank);

    private sealed record FileEntry(
        string RelativePath,
        AssetKind AssetKind,
        long Length,
        long WrittenTicks,
        string Checksum,
        IAssetScanner.AssetEntry[] Entries,
        IAssetScanner.AssetReference[] References);

    /// <summary>Creates a workspace asset index scoped to <paramref name="root"/>.</summary>
    /// <param name="root">The repository root to scan and persist under.</param>
    /// <param name="log">Optional diagnostic logger.</param>
    public WorkspaceAssetIndex(RepoRoot root, Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(root);
        _root = root;
        _log = log ?? (_ => { });
        RegisterLive(this);
    }

    /// <summary>Number of non-C# asset files currently indexed in memory.</summary>
    internal int FileCount
    {
        get
        {
            lock (_lock)
                return _files.Count;
        }
    }

    /// <summary>Persists and drops in-memory maps across every live asset index.</summary>
    /// <returns>Total asset file entries dropped.</returns>
    public static int ReleaseIdleAll()
    {
        List<WorkspaceAssetIndex> targets;
        lock (LiveLock)
        {
            targets = [];
            for (var i = Live.Count - 1; i >= 0; i--)
            {
                if (Live[i].TryGetTarget(out var target))
                    targets.Add(target);
                else
                    Live.RemoveAt(i);
            }
        }

        var dropped = 0;
        foreach (var target in targets)
            dropped += target.ReleaseIdle();
        return dropped;
    }

    /// <summary>Persists dirty entries and drops in-memory maps so an idle engine returns memory.</summary>
    /// <returns>How many file entries were dropped.</returns>
    public int ReleaseIdle()
    {
        string? key;
        lock (_lock)
            key = _lastKey;
        SaveIfDirty(key);
        lock (_lock)
        {
            if (_files.Count == 0 && !_dirty)
                return 0;
            var dropped = _files.Count;
            ClearLocked();
            Interlocked.Exchange(ref _released, 1);
            return dropped;
        }
    }

    /// <summary>
    ///     Refreshes the asset index against the repository's current files, respecting <c>.gitignore</c> and
    ///     <c>.fuseignore</c>. Unchanged files whose length and timestamp match are skipped in O(1).
    /// </summary>
    /// <param name="persistenceKey">Optional cache key naming the persisted binary file.</param>
    /// <param name="cancellationToken">Cancels enumeration and scanning.</param>
    public async Task RefreshAsync(string? persistenceKey, CancellationToken cancellationToken)
    {
        EnsureLoaded(persistenceKey);
        var ignore = FuseIgnore.Read(_root);
        var discovered = await EnumerateCandidateFilesAsync(ignore, cancellationToken).ConfigureAwait(false);
        var discoveredSet = new HashSet<string>(discovered, StringComparer.Ordinal);

        var stale = new List<(string RelativePath, IAssetScanner Scanner, long Length, long WrittenTicks)>();
        foreach (var relative in discovered)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var scanner = ScannerFor(relative);
            if (scanner is null)
                continue;

            var abs = _root.PathOf(relative).Absolute;
            var (length, ticks) = ReadFileStamp(abs);
            if (length < 0 || length > MaxAssetFileBytes)
                continue;

            lock (_lock)
            {
                if (_files.TryGetValue(relative, out var existing)
                    && existing.Length == length
                    && existing.WrittenTicks == ticks)
                {
                    continue;
                }
            }

            stale.Add((relative, scanner, length, ticks));
        }

        var updates = new List<FileEntry>(stale.Count);
        var mergeLock = new Lock();
        if (stale.Count > 0)
        {
            var degree = Math.Clamp(Environment.ProcessorCount, 1, 8);
            await Parallel.ForEachAsync(
                stale,
                new ParallelOptions { MaxDegreeOfParallelism = degree, CancellationToken = cancellationToken },
                async (item, token) =>
                {
                    var abs = _root.PathOf(item.RelativePath).Absolute;
                    string text;
                    try
                    {
                        text = await File.ReadAllTextAsync(abs, token).ConfigureAwait(false);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                    {
                        return;
                    }

                    var checksum = HashText(text);
                    lock (_lock)
                    {
                        if (_files.TryGetValue(item.RelativePath, out var existing)
                            && string.Equals(existing.Checksum, checksum, StringComparison.Ordinal))
                        {
                            lock (mergeLock)
                                updates.Add(existing with { Length = item.Length, WrittenTicks = item.WrittenTicks });
                            return;
                        }
                    }

                    var scanned = item.Scanner.Scan(item.RelativePath, text);
                    var entry = new FileEntry(
                        item.RelativePath,
                        scanned.AssetKind,
                        item.Length,
                        item.WrittenTicks,
                        checksum,
                        scanned.Entries,
                        scanned.References);
                    lock (mergeLock)
                        updates.Add(entry);
                }).ConfigureAwait(false);
        }

        var changed = false;
        lock (_lock)
        {
            var removed = _files.Keys.Where(k => !discoveredSet.Contains(k)).ToList();
            foreach (var key in removed)
            {
                _files.Remove(key);
                changed = true;
            }

            foreach (var update in updates)
            {
                _files[update.RelativePath] = update;
                changed = true;
            }

            if (changed)
            {
                RebuildInvertedLocked();
                _dirty = true;
                _lastKey = persistenceKey ?? _lastKey ?? "workspace";
            }
        }

        if (changed)
            SaveIfDirty(_lastKey);
    }

    /// <summary>
    ///     Searches indexed non-C# assets for <paramref name="query"/> (case-insensitive substring or <c>*</c> wildcard),
    ///     optionally filtered to <paramref name="kinds"/>.
    /// </summary>
    /// <param name="query">Query text or wildcard pattern.</param>
    /// <param name="kinds">Optional set of allowed <see cref="AssetKind"/> categories, or null for all.</param>
    /// <param name="max">Maximum results returned.</param>
    /// <returns>The total match count before capping and the ranked matches.</returns>
    public (int TotalCount, IReadOnlyList<AssetMatch> Matches) Search(
        string query,
        IReadOnlySet<AssetKind>? kinds,
        int max)
    {
        ReloadIfReleased();
        var trimmed = query.Trim();
        if (trimmed.Length == 0)
            return (0, []);

        var hasWildcard = trimmed.Contains('*');
        var found = new List<AssetMatch>();

        lock (_lock)
        {
            IEnumerable<string> candidatePaths;
            if (!hasWildcard && _tokenToFiles.TryGetValue(trimmed, out var exactFiles) && exactFiles.Count > 0)
            {
                // Still check substring matches across indexed files when exact token lookup is a subset;
                // for fast exact lookups we scan all matching files in memory (typical repo has < 10k asset entries).
                candidatePaths = _files.Keys;
            }
            else
            {
                candidatePaths = _files.Keys;
            }

            foreach (var path in candidatePaths)
            {
                var file = _files[path];
                if (kinds is not null && kinds.Count > 0 && !kinds.Contains(file.AssetKind))
                    continue;

                foreach (var entry in file.Entries)
                {
                    if (!TryRank(entry.Symbol, trimmed, hasWildcard, out var rank))
                        continue;
                    found.Add(new AssetMatch(entry.Symbol, entry.Kind, entry.AssetKind, entry.Path, entry.Line, rank));
                }

                // Also match outbound references when an exact identifier was queried and not already declared here.
                foreach (var reference in file.References)
                {
                    if (!string.Equals(reference.Target, trimmed, StringComparison.OrdinalIgnoreCase))
                        continue;
                    found.Add(new AssetMatch(reference.Target, "text-ref", reference.AssetKind, reference.Path, reference.Line, Rank: 3));
                }
            }
        }

        var dedup = new Dictionary<(string Path, int Line, string Symbol), AssetMatch>();
        foreach (var match in found)
        {
            var key = (match.Path, match.Line, match.Symbol);
            if (!dedup.TryGetValue(key, out var existing) || match.Rank < existing.Rank)
                dedup[key] = match;
        }

        var ordered = dedup.Values
            .OrderBy(m => m.Rank)
            .ThenBy(m => m.AssetKind)
            .ThenBy(m => m.Path, StringComparer.Ordinal)
            .ThenBy(m => m.Line)
            .ThenBy(m => m.Symbol, StringComparer.Ordinal)
            .ToList();
        var cap = Math.Clamp(max, 1, 500);
        return (ordered.Count, ordered.Take(cap).ToList());
    }

    /// <summary>
    ///     Returns every non-C# asset reference that mentions any exact identifier or <c>schema.table</c> name in
    ///     <paramref name="identifiers"/>, excluding paths in <paramref name="excludedPaths"/>.
    /// </summary>
    /// <param name="identifiers">Exact type names, symbol names, or SQL table names to look up.</param>
    /// <param name="excludedPaths">Repository-relative paths already in the input set to exclude.</param>
    /// <returns>Distinct non-C# asset references ordered by path and line number.</returns>
    public IReadOnlyList<IAssetScanner.AssetReference> FindReferencingAssets(
        IEnumerable<string> identifiers,
        IReadOnlySet<string>? excludedPaths = null)
    {
        ReloadIfReleased();
        var wanted = identifiers
            .Where(id => !string.IsNullOrWhiteSpace(id) && id.Length >= 3)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (wanted.Count == 0)
            return [];

        var wantedSet = new HashSet<string>(wanted, StringComparer.OrdinalIgnoreCase);
        var hits = new List<IAssetScanner.AssetReference>();
        var seen = new HashSet<(string Path, int Line, string Target)>();

        lock (_lock)
        {
            var candidateFiles = new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in wanted)
            {
                if (_refToFiles.TryGetValue(id, out var files))
                    candidateFiles.UnionWith(files);
                if (_tokenToFiles.TryGetValue(id, out var declFiles))
                    candidateFiles.UnionWith(declFiles);
            }

            foreach (var path in candidateFiles)
            {
                if (excludedPaths is not null && excludedPaths.Contains(path))
                    continue;
                if (!_files.TryGetValue(path, out var file))
                    continue;
                foreach (var reference in file.References)
                {
                    if (wantedSet.Contains(reference.Target) && seen.Add((reference.Path, reference.Line, reference.Target)))
                        hits.Add(reference);
                }

                foreach (var entry in file.Entries)
                {
                    if (wantedSet.Contains(entry.Symbol) && seen.Add((entry.Path, entry.Line, entry.Symbol)))
                        hits.Add(new IAssetScanner.AssetReference(entry.Symbol, entry.AssetKind, entry.Path, entry.Line));
                }
            }
        }

        return [.. hits
            .OrderBy(h => h.Path, StringComparer.Ordinal)
            .ThenBy(h => h.Line)
            .ThenBy(h => h.Target, StringComparer.Ordinal)];
    }

    /// <summary>Category label printed in <c>fuse find --all</c> and JSON reports.</summary>
    internal static string CategoryOf(AssetKind kind) => kind switch
    {
        AssetKind.TypeScript or AssetKind.Svelte => "ts/svelte",
        AssetKind.YamlSpec => "yaml",
        AssetKind.Markdown => "markdown",
        AssetKind.Sql => "sql",
        _ => kind.ToString().ToLowerInvariant(),
    };

    private async Task<List<string>> EnumerateCandidateFilesAsync(FuseIgnore ignore, CancellationToken cancellationToken)
    {
        var gitFiles = await TryGitListFilesAsync(cancellationToken).ConfigureAwait(false);
        var results = new List<string>();
        if (gitFiles is not null)
        {
            foreach (var relative in gitFiles)
            {
                var normalized = relative.Replace('\\', '/');
                if (IsEligiblePath(normalized, ignore))
                    results.Add(normalized);
            }

            return results;
        }

        WalkDirectory(_root.Path, ignore, results, cancellationToken);
        return results;
    }

    private async Task<List<string>?> TryGitListFilesAsync(CancellationToken cancellationToken)
    {
        var all = new HashSet<string>(StringComparer.Ordinal);
        foreach (var args in new[]
        {
            new[] { "--no-optional-locks", "-c", "core.quotepath=off", "ls-files", "-z", "--cached" },
            ["--no-optional-locks", "-c", "core.quotepath=off", "ls-files", "-z", "--others", "--exclude-standard"],
        })
        {
            var res = await ProcessRunner.RunAsync("git", args, _root.Path, cancellationToken).ConfigureAwait(false);
            if (res.ExitCode != 0)
                return null;
            foreach (var item in res.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
                all.Add(item);
        }

        return [.. all];
    }

    private void WalkDirectory(string directory, FuseIgnore ignore, List<string> results, CancellationToken cancellationToken)
    {
        IEnumerable<string> entries;
        try
        {
            entries = Directory.EnumerateFileSystemEntries(directory);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(entry);
            if (Directory.Exists(entry))
            {
                if (IgnoredSegments.Contains(name))
                    continue;
                WalkDirectory(entry, ignore, results, cancellationToken);
            }
            else
            {
                var repoPath = _root.PathOf(entry);
                if (IsEligiblePath(repoPath.Relative, ignore))
                    results.Add(repoPath.Relative);
            }
        }
    }

    private bool IsEligiblePath(string relative, FuseIgnore ignore)
    {
        if (string.IsNullOrWhiteSpace(relative) || ScannerFor(relative) is null)
            return false;
        var fileName = Path.GetFileName(relative);
        if (IgnoredFileNames.Contains(fileName))
            return false;
        var segments = relative.Split('/');
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (IgnoredSegments.Contains(segments[i]))
                return false;
        }

        var repoPath = _root.PathOf(relative);
        if (ignore.Ignores(repoPath))
            return false;
        return File.Exists(repoPath.Absolute);
    }

    private static IAssetScanner? ScannerFor(string relativePath)
    {
        foreach (var scanner in Scanners)
        {
            if (scanner.CanScan(relativePath))
                return scanner;
        }

        return null;
    }

    private static bool TryRank(string candidate, string query, bool hasWildcard, out int rank)
    {
        if (!hasWildcard)
        {
            if (string.Equals(candidate, query, StringComparison.OrdinalIgnoreCase))
            {
                rank = 0;
                return true;
            }

            if (candidate.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            {
                rank = 1;
                return true;
            }

            if (candidate.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                rank = 2;
                return true;
            }

            rank = int.MaxValue;
            return false;
        }

        if (WildcardMatch(candidate, query))
        {
            rank = 2;
            return true;
        }

        rank = int.MaxValue;
        return false;
    }

    private static bool WildcardMatch(string text, string pattern)
    {
        var t = 0;
        var p = 0;
        var star = -1;
        var match = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' || char.ToUpperInvariant(pattern[p]) == char.ToUpperInvariant(text[t])))
            {
                t++;
                p++;
            }
            else if (p < pattern.Length && pattern[p] == '*')
            {
                star = p++;
                match = t;
            }
            else if (star >= 0)
            {
                p = star + 1;
                t = ++match;
            }
            else
            {
                return false;
            }
        }

        while (p < pattern.Length && pattern[p] == '*')
            p++;
        return p == pattern.Length;
    }

    private void RebuildInvertedLocked()
    {
        _tokenToFiles.Clear();
        _refToFiles.Clear();
        foreach (var (path, file) in _files)
        {
            foreach (var entry in file.Entries)
                AddInverted(_tokenToFiles, entry.Symbol, path);
            foreach (var reference in file.References)
                AddInverted(_refToFiles, reference.Target, path);
        }
    }

    private static void AddInverted(Dictionary<string, HashSet<string>> map, string token, string path)
    {
        if (string.IsNullOrWhiteSpace(token))
            return;
        if (!map.TryGetValue(token, out var set))
        {
            set = new HashSet<string>(StringComparer.Ordinal);
            map[token] = set;
        }

        set.Add(path);
    }

    private void ClearLocked()
    {
        _files.Clear();
        _tokenToFiles.Clear();
        _refToFiles.Clear();
        _dirty = false;
    }

    private string IndexDirectory => Path.Combine(_root.SharedStateDirectory, "asset-index");

    private string FilePathFor(string? key)
    {
        var name = string.IsNullOrWhiteSpace(key)
            ? "workspace"
            : key.Length <= 64 && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
                ? key
                : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..24];
        return Path.Combine(IndexDirectory, name + ".bin");
    }

    private void EnsureLoaded(string? key)
    {
        ReloadIfReleased();
        var effectiveKey = key ?? _lastKey ?? "workspace";
        lock (_lock)
        {
            if (_files.Count > 0 || string.Equals(_lastKey, effectiveKey, StringComparison.Ordinal))
                return;
            _lastKey = effectiveKey;
        }

        LoadFromDisk(effectiveKey);
    }

    private void ReloadIfReleased()
    {
        if (Volatile.Read(ref _released) == 0)
            return;
        lock (_reloadLock)
        {
            if (Volatile.Read(ref _released) == 0)
                return;
            string? key;
            lock (_lock)
                key = _lastKey;
            if (!string.IsNullOrWhiteSpace(key))
                LoadFromDisk(key);
            Interlocked.Exchange(ref _released, 0);
        }
    }

    private void LoadFromDisk(string key)
    {
        var path = FilePathFor(key);
        if (!File.Exists(path))
            return;
        try
        {
            var loaded = ReadBinary(path);
            lock (_lock)
            {
                if (_files.Count > 0)
                    return;
                foreach (var file in loaded)
                    _files[file.RelativePath] = file;
                RebuildInvertedLocked();
                _dirty = false;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _log($"workspace asset index load skipped: {e.Message}");
        }
    }

    internal void SaveIfDirty(string? key = null)
    {
        List<FileEntry> snapshot;
        string effectiveKey;
        lock (_lock)
        {
            if (!_dirty)
                return;
            effectiveKey = key ?? _lastKey ?? "workspace";
            snapshot = [.. _files.Values.OrderBy(f => f.RelativePath, StringComparer.Ordinal)];
            _dirty = false;
        }

        try
        {
            var directory = IndexDirectory;
            Directory.CreateDirectory(directory);
            using var writeLock = TokenIndexStore.AcquireWriteLock(directory);
            if (writeLock is null)
                return;
            var target = FilePathFor(effectiveKey);
            var temp = $"{target}.tmp.{Environment.ProcessId}.{Guid.NewGuid():N}";
            WriteBinary(temp, snapshot);
            File.Move(temp, target, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (!_writeLogged)
            {
                _writeLogged = true;
                _log($"workspace asset index save skipped: {e.Message}");
            }
        }
    }

    private static void WriteBinary(string path, List<FileEntry> files)
    {
        var stringIds = new Dictionary<string, int>(StringComparer.Ordinal);
        var strings = new List<string>();
        int IdOf(string value)
        {
            if (stringIds.TryGetValue(value, out var id))
                return id;
            id = strings.Count;
            strings.Add(value);
            stringIds[value] = id;
            return id;
        }

        foreach (var file in files)
        {
            IdOf(file.RelativePath);
            foreach (var e in file.Entries)
            {
                IdOf(e.Symbol);
                IdOf(e.Kind);
            }

            foreach (var r in file.References)
                IdOf(r.Target);
        }

        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var writer = new BinaryWriter(stream, Encoding.UTF8);
        writer.Write(BinaryMagic);
        writer.Write(BinaryVersion);

        writer.Write7BitEncodedInt(strings.Count);
        foreach (var s in strings)
            writer.Write(s);

        writer.Write7BitEncodedInt(files.Count);
        foreach (var file in files)
        {
            writer.Write7BitEncodedInt(IdOf(file.RelativePath));
            writer.Write((byte)file.AssetKind);
            writer.Write(file.Length);
            writer.Write(file.WrittenTicks);
            writer.Write(file.Checksum);

            writer.Write7BitEncodedInt(file.Entries.Length);
            foreach (var e in file.Entries)
            {
                writer.Write7BitEncodedInt(IdOf(e.Symbol));
                writer.Write7BitEncodedInt(IdOf(e.Kind));
                writer.Write7BitEncodedInt(e.Line);
            }

            writer.Write7BitEncodedInt(file.References.Length);
            foreach (var r in file.References)
            {
                writer.Write7BitEncodedInt(IdOf(r.Target));
                writer.Write7BitEncodedInt(r.Line);
            }
        }
    }

    private static List<FileEntry> ReadBinary(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new BinaryReader(stream, Encoding.UTF8);
        if (reader.ReadUInt32() != BinaryMagic || reader.ReadInt32() != BinaryVersion)
            throw new InvalidDataException("unsupported workspace asset index header");

        var stringCount = reader.Read7BitEncodedInt();
        if (stringCount < 0 || stringCount > stream.Length)
            throw new InvalidDataException("workspace asset index string table out of range");
        var strings = new string[stringCount];
        for (var i = 0; i < stringCount; i++)
            strings[i] = reader.ReadString();

        string StringAt(int idx) => (uint)idx < (uint)strings.Length
            ? strings[idx]
            : throw new InvalidDataException("workspace asset index string id out of range");

        var fileCount = reader.Read7BitEncodedInt();
        if (fileCount < 0 || fileCount > stream.Length)
            throw new InvalidDataException("workspace asset index file table out of range");
        var result = new List<FileEntry>(fileCount);
        for (var i = 0; i < fileCount; i++)
        {
            var rel = StringAt(reader.Read7BitEncodedInt());
            var assetKind = (AssetKind)reader.ReadByte();
            var length = reader.ReadInt64();
            var ticks = reader.ReadInt64();
            var checksum = reader.ReadString();

            var entryCount = reader.Read7BitEncodedInt();
            if (entryCount < 0 || entryCount > stream.Length)
                throw new InvalidDataException("workspace asset index entry count out of range");
            var entries = entryCount == 0 ? [] : new IAssetScanner.AssetEntry[entryCount];
            for (var e = 0; e < entryCount; e++)
            {
                entries[e] = new IAssetScanner.AssetEntry(
                    StringAt(reader.Read7BitEncodedInt()),
                    StringAt(reader.Read7BitEncodedInt()),
                    assetKind,
                    rel,
                    reader.Read7BitEncodedInt());
            }

            var refCount = reader.Read7BitEncodedInt();
            if (refCount < 0 || refCount > stream.Length)
                throw new InvalidDataException("workspace asset index reference count out of range");
            var refs = refCount == 0 ? [] : new IAssetScanner.AssetReference[refCount];
            for (var r = 0; r < refCount; r++)
            {
                refs[r] = new IAssetScanner.AssetReference(
                    StringAt(reader.Read7BitEncodedInt()),
                    assetKind,
                    rel,
                    reader.Read7BitEncodedInt());
            }

            result.Add(new FileEntry(rel, assetKind, length, ticks, checksum, entries, refs));
        }

        return result;
    }

    private static (long Length, long WrittenTicks) ReadFileStamp(string absolutePath)
    {
        try
        {
            var info = new FileInfo(absolutePath);
            return info.Exists ? (info.Length, info.LastWriteTimeUtc.Ticks) : (-1, 0);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (-1, 0);
        }
    }

    private static string HashText(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static void RegisterLive(WorkspaceAssetIndex index)
    {
        lock (LiveLock)
        {
            for (var i = Live.Count - 1; i >= 0; i--)
            {
                if (!Live[i].TryGetTarget(out _))
                    Live.RemoveAt(i);
            }

            Live.Add(new WeakReference<WorkspaceAssetIndex>(index));
        }
    }

    /// <summary>Searches indexed assets through the public abstraction, mapping kinds and paths across the boundary.</summary>
    (int TotalCount, IReadOnlyList<Fuse.Indexing.Abstractions.AssetMatch> Matches) IWorkspaceAssetIndex.Search(
        string query,
        IReadOnlySet<Fuse.Indexing.Abstractions.AssetKind>? kinds,
        int max)
    {
        ArgumentNullException.ThrowIfNull(query);
        var mappedKinds = kinds?.Select(ToInternalKind).ToHashSet();
        var (totalCount, matches) = Search(query, mappedKinds, max);
        var result = new List<Fuse.Indexing.Abstractions.AssetMatch>(matches.Count);
        foreach (var match in matches)
        {
            result.Add(new Fuse.Indexing.Abstractions.AssetMatch
            {
                Symbol = match.Symbol,
                Kind = match.Kind,
                AssetKind = ToPublicKind(match.AssetKind),
                Path = _root.PathOf(match.Path),
                Line = match.Line,
                Rank = match.Rank,
            });
        }

        return (totalCount, result);
    }

    /// <summary>Returns referencing assets through the public abstraction, mapping kinds and paths across the boundary.</summary>
    IReadOnlyList<Fuse.Indexing.Abstractions.AssetReference> IWorkspaceAssetIndex.FindReferencingAssets(
        IEnumerable<string> identifiers,
        IReadOnlySet<string>? excludedPaths)
    {
        ArgumentNullException.ThrowIfNull(identifiers);
        var references = FindReferencingAssets(identifiers, excludedPaths);
        var result = new List<Fuse.Indexing.Abstractions.AssetReference>(references.Count);
        foreach (var reference in references)
        {
            result.Add(new Fuse.Indexing.Abstractions.AssetReference
            {
                Target = reference.Target,
                AssetKind = ToPublicKind(reference.AssetKind),
                Path = _root.PathOf(reference.Path),
                Line = reference.Line,
            });
        }

        return result;
    }

    private static AssetKind ToInternalKind(Fuse.Indexing.Abstractions.AssetKind kind) => kind switch
    {
        Fuse.Indexing.Abstractions.AssetKind.TypeScript => AssetKind.TypeScript,
        Fuse.Indexing.Abstractions.AssetKind.Svelte => AssetKind.Svelte,
        Fuse.Indexing.Abstractions.AssetKind.YamlSpec => AssetKind.YamlSpec,
        Fuse.Indexing.Abstractions.AssetKind.Markdown => AssetKind.Markdown,
        Fuse.Indexing.Abstractions.AssetKind.Sql => AssetKind.Sql,
        _ => AssetKind.TypeScript,
    };

    private static Fuse.Indexing.Abstractions.AssetKind ToPublicKind(AssetKind kind) => kind switch
    {
        AssetKind.TypeScript => Fuse.Indexing.Abstractions.AssetKind.TypeScript,
        AssetKind.Svelte => Fuse.Indexing.Abstractions.AssetKind.Svelte,
        AssetKind.YamlSpec => Fuse.Indexing.Abstractions.AssetKind.YamlSpec,
        AssetKind.Markdown => Fuse.Indexing.Abstractions.AssetKind.Markdown,
        AssetKind.Sql => Fuse.Indexing.Abstractions.AssetKind.Sql,
        _ => Fuse.Indexing.Abstractions.AssetKind.TypeScript,
    };
}
