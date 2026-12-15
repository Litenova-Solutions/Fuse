using System.Security.Cryptography;
using System.Text;
using Fuse.Client;
using Fuse.Failures;
using Fuse.Operations.Session;
using Fuse.Paths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Refactor;
using Fuse.Protocol.Requests;
using Fuse.Repo.Git;
namespace Fuse.Operations.Refactor;

/// <summary>
///     Applies a planned refactoring to the working tree in the client process. Every file the plan touches is read
///     and hashed before anything is written; any change on disk since planning, any existing move destination, and
///     any write or move failure stops the apply, and a failure past the first write rolls every change back.
/// </summary>
internal static class RefactorApplier
{
    /// <summary>How long the post-apply session credit waits for the engine before the apply returns without it.</summary>
    private static readonly TimeSpan AttributionTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Sends one request to the repository's engine; a test replaces it to capture the session credit.</summary>
    internal static Func<RepoRoot, EngineRequest, TimeSpan, CancellationToken, Task<EngineResponse>> SessionTransport { get; set; } =
        (root, request, timeout, cancellationToken) => EngineClient.SendAsync(root, request, timeout, cancellationToken);

    /// <summary>
    ///     Applies <paramref name="plan"/> to the repository at <paramref name="root"/>. A plan that is not clean is
    ///     refused unless <paramref name="allowErrors"/> is set and it holds no conflicts.
    /// </summary>
    /// <param name="root">The repository whose working tree the plan changes.</param>
    /// <param name="plan">The engine's verified plan of edits, moves, and deletes.</param>
    /// <param name="allowErrors">True to apply a plan with introduced errors but no conflicts.</param>
    public static ApplyOutcome Apply(RepoRoot root, RefactorPlanReport plan, bool allowErrors)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(plan);

        if (!plan.IsClean && !(allowErrors && plan.Conflicts.Length == 0))
            return new ApplyOutcome.Refused(UncleanMessage(plan), 1);

        using var applyLock = TryAcquireApplyLock(root, out var lockRefusal);
        if (lockRefusal is not null)
            return lockRefusal;

        try
        {
            var resolved = ResolvePaths(root, plan);
            var verified = VerifyBases(resolved);
            CheckDestinations(resolved);
            var prepared = PrepareEdits(resolved, verified);
            Mutate(resolved, verified, prepared);
            CleanFolders(resolved);
        }
        catch (RefusalException e)
        {
            return e.Refusal;
        }

