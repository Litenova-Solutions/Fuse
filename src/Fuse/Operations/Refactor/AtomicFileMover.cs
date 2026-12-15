using Fuse.Paths;
namespace Fuse.Operations.Refactor;

/// <summary>
///     Writes and moves files through sibling temporary files with retry, removes the empty folders a move or delete
///     leaves behind, and journals every mutation so a half-applied plan rolls back. A virus scanner or the search
///     indexer can hold a file for a moment after it was written, so every replacement is tried up to
///     <see cref="MoveAttempts"/> times, matching the settings file.
/// </summary>
internal static class AtomicFileMover
{
    /// <summary>How many times a file replacement is tried before its failure is thrown.</summary>
    internal const int MoveAttempts = 5;

    /// <summary>The wait between two replacement attempts.</summary>
    internal static readonly TimeSpan MoveRetryDelay = TimeSpan.FromMilliseconds(50);

    /// <summary>
    ///     Runs <paramref name="move"/>, and runs it again after <see cref="MoveRetryDelay"/> while it throws
    ///     <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/>, up to <see cref="MoveAttempts"/> times in
    ///     all; the last failure is thrown.
    /// </summary>
    /// <param name="move">Replaces the target file with the temporary file beside it.</param>
    /// <param name="wait">Waits the given time; a test passes one that records it instead.</param>
    internal static void MoveWithRetry(Action move, Action<TimeSpan> wait)
    {
        ArgumentNullException.ThrowIfNull(move);
        ArgumentNullException.ThrowIfNull(wait);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                move();
                return;
            }
            catch (Exception e) when ((e is IOException or UnauthorizedAccessException) && attempt < MoveAttempts)
            {
                wait(MoveRetryDelay);
            }
        }
    }

    /// <summary>Writes <paramref name="content"/> to <paramref name="path"/>, creating its directory, through a sibling temporary file.</summary>
    /// <exception cref="IOException">The file could not be written or replaced, and no temporary file is left beside it.</exception>
    public static void WriteAtomically(string path, byte[] content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(content);
        var folder = Path.GetDirectoryName(path) ?? throw new InvalidOperationException($"the file path has no directory: {path}");
        Directory.CreateDirectory(folder);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".fuse-tmp";
        try
        {
            File.WriteAllBytes(temp, content);
            MoveWithRetry(() => File.Move(temp, path, overwrite: true), Thread.Sleep);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                // The write itself failed; the message below is the one to show.
            }

            throw new IOException($"could not write {path} ({e.Message})", e);
        }
    }

    /// <summary>True when <paramref name="source"/> and <paramref name="target"/> name the same file spelled with different casing.</summary>
    public static bool IsCaseOnlyRename(string source, string target) =>
        string.Equals(source, target, StringComparison.OrdinalIgnoreCase)
        && !string.Equals(source, target, StringComparison.Ordinal);

    /// <summary>
    ///     Moves <paramref name="source"/> to <paramref name="target"/>, creating the target directory. A rename that
    ///     changes only the casing moves through a uniquely named sibling first, because Windows NTFS refuses to move
    ///     a file onto a name that differs only in casing.
    /// </summary>
    /// <exception cref="IOException">The file could not be moved; a case-only rename leaves the source where it was.</exception>
    public static void MoveAtomically(string source, string target)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        var folder = Path.GetDirectoryName(target) ?? throw new InvalidOperationException($"the move target has no directory: {target}");
        Directory.CreateDirectory(folder);
        if (!IsCaseOnlyRename(source, target))
        {
            MoveWithRetry(() => File.Move(source, target, overwrite: false), Thread.Sleep);
            return;
        }

        var temp = source + "." + Guid.NewGuid().ToString("N") + ".fuse-tmp";
        MoveWithRetry(() => File.Move(source, temp), Thread.Sleep);
        try
        {
            MoveWithRetry(() => File.Move(temp, target), Thread.Sleep);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try
            {
                MoveWithRetry(() => File.Move(temp, source), Thread.Sleep);
            }
            catch (Exception restore) when (restore is IOException or UnauthorizedAccessException)
            {
                // The move itself failed; the message below is the one to show.
            }

            throw new IOException($"could not move {source} to {target} ({e.Message})", e);
        }
    }

    /// <summary>Deletes <paramref name="folder"/> and the folders above it while each is empty, stopping below the root.</summary>
    public static void RemoveEmptyParentFolders(RepoRoot root, string folder)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        var rootPath = Path.TrimEndingDirectorySeparator(root.Path);
        while (!string.Equals(Path.TrimEndingDirectorySeparator(folder), rootPath, StringComparison.OrdinalIgnoreCase)
               && folder.StartsWith(rootPath, StringComparison.OrdinalIgnoreCase)
               && Directory.Exists(folder)
               && !Directory.EnumerateFileSystemEntries(folder).Any())
        {
            Directory.Delete(folder);
            folder = Path.GetDirectoryName(folder) ?? throw new InvalidOperationException($"the settings folder has no parent: {folder}");
        }
    }

    /// <summary>Starts a journal for one apply transaction; the applier notes every mutation and rolls it back on failure.</summary>
    internal static Journal BeginJournal() => new();

    /// <summary>
    ///     The original bytes and moved paths of one apply transaction. <see cref="RollBack"/> restores written files
    ///     first, then moves every moved file back, so a file that was both moved and edited ends where it started
    ///     with the bytes it started with.
    /// </summary>
    internal sealed class Journal
    {
        private readonly List<(string Path, byte[]? Original)> _writes = [];

        private readonly List<(string Source, string Target)> _moves = [];

        public Journal()
        {
        }

        /// <summary>Notes that <paramref name="path"/> was written or created; <paramref name="original"/> is null when the file is new.</summary>
        public void NoteWritten(string path, byte[]? original)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            _writes.Add((path, original));
        }

        /// <summary>Notes that <paramref name="source"/> moved to <paramref name="target"/>.</summary>
        public void NoteMoved(string source, string target)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(source);
            ArgumentException.ThrowIfNullOrWhiteSpace(target);
            _moves.Add((source, target));
        }

        /// <summary>
        ///     Restores every noted file and move in reverse order, each written file atomically through a
        ///     temporary file. Never throws; a file that resists stays as it is and is named in the answer, so
        ///     the caller reports an incomplete rollback instead of claiming every change was undone.
        /// </summary>
        /// <returns>The paths that could not be restored to where and what they were, in restore order.</returns>
        public IReadOnlyList<string> RollBack()
        {
            var unrestored = new List<string>();
            for (var i = _writes.Count - 1; i >= 0; i--)
            {
                var (path, original) = _writes[i];
                try
                {
                    if (original is null)
                    {
                        if (File.Exists(path))
                            File.Delete(path);
                    }
                    else
                    {
                        WriteAtomically(path, original);
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // One file that resists never stops the rest from being restored.
                    unrestored.Add(path);
                }
            }

            for (var i = _moves.Count - 1; i >= 0; i--)
            {
                var (source, target) = _moves[i];
                try
                {
                    if (File.Exists(target) || Directory.Exists(target))
                        MoveAtomically(target, source);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // One file that resists never stops the rest from being restored.
                    unrestored.Add(source);
                }
            }

            return unrestored;
        }
    }
}
