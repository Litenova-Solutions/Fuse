using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Fuse.Failures;
using Fuse.Identity;
using Fuse.Paths;
namespace Fuse.Check.Sessions;

/// <summary>
///     Which sessions wrote each changed file, as the post-edit hooks told the engine. A file keeps every session that
///     wrote it until it matches HEAD again, so a file two sessions wrote is credited to both. The record lives in the
///     state directory, so an engine that restarts still knows who wrote what; it is never written into the repository.
/// </summary>
/// <remarks>
///     <para>
///         The file holds one line per file and session, the repository-relative path and the session separated by a tab,
///         and one line per stopped session, a tab followed by the session. A session id that holds a tab, a line break
///         or another control character is refused by <see cref="IsValid"/>, so every line reads back the way it was
///         written. A line that does not read back is skipped.
///     </para>
///     <para>
///         A session has stopped once its stop hook asked for a check (<see cref="MarkStopped"/>). A subagent that has
///         stopped writes no more, so its parent session counts its edits as its own (<see cref="IsOwnEdit"/>), while a
///         subagent that is still running is left to finish its own work.
///     </para>
///     <para>
///         An external writer a launcher registered (<see cref="RegisteredSession"/>) is an ordinary writer in
///         <see cref="WritersOf"/>: a changed file under its patterns gains <c>registered:</c> followed by its name. Its
///         record lives in a second file in the state directory, so it survives an engine restart. It ends when it expires
///         or when the process it names exits, checked each time the registrations are read, as an expiry is, and by a
///         proactive reaper every five seconds. A live registration can be refreshed (<see cref="RefreshRegistration"/>)
///         to restart its 4 hours without naming its patterns again.
///     </para>
/// </remarks>
internal sealed class SessionEdits : IDisposable
{
    /// <summary>The longest session id the engine records. A harness's ids are far shorter; a longer one is refused.</summary>
    public const int MaxSessionLength = SessionId.MaxLength;

    /// <summary>What a registered writer's stored id starts with, followed by the name the launcher gave.</summary>
    public const string RegisteredPrefix = SessionId.RegisteredPrefix;

    /// <summary>The longest name a registration accepts.</summary>
    public const int MaxRegistrationNameLength = SessionId.MaxRegistrationNameLength;

    /// <summary>The most patterns one registration holds, after subtree compression, sourced from <see cref="SessionId.MaxPatternsPerRegistration"/>.</summary>
    public const int MaxPatternsPerRegistration = SessionId.MaxPatternsPerRegistration;

    /// <summary>The most registrations that are live at once, sourced from <see cref="SessionId.MaxLiveRegistrations"/>.</summary>
    public const int MaxLiveRegistrations = SessionId.MaxLiveRegistrations;

    /// <summary>How long a registration lasts without being begun again: long enough that an idle engine dying does not end it.</summary>
    public static readonly TimeSpan RegistrationLifetime = SessionId.RegistrationLifetime;

    /// <summary>How often the proactive reaper prunes ended registrations on the system clock.</summary>
    internal static readonly TimeSpan DefaultReaperInterval = TimeSpan.FromSeconds(5);

    /// <summary>How long one process liveness answer is reused before the process is asked again.</summary>
    internal static readonly TimeSpan ProcessAliveCacheDuration = TimeSpan.FromSeconds(1);

    /// <summary>The reason a registration is reported when it begins or is refreshed.</summary>
    internal const string ReasonBegan = "began";

    /// <summary>The reason a registration is reported when it ends by name.</summary>
    internal const string ReasonEnded = "ended";

    /// <summary>The reason a registration is reported when its hours run out.</summary>
    internal const string ReasonExpired = "expired";

    /// <summary>The reason a registration is reported when the process it names exits.</summary>
    internal const string ReasonProcessExited = "pid_exited";

