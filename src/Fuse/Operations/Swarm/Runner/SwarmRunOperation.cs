using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Fuse.Dotnet.Processes;
using Fuse.Operations.Plan;
using Fuse.Paths;
using Fuse.Protocol.Swarm;
using Fuse.Protocol.Transport;
namespace Fuse.Operations.Swarm.Runner;

/// <summary>
///     <c>fuse swarm run &lt;planId&gt; --runner &lt;spec&gt; [...]</c>: the continuous DAG swarm. It claims every ready slice
///     the plan allows, runs one worker per claim in the slice's worktree through a runner preset, and, the moment a
///     worker exits, runs the optional post-hook and verifies the slice under one verify/land gate. A verified slice
///     lands on the integration ref at once when <c>--land</c> is named, so the next ready slice is claimable while
///     other workers still run; a blamed slice is retried with its diagnostics in the prompt until <c>--rework</c> is
///     spent, and then escalated with its errors and worker log. A quota or authentication failure of one runner falls
///     back to the next runner in the list. The run answers a <see cref="SwarmRunReport"/>: clean when nothing
///     escalated, problems found otherwise.
/// </summary>
internal static class SwarmRunOperation
{
    /// <summary>A slice the loop is working: its claim and the one-based attempt running.</summary>
    /// <param name="Claim">The claimed slice.</param>
    /// <param name="Attempt">The one-based worker attempt.</param>
    private sealed record ActiveSlice(PlanReport.ClaimEntry Claim, int Attempt);

    /// <summary>One finished worker attempt, with the runner that ran it and the runner index a retry starts from.</summary>
    /// <param name="Claim">The claimed slice.</param>
    /// <param name="Attempt">The one-based worker attempt.</param>
    /// <param name="RunnerToken">The runner token the attempt ended on.</param>
    /// <param name="Outcome">How the attempt ended.</param>
    /// <param name="NextRunner">The runner index the slice's next attempt starts from.</param>
    private sealed record SliceCompleted(
        PlanReport.ClaimEntry Claim,
        int Attempt,
        string RunnerToken,
        SwarmWorkerOutcome Outcome,
        int NextRunner);

    /// <summary>Parses <paramref name="args"/> and runs the swarm run they name.</summary>
    /// <param name="root">The repository whose engine answers and whose pool holds the slices.</param>
    /// <param name="args">The tokens after <c>fuse swarm run</c>.</param>
    /// <param name="cancellationToken">Cancels the run and kills every worker tree.</param>
    /// <returns>The run report, or the refusal or engine message that ended the call.</returns>
    internal static async Task<OperationResult> RunAsync(RepoRoot root, string[] args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(args);
        return SwarmRunArguments.Parse(args) switch
        {
            ParseResult<SwarmRunArguments>.Parsed parsed => await RunAsync(root, parsed.Value, cancellationToken).ConfigureAwait(false),
            ParseResult<SwarmRunArguments>.Refused refused => new OperationResult(Outcome.Unanswered, refused.Message),
            _ => throw new InvalidOperationException("a parse names no other outcome"),
        };
    }

    /// <summary>Runs the continuous swarm for <paramref name="args"/>'s plan through the real plan, verify and land commands.</summary>
    /// <param name="root">The repository whose engine answers and whose pool holds the slices.</param>
    /// <param name="args">The parsed arguments.</param>
    /// <param name="cancellationToken">Cancels the run and kills every worker tree.</param>
    /// <returns>The run report, clean or with the escalated slices, or the refusal that ended the call.</returns>
    internal static Task<OperationResult> RunAsync(RepoRoot root, SwarmRunArguments args, CancellationToken cancellationToken) =>
        RunAsync(
            root,
            args,
            PlanOperation.RunAsync,
            SwarmWorkerProcess.ExecuteAsync,
            DefaultVerifyAsync,
            DefaultLandAsync,
            cancellationToken);

