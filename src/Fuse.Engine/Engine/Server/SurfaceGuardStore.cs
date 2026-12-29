using System.Security.Cryptography;
using System.Text;
using Fuse.Failures;
using Fuse.Identity;
using Fuse.Paths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
namespace Fuse.Engine.Server;

/// <summary>
///     The frozen declaration patterns a session guard registered (<c>fuse session guard &lt;name&gt; --freeze</c>),
///     kept in <c>guards.tsv</c> in the state directory so they survive an engine restart. A changed declaration
///     whose file falls under a frozen pattern is a violation the engine publishes to its watchers. At most
///     <see cref="PlanLimits.MaxGuards"/> guards live at once, each holding at most
///     <see cref="PlanLimits.MaxPatternsPerGuard"/> patterns after subtree compression. Readers work from an
///     immutable snapshot rebuilt on every change, so matching and violation computation take no lock, and the
///     record file is written outside the guard lock from that snapshot.
/// </summary>
internal sealed class SurfaceGuardStore
{
    /// <summary>The most guards live at once, sourced from <see cref="PlanLimits.MaxGuards"/>.</summary>
    public const int MaxGuards = PlanLimits.MaxGuards;

    /// <summary>The most patterns one guard holds, after subtree compression, sourced from <see cref="PlanLimits.MaxPatternsPerGuard"/>.</summary>
    public const int MaxPatternsPerGuard = PlanLimits.MaxPatternsPerGuard;

    private readonly RepoRoot _root;
    private readonly string _file;
    private readonly Lock _lock = new();
    private readonly Lock _fileLock = new();
    private readonly Dictionary<string, string[]> _guards = new(StringComparer.Ordinal);
    private GuardSnapshot[] _snapshot = [];

    /// <param name="root">The repository whose state directory holds the guards.</param>
    public SurfaceGuardStore(RepoRoot root)
    {
        _root = root;
        _file = Path.Combine(root.StateDirectory, "guards.tsv");
        Read();
    }

    /// <summary>True when at least one frozen declaration guard is registered.</summary>
    public bool HasGuards => _snapshot.Length > 0;

    /// <summary>How many guards are registered now.</summary>
    public int GuardCount => _snapshot.Length;

    /// <summary>Distinct registered frozen guard patterns, sorted ordinally.</summary>
    public IReadOnlyList<string> ActivePatterns()
    {
        var snapshot = _snapshot;
        return [.. snapshot
            .SelectMany(guard => guard.Patterns)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(pattern => pattern, StringComparer.Ordinal)];
    }

    /// <summary>Every registered guard, by name, with its frozen patterns in the order they were frozen.</summary>
    public IReadOnlyList<ReportedGuard> ListGuards() =>
        [.. _snapshot.Select(guard => new ReportedGuard(guard.Name, [.. guard.Patterns]))];

    /// <summary>
    ///     True when <paramref name="relativePath"/> matches at least one registered frozen guard pattern. The match
    ///     runs on the snapshot, under no lock, through each guard's first-segment index.
    /// </summary>
    public bool MatchesAnyGuard(string relativePath)
    {
        foreach (var guard in _snapshot)
        {
            if (guard.Index.MatchesAny(relativePath))
                return true;
        }

        return false;
    }

    /// <summary>
    ///     Replaces the frozen patterns of <paramref name="guard"/>'s session, or removes the session when the
    ///     request unfreezes it, then writes the record to disk outside the guard lock. Patterns are normalized,
    ///     deduplicated and compressed to the ones not already covered by another; a new guard past
    ///     <see cref="MaxGuards"/>, or a guard holding more than <see cref="MaxPatternsPerGuard"/> patterns once
    ///     compressed, is refused and changes nothing.
    /// </summary>
    /// <param name="guard">The freeze or unfreeze request.</param>
    /// <exception cref="FuseException">The name is not a valid guard name, a freeze names no pattern to freeze, or a cap is past.</exception>
    public void Apply(FreezeGuardRequest guard)
    {
        GuardSnapshot[] snapshot;
        lock (_lock)
        {
            var name = guard.Name;
            if (!IsValidName(name))
                throw new FuseException(ErrorCode.InvalidPath, ErrorMessages.InvalidSessionName(name));
            if (guard.Unfreeze)
            {
                _guards.Remove(name);
            }
            else
            {
                var patterns = new List<string>();
                string? firstBad = null;
                foreach (var pattern in guard.Patterns)
                {
                    if (!PathPattern.Normalize(pattern, out var clean))
                    {
                        firstBad ??= pattern;
                        continue;
                    }

                    if (!patterns.Contains(clean, StringComparer.Ordinal))
                        patterns.Add(clean);
                }

                // A freeze that keeps nothing freezes nothing; it is refused instead of acknowledged.
                if (patterns.Count == 0)
                    throw new FuseException(ErrorCode.InvalidPath, guard.Patterns.Length == 0
                        ? "a guard needs at least one path pattern; name one after --freeze"
                        : ErrorMessages.InvalidSessionPattern(firstBad));
                var compressed = PathPattern.Compress(patterns);
                if (compressed.Length > MaxPatternsPerGuard)
                    throw new FuseException(ErrorCode.InvalidPath, $"a guard holds at most {MaxPatternsPerGuard} path patterns, not {compressed.Length}; name fewer");
                if (!_guards.ContainsKey(name) && _guards.Count >= MaxGuards)
                    throw new FuseException(ErrorCode.InvalidPath, $"at most {MaxGuards} guards can be frozen at once; unfreeze one with fuse session guard <name> --unfreeze");
                _guards[name] = compressed;
            }

            RebuildSnapshotLocked();
            snapshot = _snapshot;
        }

        Write(snapshot);
    }

