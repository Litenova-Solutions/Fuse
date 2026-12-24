using System.Text;
using System.Text.Json;
using Fuse.Client;
using Fuse.Operations.Judge;
using Fuse.Paths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
using Fuse.Protocol.Swarm;
using Fuse.Protocol.Transport;
namespace Fuse.Operations.Swarm;

/// <summary>
///     <c>fuse swarm land &lt;planId&gt; [--apply] [--no-tests] [--json]</c>: lands the verified slices that still pass the
///     strict green rule on the integration ref. The landed slices' files are materialized into the integration
///     worktree uncommitted (bytes and modes copied from the slots, so binary assets survive), then re-verified
///     against the pre-land integration commit as one judge candidate over the uncommitted tree: an empty or
///     failing re-verification rolls the integration worktree back and lands nothing. Land is a preview of the main
///     tree by default: it commits on <c>refs/fuse-plans/&lt;planId&gt;</c>, advances the ledger's integration oid
///     through <c>Landed</c>, and unlocks downstream slices, while the main working tree stays untouched. With
///     <c>--apply</c> only, it takes the shared <c>apply.lock</c>, requires main's HEAD to equal the plan base and
///     every target file clean (or already holding the landed bytes from a stopped attempt), and writes the landed
///     files to main atomically with rollback.
/// </summary>
internal static class SwarmLandOperation
{
    /// <summary>How many paths one git add or clean call carries; longer lists chunk so the argument list stays bounded.</summary>
    private const int GitPathChunk = 100;

    /// <summary>Sends one request to the repository's engine; a test replaces it to capture the plan, judge, and land requests.</summary>
    internal static Func<RepoRoot, EngineRequest, TimeSpan, CancellationToken, Task<EngineResponse>> Transport { get; set; } =
        (root, request, timeout, cancellationToken) => EngineClient.SendAsync(root, request, timeout, cancellationToken);

    /// <summary>One main-tree file as it stood before an apply write, so a failed apply restores the tree exactly.</summary>
    /// <param name="RelativePath">Repository-relative path with forward slashes.</param>
    /// <param name="AbsolutePath">Absolute path in the main working tree.</param>
    /// <param name="Exists">True when the file stood in the main tree.</param>
    /// <param name="Bytes">The file's bytes before the write, or null when it did not exist.</param>
    /// <param name="Mode">The file's Unix mode bits, or -1 when no mode was read.</param>
    private sealed record MainOriginal(string RelativePath, string AbsolutePath, bool Exists, byte[]? Bytes, int Mode);

    /// <summary>Parses <paramref name="args"/> and runs the landing they name.</summary>
    /// <param name="root">The repository whose engine answers and whose pool holds the plan.</param>
    /// <param name="args">The tokens after <c>swarm</c>, starting with the mode.</param>
    /// <param name="cancellationToken">Cancels the waits for the engine.</param>
    /// <returns>The landed summary, or the refusal or engine message that ended the call.</returns>
    public static async Task<OperationResult> RunAsync(RepoRoot root, string[] args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(args);
        return SwarmArguments.Parse(args) switch
        {
            ParseResult<SwarmArguments>.Parsed parsed => await RunAsync(root, parsed.Value, cancellationToken).ConfigureAwait(false),
            ParseResult<SwarmArguments>.Refused refused => new OperationResult(Outcome.Unanswered, refused.Message),
            _ => throw new InvalidOperationException("a parse names no other outcome"),
        };
    }