    /// <summary>
    ///     Runs the continuous swarm with every dependency replaced by <paramref name="plan"/>, <paramref name="worker"/>,
    ///     <paramref name="verify"/> and <paramref name="land"/>, so a test drives the loop with deterministic answers.
    /// </summary>
    /// <param name="root">The repository whose engine answers and whose pool holds the slices.</param>
    /// <param name="args">The parsed arguments.</param>
    /// <param name="plan">Runs one plan command and answers its rendered result.</param>
    /// <param name="worker">Runs one worker attempt.</param>
    /// <param name="verify">Verifies one batch of the plan's completed slices together and records their outcomes.</param>
    /// <param name="land">Lands the plan's verified slices.</param>
    /// <param name="cancellationToken">Cancels the run and kills every worker tree.</param>
    /// <param name="progress">Receives one line per notable event; when null, the run writes them to standard error unless it prints JSON.</param>
    /// <returns>The run report, clean or with the escalated slices, or the refusal that ended the call.</returns>
    internal static async Task<OperationResult> RunAsync(
        RepoRoot root,
        SwarmRunArguments args,
        Func<RepoRoot, PlanArguments, CancellationToken, Task<OperationResult>> plan,
        Func<SwarmWorkerInvocation, CancellationToken, Task<SwarmWorkerOutcome>> worker,
        Func<RepoRoot, SwarmRunArguments, IReadOnlyList<string>, CancellationToken, Task<OperationResult>> verify,
        Func<RepoRoot, SwarmRunArguments, CancellationToken, Task<OperationResult>> land,
        CancellationToken cancellationToken,
        Action<string>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(worker);
        ArgumentNullException.ThrowIfNull(verify);
        ArgumentNullException.ThrowIfNull(land);
        var (status, statusRefusal) = await StatusAsync(root, args.PlanId, plan, cancellationToken).ConfigureAwait(false);
        if (statusRefusal is not null)
            return statusRefusal;
        var planWorkers = status!.Workers > 0 ? status.Workers : PlanArguments.DefaultWorkers;
        var effectiveWorkers = Math.Clamp(args.Workers ?? planWorkers, SwarmRunArguments.MinWorkers, SwarmRunArguments.MaxWorkers);
        var (briefText, briefRefusal) = await ReadBriefAsync(args.BriefPath, cancellationToken).ConfigureAwait(false);
        if (briefRefusal is not null)
            return briefRefusal;

        var sink = progress ?? (args.Json ? null : (Action<string>)(line => Console.Error.WriteLine(line)));
        void Report(string line) => sink?.Invoke(line);
        var currentStatus = status!;
        var projectsBySlice = ProjectsOf(currentStatus);
        var (groups, groupOf) = BuildVerificationGroups(currentStatus);
        var swarmDirectory = Path.Combine(root.StateDirectory, "swarm", args.PlanId);
        Directory.CreateDirectory(swarmDirectory);
        using var permits = new SemaphoreSlim(effectiveWorkers, effectiveWorkers);
        using var hookGate = new SemaphoreSlim(4, 4);
        using var verifyGate = new SemaphoreSlim(1, 1);
        using var workers = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var active = new Dictionary<Task<SliceCompleted>, ActiveSlice>();
        var attempts = new Dictionary<string, int>(StringComparer.Ordinal);
        var runnerCursor = new Dictionary<string, int>(StringComparer.Ordinal);
        var diagnostics = new Dictionary<string, (string[] Errors, string[] Partners)>(StringComparer.Ordinal);
        var abandoned = new HashSet<string>(StringComparer.Ordinal);
        var verified = new HashSet<string>(StringComparer.Ordinal);
        var landed = new HashSet<string>(StringComparer.Ordinal);
        var reworked = new HashSet<string>(StringComparer.Ordinal);
        var readyToVerify = new Dictionary<string, SliceCompleted>(StringComparer.Ordinal);
        var escalations = new List<SwarmRunReport.EscalatedSlice>();
        var clock = Stopwatch.StartNew();
        var peak = 0;
        try
        {
            foreach (var slice in currentStatus.Slices)
            {
                if (string.Equals(slice.Status, "verified", StringComparison.Ordinal))
                    verified.Add(slice.SliceId);
                else if (string.Equals(slice.Status, "landed", StringComparison.Ordinal))
                {
                    verified.Add(slice.SliceId);
                    landed.Add(slice.SliceId);
                }
            }

            if (args.Land && currentStatus.Slices.Any(slice => string.Equals(slice.Status, "verified", StringComparison.Ordinal)))
            {
                var resumeLand = await land(root, args, workers.Token).ConfigureAwait(false);
                if (resumeLand.Outcome == Outcome.Unanswered)
                    return resumeLand;
                var (landedStatus, landedRefusal) = await StatusAsync(root, args.PlanId, plan, workers.Token).ConfigureAwait(false);
                if (landedRefusal is not null)
                    return landedRefusal;
                currentStatus = landedStatus!;
                RecordLanded(currentStatus, verified, landed, Report);
            }

            foreach (var slice in currentStatus.Slices.Where(slice => string.Equals(slice.Status, "claimed", StringComparison.Ordinal)).ToArray())
                await ReleaseAsync(root, args.PlanId, slice.SliceId, "reclaimed stale claim on swarm resume", plan, workers.Token).ConfigureAwait(false);

            while (true)
            {
                while (active.Count < effectiveWorkers && !workers.IsCancellationRequested)
                {
                    var (claim, claimRefusal) = await ClaimAsync(root, args.PlanId, args.BriefPath is not null, plan, workers.Token).ConfigureAwait(false);
                    if (claimRefusal is not null)
                        return claimRefusal;
                    if (claim is null)
                        break;
                    if (abandoned.Contains(claim.SliceId))
                    {
                        await ReleaseAsync(root, args.PlanId, claim.SliceId, "the slice exhausted its rework budget", plan, workers.Token).ConfigureAwait(false);
                        break;
                    }

                    var attempt = attempts.GetValueOrDefault(claim.SliceId) + 1;
                    attempts[claim.SliceId] = attempt;
                    if (attempt > 1 && !diagnostics.ContainsKey(claim.SliceId))
                    {
                        var (refreshed, refreshRefusal) = await StatusAsync(root, args.PlanId, plan, workers.Token).ConfigureAwait(false);
                        if (refreshRefusal is not null)
                            return refreshRefusal;
                        RememberDiagnostics(refreshed!, diagnostics);
                    }

                    await permits.WaitAsync(workers.Token).ConfigureAwait(false);
                    var sliceDiagnostics = diagnostics.GetValueOrDefault(claim.SliceId);
                    var task = RunSliceAsync(
                        args,
                        claim,
                        attempt,
                        effectiveWorkers,
                        briefText,
                        sliceDiagnostics.Errors ?? [],
                        sliceDiagnostics.Partners ?? [],
                        swarmDirectory,
                        runnerCursor.GetValueOrDefault(claim.SliceId),
                        worker,
                        workers.Token);
                    active[task] = new ActiveSlice(claim, attempt);
                    peak = Math.Max(peak, active.Count);
                    Report(ClaimProgressLine(claim, attempt));
                }

                if (active.Count == 0)
                    break;
                var finished = await Task.WhenAny(active.Keys).ConfigureAwait(false);
                active.Remove(finished);
                permits.Release();
                var completed = await finished.ConfigureAwait(false);
                runnerCursor[completed.Claim.SliceId] = completed.NextRunner;
                if (await CompleteAsync(completed).ConfigureAwait(false) is { } halt)
                    return halt;
            }
        }
        finally
        {
            workers.Cancel();
            if (active.Count > 0)
            {
                try
                {
                    await Task.WhenAll(active.Keys).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Workers were intentionally canceled when the loop halted or the caller canceled.
                }
            }
        }

        clock.Stop();
        var report = new SwarmRunReport(
            args.PlanId,
            [.. args.Runners],
            effectiveWorkers,
            peak,
            clock.ElapsedMilliseconds,
            verified.Count,
            landed.Count,
            reworked.Count,
            [.. escalations]);
        return new OperationResult(
            escalations.Count == 0 ? Outcome.Clean : Outcome.ProblemsFound,
            args.Json ? report.RenderJson() : report.RenderText());

        async Task<OperationResult?> CompleteAsync(SliceCompleted completed)
        {
            var outcome = completed.Outcome;
            var sliceId = completed.Claim.SliceId;
            Report($"[swarm] exited {sliceId} in {Seconds(outcome.ElapsedMs)}s (exit={outcome.ExitCode})");
            if (outcome.TimedOut || outcome.Stalled || outcome.ExitCode != 0)
            {
                await RetryOrEscalateAsync(sliceId, completed.Attempt, DescribeFailure(outcome), [], outcome.LogPath).ConfigureAwait(false);
                return await FlushGroupsAsync().ConfigureAwait(false);
            }

            if (args.PostHook is { } hookCommand)
            {
                await hookGate.WaitAsync(workers.Token).ConfigureAwait(false);
                string? hookFailure;
                try
                {
                    hookFailure = await RunPostHookAsync(hookCommand, completed.Claim, projectsBySlice, args.StallSeconds, workers.Token).ConfigureAwait(false);
                }
                finally
                {
                    hookGate.Release();
                }

                if (hookFailure is not null)
                {
                    await RetryOrEscalateAsync(sliceId, completed.Attempt, hookFailure, [], outcome.LogPath).ConfigureAwait(false);
                    return await FlushGroupsAsync().ConfigureAwait(false);
                }
            }

            readyToVerify[sliceId] = completed;
            var group = groupOf.GetValueOrDefault(sliceId);
            if (group is not null && groups.TryGetValue(group, out var members) && !GroupSettled(members))
            {
                var remaining = members.Count(member => !string.Equals(member, sliceId, StringComparison.Ordinal)
                    && !abandoned.Contains(member)
                    && !verified.Contains(member)
                    && !landed.Contains(member)
                    && !readyToVerify.ContainsKey(member));
                if (remaining > 0)
                    Report($"[swarm] waiting {sliceId} for {remaining} sibling slice(s) sharing project");
            }

            return await FlushGroupsAsync().ConfigureAwait(false);
        }

        bool GroupSettled(IReadOnlyList<string> members)
        {
            foreach (var member in members)
            {
                if (abandoned.Contains(member) || verified.Contains(member) || landed.Contains(member) || readyToVerify.ContainsKey(member))
                    continue;
                return false;
            }

            return true;
        }

        async Task<OperationResult?> FlushGroupsAsync()
        {
            var progressed = true;
            while (progressed)
            {
                progressed = false;
                var candidates = readyToVerify.Keys
                    .Select(id => groupOf.GetValueOrDefault(id))
                    .OfType<string>()
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
                foreach (var group in candidates)
                {
                    if (!groups.TryGetValue(group, out var members) || !GroupSettled(members))
                        continue;
                    var batch = members.Where(readyToVerify.ContainsKey).Select(id => readyToVerify[id]).ToArray();
                    if (batch.Length == 0)
                        continue;
                    foreach (var completion in batch)
                        readyToVerify.Remove(completion.Claim.SliceId);
                    if (await VerifyGroupAsync(batch).ConfigureAwait(false) is { } halt)
                        return halt;
                    progressed = true;
                    break;
                }
            }

            return null;
        }

        async Task<OperationResult?> VerifyGroupAsync(IReadOnlyList<SliceCompleted> batch)
        {
            await verifyGate.WaitAsync(workers.Token).ConfigureAwait(false);
            try
            {
                var sliceIds = batch.Select(completion => completion.Claim.SliceId).ToArray();
                var verifyResult = await verify(root, args, sliceIds, workers.Token).ConfigureAwait(false);
                if (verifyResult.Outcome == Outcome.Unanswered)
                {
                    foreach (var completion in batch)
                        await RetryOrEscalateAsync(completion.Claim.SliceId, completion.Attempt, verifyResult.Text, [], completion.Outcome.LogPath).ConfigureAwait(false);
                    return null;
                }

                var (after, afterRefusal) = await StatusAsync(root, args.PlanId, plan, workers.Token).ConfigureAwait(false);
                if (afterRefusal is not null)
                    return afterRefusal;
                var anyVerified = false;
                foreach (var completion in batch)
                {
                    var sliceId = completion.Claim.SliceId;
                    var slice = after!.Slices.FirstOrDefault(entry => string.Equals(entry.SliceId, sliceId, StringComparison.Ordinal));
                    if (slice is null)
                    {
                        await RetryOrEscalateAsync(sliceId, completion.Attempt, $"fuse: plan '{args.PlanId}' no longer holds slice '{sliceId}'", [], completion.Outcome.LogPath).ConfigureAwait(false);
                        continue;
                    }

                    switch (slice.Status)
                    {
                        case "verified":
                            if (verified.Add(sliceId))
                                Report($"[swarm] verified {sliceId}");
                            anyVerified = true;
                            break;
                        case "landed":
                            if (verified.Add(sliceId))
                                Report($"[swarm] verified {sliceId}");
                            if (landed.Add(sliceId))
                                Report($"[swarm] landed {sliceId}");
                            anyVerified = true;
                            break;
                        case "rework":
                            diagnostics[sliceId] = (slice.ReworkErrors, slice.ConflictPartners);
                            if (completion.Attempt <= args.MaxRework)
                            {
                                reworked.Add(sliceId);
                                Report($"[swarm] rework {sliceId} (attempt {completion.Attempt})");
                            }
                            else
                            {
                                await RetryOrEscalateAsync(sliceId, completion.Attempt, "rework budget exhausted", slice.ReworkErrors, completion.Outcome.LogPath).ConfigureAwait(false);
                            }

                            break;
                        default:
                            await RetryOrEscalateAsync(sliceId, completion.Attempt, $"the slice ended verification as '{slice.Status}'", slice.ReworkErrors, completion.Outcome.LogPath).ConfigureAwait(false);
                            break;
                    }
                }

                if (!args.Land || !anyVerified)
                    return null;

                var landResult = await land(root, args, workers.Token).ConfigureAwait(false);
                if (landResult.Outcome == Outcome.Unanswered)
                {
                    foreach (var completion in batch)
                    {
                        var sliceId = completion.Claim.SliceId;
                        if (!verified.Remove(sliceId))
                            continue;
                        await RetryOrEscalateAsync(sliceId, completion.Attempt, landResult.Text, [], completion.Outcome.LogPath).ConfigureAwait(false);
                    }

                    return null;
                }

                if (landResult.Outcome == Outcome.ProblemsFound)
                {
                    foreach (var completion in batch)
                    {
                        var sliceId = completion.Claim.SliceId;
                        if (!verified.Contains(sliceId) || landed.Contains(sliceId))
                            continue;
                        abandoned.Add(sliceId);
                        escalations.Add(new SwarmRunReport.EscalatedSlice(
                            sliceId, completion.Attempt, "the slice verified but the land was refused", [], completion.Outcome.LogPath));
                        Report($"[swarm] escalated {sliceId}: the slice verified but the land was refused");
                    }

                    return null;
                }

                var (landedReport, landedRefusal) = await StatusAsync(root, args.PlanId, plan, workers.Token).ConfigureAwait(false);
                if (landedRefusal is not null)
                    return landedRefusal;
                RememberDiagnostics(landedReport!, diagnostics);
                RecordLanded(landedReport!, verified, landed, Report);
                return null;
            }
            finally
            {
                verifyGate.Release();
            }
        }

        async Task<OperationResult?> RetryOrEscalateAsync(string sliceId, int attempt, string reason, string[] errors, string logPath)
        {
            if (attempt <= args.MaxRework)
            {
                reworked.Add(sliceId);
                Report($"[swarm] rework {sliceId} (attempt {attempt})");
                await ReleaseAsync(root, args.PlanId, sliceId, reason, plan, workers.Token).ConfigureAwait(false);
                return null;
            }

            abandoned.Add(sliceId);
            escalations.Add(new SwarmRunReport.EscalatedSlice(sliceId, attempt, reason, errors, logPath));
            Report($"[swarm] escalated {sliceId}: {reason}");
            await ReleaseAsync(root, args.PlanId, sliceId, reason, plan, workers.Token).ConfigureAwait(false);
            return null;
        }
    }