        RecordSessionCredit(root, plan);
        return new ApplyOutcome.Applied(plan.Edits.Length, plan.Moves.Length, plan.Deletes.Length);
    }

    /// <summary>Every plan path resolved to an absolute path; every path lies inside the repository.</summary>
    private sealed record ResolvedPlan(
        RepoRoot Root,
        IReadOnlyList<(PlannedMove Move, string Source, string Target)> Moves,
        IReadOnlyList<(PlannedEdit Edit, string Absolute)> Edits,
        IReadOnlyList<string> Deletes,
        Dictionary<string, string> MoveTargetToSource);

    /// <summary>Every file the plan touches: its bytes on disk, and for edited and moved files the decoded text the edits apply to.</summary>
    private sealed record VerifiedFiles(
        Dictionary<string, byte[]> Originals,
        Dictionary<string, (FileEncodingPreserver.DecodedFile Decoded, string Normalized)> Bases);

    /// <summary>Carries a refusal out of a check phase to <see cref="Apply"/>, which returns it without writing.</summary>
    private sealed class RefusalException : Exception
    {
        public RefusalException(ApplyOutcome.Refused refusal)
        {
            Refusal = refusal;
        }

        /// <summary>The refusal the apply returns.</summary>
        public ApplyOutcome.Refused Refusal { get; }
    }

    /// <summary>Throws <see cref="RefusalException"/> carrying the refusal.</summary>
    private static void Refuse(string message, int exitCode) => throw new RefusalException(new ApplyOutcome.Refused(message, exitCode));

    /// <summary>
    ///     Takes this repository's apply lock (<c>apply.lock</c> in its state directory, held with
    ///     <see cref="FileShare.None"/> for the whole apply) so two applies never plan against and write the same
    ///     bases at once. The operating system releases the lock when the holder's stream closes, crash included.
    /// </summary>
    /// <param name="root">The repository whose applies the lock serializes.</param>
    /// <param name="refusal">The refusal to return when another apply holds the lock, or null when it was taken.</param>
    private static ApplyLock? TryAcquireApplyLock(RepoRoot root, out ApplyOutcome.Refused? refusal)
    {
        refusal = null;
        try
        {
            Directory.CreateDirectory(root.StateDirectory);
            var stream = new FileStream(Path.Combine(root.StateDirectory, "apply.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            return new ApplyLock(stream);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            refusal = new ApplyOutcome.Refused("fuse: another refactor apply is running for this repository; wait for it to finish and plan again", 2);
            return null;
        }
    }

    /// <summary>Holds one repository's apply lock until disposed.</summary>
    private sealed class ApplyLock : IDisposable
    {
        private readonly FileStream _stream;

        public ApplyLock(FileStream stream)
        {
            _stream = stream;
        }

        /// <summary>Releases the lock.</summary>
        public void Dispose() => _stream.Dispose();
    }

    /// <summary>Every plan path resolved to an absolute path.</summary>
    /// <exception cref="RefusalException">A path lies outside the repository or is not a valid path.</exception>
    private static ResolvedPlan ResolvePaths(RepoRoot root, RefactorPlanReport plan)
    {
        try
        {
            var moves = new List<(PlannedMove Move, string Source, string Target)>();
            foreach (var move in plan.Moves)
            {
                var source = root.PathOf(move.SourcePath).Absolute;
                var target = root.PathOf(move.TargetPath).Absolute;
                if (!root.Contains(source) || !root.Contains(target))
                    Refuse("fuse: the refactor plan names a path outside the repository; plan again", 2);
                moves.Add((move, source, target));
            }

            var targetToSource = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (_, source, target) in moves)
                targetToSource[target] = source;

            var edits = new List<(PlannedEdit Edit, string Absolute)>();
            foreach (var edit in plan.Edits)
            {
                var absolute = root.PathOf(edit.Path).Absolute;
                if (!root.Contains(absolute))
                    Refuse("fuse: the refactor plan names a path outside the repository; plan again", 2);
                edits.Add((edit, absolute));
            }

            var deletes = new List<string>();
            foreach (var deleted in plan.Deletes)
            {
                var absolute = root.PathOf(deleted).Absolute;
                if (!root.Contains(absolute))
                    Refuse("fuse: the refactor plan names a path outside the repository; plan again", 2);
                deletes.Add(absolute);
            }

            return new ResolvedPlan(root, moves, edits, deletes, targetToSource);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException)
        {
            throw new RefusalException(new ApplyOutcome.Refused($"fuse: the refactor plan names a path that is not a valid path ({e.Message}); plan again", 2));
        }
    }

    /// <summary>
    ///     Reads every file the plan touches and checks its hash against the base the engine planned from. A file
    ///     the plan only deletes has no base on the wire, so its hash is checked against its HEAD content instead:
    ///     a delete planned over the committed file must not silently discard edits made since.
    /// </summary>
    /// <exception cref="RefusalException">A file is missing, unreadable, not UTF-8, or changed since planning.</exception>
    private static VerifiedFiles VerifyBases(ResolvedPlan resolved)
    {
        var originals = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var bases = new Dictionary<string, (FileEncodingPreserver.DecodedFile Decoded, string Normalized)>(StringComparer.Ordinal);
        using var headReader = new GitBlobReader(resolved.Root.Path);
        foreach (var absolute in ReferencedFiles(resolved))
        {
            byte[] bytes;
            try
            {
                bytes = File.ReadAllBytes(absolute);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Refuse(File.Exists(absolute)
                    ? $"fuse: could not read {Relative(resolved, absolute)} ({e.Message}); plan again"
                    : $"fuse: {Relative(resolved, absolute)} is missing on disk since planning; plan again", 2);
                continue;
            }

            originals[absolute] = bytes;
            var expected = ExpectedBase(resolved, absolute);
            if (expected is null)
            {
                VerifyDeleteAgainstHead(resolved, headReader, absolute, bytes);
                continue;
            }

            FileEncodingPreserver.DecodedFile decoded;
            try
            {
                decoded = FileEncodingPreserver.Decode(bytes);
            }
            catch (DecoderFallbackException)
            {
                Refuse($"fuse: {Relative(resolved, absolute)} is not valid UTF-8; plan again", 2);
                continue;
            }

            var normalized = FileEncodingPreserver.Normalize(decoded);
            var actual = FileEncodingPreserver.BaseSha256(normalized);
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                Refuse($"fuse: {Relative(resolved, absolute)} changed on disk since planning (base {Short(expected)}, disk {Short(actual)}); plan again", 2);
            bases[absolute] = (decoded, normalized);
        }

        return new VerifiedFiles(originals, bases);
    }

    /// <summary>
    ///     Refuses a delete-only file whose bytes on disk no longer hash as its HEAD content does, so edits made
    ///     since planning are never discarded by a delete. A file HEAD does not hold (a new file the plan
    ///     deletes) has no HEAD base to check against and keeps its presence check.
    /// </summary>
    /// <exception cref="RefusalException">HEAD cannot be read, or the file changed on disk since planning.</exception>
    private static void VerifyDeleteAgainstHead(ResolvedPlan resolved, GitBlobReader headReader, string absolute, byte[] bytes)
    {
        var relative = Relative(resolved, absolute);
        byte[]? headBytes;
        try
        {
            headBytes = headReader.Read("HEAD", relative);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FuseException)
        {
            Refuse($"fuse: could not read {relative} at HEAD to verify the delete ({e.Message}); plan again", 2);
            return;
        }

        if (headBytes is null)
            return;
        var (expected, actual) = BaseHashPair(headBytes, bytes);
        if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            Refuse($"fuse: {relative} changed on disk since planning (base {Short(expected)}, disk {Short(actual)}); plan again", 2);
    }

    /// <summary>The normalized-text SHA-256 pair for HEAD and disk bytes, or the raw-bytes pair when either side is not UTF-8.</summary>
    private static (string Expected, string Actual) BaseHashPair(byte[] headBytes, byte[] diskBytes)
    {
        try
        {
            var head = FileEncodingPreserver.BaseSha256(FileEncodingPreserver.Normalize(FileEncodingPreserver.Decode(headBytes)));
            var disk = FileEncodingPreserver.BaseSha256(FileEncodingPreserver.Normalize(FileEncodingPreserver.Decode(diskBytes)));
            return (head, disk);
        }
        catch (DecoderFallbackException)
        {
            return (
                Convert.ToHexStringLower(SHA256.HashData(headBytes)),
                Convert.ToHexStringLower(SHA256.HashData(diskBytes)));
        }
    }

    /// <summary>Every absolute path the plan reads: edit sources (through the move map), move sources, and deletes.</summary>
    private static IEnumerable<string> ReferencedFiles(ResolvedPlan resolved)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (_, absolute) in resolved.Edits)
        {
            var onDisk = resolved.MoveTargetToSource.GetValueOrDefault(absolute, absolute);
            if (seen.Add(onDisk))
                yield return onDisk;
        }

        foreach (var (_, source, _) in resolved.Moves)
        {
            if (seen.Add(source))
                yield return source;
        }

        foreach (var absolute in resolved.Deletes)
        {
            if (seen.Add(absolute))
                yield return absolute;
        }
    }

    /// <summary>The base hash the plan expects for <paramref name="absolute"/>, or null for a file the plan only deletes.</summary>
    private static string? ExpectedBase(ResolvedPlan resolved, string absolute)
    {
        foreach (var (edit, editAbsolute) in resolved.Edits)
        {
            if (string.Equals(resolved.MoveTargetToSource.GetValueOrDefault(editAbsolute, editAbsolute), absolute, StringComparison.Ordinal))
                return edit.BaseSha256;
        }

        foreach (var (move, source, _) in resolved.Moves)
        {
            if (string.Equals(source, absolute, StringComparison.Ordinal))
                return move.BaseSha256;
        }

        return null;
    }

    /// <summary>Refuses when a move destination already exists, unless it is the source spelled with different casing.</summary>
    /// <exception cref="RefusalException">A destination exists or a move names its own file.</exception>
    private static void CheckDestinations(ResolvedPlan resolved)
    {
        foreach (var (_, source, target) in resolved.Moves)
        {
            if (string.Equals(source, target, StringComparison.Ordinal))
                Refuse($"fuse: cannot move {Relative(resolved, source)} onto itself", 2);
            if ((File.Exists(target) || Directory.Exists(target)) && !AtomicFileMover.IsCaseOnlyRename(source, target))
                Refuse($"fuse: cannot move {Relative(resolved, source)} to {Relative(resolved, target)}: the destination already exists", 2);
        }
    }

    /// <summary>Dry-runs every edit against its base text, so a corrupt offset refuses before any file is written.</summary>
    /// <exception cref="RefusalException">The plan edits one file twice or an edit does not fit its base text.</exception>
    private static Dictionary<string, string> PrepareEdits(ResolvedPlan resolved, VerifiedFiles verified)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var prepared = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (edit, absolute) in resolved.Edits)
        {
            if (!seen.Add(absolute))
                Refuse($"fuse: the refactor plan edits {Relative(resolved, absolute)} twice; plan again", 2);
            var onDisk = resolved.MoveTargetToSource.GetValueOrDefault(absolute, absolute);
            try
            {
                prepared[absolute] = FileEncodingPreserver.ApplyEdits(verified.Bases[onDisk].Normalized, edit.Edits);
            }
            catch (InvalidOperationException e)
            {
                Refuse($"fuse: the refactor plan edit for {Relative(resolved, absolute)} does not apply ({e.Message}); plan again", 2);
            }
        }

        return prepared;
    }

    /// <summary>Moves, edits, and deletes every file, rolling everything back when one step fails.</summary>
    /// <exception cref="RefusalException">A write, move, or delete failed; every change was rolled back.</exception>
    private static void Mutate(ResolvedPlan resolved, VerifiedFiles verified, Dictionary<string, string> prepared)
    {
        var journal = AtomicFileMover.BeginJournal();
        var current = resolved.Root.Path;
        try
        {
            foreach (var (_, source, target) in resolved.Moves)
            {
                current = source;
                journal.NoteMoved(source, target);
                AtomicFileMover.MoveAtomically(source, target);
            }

            foreach (var (_, absolute) in resolved.Edits)
            {
                current = absolute;
                var onDisk = resolved.MoveTargetToSource.GetValueOrDefault(absolute, absolute);
                var decoded = verified.Bases[onDisk].Decoded;
                journal.NoteWritten(absolute, verified.Originals[onDisk]);
                AtomicFileMover.WriteAtomically(absolute, FileEncodingPreserver.Encode(prepared[absolute], decoded.HasBom, decoded.Newline));
            }

            foreach (var absolute in resolved.Deletes)
            {
                current = absolute;
                journal.NoteWritten(absolute, verified.Originals[absolute]);
                File.Delete(absolute);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            var unrestored = journal.RollBack();
            if (unrestored.Count == 0)
                Refuse($"fuse: could not apply the refactor plan ({Relative(resolved, current)}: {e.Message}); every change was rolled back", 2);
            var names = string.Join(", ", unrestored.Select(path => Relative(resolved, path)));
            Refuse($"fuse: could not apply the refactor plan ({Relative(resolved, current)}: {e.Message}); rollback was incomplete: {names} could not be restored, so restore them from git or plan again", 2);
        }
    }

    /// <summary>Removes the source folders a move or delete emptied. Best effort: the apply already succeeded.</summary>
    private static void CleanFolders(ResolvedPlan resolved)
    {
        foreach (var (_, source, _) in resolved.Moves)
        {
            if (Path.GetDirectoryName(source) is { } folder)
                TryClean(resolved, folder);
        }

        foreach (var absolute in resolved.Deletes)
        {
            if (Path.GetDirectoryName(absolute) is { } folder)
                TryClean(resolved, folder);
        }
    }

    /// <summary>Removes empty folders without ever failing the apply they follow.</summary>
    private static void TryClean(ResolvedPlan resolved, string folder)
    {
        try
        {
            AtomicFileMover.RemoveEmptyParentFolders(resolved.Root, folder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The apply already succeeded; a folder that resists stays where it is.
        }
    }

    /// <summary>
    ///     Credits every edited and destination path to the session <c>FUSE_SESSION</c> names, so the next session
    ///     check attributes them to this apply. Best effort: the apply already succeeded, and the send only decides
    ///     how fast the next check credits the files. The operation must not send the same credit again.
    /// </summary>
    private static void RecordSessionCredit(RepoRoot root, RefactorPlanReport plan)
    {
        var session = SessionOperation.EnvironmentSession;
        if (session is null)
            return;
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var edit in plan.Edits)
            paths.Add(edit.Path);
        foreach (var move in plan.Moves)
            paths.Add(move.TargetPath);
        if (paths.Count == 0)
            return;
        try
        {
            SessionTransport(root, new EngineRequest.RecordSessionEdits(session, [.. paths]), AttributionTimeout, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            // The apply already succeeded; without the credit the next session check still reads the files from disk.
        }
    }

    /// <summary>The message for a plan that is not clean: its conflicts, or its introduced errors and the flag that permits them.</summary>
    private static string UncleanMessage(RefactorPlanReport plan)
    {
        var lines = new List<string>();
        if (plan.Conflicts.Length > 0)
        {
            lines.Add($"fuse: refactor plan has {plan.Conflicts.Length} conflict(s); resolve them and plan again");
            foreach (var conflict in plan.Conflicts)
                lines.Add($"conflict {conflict.Kind} {conflict.Path}: {conflict.Message}");
        }

        if (plan.IntroducedErrors.Length > 0)
        {
            lines.Add($"fuse: refactor plan introduces {plan.IntroducedErrors.Length} error(s); pass --allow-errors to apply it anyway");
            foreach (var error in plan.IntroducedErrors)
                lines.Add(error.Error.ToString());
        }

        if (lines.Count == 0)
            lines.Add("fuse: refactor plan is not clean; plan again");
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>The repository-relative path of <paramref name="absolute"/>, with forward slashes.</summary>
    private static string Relative(ResolvedPlan resolved, string absolute) => resolved.Root.PathOf(absolute).Relative;

    /// <summary>The first 12 characters of <paramref name="hash"/>, for naming a base in a refusal.</summary>
    private static string Short(string hash) => hash.Length > 12 ? hash[..12] : hash;
}