    private readonly RepoRoot _root;
    private readonly string? _file;
    private readonly string? _registrationsFile;
    private readonly TimeProvider _timeProvider;
    private readonly Action<string>? _log;
    private readonly Func<int, bool>? _processIsRunning;
    private readonly Func<ProcessIdentity, bool>? _processIsAlive;
    private readonly Lock _lock = new();
    private readonly Dictionary<RepoPath, HashSet<string>> _writers = [];
    private readonly HashSet<string> _stopped = new(StringComparer.Ordinal);
    private readonly List<RegisteredSession> _registrations = [];
    private readonly Dictionary<string, long?> _processStartTicks = new(StringComparer.Ordinal);
    private readonly Dictionary<(int Pid, long? StartTicks), (bool Alive, DateTimeOffset CheckedAt)> _processAliveCache = [];
    private readonly Timer? _reaper;
    private string? _recordsHash;

    /// <summary>
    ///     Raised, outside the lock, for every registration change: a begin or refresh (<see cref="ReasonBegan"/>), an
    ///     end by name (<see cref="ReasonEnded"/>), an expiry (<see cref="ReasonExpired"/>) and a tied process exiting
    ///     (<see cref="ReasonProcessExited"/>). The engine route sets it to publish watch events; a failed
    ///     notification is logged and never fails the registration change itself.
    /// </summary>
    internal Action<RegistrationChange>? RegistrationChanged { get; set; }

    /// <param name="root">The repository, which turns a recorded path back into a <see cref="RepoPath"/>.</param>
    /// <param name="file">The file the record is kept in, or null to keep it in memory only.</param>
    /// <param name="registrationsFile">The file the registrations are kept in, or null to keep them in memory only.</param>
    /// <param name="timeProvider">What time it is, in UTC; tests move it past an expiry.</param>
    /// <param name="log">Where an expiry is logged, or null to log nowhere.</param>
    /// <param name="processIsRunning">Whether a process is running, or null to ask the operating system; tests say a process has exited without ending one. This seam answers by pid alone and is never cached, so a caller that flips it is seen at once.</param>
    /// <param name="processIsAlive">Whether a <see cref="ProcessIdentity"/> is a live process, or null to ask the operating system; its answers are cached for <see cref="ProcessAliveCacheDuration"/>.</param>
    /// <param name="reaperInterval">How often ended registrations are pruned proactively, or <see cref="DefaultReaperInterval"/> on the system clock when null; a custom <paramref name="timeProvider"/> runs no timer unless one is named here.</param>
    public SessionEdits(RepoRoot root, string? file, string? registrationsFile = null, TimeProvider? timeProvider = null, Action<string>? log = null, Func<int, bool>? processIsRunning = null, Func<ProcessIdentity, bool>? processIsAlive = null, TimeSpan? reaperInterval = null)
    {
        _root = root;
        _file = file;
        _registrationsFile = registrationsFile;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _log = log;
        _processIsRunning = processIsRunning;
        _processIsAlive = processIsAlive;
        Read();
        ReadRegistrations();
        var every = reaperInterval ?? (ReferenceEquals(_timeProvider, TimeProvider.System) ? DefaultReaperInterval : null);
        if (every is { } interval && interval > TimeSpan.Zero)
            _reaper = new Timer(static state => ((SessionEdits)state!).ReapQuietly(), this, interval, interval);
    }

    /// <summary>True when <paramref name="session"/> can be recorded: not blank, at most <see cref="MaxSessionLength"/> characters, no control characters.</summary>
    public static bool IsValid(string? session) => SessionId.IsValid(session);

    /// <summary>
    ///     True when <paramref name="name"/> can be registered: 1 to 64 letters, digits, <c>-</c>, <c>_</c> or <c>.</c>. No
    ///     slash or colon, so a registration never aliases a harness session or acquires subagent semantics.
    /// </summary>
    public static bool IsValidRegistrationName(string? name) => SessionId.IsValidRegistrationName(name);

    /// <summary>Records that <paramref name="session"/> wrote <paramref name="paths"/>.</summary>
    public void Record(string session, IEnumerable<RepoPath> paths)
    {
        lock (_lock)
        {
            var added = false;
            foreach (var path in paths)
            {
                if (!_writers.TryGetValue(path, out var sessions))
                    _writers[path] = sessions = new HashSet<string>(StringComparer.Ordinal);
                added |= sessions.Add(session);
            }

            if (added)
                Write();
        }
    }