    /// <summary>Lands the verified green subset of <paramref name="args"/>'s plan on its integration ref.</summary>
    /// <param name="root">The repository whose engine answers and whose pool and main tree the land writes.</param>
    /// <param name="args">The parsed swarm arguments; the mode must be <c>land</c>.</param>
    /// <param name="cancellationToken">Cancels the waits for the engine and the git work.</param>
    /// <returns>Clean when the subset landed, problems found when nothing passed or re-verification failed, or the refusal that ended the call.</returns>
    public static async Task<OperationResult> RunAsync(RepoRoot root, SwarmArguments args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(args);
        if (args.Mode != SwarmArguments.OperationMode.Land)
            return new OperationResult(Outcome.Unanswered, $"fuse: swarm land was asked to run {args.Mode}; name the mode again\n{SwarmArguments.LandUsage}");

        var (status, statusRefusal) = await SwarmVerifyOperation.PlanStatusAsync(root, args.PlanId, Transport, cancellationToken).ConfigureAwait(false);
        if (statusRefusal is not null)
            return statusRefusal;

        var selected = status!.Slices.Where(slice => string.Equals(slice.Status, "verified", StringComparison.Ordinal)).ToArray();
        if (selected.Length == 0)
        {
            return new OperationResult(
                Outcome.Unanswered,
                $"fuse: plan '{args.PlanId}' holds no verified slice to land; run fuse swarm verify {args.PlanId} first");
        }

        var landedStatus = status.Slices
            .Where(slice => string.Equals(slice.Status, "landed", StringComparison.Ordinal))
            .Select(slice => slice.SliceId)
            .ToHashSet(StringComparer.Ordinal);
        var selectedIds = selected.Select(slice => slice.SliceId).ToHashSet(StringComparer.Ordinal);
        foreach (var slice in selected)
        {
            var waiting = slice.Dependencies.Where(dep => !selectedIds.Contains(dep) && !landedStatus.Contains(dep)).ToArray();
            if (waiting.Length > 0)
            {
                return new OperationResult(
                    Outcome.Unanswered,
                    $"fuse: slice '{slice.SliceId}' waits on {string.Join(", ", waiting)}; verify and land its dependencies first");
            }
        }

        var preLandOid = status.IntegrationOid.Length > 0 ? status.IntegrationOid : status.BaseHeadOid;
        var integrationPath = SwarmVerifyOperation.IntegrationPath(root, args.PlanId);
        if (await SwarmVerifyOperation.EnsureIntegrationAsync(root, args.PlanId, preLandOid, integrationPath, cancellationToken).ConfigureAwait(false) is { } ensureRefusal)
            return new OperationResult(Outcome.Unanswered, ensureRefusal);

        var (candidates, touchedBySlice, loadRefusal) = await SwarmVerifyOperation.LoadCandidatesAsync(root, args.PlanId, selected, integrationPath, cancellationToken).ConfigureAwait(false);
        if (loadRefusal is not null)
            return new OperationResult(Outcome.Unanswered, loadRefusal);

        var (report, judgeRefusal) = await SwarmVerifyOperation.SendJudgeAsync(root, candidates!, bisect: true, runTests: !args.NoTests, Transport, cancellationToken).ConfigureAwait(false);
        if (judgeRefusal is not null)
            return judgeRefusal;

        var outcomes = SwarmVerifyOperation.SliceOutcomes(report!, selected, touchedBySlice!, status.Slices, args.NoTests);
        var landedOutcomes = outcomes.Where(outcome => outcome.Passed).ToArray();
        if (landedOutcomes.Length == 0)
        {
            return args.Json
                ? new OperationResult(Outcome.ProblemsFound, JsonSerializer.Serialize(report, ProtocolJson.Default.JudgeReport))
                : RenderNoGreen(args.PlanId, report!, outcomes);
        }

        var landedIds = landedOutcomes.Select(outcome => outcome.SliceId).ToArray();
        var landedSlices = selected.Where(slice => landedIds.Contains(slice.SliceId, StringComparer.Ordinal)).ToArray();
        var (pathsBySlice, changedRefusal) = await ChangedPathsBySliceAsync(root, args.PlanId, landedSlices, cancellationToken).ConfigureAwait(false);
        if (changedRefusal is not null)
            return new OperationResult(Outcome.Unanswered, changedRefusal);

        var writersByPath = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (sliceId, paths) in pathsBySlice)
        {
            foreach (var path in paths)
            {
                if (!writersByPath.TryGetValue(path, out var writers))
                    writersByPath[path] = writers = [];
                writers.Add(sliceId);
            }
        }

        var overlaps = writersByPath.Where(pair => pair.Value.Count > 1).ToArray();
        if (overlaps.Length > 0)
        {
            var named = string.Join("; ", overlaps.Select(pair => $"{pair.Key} ({string.Join(", ", pair.Value)})"));
            return new OperationResult(
                Outcome.Unanswered,
                $"fuse: landed slices write the same file, so no merged buffer exists on the client to materialize: {named}; land one writer at a time");
        }

        var landedPaths = writersByPath.Keys.OrderBy(path => path, StringComparer.Ordinal).ToArray();
        if (landedPaths.Length == 0)
        {
            return new OperationResult(
                Outcome.Unanswered,
                $"fuse: the verified slices of plan '{args.PlanId}' hold no file changes to land");
        }

