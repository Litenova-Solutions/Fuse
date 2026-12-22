using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Fuse.Check.Candidates;
using Fuse.Check.Model;
using Fuse.Identity;
using Fuse.Paths;
namespace Fuse.Check.Pipeline;

/// <summary>
///     The answers of recent checks by what the tree held when they ran, so a check with nothing changed since is
///     answered without binding anything again. It lives in memory only; an engine that restarts checks again. The
///     store is locked, so checks that run at the same time keep and take answers without corrupting it, under the
///     same content key each would compute alone.
/// </summary>
internal sealed class KeptCheck
{
    /// <summary>The most answers a store built with no memory ceiling keeps; past it the answer unused the longest goes.</summary>
    internal const int MaxEntries = PlanLimits.MinKeptAnswers;

    /// <summary>
    ///     The most changed files a kept answer is keyed by. Past it the kept answer costs more hashing than it saves,
    ///     so a check runs as usual and the engine shares no answer by content key.
    /// </summary>
    internal const int MaxChangedFiles = 500;

    /// <summary>
    ///     The most file hashes kept; past it the hash unused the longest goes. Four times
    ///     <see cref="MaxChangedFiles"/>, so a swarm editing 150 to 500 files never thrashes the hash cache.
    /// </summary>
    internal const int MaxFileHashEntries = 2048;

    /// <summary>What a changed file that no longer exists on disk contributes to a key in place of its content hash.</summary>
    internal const string DeletedHash = "<deleted>";

    /// <summary>
    ///     How settled a file's write time must be before its length and write time may be trusted as its content
    ///     stamp: a file written moments ago may still be written again with the same length, so its hash is read
    ///     from its bytes until its stamp has been still this long.
    /// </summary>
    internal const int SettledMilliseconds = 2000;

    private static readonly ConcurrentDictionary<string, (long Length, long WrittenTicks, string Hash)> FileHashes = new(StringComparer.Ordinal);
    private static readonly List<string> FileHashOrder = [];
    private static readonly Lock FileHashLock = new();

    private readonly Dictionary<string, CheckResult> _answers = new(StringComparer.Ordinal);
    private readonly List<string> _order = [];
    private readonly Lock _lock = new();
    private readonly int _maxEntries;
    private int _maxChangedFiles = MaxChangedFiles;
    private static int _maxFileHashEntries = MaxFileHashEntries;

    /// <summary>The active changed-file limit before kept answers are skipped.</summary>
    public int MaxChangedFilesLimit => Volatile.Read(ref _maxChangedFiles);

    /// <summary>Updates the kept-answer changed-file limit and raises the file-hash cache cap proportionally.</summary>
    public void UpdateChangedFilesLimit(int maxChangedFiles)
    {
        var effective = Math.Max(MaxChangedFiles, maxChangedFiles);
        Volatile.Write(ref _maxChangedFiles, effective);
        var hashCap = PlanLimits.FileHashEntriesCap(effective);
        int current;
        while ((current = Volatile.Read(ref _maxFileHashEntries)) < hashCap)
        {
            if (Interlocked.CompareExchange(ref _maxFileHashEntries, hashCap, current) == current)
                break;
        }
    }

    /// <param name="ceilingBytes">The engine memory ceiling in bytes the kept-answer bound scales from, or 0 for the default bound.</param>
    public KeptCheck(long ceilingBytes = 0)
    {
        _maxEntries = PlanLimits.KeptAnswersCap(ceilingBytes);
    }

    /// <summary>How many answers this store keeps at most, scaled from its memory ceiling.</summary>
    public int KeptLimit => _maxEntries;

    /// <summary>How many answers a memory ceiling of <paramref name="ceilingBytes"/> bytes affords: <c>clamp(ceiling / 32 MB, 64, 512)</c>.</summary>
    /// <param name="ceilingBytes">The engine memory ceiling in bytes, or 0 or less for the default bound.</param>
    internal static int KeptLimitForCeilingBytes(long ceilingBytes) => PlanLimits.KeptAnswersCap(ceilingBytes);

    /// <summary>How many file hashes are kept, by absolute path.</summary>
    internal static int CachedFileHashes => FileHashes.Count;