    /// <summary>Records that <paramref name="session"/> has stopped, so its parent session counts its edits as its own.</summary>
    public void MarkStopped(string session)
    {
        lock (_lock)
        {
            if (_stopped.Add(session))
                Write();
        }
    }

    /// <summary>
    ///     True when <paramref name="writer"/>'s edits count as <paramref name="session"/>'s own: it is the session, or a
    ///     subagent of it that has stopped. A subagent's id is its parent's followed by a slash and the subagent's own.
    ///     Both spellings of a registered session count: the name a gate sends and the stored id with its
    ///     <c>registered:</c> prefix.
    /// </summary>
    public bool IsOwnEdit(string writer, string session)
    {
        var writerName = SessionId.DisplayNameOf(writer);
        var sessionName = SessionId.DisplayNameOf(session);
        if (string.Equals(writerName, sessionName, StringComparison.Ordinal))
            return true;
        if (writerName.Length <= sessionName.Length + 1 || writerName[sessionName.Length] != '/' || !writerName.StartsWith(sessionName, StringComparison.Ordinal))
            return false;
        lock (_lock)
            return _stopped.Contains(writer) || _stopped.Any(stopped => string.Equals(SessionId.DisplayNameOf(stopped), writerName, StringComparison.Ordinal));
    }

    /// <summary>
    ///     Registers <paramref name="name"/> for <paramref name="patterns"/>, replacing a live registration of the same name
    ///     and restarting its 4 hours. The patterns are repository-relative, as <see cref="PathPattern"/> matches them,
    ///     and are compressed to the patterns not already covered by another of them. With <paramref name="pid"/>, the
    ///     registration also ends when that process exits, whichever comes first; a <paramref name="pid"/> that names
    ///     no process holds no registration to a process and only the hours apply. <paramref name="processStartTicks"/>
    ///     is that process's start stamp, so a pid the operating system reused for a new process does not keep the
    ///     registration alive.
    /// </summary>
    /// <exception cref="FuseException">The name or a pattern is not valid, or too many sessions are registered.</exception>
    public void BeginRegistration(string name, IReadOnlyList<string> patterns, int? pid = null, long? processStartTicks = null) =>
        BeginRegistrations([new RegistrationSpec(name, patterns, pid, processStartTicks)]);

    /// <summary>
    ///     Registers every session in <paramref name="specs"/> together: every name and pattern is validated first, so
    ///     a batch that cannot hold registers none of them, and the registrations are then applied under one lock and
    ///     written to the registrations file once, through a temporary file moved over it, so a reader never sees half
    ///     a batch. A name repeated in the batch keeps its last registration. An empty batch registers nothing.
    /// </summary>
    /// <param name="specs">The registrations to begin together.</param>
    /// <exception cref="FuseException">A name or a pattern is not valid, or too many sessions would be live.</exception>
    public void BeginRegistrations(IReadOnlyList<RegistrationSpec> specs)
    {
        ArgumentNullException.ThrowIfNull(specs);
        if (specs.Count == 0)
            return;
        var validated = new List<RegistrationSpec>(specs.Count);
        foreach (var spec in specs)
            validated.Add(ValidateSpec(spec));

        List<RegistrationChange> ended;
        var began = new List<RegistrationChange>();
        lock (_lock)
        {
            ended = PruneExpiredLocked();
            var known = _registrations.Select(r => r.Session).ToHashSet(StringComparer.Ordinal);
            var additions = new HashSet<string>(StringComparer.Ordinal);
            foreach (var spec in validated)
            {
                var session = RegisteredPrefix + spec.Name;
                if (!known.Contains(session))
                    additions.Add(session);
            }

            if (_registrations.Count + additions.Count > MaxLiveRegistrations)
                throw new FuseException(ErrorCode.InvalidPath, ErrorMessages.TooManyRegisteredSessions());
            var expires = _timeProvider.GetUtcNow() + RegistrationLifetime;
            foreach (var spec in validated)
            {
                var session = RegisteredPrefix + spec.Name;
                var registration = new RegisteredSession(session, spec.Patterns, expires, spec.Pid);
                var at = _registrations.FindIndex(r => r.Session == session);
                if (at >= 0)
                    _registrations[at] = registration;
                else
                    _registrations.Add(registration);
                if (spec.ProcessStartTicks is { } ticks)
                    _processStartTicks[session] = ticks;
                else
                    _processStartTicks.Remove(session);
                var change = new RegistrationChange(spec.Name, ReasonBegan, spec.Pid, spec.Patterns);
                var pending = began.FindIndex(c => c.Session == spec.Name);
                if (pending >= 0)
                    began[pending] = change;
                else
                    began.Add(change);
            }

            WriteRegistrations();
        }

        NotifyRegistrations(ended);
        NotifyRegistrations(began);
    }