        return await LandAsync(root, args, status, preLandOid, integrationPath, landedSlices, landedIds, pathsBySlice, landedPaths, report!, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     Materializes the landed slices into the integration worktree, re-verifies the uncommitted tree against
    ///     <paramref name="preLandOid"/>, optionally writes main, commits on the integration ref, and records
    ///     <c>Landed</c>. Every failure before the commit rolls the integration worktree (and, for <c>--apply</c>, the
    ///     main tree) back to its pre-land state.
    /// </summary>
    /// <param name="root">The repository whose pool, ref, and main tree the land writes.</param>
    /// <param name="args">The parsed land arguments.</param>
    /// <param name="status">The plan report the land started from.</param>
    /// <param name="preLandOid">The integration commit the re-verification and rollback anchor to.</param>
    /// <param name="integrationPath">The integration worktree path.</param>
    /// <param name="landedSlices">The verified slices that passed the land judge.</param>
    /// <param name="landedIds">The landed slice ids in judged order.</param>
    /// <param name="pathsBySlice">Each landed slice's changed paths.</param>
    /// <param name="landedPaths">Every landed path, sorted; each path has exactly one writer.</param>
    /// <param name="judgeReport">The land judge report the subset label is read from.</param>
    /// <param name="cancellationToken">Cancels the git work and engine waits.</param>
    /// <returns>The landed summary, or the refusal or problem that stopped the land.</returns>
    private static async Task<OperationResult> LandAsync(
        RepoRoot root,
        SwarmArguments args,
        PlanReport status,
        string preLandOid,
        string integrationPath,
        PlanReport.SliceEntry[] landedSlices,
        string[] landedIds,
        Dictionary<string, string[]> pathsBySlice,
        string[] landedPaths,
        JudgeReport judgeReport,
        CancellationToken cancellationToken)
    {
        if (Materialize(root, args.PlanId, landedSlices, pathsBySlice, integrationPath) is { } materializeRefusal)
        {
            await RollbackIntegrationAsync(integrationPath, preLandOid, landedPaths, cancellationToken).ConfigureAwait(false);
            return new OperationResult(Outcome.Unanswered, materializeRefusal);
        }

        var (reverifyReport, reverifyRefusal) = await ReverifyAsync(root, integrationPath, args.NoTests, cancellationToken).ConfigureAwait(false);
        if (reverifyRefusal is not null)
        {
            await RollbackIntegrationAsync(integrationPath, preLandOid, landedPaths, cancellationToken).ConfigureAwait(false);
            return new OperationResult(Outcome.Unanswered, reverifyRefusal);
        }

        var reverify = reverifyReport!;
        if (!SwarmVerifyOperation.GreenRuleOf(reverify, args.NoTests).Passed)
        {
            await RollbackIntegrationAsync(integrationPath, preLandOid, landedPaths, cancellationToken).ConfigureAwait(false);
            return args.Json
                ? new OperationResult(Outcome.ProblemsFound, JsonSerializer.Serialize(reverify, ProtocolJson.Default.JudgeReport))
                : RenderReverifyFailed(args.PlanId, preLandOid, reverify, args.NoTests);
        }

        MainOriginal[] originals = [];
        if (args.Apply)
        {
            var (applyRefusal, captured) = await ApplyToMainAsync(root, status, integrationPath, landedPaths, cancellationToken).ConfigureAwait(false);
            originals = captured;
            if (applyRefusal is not null)
            {
                await RollbackIntegrationAsync(integrationPath, preLandOid, landedPaths, cancellationToken).ConfigureAwait(false);
                return new OperationResult(Outcome.Unanswered, applyRefusal);
            }
        }

        var (newOid, commitRefusal) = await CommitIntegrationAsync(root, args.PlanId, integrationPath, landedIds, landedPaths, cancellationToken).ConfigureAwait(false);
        if (commitRefusal is not null)
        {
            await RollbackIntegrationAsync(integrationPath, preLandOid, landedPaths, cancellationToken).ConfigureAwait(false);
            if (args.Apply)
                RestoreMain(originals);
            return new OperationResult(Outcome.Unanswered, commitRefusal);
        }

        var subsetLabel = SwarmVerifyOperation.SubsetLabelOf(
            judgeReport,
            judgeReport.Verdicts.Length > 0 ? judgeReport.Verdicts.Length : landedIds.Length);
        var recordRequest = new EngineRequest.PlanRecordLand(args.PlanId, landedIds, newOid!, subsetLabel);
        var recordResponse = await Transport(root, recordRequest, TimeSpan.FromMinutes(2), cancellationToken).ConfigureAwait(false);
        if (recordResponse is not EngineResponse.PlanReportAnswered recorded)
        {
            var message = (recordResponse as EngineResponse.Unanswered)?.Message
                ?? $"the Fuse engine sent no plan report ({recordResponse.GetType().Name})";
            return new OperationResult(
                Outcome.Unanswered,
                $"fuse: landed commit {newOid} on refs/fuse-plans/{args.PlanId}, but the ledger did not record the land: {message}; run fuse plan status {args.PlanId} to reconcile");
        }

        if (args.Json)
            return new OperationResult(Outcome.Clean, JsonSerializer.Serialize(recorded.Report, ProtocolJson.Default.PlanReport));
        return RenderLanded(args.PlanId, judgeReport, landedIds, subsetLabel, newOid!, args.Apply, landedPaths.Length);
    }

    /// <summary>Every changed path of each landed slice's slot: tracked diff names plus untracked files, sorted.</summary>
    /// <param name="root">The repository the pool belongs to.</param>
    /// <param name="planId">Plan identifier naming the pool folder.</param>
    /// <param name="landedSlices">The landed slices.</param>
    /// <param name="cancellationToken">Cancels the git reads.</param>
    /// <returns>Each slice's changed paths, or the refusal to print.</returns>
    private static async Task<(Dictionary<string, string[]> PathsBySlice, string? Refusal)> ChangedPathsBySliceAsync(
        RepoRoot root,
        string planId,
        IReadOnlyList<PlanReport.SliceEntry> landedSlices,
        CancellationToken cancellationToken)
    {
        var bySlice = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var slice in landedSlices)
        {
            var slotPath = SwarmVerifyOperation.SlotPathOf(root, planId, slice);
            if (slotPath is null)
                return (bySlice, $"fuse: slice '{slice.SliceId}' of plan '{planId}' holds no worktree slot; claim it with fuse plan next first");
            var (paths, refusal) = await ChangedPathsAsync(slotPath, cancellationToken).ConfigureAwait(false);
            if (refusal is not null)
                return (bySlice, $"fuse: slice '{slice.SliceId}': {refusal}");
            bySlice[slice.SliceId] = paths;
        }

        return (bySlice, null);
    }