    /// <summary>Drops every kept answer, when the memory budget sheds kept answers and caches at a request boundary. The next check of each scope runs again.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _answers.Clear();
            _order.Clear();
        }
    }

    /// <summary>The kept answer for <paramref name="key"/>, moved to most recently used, or false when nothing is kept for it.</summary>
    public bool TryGet(string key, [NotNullWhen(true)] out CheckResult? result)
    {
        lock (_lock)
        {
            if (_answers.TryGetValue(key, out var value) && value is { } kept)
            {
                _order.Remove(key);
                _order.Add(key);
                result = kept;
                return true;
            }

            result = null;
            return false;
        }
    }

    /// <summary>
    ///     Keeps <paramref name="result"/> for <paramref name="key"/>, forgetting the answer unused the longest past the
    ///     cap. A result whose analyzers did not finish is kept for nothing: it holds only what finished in time, so a
    ///     repeat runs the check again.
    /// </summary>
    public void Keep(string key, CheckResult result)
    {
        if (result.AnalyzersUnfinished > 0)
            return;
        lock (_lock)
        {
            if (_answers.ContainsKey(key))
            {
                _answers[key] = result;
                _order.Remove(key);
                _order.Add(key);
                return;
            }

            if (_order.Count >= _maxEntries)
            {
                _answers.Remove(_order[0]);
                _order.RemoveAt(0);
            }

            _answers[key] = result;
            _order.Add(key);
        }
    }

    /// <summary>
    ///     The key for a check of <paramref name="scopeKey"/> answered to <paramref name="session"/>, or null when a
    ///     changed file cannot be read: the check runs then instead of answering from a key that leaves a file out.
    /// </summary>
    /// <param name="scopeKey">The scope checked: all changes, or the named files in sorted order.</param>
    /// <param name="maxReported">The most errors the answer reports, or 0 for the default; a kept answer holds only the errors its cap allowed, so the cap keys it too.</param>
    /// <param name="session">The session the answer is for, or null for every error.</param>
    /// <param name="compilationWide">Whether the check runs the analyzers that read the whole compilation.</param>
    /// <param name="headIdentity">The commit the baseline is taken from.</param>
    /// <param name="configurationGeneration">The workspace generation, which moves when projects are evaluated again.</param>
    /// <param name="baselineGeneration">
    ///     The baseline generation, which moves when the baseline's content does: a generated file a build wrote again
    ///     changes what HEAD is compared with, without HEAD moving.
    /// </param>
    /// <param name="sessionRecordsHash">A hash of which sessions wrote each changed file.</param>
    /// <param name="changedFiles">Every file that differs from HEAD, with its absolute path to read.</param>
    public static string? KeyFor(
        string scopeKey,
        int maxReported,
        string? session,
        bool compilationWide,
        string headIdentity,
        int configurationGeneration,
        int baselineGeneration,
        string sessionRecordsHash,
        IEnumerable<(string Relative, string Absolute)> changedFiles)
    {
        List<string> lines;
        try
        {
            lines = changedFiles
                .OrderBy(f => f.Relative, StringComparer.Ordinal)
                .Select(f => $"{f.Relative}={FileHashFor(f.Absolute)}")
                .ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        var capKey = maxReported == 0 ? "cap:default" : $"cap:{maxReported.ToString(CultureInfo.InvariantCulture)}";
        var parts = new List<string>(lines.Count + 7)
        {
            capKey + ":" + scopeKey,
            session ?? "",
            compilationWide ? "1" : "0",
            headIdentity,
            configurationGeneration.ToString(CultureInfo.InvariantCulture),
            baselineGeneration.ToString(CultureInfo.InvariantCulture),
            sessionRecordsHash,
        };
        parts.AddRange(lines);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", parts))));
    }

    /// <summary>
    ///     The hex SHA-256 of the file at <paramref name="absolute"/>, kept by its absolute path with its length
    ///     and last write time in ticks. A settled file (<see cref="SettledMilliseconds"/>) whose stamp is as it
    ///     was when its hash was kept is not read or hashed again; a file written more recently than that is
    ///     hashed from its bytes every time and its hash is not kept, because its stamp may still move under a
    ///     same-length rewrite. A hash is kept only when the file still has the stamp it had before the read,
    ///     so a write during the read keeps nothing. Past <see cref="MaxFileHashEntries"/> the hash unused the
    ///     longest goes, as in <see cref="ChangeReach"/>. A file deleted from disk hashes to <see cref="DeletedHash"/>,
    ///     so a deletion keys an answer like any other change and recreating the file changes the key.
    /// </summary>
    private static string FileHashFor(string absolute)
    {
        if (!File.Exists(absolute))
            return DeletedHash;
        var stamp = StampOf(absolute);
        var settled = IsSettled(stamp.WrittenTicks, DateTime.UtcNow.Ticks);
        if (settled)
        {
            lock (FileHashLock)
            {
                if (FileHashes.TryGetValue(absolute, out var kept) && kept.Length == stamp.Length && kept.WrittenTicks == stamp.WrittenTicks)
                {
                    FileHashOrder.Remove(absolute);
                    FileHashOrder.Add(absolute);
                    return kept.Hash;
                }
            }
        }

        var hash = Convert.ToHexString(SHA256.HashData(SharedRead.AllBytes(absolute)));
        if (!settled)
            return hash;
        try
        {
            if (StampOf(absolute) != stamp)
                return hash;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return hash;
        }

        lock (FileHashLock)
        {
            FileHashes[absolute] = (stamp.Length, stamp.WrittenTicks, hash);
            FileHashOrder.Remove(absolute);
            FileHashOrder.Add(absolute);
            var hashCap = Volatile.Read(ref _maxFileHashEntries);
            while (FileHashes.Count > hashCap && FileHashOrder.Count > 0)
            {
                var oldest = FileHashOrder[0];
                FileHashOrder.RemoveAt(0);
                FileHashes.TryRemove(oldest, out _);
            }
        }

        return hash;
    }

    /// <summary>True when a file last written at <paramref name="writtenTicks"/> has been still for at least <see cref="SettledMilliseconds"/> at <paramref name="nowTicks"/>.</summary>
    internal static bool IsSettled(long writtenTicks, long nowTicks) =>
        nowTicks - writtenTicks >= SettledMilliseconds * (long)TimeSpan.TicksPerMillisecond;

    /// <summary>The length and last write time in ticks of the file at <paramref name="absolute"/>.</summary>
    private static (long Length, long WrittenTicks) StampOf(string absolute)
    {
        var info = new FileInfo(absolute);
        return (info.Length, info.LastWriteTimeUtc.Ticks);
    }
}