    /// <summary>
    ///     Restarts the 4 hours of the live registration <paramref name="name"/> (<c>fuse session refresh</c>), keeping
    ///     its patterns and its tied process. False when no registration is live under it, which includes a name no
    ///     registration accepts.
    /// </summary>
    public bool RefreshRegistration(string name)
    {
        List<RegistrationChange> ended;
        RegistrationChange? refreshed = null;
        lock (_lock)
        {
            ended = PruneExpiredLocked();
            var at = _registrations.FindIndex(r => r.Session == RegisteredPrefix + name);
            if (at >= 0)
            {
                var registration = _registrations[at];
                _registrations[at] = registration with { Expires = _timeProvider.GetUtcNow() + RegistrationLifetime };
                WriteRegistrations();
                refreshed = new RegistrationChange(name, ReasonBegan, registration.Pid, registration.Patterns);
            }
        }

        NotifyRegistrations(ended);
        if (refreshed is not null)
            NotifyRegistrations([refreshed]);
        return refreshed is not null;
    }

    /// <summary>Validates one registration spec and returns it with normalized, compressed patterns and a process identity that names a process or none.</summary>
    private static RegistrationSpec ValidateSpec(RegistrationSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (!SessionId.IsValidRegistrationName(spec.Name))
            throw new FuseException(ErrorCode.InvalidPath, ErrorMessages.InvalidSessionName(spec.Name));
        if (spec.Patterns.Count == 0)
            throw new FuseException(ErrorCode.InvalidPath, ErrorMessages.SessionNeedsPattern());
        var normalized = new List<string>(spec.Patterns.Count);
        foreach (var pattern in spec.Patterns)
        {
            if (!PathPattern.Normalize(pattern, out var clean))
                throw new FuseException(ErrorCode.InvalidPath, ErrorMessages.InvalidSessionPattern(pattern));
            normalized.Add(clean);
        }

        var compressed = PathPattern.Compress(normalized);
        if (compressed.Length > MaxPatternsPerRegistration)
            throw new FuseException(ErrorCode.InvalidPath, ErrorMessages.TooManySessionPatterns(compressed.Length));
        var pid = spec.Pid is > 0 ? spec.Pid : null;
        var ticks = pid is not null && spec.ProcessStartTicks is > 0 ? spec.ProcessStartTicks : null;
        return new RegistrationSpec(spec.Name, compressed, pid, ticks);
    }

    /// <summary>Ends the registration <paramref name="name"/>, or false when none is live under it.</summary>
    public bool EndRegistration(string name)
    {
        List<RegistrationChange> ended;
        RegistrationChange? removedChange = null;
        lock (_lock)
        {
            ended = PruneExpiredLocked();
            var session = SessionId.RegisteredPrefix + name;
            var at = _registrations.FindIndex(r => r.Session == session);
            if (at >= 0)
            {
                var registration = _registrations[at];
                _registrations.RemoveAt(at);
                _processStartTicks.Remove(session);
                removedChange = new RegistrationChange(name, ReasonEnded, registration.Pid, registration.Patterns);
            }

            if (removedChange is not null)
                WriteRegistrations();
        }

        NotifyRegistrations(ended);
        if (removedChange is not null)
            NotifyRegistrations([removedChange]);
        return removedChange is not null;
    }

