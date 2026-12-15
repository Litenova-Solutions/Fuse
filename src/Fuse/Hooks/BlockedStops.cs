using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Fuse.Harnesses.Setup;
using Fuse.Paths;
using Fuse.Protocol.Check;
namespace Fuse.Hooks;

/// <summary>
///     What one session's last blocked stop found, and which files that session wrote, each kept in a file in the
///     repository's state directory. A stop that finds the same errors again, with none of them in a file the session
///     wrote after that block, lets the agent finish instead of blocking it on errors it cannot act on. An error in a
///     file the session wrote after the block blocks again, so work the session itself did is never let through. The
///     same protection covers a missing restore, which blocks with no error set to compare: its answer text is held the
///     same way, so stopping twice over one unrestored project with no edit between the stops lets the second stop
///     through instead of looping on an answer the session cannot act on without running the restore. Every write
///     replaces its file through a uniquely named temporary beside it, so a concurrent hook never reads a half-written
///     file, and the written-files history keeps one line per file at its latest written time, bounded by
///     <see cref="MaxWrittenPaths"/> paths, so a long session's file stops growing once it holds that many.
/// </summary>
internal static partial class BlockedStops
{
    /// <summary>How many distinct paths one session's written-files history keeps, dropping the least recently written past it.</summary>
    internal const int MaxWrittenPaths = 4096;

    /// <summary>One blocked stop: the error set it held, the tree it ended on, and when it blocked.</summary>
    /// <param name="Errors">The blocked errors, each as <see cref="KeyOf"/> writes it, in ordinal order.</param>
    /// <param name="Tree">The tree stamp the check ended on, or null when the check sent none.</param>
    /// <param name="BlockedAt">When the stop blocked, in UTC.</param>
    internal sealed record BlockedStop(string[] Errors, string? Tree, DateTimeOffset BlockedAt);

    /// <summary>One error as a blocked stop holds it: file, position, id and message, so an edit that moves or rewords an error counts as a different error.</summary>
    internal static string KeyOf(ReportedError error) =>
        $"{error.Error.Path}|{error.Error.Line}|{error.Error.Column}|{error.Error.Id}|{error.Error.Message}";

