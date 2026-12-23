using System.Diagnostics;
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
    /// <param name="verify">Verifies the plan's completed slices and records their outcomes.</param>
    /// <param name="land">Lands the plan's verified slices.</param>
    /// <param name="cancellationToken">Cancels the run and kills every worker tree.</param>
    /// <returns>The run report, clean or with the escalated slices, or the refusal that ended the call.</returns>
    internal static async Task<OperationResult> RunAsync(
        RepoRoot root,
        SwarmRunArguments args,
        Func<RepoRoot, PlanArguments, CancellationToken, Task<OperationResult>> plan,
        Func<SwarmWorkerInvocation, CancellationToken, Task<SwarmWorkerOutcome>> worker,
        Func<RepoRoot, SwarmRunArguments, CancellationToken, Task<OperationResult>> verify,
        Func<RepoRoot, SwarmRunArguments, CancellationToken, Task<OperationResult>> land,
        CancellationToken cancellationToken)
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

        var projectsBySlice = ProjectsOf(status);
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
        var escalations = new List<SwarmRunReport.EscalatedSlice>();
        var clock = Stopwatch.StartNew();
        var peak = 0;
        try
        {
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
                        briefText,
                        sliceDiagnostics.Errors ?? [],
                        sliceDiagnostics.Partners ?? [],
                        swarmDirectory,
                        runnerCursor.GetValueOrDefault(claim.SliceId),
                        worker,
                        workers.Token);
                    active[task] = new ActiveSlice(claim, attempt);
                    peak = Math.Max(peak, active.Count);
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
            if (outcome.TimedOut || outcome.Stalled || outcome.ExitCode != 0)
                return await RetryOrEscalateAsync(completed.Claim.SliceId, completed.Attempt, DescribeFailure(outcome), [], outcome.LogPath).ConfigureAwait(false);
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
                    return await RetryOrEscalateAsync(completed.Claim.SliceId, completed.Attempt, hookFailure, [], outcome.LogPath).ConfigureAwait(false);
            }

            return await VerifySliceAsync(completed).ConfigureAwait(false);
        }

        async Task<OperationResult?> RetryOrEscalateAsync(string sliceId, int attempt, string reason, string[] errors, string logPath)
        {
            if (attempt <= args.MaxRework)
            {
                reworked.Add(sliceId);
                await ReleaseAsync(root, args.PlanId, sliceId, reason, plan, workers.Token).ConfigureAwait(false);
                return null;
            }

            abandoned.Add(sliceId);
            escalations.Add(new SwarmRunReport.EscalatedSlice(sliceId, attempt, reason, errors, logPath));
            await ReleaseAsync(root, args.PlanId, sliceId, reason, plan, workers.Token).ConfigureAwait(false);
            return null;
        }

        async Task<OperationResult?> VerifySliceAsync(SliceCompleted completed)
        {
            var sliceId = completed.Claim.SliceId;
            await verifyGate.WaitAsync(workers.Token).ConfigureAwait(false);
            try
            {
                var verifyResult = await verify(root, args, workers.Token).ConfigureAwait(false);
                if (verifyResult.Outcome == Outcome.Unanswered)
                    return verifyResult;
                var (after, afterRefusal) = await StatusAsync(root, args.PlanId, plan, workers.Token).ConfigureAwait(false);
                if (afterRefusal is not null)
                    return afterRefusal;
                var slice = after!.Slices.FirstOrDefault(entry => string.Equals(entry.SliceId, sliceId, StringComparison.Ordinal));
                if (slice is null)
                    return new OperationResult(Outcome.Unanswered, $"fuse: plan '{args.PlanId}' no longer holds slice '{sliceId}'");
                switch (slice.Status)
                {
                    case "verified":
                        verified.Add(sliceId);
                        if (!args.Land)
                            return null;
                        var landResult = await land(root, args, workers.Token).ConfigureAwait(false);
                        if (landResult.Outcome == Outcome.Unanswered)
                            return landResult;
                        if (landResult.Outcome == Outcome.ProblemsFound)
                        {
                            abandoned.Add(sliceId);
                            escalations.Add(new SwarmRunReport.EscalatedSlice(
                                sliceId, completed.Attempt, "the slice verified but the land was refused", [], completed.Outcome.LogPath));
                            return null;
                        }

                        var (landedReport, landedRefusal) = await StatusAsync(root, args.PlanId, plan, workers.Token).ConfigureAwait(false);
                        if (landedRefusal is not null)
                            return landedRefusal;
                        RememberDiagnostics(landedReport!, diagnostics);
                        foreach (var entry in landedReport!.Slices)
                        {
                            if (!string.Equals(entry.Status, "landed", StringComparison.Ordinal))
                                continue;
                            landed.Add(entry.SliceId);
                            verified.Add(entry.SliceId);
                        }

                        return null;
                    case "rework":
                        reworked.Add(sliceId);
                        diagnostics[sliceId] = (slice.ReworkErrors, slice.ConflictPartners);
                        return completed.Attempt <= args.MaxRework
                            ? null
                            : await RetryOrEscalateAsync(sliceId, completed.Attempt, "rework budget exhausted", slice.ReworkErrors, completed.Outcome.LogPath).ConfigureAwait(false);
                    case "landed":
                        verified.Add(sliceId);
                        landed.Add(sliceId);
                        return null;
                    default:
                        return await RetryOrEscalateAsync(sliceId, completed.Attempt, $"the slice ended verification as '{slice.Status}'", slice.ReworkErrors, completed.Outcome.LogPath).ConfigureAwait(false);
                }
            }
            finally
            {
                verifyGate.Release();
            }
        }
    }

    /// <summary>Verifies completed slices through <see cref="SwarmVerifyOperation"/> with the plan the run named.</summary>
    /// <param name="root">The repository whose engine answers and whose pool holds the slices.</param>
    /// <param name="args">The run arguments; the verify arguments derive from the plan.</param>
    /// <param name="cancellationToken">Cancels the verification.</param>
    /// <returns>The verification result.</returns>
    private static Task<OperationResult> DefaultVerifyAsync(RepoRoot root, SwarmRunArguments args, CancellationToken cancellationToken) =>
        SwarmVerifyOperation.RunAsync(
            root,
            new SwarmArguments(SwarmArguments.OperationMode.Verify, args.PlanId, Wave: null, Apply: false, Json: true, NoTests: args.NoTests),
            cancellationToken);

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
            var preset = SwarmRunnerPreset.Resolve(args.Runners[index], claim.WorktreePath, claim.SessionName, promptPath, donePath, claim.SliceId);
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