    /// <summary>The registrations that have not ended, after pruning those that have.</summary>
    public IReadOnlyList<RegisteredSession> LiveRegistrations()
    {
        List<RegistrationChange> ended;
        List<RegisteredSession> live;
        lock (_lock)
        {
            ended = PruneExpiredLocked();
            live = [.. _registrations];
        }

        NotifyRegistrations(ended);
        return live;
    }

    /// <summary>
    ///     The live registration <paramref name="session"/> names, by its bare name or its stored id, or null when none
    ///     is live under it. A check of every change answered to a matching session narrows its starting targets to the
    ///     changed files under this registration's patterns and the files the session is credited with.
    /// </summary>
    public RegisteredSession? RegistrationFor(string session)
    {
        List<RegistrationChange> ended;
        RegisteredSession? found;
        lock (_lock)
        {
            ended = PruneExpiredLocked();
            var name = SessionId.DisplayNameOf(session);
            found = _registrations.FirstOrDefault(r => string.Equals(SessionId.DisplayNameOf(r.Session), name, StringComparison.Ordinal));
        }

        NotifyRegistrations(ended);
        return found;
    }

    /// <summary>
    ///     Drops the record of every file not in <paramref name="changed"/>: such a file matches HEAD again, so the sessions
    ///     that wrote it are not credited with it when it changes again. The caller passes the changed set a sync has
    ///     just verified against HEAD, so a file the tracker has not folded in yet is never dropped by this call.
    /// </summary>
    /// <param name="changed">Every file that differs from HEAD now, as the tracker verified after a sync.</param>
    public void Forget(IReadOnlyCollection<RepoPath> changed)
    {
        lock (_lock)
            ForgetUnchanged(changed);
    }

    /// <summary>
    ///     A hash of the record as it is now, in the order the file keeps it, so a kept answer is answered again
    ///     only while the record reads the same. The hash is kept until a write clears it, so a repeat reads no
    ///     sorted record and hashes nothing again. Expired registrations are pruned first, as they were, so a
    ///     registration that ended by time or by its process exiting still changes the hash: pruning scans only
    ///     the registrations, at most <see cref="MaxLiveRegistrations"/>, and not the writers.
    /// </summary>
    internal string RecordsHash()
    {
        List<RegistrationChange> ended;
        string hash;
        lock (_lock)
        {
            ended = PruneExpiredLocked();
            if (_recordsHash is not null)
            {
                hash = _recordsHash;
            }
            else
            {
                var lines = _writers.OrderBy(w => w.Key.Relative, StringComparer.Ordinal)
                    .SelectMany(w => w.Value.Order(StringComparer.Ordinal).Select(session => $"{w.Key.Relative}\t{session}"))
                    .Concat(_stopped.Order(StringComparer.Ordinal).Select(session => $"\t{session}"))
                    .Concat(_registrations.OrderBy(r => r.Session, StringComparer.Ordinal)
                        .Select(r => $"{r.Session}\t{r.Expires.UtcTicks}\t{ProcessTokenOf(r)}\t{string.Join("\t", r.Patterns.Order(StringComparer.Ordinal))}"));
                hash = _recordsHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", lines))));
            }
        }

        NotifyRegistrations(ended);
        return hash;
    }