    /// <summary>The blocked stop <paramref name="session"/> last met in the state directory, or null when it met none that reads back.</summary>
    internal static BlockedStop? Load(string stateDirectory, string session)
    {
        try
        {
            var path = BlockedFile(stateDirectory, session);
            if (!File.Exists(path))
                return null;
            return JsonSerializer.Deserialize(File.ReadAllText(path), BlockedStopJson.Default.BlockedStop);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>The blocked stop <paramref name="session"/> last met in <paramref name="root"/>, or null.</summary>
    internal static BlockedStop? Load(RepoRoot root, string session) => Load(root.StateDirectory, session);

    /// <summary>
    ///     Records <paramref name="stop"/> as the stop <paramref name="session"/> last met, replacing its file through a
    ///     temporary beside it. A failure to write it is dropped: the next stop then blocks again, which is the safe side.
    /// </summary>
    internal static void Save(string stateDirectory, string session, BlockedStop stop)
    {
        try
        {
            WriteAtomic(BlockedFile(stateDirectory, session), JsonSerializer.Serialize(stop, BlockedStopJson.Default.BlockedStop));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Records <paramref name="stop"/> as the stop <paramref name="session"/> last met in <paramref name="root"/>.</summary>
    internal static void Save(RepoRoot root, string session, BlockedStop stop) => Save(root.StateDirectory, session, stop);

    /// <summary>The stop a blocked stop records for <paramref name="errors"/> on <paramref name="tree"/> at <paramref name="blockedAt"/>.</summary>
    internal static BlockedStop StopFor(IReadOnlyList<ReportedError> errors, string? tree, DateTimeOffset blockedAt) =>
        new([.. errors.Select(KeyOf).Order(StringComparer.Ordinal)], tree, blockedAt);

    /// <summary>The blocked stop a missing restore records for <paramref name="restoreText"/> at <paramref name="blockedAt"/>.</summary>
    internal static BlockedStop RestoreStopFor(string restoreText, DateTimeOffset blockedAt) =>
        new([$"{RestoreKeyPrefix}{restoreText.Trim()}"], null, blockedAt);

    /// <summary>The one held error a missing-restore stop carries, so it can never read as a compiler error's key.</summary>
    private const string RestoreKeyPrefix = "restore-needed|";

    /// <summary>
    ///     Records that <paramref name="session"/> wrote <paramref name="relativePaths"/> at <paramref name="at"/>. The
    ///     history is rewritten whole through a temporary beside it, one line per path at its latest written time, so
    ///     concurrent hooks never append into one another and the file holds at most <see cref="MaxWrittenPaths"/>
    ///     lines however long the session runs.
    /// </summary>
    internal static void NoteWritten(string stateDirectory, string session, IEnumerable<string> relativePaths, DateTimeOffset at)
    {
        try
        {
            var paths = relativePaths.Distinct(StringComparer.Ordinal).ToList();
            if (paths.Count == 0)
                return;
            var latest = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
            foreach (var (writtenAt, path) in ReadWritten(stateDirectory, session))
            {
                if (!latest.TryGetValue(path, out var held) || writtenAt > held)
                    latest[path] = writtenAt;
            }

            foreach (var path in paths)
            {
                if (!latest.TryGetValue(path, out var held) || at > held)
                    latest[path] = at;
            }

            var kept = latest
                .OrderBy(kv => kv.Value)
                .Skip(Math.Max(0, latest.Count - MaxWrittenPaths))
                .ToList();
            var content = string.Join(Environment.NewLine, kept.Select(kv => $"{kv.Value.UtcTicks}\t{kv.Key}"));
            if (content.Length > 0)
                content += Environment.NewLine;
            WriteAtomic(WrittenFile(stateDirectory, session), content);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Records that <paramref name="session"/> wrote the files at <paramref name="relativePaths"/> in <paramref name="root"/>.</summary>
    internal static void NoteWritten(RepoRoot root, string session, IEnumerable<string> relativePaths) =>
        NoteWritten(root.StateDirectory, session, relativePaths, DateTimeOffset.UtcNow);

    /// <summary>
    ///     Records <paramref name="relativePaths"/> as written by <paramref name="session"/> at <paramref name="at"/>, once
    ///     per file since <paramref name="since"/>: a file that already has a written time after <paramref name="since"/>
    ///     is not recorded again, so a post-edit hook for a file the session already wrote after its last blocked stop
    ///     writes no state file. A file with no written time after <paramref name="since"/> is recorded, so a stop
    ///     still tells a file written after that block from one written before it.
    /// </summary>
    internal static void NoteWrittenOnce(string stateDirectory, string session, IEnumerable<string> relativePaths, DateTimeOffset since, DateTimeOffset at)
    {
        var paths = relativePaths.Distinct(StringComparer.Ordinal).ToList();
        if (paths.Count == 0)
            return;
        var latest = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var (writtenAt, path) in ReadWritten(stateDirectory, session))
        {
            if (!latest.TryGetValue(path, out var held) || writtenAt > held)
                latest[path] = writtenAt;
        }

        var missing = paths.Where(p => !latest.TryGetValue(p, out var held) || held <= since).ToList();
        if (missing.Count > 0)
            NoteWritten(stateDirectory, session, missing, at);
    }

    /// <summary>Records <paramref name="relativePaths"/> as written by <paramref name="session"/> in <paramref name="root"/> at most once since its last blocked stop.</summary>
    internal static void NoteWrittenOnce(RepoRoot root, string session, IEnumerable<string> relativePaths)
    {
        var since = Load(root, session)?.BlockedAt ?? DateTimeOffset.MinValue;
        NoteWrittenOnce(root.StateDirectory, session, relativePaths, since, DateTimeOffset.UtcNow);
    }

    /// <summary>Every repository-relative path <paramref name="session"/> has written in the state directory, with forward slashes as written.</summary>
    internal static HashSet<string> AllWritten(string stateDirectory, string session) =>
        [.. ReadWritten(stateDirectory, session).Select(w => w.Path)];

    /// <summary>Every repository-relative path <paramref name="session"/> has written in <paramref name="root"/>.</summary>
    internal static HashSet<string> AllWritten(RepoRoot root, string session) => AllWritten(root.StateDirectory, session);

    /// <summary>The paths <paramref name="session"/> wrote after <paramref name="since"/>, each once.</summary>
    internal static HashSet<string> WrittenSince(string stateDirectory, string session, DateTimeOffset since) =>
        [.. ReadWritten(stateDirectory, session).Where(w => w.At > since).Select(w => w.Path)];

    /// <summary>The paths <paramref name="session"/> wrote in <paramref name="root"/> after <paramref name="since"/>.</summary>
    internal static HashSet<string> WrittenSince(RepoRoot root, string session, DateTimeOffset since) => WrittenSince(root.StateDirectory, session, since);

    /// <summary>
    ///     True when <paramref name="current"/> is the blocked answer <paramref name="previous"/> holds: the same error
    ///     set, the same tree where both checks stamped one, and no error in a file the session wrote after that block.
    /// </summary>
    internal static bool IsRepeat(BlockedStop? previous, IReadOnlyList<ReportedError> current, string? tree, IReadOnlySet<string> writtenSince)
    {
        if (previous is null || current.Count == 0)
            return false;
        if (previous.Tree is not null && tree is not null && previous.Tree != tree)
            return false;
        var keys = current.Select(KeyOf).Order(StringComparer.Ordinal).ToList();
        if (!keys.SequenceEqual(previous.Errors.Order(StringComparer.Ordinal)))
            return false;
        return !current.Any(e => writtenSince.Contains(e.Error.Path));
    }

    /// <summary>
    ///     True when <paramref name="restoreText"/> is the missing-restore answer <paramref name="previous"/> holds and
    ///     the session wrote nothing after that block, so blocking again would repeat an answer it cannot act on
    ///     without the restore between the two stops.
    /// </summary>
    internal static bool IsRestoreRepeat(BlockedStop? previous, string restoreText, IReadOnlySet<string> writtenSince) =>
        previous is not null
        && previous.Errors.Length == 1
        && previous.Errors[0] == $"{RestoreKeyPrefix}{restoreText.Trim()}"
        && writtenSince.Count == 0;

    /// <summary>
    ///     How many of <paramref name="current"/> the blocked answer <paramref name="previous"/> did not hold, and how
    ///     many of those sit in a file the session wrote. With no blocked answer held, every error counts as unseen.
    /// </summary>
    internal static (int Unseen, int InEditedFiles) Delta(BlockedStop? previous, IReadOnlyList<ReportedError> current, IReadOnlySet<string> editedFiles)
    {
        var held = previous is null ? new HashSet<string>(StringComparer.Ordinal) : new HashSet<string>(previous.Errors, StringComparer.Ordinal);
        var unseen = current.Where(e => !held.Contains(KeyOf(e))).ToList();
        return (unseen.Count, unseen.Count(e => editedFiles.Contains(e.Error.Path)));
    }

    /// <summary>
    ///     Writes <paramref name="content"/> to <paramref name="path"/> through a uniquely named temporary beside it,
    ///     moved onto the path as <see cref="SettingsFile.MoveWithRetry"/> moves a settings file. A concurrent reader
    ///     sees the file before or after, never half written; a failure deletes the temporary and throws.
    /// </summary>
    private static void WriteAtomic(string path, string content)
    {
        var folder = Path.GetDirectoryName(path) ?? throw new InvalidOperationException($"the blocked stops path has no directory: {path}");
        Directory.CreateDirectory(folder);
        var temp = Path.Combine(folder, $".{Path.GetFileName(path)}.{Guid.NewGuid().ToString("N")}.tmp");
        try
        {
            File.WriteAllText(temp, content);
            SettingsFile.MoveWithRetry(() => File.Move(temp, path, overwrite: true), Thread.Sleep);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                // The write itself failed; the exception below is the one to show.
            }

            throw;
        }
    }

    private static string BlockedFile(string stateDirectory, string session) => Path.Combine(stateDirectory, $"stop-blocked-{Hash(session)}.json");

    private static string WrittenFile(string stateDirectory, string session) => Path.Combine(stateDirectory, $"stop-written-{Hash(session)}.tsv");

    private static List<(DateTimeOffset At, string Path)> ReadWritten(string stateDirectory, string session)
    {
        var written = new List<(DateTimeOffset At, string Path)>();
        try
        {
            var path = WrittenFile(stateDirectory, session);
            if (!File.Exists(path))
                return written;
            foreach (var line in File.ReadAllLines(path))
            {
                var tab = line.IndexOf('\t');
                if (tab <= 0 || tab == line.Length - 1)
                    continue;
                if (long.TryParse(line[..tab], System.Globalization.CultureInfo.InvariantCulture, out var ticks))
                    written.Add((new DateTimeOffset(ticks, TimeSpan.Zero), line[(tab + 1)..]));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }

        return written;
    }

    // 128 bits of the session hash name the file: two sessions merge their histories only on a collision past any fleet size.
    private static string Hash(string session) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(session)))[..32];

    [JsonSerializable(typeof(BlockedStop))]
    private sealed partial class BlockedStopJson : JsonSerializerContext
    {
    }
}