    /// <summary>One worktree's changed paths against its HEAD: tracked names and untracked files, NUL-separated, sorted.</summary>
    /// <param name="worktreePath">The worktree to read.</param>
    /// <param name="cancellationToken">Cancels the git reads.</param>
    /// <returns>The sorted repository-relative paths, or the refusal to print.</returns>
    private static async Task<(string[] Paths, string? Refusal)> ChangedPathsAsync(string worktreePath, CancellationToken cancellationToken)
    {
        var (diffExit, diff) = await SwarmVerifyOperation.GitAsync(worktreePath, ["diff", "--name-only", "-z", "HEAD"], cancellationToken).ConfigureAwait(false);
        if (diffExit != 0)
            return ([], $"fuse: git diff failed in '{worktreePath}': {diff.Trim()}");
        var (lsExit, untracked) = await SwarmVerifyOperation.GitAsync(worktreePath, ["ls-files", "--others", "--exclude-standard", "-z"], cancellationToken).ConfigureAwait(false);
        if (lsExit != 0)
            return ([], $"fuse: git cannot list untracked files in '{worktreePath}': {untracked.Trim()}");
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in diff.TrimEnd('\r', '\n').Split('\0', StringSplitOptions.RemoveEmptyEntries))
            paths.Add(path.Replace('\\', '/'));
        foreach (var path in untracked.TrimEnd('\r', '\n').Split('\0', StringSplitOptions.RemoveEmptyEntries))
            paths.Add(path.Replace('\\', '/'));
        return ([.. paths.OrderBy(path => path, StringComparer.Ordinal)], null);
    }

    /// <summary>
    ///     Copies every landed path from its single writer's slot into the integration worktree (bytes and file mode,
    ///     so binary assets and executables survive), and deletes paths the slot deleted. The caller checked that no
    ///     path has two writers, so no copy overwrites another slice's work.
    /// </summary>
    /// <param name="root">The repository the pool belongs to.</param>
    /// <param name="planId">Plan identifier naming the pool folder.</param>
    /// <param name="landedSlices">The landed slices, for their slot paths.</param>
    /// <param name="pathsBySlice">Each landed slice's changed paths.</param>
    /// <param name="integrationPath">The integration worktree path.</param>
    /// <returns>The refusal to print, or null when every path materialized.</returns>
    private static string? Materialize(
        RepoRoot root,
        string planId,
        IReadOnlyList<PlanReport.SliceEntry> landedSlices,
        IReadOnlyDictionary<string, string[]> pathsBySlice,
        string integrationPath)
    {
        foreach (var slice in landedSlices)
        {
            var slotPath = SwarmVerifyOperation.SlotPathOf(root, planId, slice);
            if (slotPath is null)
                return $"fuse: slice '{slice.SliceId}' of plan '{planId}' holds no worktree slot; claim it with fuse plan next first";
            var paths = pathsBySlice.GetValueOrDefault(slice.SliceId) ?? [];
            foreach (var relative in paths)
            {
                var source = AbsoluteUnder(slotPath, relative);
                var target = AbsoluteUnder(integrationPath, relative);
                try
                {
                    if (File.Exists(source))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        File.Copy(source, target, overwrite: true);
                        CopyMode(source, target);
                    }
                    else if (Directory.Exists(source))
                    {
                        return $"fuse: '{relative}' is a folder in slice '{slice.SliceId}'; land a file change instead";
                    }
                    else if (File.Exists(target))
                    {
                        File.Delete(target);
                    }
                    else if (Directory.Exists(target))
                    {
                        return $"fuse: '{relative}' is a folder in the integration worktree; remove it first";
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    return $"fuse: cannot materialize '{relative}' from slice '{slice.SliceId}' into the integration worktree: {e.Message}";
                }
            }
        }

        return null;
    }

    /// <summary>An absolute path under <paramref name="worktree"/> for one repository-relative path.</summary>
    /// <param name="worktree">The worktree root.</param>
    /// <param name="relativePath">Repository-relative path with forward slashes.</param>
    /// <returns>The absolute path.</returns>
    private static string AbsoluteUnder(string worktree, string relativePath) =>
        Path.Combine(worktree, relativePath.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>Copies one file's Unix mode bits to another file; a no-op where modes do not apply.</summary>
    /// <param name="source">The file to read the mode from.</param>
    /// <param name="target">The file to set the mode on.</param>
    private static void CopyMode(string source, string target)
    {
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(target, File.GetUnixFileMode(source));
    }

    /// <summary>One file's Unix mode bits for an atomic write, or -1 where modes do not apply.</summary>
    /// <param name="path">The file to read.</param>
    /// <returns>The mode bits, or -1 on Windows or when the file cannot be read.</returns>
    private static int ModeOf(string path)
    {
        if (OperatingSystem.IsWindows())
            return -1;
        try
        {
            return (int)File.GetUnixFileMode(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return -1;
        }
    }

    /// <summary>
    ///     Re-judges the materialized but uncommitted integration tree as one candidate against its own HEAD
    ///     (the pre-land integration commit in the caller), so an empty or vacuous materialization can never read
    ///     green: the caller also refuses an empty landed path set before materializing.
    /// </summary>
    /// <param name="root">The repository whose engine answers.</param>
    /// <param name="integrationPath">The integration worktree holding the uncommitted materialization.</param>
    /// <param name="noTests">True to re-verify with the compile and analyzer gates only, skipping the shadow tests.</param>
    /// <param name="cancellationToken">Cancels the git reads and the wait for the answer.</param>
    /// <returns>The re-verification report, or the refusal to print.</returns>
    private static async Task<(JudgeReport? Report, string? Refusal)> ReverifyAsync(
        RepoRoot root,
        string integrationPath,
        bool noTests,
        CancellationToken cancellationToken)
    {
        var (loaded, refusal) = await CandidateDiffLoader.LoadCandidateAsync(integrationPath, integrationPath, cancellationToken).ConfigureAwait(false);
        if (loaded is null)
            return (null, refusal ?? $"fuse: the materialized integration worktree at '{integrationPath}' does not exist");
        if (!loaded.Diff.Contains("diff --git", StringComparison.Ordinal))
            return (null, "fuse: the materialized integration tree holds no diff to re-verify; nothing was landed");
        var bytes = Encoding.UTF8.GetByteCount(loaded.Diff);
        if (bytes > JudgeLimits.MaxDiffBytes)
        {
            return (null,
                $"fuse: the materialized diff holds {bytes} bytes, more than the {JudgeLimits.MaxDiffBytes / (1024 * 1024)} MB one re-verification candidate holds; land fewer slices at a time");
        }

        var candidate = new JudgeRequest.Candidate("integration", loaded.Diff, integrationPath);
        var (report, judgeRefusal) = await SwarmVerifyOperation.SendJudgeAsync(root, [candidate], bisect: false, runTests: !noTests, Transport, cancellationToken).ConfigureAwait(false);
        return judgeRefusal is not null ? (null, judgeRefusal.Text) : (report, null);
    }

    /// <summary>Restores the integration worktree to <paramref name="preLandOid"/> and removes the materialized paths.</summary>
    /// <param name="integrationPath">The integration worktree path.</param>
    /// <param name="preLandOid">The commit to restore.</param>
    /// <param name="landedPaths">The paths the land materialized.</param>
    /// <param name="cancellationToken">Cancels the git work.</param>
    /// <returns>A task to await; rollback is best-effort and reports nothing.</returns>
    private static async Task RollbackIntegrationAsync(
        string integrationPath,
        string preLandOid,
        string[] landedPaths,
        CancellationToken cancellationToken)
    {
        await SwarmVerifyOperation.GitAsync(integrationPath, ["reset", "--hard", "-q", preLandOid], cancellationToken).ConfigureAwait(false);
        foreach (var chunk in landedPaths.Chunk(GitPathChunk))
        {
            var args = new List<string> { "clean", "-fd", "-q", "--" };
            args.AddRange(chunk);
            await SwarmVerifyOperation.GitAsync(integrationPath, args, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Commits the materialized paths in the integration worktree and advances <c>refs/fuse-plans/&lt;planId&gt;</c> to the new commit.</summary>
    /// <param name="root">The repository whose ref advances.</param>
    /// <param name="planId">Plan identifier naming the ref.</param>
    /// <param name="integrationPath">The integration worktree path.</param>
    /// <param name="landedIds">The landed slice ids for the commit message.</param>
    /// <param name="landedPaths">Every landed path.</param>
    /// <param name="cancellationToken">Cancels the git work.</param>
    /// <returns>The new commit oid, or the refusal to print.</returns>
    private static async Task<(string? Oid, string? Refusal)> CommitIntegrationAsync(
        RepoRoot root,
        string planId,
        string integrationPath,
        string[] landedIds,
        string[] landedPaths,
        CancellationToken cancellationToken)
    {
        foreach (var chunk in landedPaths.Chunk(GitPathChunk))
        {
            var add = new List<string> { "add", "-A", "--" };
            add.AddRange(chunk);
            var (addExit, addOutput) = await SwarmVerifyOperation.GitAsync(integrationPath, add, cancellationToken).ConfigureAwait(false);
            if (addExit != 0)
                return (null, $"fuse: git cannot stage the landed files: {addOutput.Trim()}");
        }

        var message = $"fuse swarm land {planId}: {string.Join(", ", landedIds)}";
        var (commitExit, commitOutput) = await SwarmVerifyOperation.GitAsync(integrationPath, ["commit", "-q", "-m", message], cancellationToken).ConfigureAwait(false);
        if (commitExit != 0)
            return (null, $"fuse: git cannot commit the landed files on the integration worktree: {commitOutput.Trim()}");
        var (headExit, head) = await SwarmVerifyOperation.GitAsync(integrationPath, ["rev-parse", "HEAD"], cancellationToken).ConfigureAwait(false);
        if (headExit != 0)
            return (null, $"fuse: git cannot read the landed commit: {head.Trim()}");
        var oid = head.Trim();
        var refName = $"refs/fuse-plans/{planId}";
        var (refExit, refOutput) = await SwarmVerifyOperation.GitAsync(root.Path, ["update-ref", refName, oid], cancellationToken).ConfigureAwait(false);
        return refExit == 0
            ? (oid, null)
            : (null, $"fuse: git cannot advance {refName} to {oid}: {refOutput.Trim()}");
    }

    /// <summary>
    ///     Writes the landed files to the main working tree under the shared <c>apply.lock</c>: main's HEAD must
    ///     equal the plan base, and every target file must be clean or already hold the landed bytes (a stopped
    ///     earlier attempt). Each file lands by temp file and rename; any failure restores every captured original.
    /// </summary>
    /// <param name="root">The repository whose main tree the apply writes.</param>
    /// <param name="status">The plan report naming the plan base.</param>
    /// <param name="integrationPath">The integration worktree holding the landed bytes.</param>
    /// <param name="landedPaths">Every landed path.</param>
    /// <param name="cancellationToken">Cancels the git reads.</param>
    /// <returns>The refusal to print (originals are then empty or restored) and the captured originals on success.</returns>
    private static async Task<(string? Refusal, MainOriginal[] Originals)> ApplyToMainAsync(
        RepoRoot root,
        PlanReport status,
        string integrationPath,
        string[] landedPaths,
        CancellationToken cancellationToken)
    {
        FileStream lockStream;
        try
        {
            Directory.CreateDirectory(root.StateDirectory);
            lockStream = new FileStream(Path.Combine(root.StateDirectory, "apply.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return ("fuse: another apply is running for this repository; wait for it to finish and land again", []);
        }

        using (lockStream)
        {
            var (headExit, head) = await SwarmVerifyOperation.GitAsync(root.Path, ["rev-parse", "HEAD"], cancellationToken).ConfigureAwait(false);
            if (headExit != 0)
                return ($"fuse: git cannot read the main HEAD: {head.Trim()}", []);
            if (!string.Equals(head.Trim(), status.BaseHeadOid, StringComparison.Ordinal))
            {
                return ($"fuse: main HEAD is {head.Trim()}, but plan '{status.PlanId}' was compiled from {status.BaseHeadOid}; land onto the plan base first", []);
            }

            var landedBytes = new Dictionary<string, byte[]?>(StringComparer.Ordinal);
            foreach (var relative in landedPaths)
            {
                var source = AbsoluteUnder(integrationPath, relative);
                landedBytes[relative] = File.Exists(source) ? await File.ReadAllBytesAsync(source, cancellationToken).ConfigureAwait(false) : null;
            }

            var (dirty, dirtyRefusal) = await DirtyPathsAsync(root.Path, landedPaths, cancellationToken).ConfigureAwait(false);
            if (dirtyRefusal is not null)
                return (dirtyRefusal, []);
            var blocked = new List<string>();
            foreach (var relative in dirty)
            {
                var mainPath = AbsoluteUnder(root.Path, relative);
                var mainBytes = File.Exists(mainPath) ? await File.ReadAllBytesAsync(mainPath, cancellationToken).ConfigureAwait(false) : null;
                if (!BytesEqual(mainBytes, landedBytes[relative]))
                    blocked.Add(relative);
            }

            if (blocked.Count > 0)
            {
                return ($"fuse: landed files are dirty in the main working tree and do not hold the landed bytes: {string.Join(", ", blocked)}; settle them first", []);
            }

            var originals = new List<MainOriginal>(landedPaths.Length);
            foreach (var relative in landedPaths)
            {
                var mainPath = AbsoluteUnder(root.Path, relative);
                originals.Add(File.Exists(mainPath)
                    ? new MainOriginal(relative, mainPath, true, await File.ReadAllBytesAsync(mainPath, cancellationToken).ConfigureAwait(false), ModeOf(mainPath))
                    : new MainOriginal(relative, mainPath, false, null, -1));
            }

            try
            {
                foreach (var relative in landedPaths)
                {
                    var target = AbsoluteUnder(root.Path, relative);
                    var bytes = landedBytes[relative];
                    if (bytes is null)
                    {
                        if (File.Exists(target))
                            File.Delete(target);
                    }
                    else
                    {
                        var source = AbsoluteUnder(integrationPath, relative);
                        AtomicWrite(target, bytes, ModeOf(source));
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                RestoreMain([.. originals]);
                return ($"fuse: writing landed files to the main working tree failed: {e.Message}; the main working tree was restored", []);
            }

            return (null, [.. originals]);
        }
    }

    /// <summary>The landed target paths git reports dirty or untracked in the main tree.</summary>
    /// <param name="rootPath">The main working tree path.</param>
    /// <param name="landedPaths">Every landed path, so the status stays scoped to the targets.</param>
    /// <param name="cancellationToken">Cancels the git read.</param>
    /// <returns>The dirty paths among the targets, or the refusal to print.</returns>
    private static async Task<(string[] Dirty, string? Refusal)> DirtyPathsAsync(
        string rootPath,
        string[] landedPaths,
        CancellationToken cancellationToken)
    {
        var dirty = new HashSet<string>(StringComparer.Ordinal);
        foreach (var chunk in landedPaths.Chunk(GitPathChunk))
        {
            var args = new List<string> { "status", "--porcelain=v1", "-z", "--" };
            args.AddRange(chunk);
            var (exit, output) = await SwarmVerifyOperation.GitAsync(rootPath, args, cancellationToken).ConfigureAwait(false);
            if (exit != 0)
                return ([], $"fuse: git cannot read the main working tree status: {output.Trim()}");
            var tokens = output.TrimEnd('\r', '\n').Split('\0', StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < tokens.Length; i++)
            {
                var token = tokens[i];
                if (token.Length < 4)
                    continue;
                dirty.Add(token[3..].Replace('\\', '/'));
                // A rename or copy entry carries its source path as the next NUL token.
                if (token[0] is 'R' or 'C' || token[1] is 'R' or 'C')
                    i++;
            }
        }

        return ([.. dirty], null);
    }

    /// <summary>Restores every captured main-tree original: rewrites held bytes and modes, deletes files the apply created.</summary>
    /// <param name="originals">The originals <see cref="ApplyToMainAsync"/> captured.</param>
    private static void RestoreMain(IReadOnlyList<MainOriginal> originals)
    {
        foreach (var original in originals)
        {
            try
            {
                if (original.Exists && original.Bytes is not null)
                    AtomicWrite(original.AbsolutePath, original.Bytes, original.Mode);
                else if (File.Exists(original.AbsolutePath))
                    File.Delete(original.AbsolutePath);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
            }
        }
    }

    /// <summary>Writes <paramref name="bytes"/> to <paramref name="target"/> by same-folder temp file and rename, with its mode.</summary>
    /// <param name="target">The absolute destination path.</param>
    /// <param name="bytes">The file bytes.</param>
    /// <param name="mode">Unix mode bits to set, or -1 to leave the temp file's mode.</param>
    private static void AtomicWrite(string target, byte[] bytes, int mode)
    {
        var directory = Path.GetDirectoryName(target) ?? throw new ArgumentException("a landed path holds no folder", nameof(target));
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, ".fuse-land-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllBytes(temp, bytes);
            if (mode >= 0 && !OperatingSystem.IsWindows())
                File.SetUnixFileMode(temp, (UnixFileMode)mode);
            File.Move(temp, target, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }

            throw;
        }
    }

    /// <summary>True when two byte arrays are equal as file contents, absence included.</summary>
    /// <param name="left">One side's bytes, or null for an absent file.</param>
    /// <param name="right">The other side's bytes, or null for an absent file.</param>
    /// <returns>True when both stand absent or hold identical bytes.</returns>
    private static bool BytesEqual(byte[]? left, byte[]? right) =>
        (left is null && right is null) || (left is not null && right is not null && left.AsSpan().SequenceEqual(right));

    /// <summary>Renders a land where no slice passes the strict green rule: nothing was written anywhere.</summary>
    /// <param name="planId">Plan identifier.</param>
    /// <param name="report">The land judge report.</param>
    /// <param name="outcomes">The per-slice outcomes, all failed.</param>
    /// <returns>Problems found with each slice's errors and the verify pointer.</returns>
    private static OperationResult RenderNoGreen(string planId, JudgeReport report, IReadOnlyList<SwarmVerifyOperation.SliceOutcome> outcomes)
    {
        var text = new StringBuilder();
        text.Append($"fuse swarm land {planId}: no slice passes the strict green landing rule ({report.Summary})");
        foreach (var outcome in outcomes)
        {
            text.Append($"\n  not landed: {outcome.SliceId}");
            foreach (var error in outcome.Errors)
                text.Append($"\n    {error}");
        }

        text.Append($"\n  run fuse swarm verify {planId} to record rework, fix the slices, and land again");
        return new OperationResult(Outcome.ProblemsFound, text.ToString());
    }

    /// <summary>Renders a failed uncommitted re-verification: the gate reasons and the judged errors, rolled back.</summary>
    /// <param name="planId">Plan identifier.</param>
    /// <param name="preLandOid">The integration commit the worktree was rolled back to.</param>
    /// <param name="report">The re-verification judge report.</param>
    /// <param name="skipTests">True when <c>--no-tests</c> skipped the shadow tests, so the tests clause holds without a test outcome.</param>
    /// <returns>Problems found naming the rollback anchor.</returns>
    private static OperationResult RenderReverifyFailed(string planId, string preLandOid, JudgeReport report, bool skipTests)
    {
        var text = new StringBuilder();
        text.Append($"fuse swarm land {planId}: the materialized integration tree failed re-verification ({report.Summary}); rolled back to {preLandOid}");
        foreach (var reason in SwarmVerifyOperation.GateReasons(report, SwarmVerifyOperation.GreenRuleOf(report, skipTests)))
            text.Append($"\n  gate: {reason}");
        foreach (var verdict in report.Verdicts)
        {
            if (verdict.ConflictReason is { Length: > 0 } conflict)
                text.Append($"\n  conflict: {conflict}");
            foreach (var error in verdict.Errors.Take(10))
                text.Append($"\n    {SwarmVerifyOperation.FormatError(error)}");
        }

        foreach (var conflict in report.Conflicts)
            text.Append($"\n  conflict: {conflict}");
        return new OperationResult(Outcome.ProblemsFound, text.ToString());
    }

    /// <summary>Renders a landing: the subset, the integration commit and ref, and whether main was written.</summary>
    /// <param name="planId">Plan identifier.</param>
    /// <param name="report">The land judge report.</param>
    /// <param name="landedIds">The landed slice ids.</param>
    /// <param name="subsetLabel">The subset label when a proper green subset landed, or null.</param>
    /// <param name="newOid">The integration commit the land created.</param>
    /// <param name="applied">True when <c>--apply</c> wrote the landed files to main.</param>
    /// <param name="landedPathCount">How many files the land wrote.</param>
    /// <returns>The clean landing summary.</returns>
    private static OperationResult RenderLanded(
        string planId,
        JudgeReport report,
        string[] landedIds,
        string? subsetLabel,
        string newOid,
        bool applied,
        int landedPathCount)
    {
        var text = new StringBuilder();
        text.Append($"fuse swarm land {planId}: landed {string.Join(", ", landedIds)} ({report.Summary})");
        if (subsetLabel is not null)
            text.Append($"\n  subset: {subsetLabel}");
        text.Append($"\n  integration: {newOid} on refs/fuse-plans/{planId}");
        text.Append(applied
            ? $"\n  main: wrote {landedPathCount} landed file(s) to the main working tree"
            : "\n  main: preview only; the main working tree is unchanged (pass --apply to write the landed files)");
        return new OperationResult(Outcome.Clean, text.ToString());
    }
}