    /// <summary>
    ///     The sessions that wrote each of <paramref name="changed"/>, for the files any session wrote. This read drops
    ///     nothing: its <paramref name="changed"/> may come from a generation pinned before a session recorded its
    ///     file, as the background re-check reads it without a sync, so a writer the set does not name yet stays
    ///     recorded until <see cref="Forget"/> drops it from a set the tracker verified.
    /// </summary>
    /// <param name="changed">Every file that differs from HEAD now.</param>
    public Dictionary<RepoPath, IReadOnlySet<string>> WritersOf(IReadOnlyCollection<RepoPath> changed)
    {
        List<RegistrationChange> ended;
        Dictionary<RepoPath, IReadOnlySet<string>> writers;
        lock (_lock)
        {
            ended = PruneExpiredLocked();
            var current = changed as IReadOnlySet<RepoPath> ?? changed.ToHashSet();
            writers = _writers.Where(w => current.Contains(w.Key))
                .ToDictionary(w => w.Key, IReadOnlySet<string> (w) => w.Value.ToHashSet(StringComparer.Ordinal));
            // One first-segment index per registration: a changed file tests only the patterns whose first segment
            // can match its own, instead of every pattern of every registration.
            var indexes = _registrations.Select(r => (r.Session, Index: new PathPattern.PatternIndex(r.Patterns))).ToList();
            foreach (var path in changed)
            {
                foreach (var (session, index) in indexes)
                {
                    if (index.MatchesAny(path.Relative))
                    {
                        if (!writers.TryGetValue(path, out var sessions))
                            writers[path] = sessions = new HashSet<string>(StringComparer.Ordinal);
                        ((HashSet<string>)sessions).Add(session);
                    }
                }
            }
        }

        NotifyRegistrations(ended);
        return writers;
    }

    /// <summary>
    ///     The changed files whose writers are all other sessions than <paramref name="session"/>: own files, jointly written
    ///     files, and files no session is credited with are all kept. What a stop check and a session's test plan leave out.
    /// </summary>
    public HashSet<RepoPath> OnlyOtherSessionsWrote(IReadOnlyCollection<RepoPath> changed, string session)
    {
        var writers = WritersOf(changed);
        if (!writers.Values.Any(sessions => sessions.Any(writer => IsOwnEdit(writer, session))))
            return [];
        return writers.Where(w => w.Value.Count > 0 && !w.Value.Any(writer => IsOwnEdit(writer, session)))
            .Select(w => w.Key)
            .ToHashSet();
    }

    private void ForgetUnchanged(IReadOnlyCollection<RepoPath> changed)
    {
        var current = changed as IReadOnlySet<RepoPath> ?? changed.ToHashSet();
        var stale = _writers.Keys.Where(p => !current.Contains(p)).ToList();
        foreach (var path in stale)
            _writers.Remove(path);
        // A stopped session that no file is credited to any more has nothing left to count.
        var gone = _stopped.RemoveWhere(s => !_writers.Values.Any(w => w.Contains(s)));
        if (stale.Count > 0 || gone > 0)
            Write();
    }

    /// <summary>
    ///     Whether the process <paramref name="identity"/> names is a live process: by pid and start stamp together, so
    ///     a reused pid reads as exited. Operating-system answers are cached for <see cref="ProcessAliveCacheDuration"/>
    ///     on <see cref="_timeProvider"/>'s clock, so a prune over hundreds of registrations asks each process once a
    ///     second at most. The by-pid test seam is never cached, so a caller that flips it is seen at once. The caller
    ///     holds the lock.
    /// </summary>
    private bool IsProcessAlive(ProcessIdentity identity)
    {
        if (_processIsRunning is { } legacy)
            return legacy(identity.Pid);
        var now = _timeProvider.GetUtcNow();
        var key = (identity.Pid, identity.StartTimeTicks);
        if (_processAliveCache.TryGetValue(key, out var cached) && now - cached.CheckedAt < ProcessAliveCacheDuration)
            return cached.Alive;
        var alive = _processIsAlive?.Invoke(identity) ?? ProcessIdentity.IsAlive(identity);
        if (_processAliveCache.Count >= 1024)
            _processAliveCache.Clear();
        _processAliveCache[key] = (alive, now);
        return alive;
    }