    /// <summary>
    ///     One <c>guard_violation</c> event per guard and changed declaration whose file matches one of that guard's
    ///     frozen patterns, deduplicated within the computation by (guard, path, declaration surface hash): the same
    ///     declaration header reported twice for one file is one violation. Files not in
    ///     <paramref name="changedFiles"/>, and files with no changed declarations in
    ///     <paramref name="changedDeclarations"/>, report nothing. The computation runs on the snapshot, under no lock.
    /// </summary>
    /// <param name="changedFiles">Every file that differs from HEAD now.</param>
    /// <param name="changedDeclarations">The changed declaration headers of each file.</param>
    /// <returns>The violations, ordered by changed file, then guard name, then declaration.</returns>
    public IReadOnlyList<WatchEvent.GuardViolated> Violations(IReadOnlyList<RepoPath> changedFiles, IReadOnlyDictionary<RepoPath, IReadOnlyList<string>> changedDeclarations)
    {
        var snapshot = _snapshot;
        if (snapshot.Length == 0)
            return [];
        var events = new List<WatchEvent.GuardViolated>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in changedFiles)
        {
            if (!changedDeclarations.TryGetValue(file, out var declarations))
                continue;
            var relative = file.Relative;
            var hashes = new string[declarations.Count];
            for (var h = 0; h < declarations.Count; h++)
                hashes[h] = DeclarationSurfaceHash(declarations[h]);
            foreach (var guard in snapshot)
            {
                var matching = guard.Index.MatchingPatterns(relative);
                if (matching.Count == 0)
                    continue;
                var matched = matching[0];
                for (var i = 0; i < declarations.Count; i++)
                {
                    var declaration = declarations[i];
                    if (!seen.Add($"{guard.Name}\t{relative}\t{hashes[i]}"))
                        continue;
                    events.Add(new WatchEvent.GuardViolated
                    {
                        GuardName = guard.Name,
                        ViolatedPattern = matched,
                        Declaration = declaration,
                        Message = $"{declaration} in {relative} changed under frozen pattern {matched} of {guard.Name}",
                    });
                }
            }
        }

        return events;
    }

    /// <summary>The SHA-256 hash of one changed declaration's surface, the dedup key a violation is remembered by within one computation.</summary>
    /// <param name="declaration">The changed declaration header.</param>
    internal static string DeclarationSurfaceHash(string declaration) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(declaration)));

    /// <summary>Rebuilds the immutable snapshot from the guards as they are now. The caller holds the lock.</summary>
    private void RebuildSnapshotLocked() =>
        _snapshot = [.. _guards.OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new GuardSnapshot(g.Key, g.Value, new PathPattern.PatternIndex(g.Value)))];

    /// <summary>Loads the guards from <c>guards.tsv</c>, skipping a line that does not read back as a name and a pattern and every guard or pattern past the caps.</summary>
    private void Read()
    {
        if (!File.Exists(_file))
            return;
        try
        {
            foreach (var line in File.ReadAllLines(_file))
            {
                var parts = line.Split('\t');
                if (parts.Length != 2 || !IsValidName(parts[0]) || !PathPattern.Normalize(parts[1], out var clean))
                    continue;
                if (!_guards.TryGetValue(parts[0], out var patterns))
                {
                    if (_guards.Count >= MaxGuards)
                        continue;
                    _guards[parts[0]] = patterns = [];
                }

                if (patterns.Length >= MaxPatternsPerGuard || patterns.Contains(clean, StringComparer.Ordinal))
                    continue;
                _guards[parts[0]] = [.. patterns, clean];
            }

            var compressed = new Dictionary<string, string[]>(StringComparer.Ordinal);
            foreach (var guard in _guards)
                compressed[guard.Key] = PathPattern.Compress(guard.Value);
            _guards.Clear();
            foreach (var guard in compressed)
                _guards[guard.Key] = guard.Value;
            RebuildSnapshotLocked();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // A record that cannot be read freezes nothing, which is what a check reported before guards were kept.
            _guards.Clear();
            _snapshot = [];
        }
    }

    /// <summary>
    ///     Replaces <c>guards.tsv</c> with <paramref name="snapshot"/> through a temporary file moved over it, so a
    ///     reader never sees half of it. Runs outside the guard lock; file writes serialize on their own lock, and a
    ///     snapshot a newer change has already replaced is not written at all, so racing applies cannot leave the
    ///     older record on disk.
    /// </summary>
    private void Write(GuardSnapshot[] snapshot)
    {
        lock (_fileLock)
        {
            if (!ReferenceEquals(snapshot, _snapshot))
                return;
            try
            {
                Directory.CreateDirectory(_root.StateDirectory);
                var lines = snapshot
                    .SelectMany(g => g.Patterns.Order(StringComparer.Ordinal).Select(pattern => $"{g.Name}\t{pattern}"));
                var temporary = _file + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllLines(temporary, lines);
                File.Move(temporary, _file, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // The guards in memory still hold; only an engine that restarts before the next write loses them.
            }
        }
    }

    /// <summary>True when <paramref name="name"/> can be kept: 1 to 64 letters, digits, <c>-</c>, <c>_</c> or <c>.</c>.</summary>
    private static bool IsValidName(string? name) =>
        !string.IsNullOrEmpty(name) && name.Length <= 64 && name.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.');

    /// <summary>One guard as readers see it: its name, its patterns, and the first-segment index over them.</summary>
    private sealed record GuardSnapshot(string Name, string[] Patterns, PathPattern.PatternIndex Index);
}