    /// <summary>Verifies completed slices through <see cref="SwarmVerifyOperation"/> with the plan the run named.</summary>
    /// <param name="root">The repository whose engine answers and whose pool holds the slices.</param>
    /// <param name="args">The run arguments; the verify arguments derive from the plan.</param>
    /// <param name="sliceIds">The batch of slices to verify together.</param>
    /// <param name="cancellationToken">Cancels the verification.</param>
    /// <returns>The verification result.</returns>
    private static Task<OperationResult> DefaultVerifyAsync(RepoRoot root, SwarmRunArguments args, IReadOnlyList<string> sliceIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sliceIds);
        return SwarmVerifyOperation.RunAsync(
            root,
            new SwarmArguments(SwarmArguments.OperationMode.Verify, args.PlanId, Wave: null, Apply: false, Json: true, NoTests: args.NoTests, SliceIds: sliceIds),
            cancellationToken);
    }

    /// <summary>
    ///     The progress line for a claimed slice: its slot name, or the worktree folder's name when the claim names no
    ///     slot, so the run never prints an empty location.
    /// </summary>
    /// <param name="claim">The claimed slice.</param>
    /// <param name="attempt">The one-based attempt about to run.</param>
    /// <returns>The line the run reports.</returns>
    internal static string ClaimProgressLine(PlanReport.ClaimEntry claim, int attempt)
    {
        ArgumentNullException.ThrowIfNull(claim);
        var location = ClaimLocation(claim);
        return location.Length == 0
            ? $"[swarm] claimed {claim.SliceId} (attempt {attempt})"
            : $"[swarm] claimed {claim.SliceId} in {location} (attempt {attempt})";
    }

    /// <summary>
    ///     Where a claim runs: its slot name, else the last segment of its worktree path, else the worktree path
    ///     itself, else nothing.
    /// </summary>
    /// <param name="claim">The claimed slice.</param>
    /// <returns>The location text, or an empty string when the claim names none.</returns>
    private static string ClaimLocation(PlanReport.ClaimEntry claim)
    {
        if (!string.IsNullOrWhiteSpace(claim.SlotName))
            return claim.SlotName;
        if (string.IsNullOrWhiteSpace(claim.WorktreePath))
            return "";
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(claim.WorktreePath));
        return name.Length > 0 ? name : claim.WorktreePath;
    }

    /// <summary>Lands verified slices through <see cref="SwarmLandOperation"/>, applying to the main tree when the run asked.</summary>
    /// <param name="root">The repository whose engine answers and whose pool and main tree the land writes.</param>
    /// <param name="args">The run arguments; the land arguments derive from the plan and the apply flag.</param>
    /// <param name="cancellationToken">Cancels the landing.</param>
    /// <returns>The landing result.</returns>
    private static Task<OperationResult> DefaultLandAsync(RepoRoot root, SwarmRunArguments args, CancellationToken cancellationToken) =>
        SwarmLandOperation.RunAsync(
            root,
            new SwarmArguments(SwarmArguments.OperationMode.Land, args.PlanId, Wave: null, Apply: args.Apply, Json: true, NoTests: args.NoTests),
            cancellationToken);

    /// <summary>
    ///     Runs one slice attempt: composes the prompt, writes it beside the slice's logs, and tries the runners from
    ///     <paramref name="startRunner"/> onward, moving to the next runner when one reports a quota or authentication
    ///     failure.
    /// </summary>
    /// <param name="args">The run arguments that name the runners and the timeouts.</param>
    /// <param name="claim">The claimed slice.</param>
    /// <param name="attempt">The one-based attempt.</param>
    /// <param name="concurrentWorkers">The swarm worker cap, used to scale each worker's Roslyn and MSBuild thread pool.</param>
    /// <param name="briefText">The user's brief text, or null.</param>
    /// <param name="reworkErrors">The diagnostics that blamed the previous attempt.</param>
    /// <param name="conflictPartners">The slice ids sharing a touched file with the blamed attempt.</param>
    /// <param name="swarmDirectory">The state folder holding this plan's prompts and logs.</param>
    /// <param name="startRunner">The runner index to start from.</param>
    /// <param name="worker">Runs one worker attempt.</param>
    /// <param name="cancellationToken">Cancels the attempt and kills its worker tree.</param>
    /// <returns>The finished attempt.</returns>
    private static async Task<SliceCompleted> RunSliceAsync(
        SwarmRunArguments args,
        PlanReport.ClaimEntry claim,
        int attempt,
        int concurrentWorkers,
        string? briefText,
        IReadOnlyList<string> reworkErrors,
        IReadOnlyList<string> conflictPartners,
        string swarmDirectory,
        int startRunner,
        Func<SwarmWorkerInvocation, CancellationToken, Task<SwarmWorkerOutcome>> worker,
        CancellationToken cancellationToken)
    {
        var prompt = SwarmPromptComposer.Compose(briefText, args.PlanId, claim, attempt, reworkErrors, conflictPartners);
        var promptPath = Path.Combine(swarmDirectory, $"prompt-{FileStem(claim.SliceId, attempt, 0)}.md");
        var stall = TimeSpan.FromSeconds(args.StallSeconds);
        var hard = TimeSpan.FromSeconds(args.TimeoutSeconds);
        await File.WriteAllTextAsync(promptPath, prompt, cancellationToken).ConfigureAwait(false);
        var first = Math.Clamp(startRunner, 0, args.Runners.Count - 1);
        SwarmWorkerOutcome? lastOutcome = null;
        for (var index = first; index < args.Runners.Count; index++)
        {
            var stem = FileStem(claim.SliceId, attempt, index);
            var logPath = Path.Combine(swarmDirectory, $"worker-{stem}.log");
            var donePath = Path.Combine(swarmDirectory, $"done-{stem}.json");
            var preset = SwarmRunnerPreset.Resolve(args.Runners[index], claim.WorktreePath, claim.SessionName, promptPath, donePath, claim.SliceId, concurrentWorkers);
            lastOutcome = await worker(
                new SwarmWorkerInvocation(
                    claim.SliceId,
                    preset.Token,
                    preset.Executable,
                    preset.Arguments,
                    preset.EnvironmentVariables,
                    preset.PromptViaStdin,
                    prompt,
                    promptPath,
                    claim.WorktreePath,
                    logPath,
                    donePath,
                    stall,
                    hard),
                cancellationToken).ConfigureAwait(false);
            if (!lastOutcome.QuotaOrAuthFailure)
                return new SliceCompleted(claim, attempt, preset.Token, lastOutcome, index);
        }

        return new SliceCompleted(claim, attempt, args.Runners[^1], lastOutcome!, args.Runners.Count - 1);
    }

    /// <summary>Runs the post-hook in the slice worktree, expanding its placeholders, and words a non-zero exit.</summary>
    /// <param name="command">The command as <c>--post-hook</c> named it.</param>
    /// <param name="claim">The claimed slice.</param>
    /// <param name="projectsBySlice">Each slice's owning projects.</param>
    /// <param name="stallSeconds">How long the hook may write no output before its tree is killed.</param>
    /// <param name="cancellationToken">Cancels the hook and kills its tree.</param>
    /// <returns>The failure line, or null when the hook exited zero.</returns>
    private static async Task<string?> RunPostHookAsync(
        string command,
        PlanReport.ClaimEntry claim,
        Dictionary<string, string[]> projectsBySlice,
        int stallSeconds,
        CancellationToken cancellationToken)
    {
        var project = projectsBySlice.TryGetValue(claim.SliceId, out var projects) && projects.Length > 0 ? projects[0] : "";
        var module = project.Length > 0 ? Path.GetFileNameWithoutExtension(project) : "";
        var (fileName, arguments) = SwarmRunnerPreset.SplitHookCommand(command, claim.WorktreePath, claim.SliceId, project, module);
        var result = await ProcessRunner.RunAsync(
            fileName,
            arguments,
            claim.WorktreePath,
            cancellationToken,
            inactivityTimeout: TimeSpan.FromSeconds(stallSeconds)).ConfigureAwait(false);
        return result.ExitCode == 0 ? null : $"--post-hook exited with code {result.ExitCode}";
    }

    /// <summary>Reads the optional brief file the run prepends to every prompt.</summary>
    /// <param name="path">The path <c>--brief</c> named, or null.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The brief text, or the refusal when it cannot be read.</returns>
    private static async Task<(string? Text, OperationResult? Refusal)> ReadBriefAsync(string? path, CancellationToken cancellationToken)
    {
        if (path is null)
            return (null, null);
        try
        {
            return (await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false), null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (null, new OperationResult(Outcome.Unanswered, $"fuse: the brief file '{path}' could not be read: {e.Message}"));
        }
    }

    /// <summary>Asks the engine for the plan's compiled plan and live slice states.</summary>
    /// <param name="root">The repository whose engine answers.</param>
    /// <param name="planId">The plan identifier.</param>
    /// <param name="plan">Runs one plan command.</param>
    /// <param name="cancellationToken">Cancels the wait for the answer.</param>
    /// <returns>The plan report, or the refusal to print.</returns>
    private static async Task<(PlanReport? Report, OperationResult? Refusal)> StatusAsync(
        RepoRoot root,
        string planId,
        Func<RepoRoot, PlanArguments, CancellationToken, Task<OperationResult>> plan,
        CancellationToken cancellationToken)
    {
        var result = await plan(root, PlanCommandArguments("status", planId), cancellationToken).ConfigureAwait(false);
        if (result.Outcome == Outcome.Unanswered)
            return (null, result);
        try
        {
            var report = JsonSerializer.Deserialize(result.Text, ProtocolJson.Default.PlanReport);
            return report is null
                ? (null, Unreadable(planId))
                : (report, null);
        }
        catch (JsonException)
        {
            return (null, Unreadable(planId));
        }
    }

    /// <summary>Claims the next ready slice, which is a rework slice while one remains.</summary>
    /// <param name="root">The repository whose engine answers and whose pool provisions the slot.</param>
    /// <param name="planId">The plan identifier.</param>
    /// <param name="skipBrief">When true, skips the Roslyn context brief request because the caller provided a brief file.</param>
    /// <param name="plan">Runs one plan command.</param>
    /// <param name="cancellationToken">Cancels the claim.</param>
    /// <returns>The claim, null when nothing is ready, or the refusal to print.</returns>
    private static async Task<(PlanReport.ClaimEntry? Entry, OperationResult? Refusal)> ClaimAsync(
        RepoRoot root,
        string planId,
        bool skipBrief,
        Func<RepoRoot, PlanArguments, CancellationToken, Task<OperationResult>> plan,
        CancellationToken cancellationToken)
    {
        var result = await plan(root, PlanCommandArguments("next", planId, skipBrief: skipBrief), cancellationToken).ConfigureAwait(false);
        if (result.Outcome == Outcome.Unanswered)
            return (null, result);
        try
        {
            var entry = JsonSerializer.Deserialize(result.Text, ProtocolJson.Default.ClaimEntry);
            return (string.IsNullOrEmpty(entry?.SliceId) ? null : entry, null);
        }
        catch (JsonException)
        {
            return (null, new OperationResult(Outcome.Unanswered, $"fuse: the claim on plan '{planId}' was not readable; run the command again"));
        }
    }

    /// <summary>Releases a claimed slice, with a reason the ledger records; an engine that refuses reconciles it by lease.</summary>
    /// <param name="root">The repository whose engine answers.</param>
    /// <param name="planId">The plan identifier.</param>
    /// <param name="sliceId">The slice to release.</param>
    /// <param name="reason">Why the slice is released.</param>
    /// <param name="plan">Runs one plan command.</param>
    /// <param name="cancellationToken">Cancels the release.</param>
    /// <returns>A task to await.</returns>
    private static async Task ReleaseAsync(
        RepoRoot root,
        string planId,
        string sliceId,
        string reason,
        Func<RepoRoot, PlanArguments, CancellationToken, Task<OperationResult>> plan,
        CancellationToken cancellationToken)
    {
        await plan(root, PlanCommandArguments("release", planId, sliceId, reason), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Builds one plan command's arguments with the brief budget a claim requests.</summary>
    /// <param name="command">The plan subcommand.</param>
    /// <param name="planId">The plan identifier.</param>
    /// <param name="sliceId">The slice a release names, or null.</param>
    /// <param name="reason">The reason a release records, or null.</param>
    /// <param name="skipBrief">When true, skips the Roslyn context brief request on claim.</param>
    /// <returns>The plan arguments, printed as JSON.</returns>
    private static PlanArguments PlanCommandArguments(string command, string planId, string? sliceId = null, string? reason = null, bool skipBrief = false) =>
        new(command, planId, sliceId, ReworkSliceId: null, reason, PlanArguments.DefaultWorkers, [], BriefArguments.DefaultBudgetBytes, Json: true, SkipBrief: skipBrief);

    /// <summary>Each slice's owning projects, from the plan status.</summary>
    /// <param name="status">The plan status report.</param>
    /// <returns>The projects keyed by slice id.</returns>
    private static Dictionary<string, string[]> ProjectsOf(PlanReport status)
    {
        var projects = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var slice in status.Slices)
            projects[slice.SliceId] = slice.Projects;
        return projects;
    }

    /// <summary>
    ///     Groups the slices that must verify together: within one wave, slices that share any project are one group, so a
    ///     plan that splits one project across many slices verifies them in one call once all have exited. A slice with no
    ///     projects, or one that shares none within its wave, is its own singleton group.
    /// </summary>
    /// <param name="status">The plan status report.</param>
    /// <returns>The members of each group keyed by group id, and each slice's group id.</returns>
    private static (Dictionary<string, string[]> Groups, Dictionary<string, string> GroupOf) BuildVerificationGroups(PlanReport status)
    {
        var parent = new Dictionary<string, string>(StringComparer.Ordinal);
        string Find(string id)
        {
            while (!string.Equals(parent[id], id, StringComparison.Ordinal))
            {
                parent[id] = parent[parent[id]];
                id = parent[id];
            }

            return id;
        }

        void Union(string left, string right)
        {
            var leftRoot = Find(left);
            var rightRoot = Find(right);
            if (string.Equals(leftRoot, rightRoot, StringComparison.Ordinal))
                return;
            if (string.CompareOrdinal(leftRoot, rightRoot) < 0)
                parent[rightRoot] = leftRoot;
            else
                parent[leftRoot] = rightRoot;
        }

        foreach (var slice in status.Slices)
            parent[slice.SliceId] = slice.SliceId;
        foreach (var wave in status.Slices.GroupBy(slice => slice.Wave))
        {
            var members = wave.ToArray();
            for (var i = 0; i < members.Length; i++)
                for (var j = i + 1; j < members.Length; j++)
                    if (SharesProject(members[i], members[j]))
                        Union(members[i].SliceId, members[j].SliceId);
        }

        var groups = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var groupOf = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var slice in status.Slices)
            groupOf[slice.SliceId] = Find(slice.SliceId);
        foreach (var pair in groupOf.GroupBy(pair => pair.Value, StringComparer.Ordinal))
            groups[pair.Key] = [.. pair.Select(entry => entry.Key)];
        return (groups, groupOf);
    }

    /// <summary>True when <paramref name="left"/> and <paramref name="right"/> share at least one owning project.</summary>
    /// <param name="left">One slice.</param>
    /// <param name="right">The other slice.</param>
    /// <returns>True when both name a common project.</returns>
    private static bool SharesProject(PlanReport.SliceEntry left, PlanReport.SliceEntry right) =>
        left.Projects.Length > 0
        && right.Projects.Length > 0
        && left.Projects.Intersect(right.Projects, StringComparer.Ordinal).Any();

    /// <summary>Records every landed slice in <paramref name="status"/> and reports each one newly seen.</summary>
    /// <param name="status">The plan status report.</param>
    /// <param name="verified">The slices already counted verified; a landed slice joins it.</param>
    /// <param name="landed">The slices already counted landed; only a newly landed slice is reported.</param>
    /// <param name="report">Receives one line per newly landed slice.</param>
    private static void RecordLanded(PlanReport status, HashSet<string> verified, HashSet<string> landed, Action<string> report)
    {
        foreach (var entry in status.Slices)
        {
            if (!string.Equals(entry.Status, "landed", StringComparison.Ordinal))
                continue;
            verified.Add(entry.SliceId);
            if (landed.Add(entry.SliceId))
                report($"[swarm] landed {entry.SliceId}");
        }
    }

    /// <summary>The elapsed milliseconds as seconds with two decimals, for a progress line.</summary>
    /// <param name="milliseconds">The elapsed milliseconds.</param>
    /// <returns>The seconds, without a unit.</returns>
    private static string Seconds(long milliseconds) =>
        (milliseconds / 1000.0).ToString("0.00", CultureInfo.InvariantCulture);

    /// <summary>Records each slice's latest rework diagnostics from a status report.</summary>
    /// <param name="report">The status report.</param>
    /// <param name="target">The diagnostics to update, keyed by slice id.</param>
    private static void RememberDiagnostics(PlanReport report, Dictionary<string, (string[] Errors, string[] Partners)> target)
    {
        foreach (var slice in report.Slices)
            target[slice.SliceId] = (slice.ReworkErrors, slice.ConflictPartners);
    }

    /// <summary>Words how a worker attempt failed.</summary>
    /// <param name="outcome">The failed attempt.</param>
    /// <returns>The failure line.</returns>
    private static string DescribeFailure(SwarmWorkerOutcome outcome) =>
        outcome.TimedOut
            ? "the worker exceeded its hard timeout"
            : outcome.Stalled
                ? "the worker stalled"
                : $"the worker exited with code {outcome.ExitCode}";

    /// <summary>The refusal for a plan answer that was not readable JSON.</summary>
    /// <param name="planId">The plan identifier.</param>
    /// <returns>The unanswered result.</returns>
    private static OperationResult Unreadable(string planId) =>
        new(Outcome.Unanswered, $"fuse: the plan status of '{planId}' was not readable; run the command again");

    /// <summary>A filesystem-safe stem of one slice attempt and runner.</summary>
    /// <param name="sliceId">The slice identifier.</param>
    /// <param name="attempt">The one-based attempt.</param>
    /// <param name="runner">The runner index.</param>
    /// <returns>The stem.</returns>
    private static string FileStem(string sliceId, int attempt, int runner) =>
        $"{new string([.. sliceId.Select(character => char.IsLetterOrDigit(character) || character is '-' or '_' or '.' ? character : '_')])}-a{attempt}-r{runner}";
}