    /// <summary>
    ///     Drops every registration that has ended, by expiry or by its process exiting, logging each once, and returns
    ///     the changes to report. The caller holds the lock and reports them after releasing it.
    /// </summary>
    private List<RegistrationChange> PruneExpiredLocked()
    {
        var now = _timeProvider.GetUtcNow();
        var expired = _registrations.Where(r => r.Expires <= now
            || (r.Pid is { } pid && !IsProcessAlive(new ProcessIdentity(pid, _processStartTicks.GetValueOrDefault(r.Session))))).ToList();
        if (expired.Count == 0)
            return [];
        var ended = new List<RegistrationChange>(expired.Count);
        foreach (var registration in expired)
        {
            _registrations.Remove(registration);
            _processStartTicks.Remove(registration.Session);
            var reason = registration.Expires <= now ? ReasonExpired : ReasonProcessExited;
            _log?.Invoke(reason == ReasonExpired
                ? $"registered session {SessionId.DisplayNameOf(registration.Session)} expired; its files count as no session's now"
                : $"registered session {SessionId.DisplayNameOf(registration.Session)} ended; its process exited, so its files count as no session's now");
            ended.Add(new RegistrationChange(SessionId.DisplayNameOf(registration.Session), reason, registration.Pid, registration.Patterns));
        }

        WriteRegistrations();
        return ended;
    }

    /// <summary>Reports <paramref name="changes"/> to <see cref="RegistrationChanged"/>; a listener that fails is logged and changes nothing.</summary>
    private void NotifyRegistrations(List<RegistrationChange> changes)
    {
        if (RegistrationChanged is not { } handler || changes.Count == 0)
            return;
        foreach (var change in changes)
        {
            try
            {
                handler(change);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _log?.Invoke($"session registration notification failed: {e.Message}");
            }
        }
    }

    /// <summary>The process token <paramref name="registration"/> is stored by, or empty when it names no process. The caller holds the lock.</summary>
    private string ProcessTokenOf(RegisteredSession registration) =>
        registration.Pid is { } pid ? new ProcessIdentity(pid, _processStartTicks.GetValueOrDefault(registration.Session)).FormatToken() : "";

    /// <summary>Prunes ended registrations and reports them now, as the reaper does on its timer; tests call it instead of waiting.</summary>
    internal void ReapNow()
    {
        List<RegistrationChange> ended;
        lock (_lock)
            ended = PruneExpiredLocked();
        NotifyRegistrations(ended);
    }

    /// <summary>Runs one reaper pass, logging a failure instead of throwing on the timer thread.</summary>
    private void ReapQuietly()
    {
        try
        {
            ReapNow();
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            try
            {
                _log?.Invoke($"session reaper failed: {e.Message}");
            }
            catch (Exception)
            {
                // A log that cannot be written loses the line, never the reaper.
            }
        }
    }

    /// <summary>Stops the proactive reaper. Registrations are still pruned whenever they are read.</summary>
    public void Dispose() => _reaper?.Dispose();

    private void Read()
    {
        if (_file is null || !File.Exists(_file))
            return;
        try
        {
            foreach (var line in File.ReadAllLines(_file))
            {
                var tab = line.IndexOf('\t', StringComparison.Ordinal);
                if (tab < 0)
                    continue;
                var session = line[(tab + 1)..];
                if (!SessionId.IsValid(session))
                    continue;
                if (tab == 0)
                {
                    _stopped.Add(session);
                    continue;
                }

                var path = _root.PathOf(line[..tab]);
                if (!_writers.TryGetValue(path, out var sessions))
                    _writers[path] = sessions = new HashSet<string>(StringComparer.Ordinal);
                sessions.Add(session);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // A record that cannot be read leaves every file unattributed, which reports what a check reported before
            // sessions were recorded.
            _writers.Clear();
            _stopped.Clear();
        }
    }

    /// <summary>Replaces the file with the record as it is now, through a temporary file so a reader never sees half of it.</summary>
    private void Write()
    {
        _recordsHash = null;
        if (_file is null)
            return;
        try
        {
            var lines = _writers.OrderBy(w => w.Key.Relative, StringComparer.Ordinal)
                .SelectMany(w => w.Value.Order(StringComparer.Ordinal).Select(session => $"{w.Key.Relative}\t{session}"))
                .Concat(_stopped.Order(StringComparer.Ordinal).Select(session => $"\t{session}"));
            var temporary = _file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllLines(temporary, lines);
            File.Move(temporary, _file, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The record in memory still holds; only an engine that restarts before the next write loses it.
        }
    }

    private void ReadRegistrations()
    {
        if (_registrationsFile is null || !File.Exists(_registrationsFile))
            return;
        try
        {
            foreach (var line in File.ReadAllLines(_registrationsFile))
            {
                var parts = line.Split('\t');
                if (parts.Length < 3 || !long.TryParse(parts[0], out var ticks) || !SessionId.IsValidRegistrationName(parts[1]))
                    continue;
                int? pid = null;
                long? startTicks = null;
                var named = parts[2..];
                var valid = true;
                if (named.Length > 0 && named[^1].StartsWith("pid:", StringComparison.Ordinal))
                {
                    var token = named[^1];
                    named = named[..^1];
                    if (ProcessIdentity.TryParseToken(token, out var identity))
                    {
                        pid = identity.Pid;
                        startTicks = identity.StartTimeTicks;
                    }
                    else
                    {
                        valid = false;
                    }
                }

                var patterns = new List<string>();
                foreach (var pattern in named)
                {
                    if (!PathPattern.Normalize(pattern, out var clean))
                    {
                        valid = false;
                        break;
                    }

                    patterns.Add(clean);
                }

                if (!valid || patterns.Count == 0 || patterns.Count > MaxPatternsPerRegistration)
                    continue;
                var stored = SessionId.RegisteredPrefix + parts[1];
                _registrations.RemoveAll(r => r.Session == stored);
                _registrations.Add(new RegisteredSession(stored, patterns, new DateTimeOffset(ticks, TimeSpan.Zero), pid));
                if (startTicks is { } stamp)
                    _processStartTicks[stored] = stamp;
                else
                    _processStartTicks.Remove(stored);
                if (_registrations.Count > MaxLiveRegistrations)
                {
                    var dropped = _registrations[0];
                    _registrations.RemoveAt(0);
                    _processStartTicks.Remove(dropped.Session);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // A record that cannot be read credits no file to a registered writer, which reports what a check reported
            // before anything was registered.
            _registrations.Clear();
            _processStartTicks.Clear();
        }
    }

    /// <summary>Replaces the registrations file with the registrations as they are now, through a uniquely named temporary file moved over it. The caller holds the lock.</summary>
    private void WriteRegistrations()
    {
        _recordsHash = null;
        if (_registrationsFile is null)
            return;
        try
        {
            var lines = _registrations.OrderBy(r => r.Session, StringComparer.Ordinal)
                .Select(r => $"{r.Expires.UtcTicks.ToString(CultureInfo.InvariantCulture)}\t{SessionId.DisplayNameOf(r.Session)}\t{string.Join("\t", r.Patterns)}{(ProcessTokenOf(r) is { Length: > 0 } token ? $"\t{token}" : "")}");
            var temporary = _registrationsFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllLines(temporary, lines);
            File.Move(temporary, _registrationsFile, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The record in memory still holds; only an engine that restarts before the next write loses it.
        }
    }

    /// <summary>One writer registration to begin, alone or in an atomic batch.</summary>
    /// <param name="Name">The name the launcher gives the writer.</param>
    /// <param name="Patterns">Repository-relative path patterns, as the launcher named them.</param>
    /// <param name="Pid">The process the registration is tied to, or null for no process.</param>
    /// <param name="ProcessStartTicks">That process's start stamp, so a reused pid does not keep the registration alive.</param>
    internal sealed record RegistrationSpec(string Name, IReadOnlyList<string> Patterns, int? Pid = null, long? ProcessStartTicks = null);

    /// <summary>One registration change reported through <see cref="RegistrationChanged"/>.</summary>
    /// <param name="Session">The registration's display name, without the stored prefix.</param>
    /// <param name="Reason">Why it changed: <see cref="ReasonBegan"/>, <see cref="ReasonEnded"/>, <see cref="ReasonExpired"/> or <see cref="ReasonProcessExited"/>.</param>
    /// <param name="Pid">The process the registration was tied to, or null.</param>
    /// <param name="Patterns">The registration's patterns, in normalized form.</param>
    internal sealed record RegistrationChange(string Session, string Reason, int? Pid, IReadOnlyList<string> Patterns);
}
