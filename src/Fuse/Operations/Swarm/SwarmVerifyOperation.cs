using System.Text;
using System.Text.Json;
using Fuse.Client;
using Fuse.Dotnet.Processes;
using Fuse.Operations.Judge;
using Fuse.Operations.Worktrees;
using Fuse.Paths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Check;
using Fuse.Protocol.Requests;
using Fuse.Protocol.Swarm;
using Fuse.Protocol.Transport;
namespace Fuse.Operations.Swarm;

/// <summary>
///     <c>fuse swarm verify &lt;planId&gt; [--wave &lt;n&gt;] [--slice &lt;id&gt;...] [--no-tests] [--json]</c>: loads each completed
///     slice's diff from its worktree slot on the client, fails no slice on disk, and asks the engine to judge the
///     candidates in memory against the integration overlay (the AST and JavaScript three-way mergers stay in the engine;
///     slice writer maps join there for each error's <c>CausedBy</c>). Named <c>--slice</c> ids narrow the run to those
///     slices alone, so verifying one finished slice never drags in a still-running sibling. The engine runs the chunked
///     shadow tests and the frontend check over the judged fork. Each slice then records <c>Verified</c> or
///     <c>ReworkQueued</c> in the plan ledger with its caused-by errors, conflict partners, and landed dependencies. The
///     strict green landing rule decides every slice: it compiles, no affected test project was omitted or left
///     unprepared, the shadow tests passed (or no .NET test project is affected, or <c>--no-tests</c> skipped them), the
///     frontend gate passed, and no contract is stale. A slice that edits a file only another slice owns is queued for
///     rework with that owner as its conflict partner. <see cref="SwarmLandOperation"/> reuses the loading, judging, and
///     outcome helpers here.
/// </summary>
internal static class SwarmVerifyOperation
{
    /// <summary>How long a plan status round trip waits for the engine before the command reports it did not answer.</summary>
    private static readonly TimeSpan StatusTimeout = TimeSpan.FromMinutes(2);

    /// <summary>How long judging and shadow-testing the candidates waits for the engine before the command reports it did not answer.</summary>
    private static readonly TimeSpan JudgeTimeout = TimeSpan.FromMinutes(10);

    /// <summary>How one file's relative spellings compare on the volume holding the local state folder: without regard to case on a case-insensitive volume, as a Windows or default macOS volume is.</summary>
    private static readonly StringComparer RelativePathComparer =
        RepoRoot.ProbeVolumeIsCaseInsensitive(LocalState.Repositories) ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>Sends one request to the repository's engine; a test replaces it to capture the plan and judge requests.</summary>
    internal static Func<RepoRoot, EngineRequest, TimeSpan, CancellationToken, Task<EngineResponse>> Transport { get; set; } =
        (root, request, timeout, cancellationToken) => EngineClient.SendAsync(root, request, timeout, cancellationToken);

    /// <summary>The strict green landing rule read off one judge report, one component per clause.</summary>
    /// <param name="Compiles">True when the combined fork compiled with no introduced error and no conflict.</param>
    /// <param name="OmittedTestProjects">Affected test projects the shadow run never reached.</param>
    /// <param name="UnpreparedTestProjects">Affected test projects no shadow run was prepared for.</param>
    /// <param name="TestsRule">True when the shadow tests passed, or when they did not run because no .NET test project is affected.</param>
    /// <param name="FrontendGatePassed">True when no judged error sits in a frontend source file.</param>
    /// <param name="NoStaleContracts">True when no named stale-contract conflict rides on the report or a verdict.</param>
    internal sealed record GreenRule(
        bool Compiles,
        int OmittedTestProjects,
        int UnpreparedTestProjects,
        bool TestsRule,
        bool FrontendGatePassed,
        bool NoStaleContracts)
    {
        /// <summary>True when every clause of the strict green landing rule holds.</summary>
        public bool Passed => Compiles
            && OmittedTestProjects == 0
            && UnpreparedTestProjects == 0
            && TestsRule
            && FrontendGatePassed
            && NoStaleContracts;
    }

    /// <summary>One slice's verification outcome as the plan ledger records it.</summary>
    /// <param name="SliceId">The slice the outcome belongs to.</param>
    /// <param name="Passed">True to record <c>Verified</c>, false to record <c>ReworkQueued</c>.</param>
    /// <param name="Errors">The caused-by error lines for a failed slice; empty for a passed slice.</param>
    /// <param name="ConflictPartners">Slice ids sharing a touched file with this slice.</param>
    /// <param name="LandedDeps">Upstream slice ids already landed when this outcome was recorded.</param>
    internal sealed record SliceOutcome(
        string SliceId,
        bool Passed,
        string[] Errors,
        string[] ConflictPartners,
        string[] LandedDeps);

    /// <summary>Parses <paramref name="args"/> and runs the verification they name.</summary>
    /// <param name="root">The repository whose engine answers and whose pool holds the slices.</param>
    /// <param name="args">The tokens after <c>swarm</c>, starting with the mode.</param>
    /// <param name="cancellationToken">Cancels the waits for the engine.</param>
    /// <returns>The verdicts and recorded outcomes, or the refusal or engine message that ended the call.</returns>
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

    /// <summary>Verifies the completed slices of <paramref name="args"/>'s plan and records each outcome in the ledger.</summary>
    /// <param name="root">The repository whose engine answers and whose pool holds the slices.</param>
    /// <param name="args">The parsed swarm arguments; the mode must be <c>verify</c>.</param>
    /// <param name="cancellationToken">Cancels the waits for the engine and the git reads.</param>
    /// <returns>Clean when every judged slice verified, problems found when rework was queued, or the refusal that ended the call.</returns>
    public static async Task<OperationResult> RunAsync(RepoRoot root, SwarmArguments args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(args);
        if (args.Mode != SwarmArguments.OperationMode.Verify)
            return new OperationResult(Outcome.Unanswered, $"fuse: swarm verify was asked to run {args.Mode}; name the mode again\n{SwarmArguments.VerifyUsage}");

        var (status, statusRefusal) = await PlanStatusAsync(root, args.PlanId, Transport, cancellationToken).ConfigureAwait(false);
        if (statusRefusal is not null)
            return statusRefusal;

        var selected = status!.Slices
            .Where(slice => slice.Status is "claimed" or "rework")
            .Where(slice => args.Wave is null || slice.Wave == args.Wave.Value)
            .Where(slice => args.SliceIds is not { Count: > 0 } named || named.Contains(slice.SliceId, StringComparer.Ordinal))
            .ToArray();
        if (selected.Length == 0)
        {
            if (args.SliceIds is { Count: > 0 } requested)
            {
                return new OperationResult(
                    Outcome.Unanswered,
                    $"fuse: plan '{args.PlanId}' holds no completed slice named by --slice {string.Join(", ", requested)} to verify; claim those slices with fuse plan next and finish them first");
            }

            var scope = args.Wave is { } wave ? $" in wave {wave}" : "";
            return new OperationResult(
                Outcome.Unanswered,
                $"fuse: plan '{args.PlanId}' holds no completed slice{scope} to verify; claim slices with fuse plan next and finish them first");
        }

        var integrationOid = status.IntegrationOid.Length > 0 ? status.IntegrationOid : status.BaseHeadOid;
        var integrationPath = IntegrationPath(root, args.PlanId);
        var judgeRoot = integrationPath;
        if (string.Equals(integrationOid, status.BaseHeadOid, StringComparison.Ordinal)
            && await MainHeadEqualsAsync(root, integrationOid, cancellationToken).ConfigureAwait(false))
        {
            // Nothing landed yet and main stands at the integration commit: judge over the warm, restored main
            // workspace instead of creating and restoring a second integration worktree.
            judgeRoot = root.Path;
        }
        else if (await EnsureIntegrationAsync(root, args.PlanId, integrationOid, integrationPath, cancellationToken).ConfigureAwait(false) is { } ensureRefusal)
        {
            return new OperationResult(Outcome.Unanswered, ensureRefusal);
        }

        var (candidates, touchedBySlice, loadRefusal) = await LoadCandidatesAsync(root, args.PlanId, selected, judgeRoot, cancellationToken).ConfigureAwait(false);
        if (loadRefusal is not null)
            return new OperationResult(Outcome.Unanswered, loadRefusal);

        var (report, judgeRefusal) = await SendJudgeAsync(root, candidates!, bisect: true, runTests: !args.NoTests, Transport, cancellationToken).ConfigureAwait(false);
        if (judgeRefusal is not null)
            return judgeRefusal;

        var outcomes = SliceOutcomes(report!, selected, touchedBySlice!, status.Slices, args.NoTests);
        string? recordRefusal = null;
        foreach (var outcome in outcomes)
        {
            if (await RecordVerifyAsync(root, args.PlanId, outcome, cancellationToken).ConfigureAwait(false) is { } refused)
                recordRefusal = refused;
        }

        if (recordRefusal is not null)
            return new OperationResult(Outcome.Unanswered, recordRefusal);
        if (args.Json)
            return new OperationResult(
                outcomes.All(outcome => outcome.Passed) ? Outcome.Clean : Outcome.ProblemsFound,
                JsonSerializer.Serialize(report, ProtocolJson.Default.JudgeReport));
        return RenderVerify(args.PlanId, report!, outcomes);
    }

    /// <summary>Asks the engine for <paramref name="planId"/>'s compiled plan and live slice states.</summary>
    /// <param name="root">The repository whose engine answers.</param>
    /// <param name="planId">Plan identifier to inspect.</param>
    /// <param name="transport">Sends one request to the engine.</param>
    /// <param name="cancellationToken">Cancels the wait for the answer.</param>
    /// <returns>The plan report, or the refusal to print when the engine sent none.</returns>
    internal static async Task<(PlanReport? Report, OperationResult? Refusal)> PlanStatusAsync(
        RepoRoot root,
        string planId,
        Func<RepoRoot, EngineRequest, TimeSpan, CancellationToken, Task<EngineResponse>> transport,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transport);
        var response = await transport(root, new EngineRequest.PlanStatus(planId), StatusTimeout, cancellationToken).ConfigureAwait(false);
        if (response is not EngineResponse.PlanReportAnswered answered)
            return (null, OperationResult.Unanswered(response, "plan report"));
        return (answered.Report, null);
    }

    /// <summary>Asks the engine to judge <paramref name="candidates"/> in memory with the shadow tests it names.</summary>
    /// <param name="root">The repository whose engine answers.</param>
    /// <param name="candidates">The slice candidates, each named by its slice id and routed to the integration overlay.</param>
    /// <param name="bisect">True to isolate the failing candidates behind introduced errors.</param>
    /// <param name="runTests">True to shadow-test the combined fork before anything is landed.</param>
    /// <param name="transport">Sends one request to the engine.</param>
    /// <param name="cancellationToken">Cancels the wait for the answer.</param>
    /// <returns>The judge report, or the refusal to print when the engine sent none.</returns>
    internal static async Task<(JudgeReport? Report, OperationResult? Refusal)> SendJudgeAsync(
        RepoRoot root,
        JudgeRequest.Candidate[] candidates,
        bool bisect,
        bool runTests,
        Func<RepoRoot, EngineRequest, TimeSpan, CancellationToken, Task<EngineResponse>> transport,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(transport);
        var request = new EngineRequest.Judge(
            new JudgeRequest(JudgeRequest.JudgeMode.Combine, candidates, Bisect: bisect, RunTests: runTests));
        var response = await transport(root, request, JudgeTimeout, cancellationToken).ConfigureAwait(false);
        if (response is not EngineResponse.JudgeAnswered answered)
            return (null, OperationResult.Unanswered(response, "judge report"));
        return (answered.Report, null);
    }

    /// <summary>Records one slice outcome (<c>Verified</c> or <c>ReworkQueued</c>) in the plan ledger through the engine.</summary>
    /// <param name="root">The repository whose engine owns the ledger.</param>
    /// <param name="planId">Plan identifier.</param>
    /// <param name="outcome">The slice outcome to record.</param>
    /// <param name="cancellationToken">Cancels the wait for the answer.</param>
    /// <returns>The refusal to print when the engine refused the record, or null when it was recorded.</returns>
    private static async Task<string?> RecordVerifyAsync(RepoRoot root, string planId, SliceOutcome outcome, CancellationToken cancellationToken)
    {
        var request = new EngineRequest.PlanRecordVerify(
            planId,
            outcome.SliceId,
            outcome.Passed,
            outcome.Errors,
            outcome.ConflictPartners,
            outcome.LandedDeps);
        var response = await Transport(root, request, StatusTimeout, cancellationToken).ConfigureAwait(false);
        if (response is EngineResponse.PlanReportAnswered)
            return null;
        var message = (response as EngineResponse.Unanswered)?.Message
            ?? $"the Fuse engine sent no plan report ({response.GetType().Name})";
        return $"fuse: could not record the verify outcome of slice '{outcome.SliceId}' in plan '{planId}': {message}; run the command again";
    }

    /// <summary>The pool folder holding <paramref name="planId"/>'s worktree slots and its integration worktree.</summary>
    /// <param name="root">The repository the pool belongs to; the pool lives in its shared state directory.</param>
    /// <param name="planId">Plan identifier naming the pool folder.</param>
    /// <returns>The absolute pool path.</returns>
    internal static string PoolPath(RepoRoot root, string planId) =>
        Path.Combine(root.SharedStateDirectory, "pool", planId);

    /// <summary>The integration worktree path of <paramref name="planId"/> inside its pool.</summary>
    /// <param name="root">The repository the pool belongs to.</param>
    /// <param name="planId">Plan identifier naming the pool folder.</param>
    /// <returns>The absolute integration worktree path.</returns>
    internal static string IntegrationPath(RepoRoot root, string planId) =>
        Path.Combine(PoolPath(root, planId), "integration");

    /// <summary>The worktree slot path of one slice: the path its claim recorded, or its slot folder in the pool.</summary>
    /// <param name="root">The repository the pool belongs to.</param>
    /// <param name="planId">Plan identifier naming the pool folder.</param>
    /// <param name="slice">The claimed slice.</param>
    /// <returns>The absolute slot path, or null when the slice holds no slot.</returns>
    internal static string? SlotPathOf(RepoRoot root, string planId, PlanReport.SliceEntry slice)
    {
        if (!string.IsNullOrWhiteSpace(slice.WorktreePath))
            return slice.WorktreePath;
        return string.IsNullOrWhiteSpace(slice.SlotName) ? null : Path.Combine(PoolPath(root, planId), slice.SlotName);
    }

    /// <summary>
    ///     Loads each slice's diff from its slot worktree and rewraps it as a judge candidate named by slice id and
    ///     routed to <paramref name="judgeRoot"/>, so the engine judges every slice against the overlay of that
    ///     workspace in memory and never applies a patch to disk. Untracked files join the diff binary-safe through the
    ///     candidate loader; tracked binary changes keep the loader's stanza form.
    /// </summary>
    /// <param name="root">The repository the pool belongs to.</param>
    /// <param name="planId">Plan identifier naming the pool folder.</param>
    /// <param name="slices">The completed slices to load.</param>
    /// <param name="judgeRoot">The workspace every candidate judges against: the integration worktree, or main's warm working tree.</param>
    /// <param name="cancellationToken">Cancels the git reads.</param>
    /// <returns>The candidates and each slice's touched paths, or the refusal to print.</returns>
    internal static async Task<(JudgeRequest.Candidate[]? Candidates, Dictionary<string, string[]>? TouchedBySlice, string? Refusal)>
        LoadCandidatesAsync(
            RepoRoot root,
            string planId,
            IReadOnlyList<PlanReport.SliceEntry> slices,
            string judgeRoot,
            CancellationToken cancellationToken)
    {
        var candidates = new List<JudgeRequest.Candidate>(slices.Count);
        var touchedBySlice = new Dictionary<string, string[]>(StringComparer.Ordinal);
        long totalBytes = 0;
        foreach (var slice in slices)
        {
            var slotPath = SlotPathOf(root, planId, slice);
            if (slotPath is null)
            {
                return (null, null,
                    $"fuse: slice '{slice.SliceId}' of plan '{planId}' holds no worktree slot; claim it with fuse plan next first");
            }
            var (loaded, _) = await CandidateDiffLoader.LoadCandidateAsync(slotPath, slotPath, cancellationToken).ConfigureAwait(false);
            if (loaded is null)
            {
                return (null, null,
                    $"fuse: slice '{slice.SliceId}' of plan '{planId}' holds no readable worktree at '{slotPath}'; claim it with fuse plan next first");
            }

            var bytes = Encoding.UTF8.GetByteCount(loaded.Diff);
            if (bytes > JudgeLimits.MaxDiffBytes)
                return (null, null, $"fuse: the diff of slice '{slice.SliceId}' holds {bytes} bytes, more than the {JudgeLimits.MaxDiffBytes / (1024 * 1024)} MB one candidate holds; shorten the diff");
            totalBytes += bytes;
            if (totalBytes > JudgeLimits.MaxTotalDiffBytes)
                return (null, null, $"fuse: the slices hold {totalBytes} bytes of diff, more than the {JudgeLimits.MaxTotalDiffBytes / (1024 * 1024)} MB a judge call scores; verify fewer slices at a time with --wave");
            candidates.Add(new JudgeRequest.Candidate(slice.SliceId, loaded.Diff, judgeRoot));
            touchedBySlice[slice.SliceId] = TouchedPathsOf(loaded.Diff);
        }

        return ([.. candidates], touchedBySlice, null);
    }

    /// <summary>Every repository-relative path one diff touches, from its <c>+++ b/</c> and <c>--- a/</c> lines.</summary>
    /// <param name="diff">The unified diff text.</param>
    /// <returns>The touched paths in first-seen order, without duplicates.</returns>
    internal static string[] TouchedPathsOf(string diff)
    {
        ArgumentNullException.ThrowIfNull(diff);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var paths = new List<string>();
        foreach (var line in diff.Split('\n'))
        {
            string? path = null;
            if (line.StartsWith("+++ b/", StringComparison.Ordinal))
                path = line["+++ b/".Length..].Trim();
            else if (line.StartsWith("--- a/", StringComparison.Ordinal))
                path = line["--- a/".Length..].Trim();
            else if (line.StartsWith("diff --git a/", StringComparison.Ordinal))
            {
                var rest = line["diff --git a/".Length..];
                var split = rest.IndexOf(" b/", StringComparison.Ordinal);
                path = split > 0 ? rest[..split].Trim() : null;
            }

            if (path is { Length: > 0 } && seen.Add(path))
                paths.Add(path);
        }

        return [.. paths];
    }

    /// <summary>True when the main working tree's HEAD stands at <paramref name="oid"/>, so its checkout is the warm judge root.</summary>
    /// <param name="root">The repository whose main HEAD is read.</param>
    /// <param name="oid">The commit the main HEAD must equal.</param>
    /// <param name="cancellationToken">Cancels the git read.</param>
    /// <returns>True when main's HEAD equals <paramref name="oid"/>.</returns>
    internal static async Task<bool> MainHeadEqualsAsync(RepoRoot root, string oid, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        var (exit, head) = await GitAsync(root.Path, ["rev-parse", "HEAD"], cancellationToken).ConfigureAwait(false);
        return exit == 0 && string.Equals(head.Trim(), oid, StringComparison.Ordinal);
    }

    /// <summary>
    ///     Creates the integration worktree at <paramref name="integrationOid"/> through the worktree pool when the pool
    ///     holds none, so it carries the local NuGet feed links and the .NET restore a judge run needs. A worktree already
    ///     there is refused when it stands at another commit or holds uncommitted work, so a verify or land never judges
    ///     against or overwrites somebody else's integration state.
    /// </summary>
    /// <param name="root">The repository whose worktree list gains the integration worktree.</param>
    /// <param name="planId">Plan identifier naming the refusal and the pool folder.</param>
    /// <param name="integrationOid">The commit the integration worktree must stand at.</param>
    /// <param name="integrationPath">The integration worktree path inside the pool.</param>
    /// <param name="cancellationToken">Cancels the git and restore processes.</param>
    /// <returns>The refusal to print, or null when the integration worktree stands ready at the oid.</returns>
    internal static async Task<string?> EnsureIntegrationAsync(
        RepoRoot root,
        string planId,
        string integrationOid,
        string integrationPath,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        if (string.IsNullOrWhiteSpace(integrationOid))
            return $"fuse: plan '{planId}' names no integration commit; compile the plan again";
        if (!Directory.Exists(integrationPath))
        {
            var provision = await new WorktreePool(root, ProcessRunner.Default)
                .EnsureIntegrationAsync(planId, integrationOid, cancellationToken)
                .ConfigureAwait(false);
            return provision.Error is null
                ? null
                : $"fuse: cannot prepare the integration worktree of plan '{planId}': {provision.Error}";
        }

        var (headExit, head) = await GitAsync(integrationPath, ["rev-parse", "HEAD"], cancellationToken).ConfigureAwait(false);
        if (headExit != 0)
            return $"fuse: '{integrationPath}' is not a readable worktree of this repository; remove it from the pool and run the command again";
        var actual = head.Trim();
        if (!string.Equals(actual, integrationOid, StringComparison.Ordinal))
        {
            return $"fuse: the integration worktree of plan '{planId}' stands at {actual}, but the ledger names {integrationOid}; land or reconcile the difference first";
        }

        var (statusExit, status) = await GitAsync(integrationPath, ["status", "--porcelain"], cancellationToken).ConfigureAwait(false);
        if (statusExit != 0)
            return $"fuse: git cannot read the integration worktree of plan '{planId}': {status.Trim()}";
        return status.Trim().Length == 0
            ? null
            : $"fuse: the integration worktree of plan '{planId}' holds uncommitted work; finish or discard it first";
    }

    /// <summary>Runs one git command in <paramref name="directory"/> with an argument list, never a shell string.</summary>
    /// <param name="directory">Folder git runs in.</param>
    /// <param name="arguments">Arguments after <c>git -C directory</c>.</param>
    /// <param name="cancellationToken">Kills the git process when cancelled.</param>
    /// <returns>The exit code and the combined output.</returns>
    internal static async Task<(int ExitCode, string Output)> GitAsync(
        string directory,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var full = new List<string>(arguments.Count + 2) { "-C", directory };
        full.AddRange(arguments);
        var result = await ProcessRunner.RunAsync("git", full, directory, cancellationToken).ConfigureAwait(false);
        return (result.ExitCode, result.Output);
    }

    /// <summary>The strict green landing rule read off <paramref name="report"/>.</summary>
    /// <param name="report">The judge report over the judged candidates.</param>
    /// <param name="skipTests">True when <c>--no-tests</c> asked the engine to skip the shadow tests, so the tests clause holds without a test outcome.</param>
    /// <returns>The rule components; <see cref="GreenRule.Passed"/> is their conjunction.</returns>
    internal static GreenRule GreenRuleOf(JudgeReport report, bool skipTests = false)
    {
        ArgumentNullException.ThrowIfNull(report);
        var frontendPassed = !report.Verdicts
            .SelectMany(verdict => verdict.Errors)
            .Any(error => PathRules.IsFrontendSource(error.Error.Path));
        var noStale = !report.Conflicts.Any(IsStaleConflict)
            && !report.Verdicts.Any(verdict => verdict.ConflictReason is { } reason && IsStaleConflict(reason));
        var noAffected = report.TestOutput?.Contains("no test project is affected", StringComparison.Ordinal) == true;
        var testsRule = skipTests || report.TestsPassed == true || (report.TestsPassed is null && noAffected);
        return new GreenRule(
            report.Clean,
            report.OmittedTestProjects,
            report.UnpreparedTestProjects,
            testsRule,
            frontendPassed,
            noStale);
    }

    /// <summary>True when one conflict line is a named stale-contract conflict.</summary>
    /// <param name="conflict">The conflict line as the engine wrote it.</param>
    /// <returns>True for a stale contract artifact or stale generated client conflict.</returns>
    private static bool IsStaleConflict(string conflict) =>
        conflict.StartsWith("stale ", StringComparison.Ordinal);

    /// <summary>The gate clauses <paramref name="rule"/> fails, one line each, for rework errors and rendering.</summary>
    /// <param name="report">The judge report the rule was read from.</param>
    /// <param name="rule">The rule components.</param>
    /// <returns>One refusal line per failed gate clause; empty when the gate holds.</returns>
    internal static string[] GateReasons(JudgeReport report, GreenRule rule)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(rule);
        var reasons = new List<string>();
        if (rule.OmittedTestProjects > 0)
            reasons.Add($"omitted test projects: {rule.OmittedTestProjects} affected test project(s) were never reached");
        if (rule.UnpreparedTestProjects > 0)
            reasons.Add($"unprepared test projects: {rule.UnpreparedTestProjects} affected test project(s) held no prepared shadow run");
        if (!rule.TestsRule)
        {
            reasons.Add(report.TestsPassed == false
                ? "shadow tests failed over the judged fork"
                : "shadow tests did not run and no-affected-tests is not established");
        }

        if (!rule.FrontendGatePassed)
            reasons.Add("frontend gate failed: a judged error sits in a frontend source file");
        if (!rule.NoStaleContracts)
        {
            var stale = report.Conflicts.Where(IsStaleConflict).ToArray();
            reasons.Add(stale.Length > 0
                ? $"stale contracts: {string.Join("; ", stale)}"
                : "stale contracts: a verdict carries a stale-contract conflict");
        }

        return [.. reasons];
    }

    /// <summary>
    ///     Maps one judge report to a ledger outcome per judged slice: the bisect green subset passes, every other
    ///     slice fails with its caused-by errors, and a failed strict green gate fails every slice even when it
    ///     compiled, because nothing unverified by the gate may land. A slice that edits a file another slice owns
    ///     fails too, so one worker cannot silently corrupt a sibling's work.
    /// </summary>
    /// <param name="report">The judge report over the judged slices, bisected when combining introduced errors.</param>
    /// <param name="judged">The slices the report judged, in candidate order.</param>
    /// <param name="touchedBySlice">Each judged slice's touched paths, for conflict partners and the ownership guard.</param>
    /// <param name="allSlices">Every slice of the plan, for landed dependencies and each file's owner.</param>
    /// <param name="skipTests">True when <c>--no-tests</c> skipped the shadow tests, so the tests clause holds without a test outcome.</param>
    /// <returns>One outcome per judged slice, in judged order.</returns>
    internal static IReadOnlyList<SliceOutcome> SliceOutcomes(
        JudgeReport report,
        IReadOnlyList<PlanReport.SliceEntry> judged,
        IReadOnlyDictionary<string, string[]> touchedBySlice,
        IReadOnlyList<PlanReport.SliceEntry> allSlices,
        bool skipTests = false)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(judged);
        ArgumentNullException.ThrowIfNull(touchedBySlice);
        ArgumentNullException.ThrowIfNull(allSlices);
        var rule = GreenRuleOf(report, skipTests);
        var gateReasons = GateReasons(report, rule);
        var verdictByName = report.Verdicts.ToDictionary(verdict => verdict.Name, StringComparer.Ordinal);
        var ownersByFile = OwnersByFile(allSlices);
        var landedIds = allSlices
            .Where(slice => string.Equals(slice.Status, "landed", StringComparison.Ordinal))
            .Select(slice => slice.SliceId)
            .ToHashSet(StringComparer.Ordinal);
        var outcomes = new List<SliceOutcome>(judged.Count);
        foreach (var slice in judged)
        {
            var verdict = verdictByName.GetValueOrDefault(slice.SliceId);
            var errors = new List<string>();
            bool passed;
            if (report.Bisect is { } bisect)
            {
                passed = bisect.GreenSubset.Contains(slice.SliceId, StringComparer.Ordinal);
                if (!passed)
                {
                    errors.AddRange(FailureLines(slice.SliceId, bisect, verdict, report.UnclassifiedCandidates));
                }
                else if (verdict?.ConflictReason is { Length: > 0 } subsetReason)
                {
                    passed = false;
                    errors.Add(subsetReason);
                }
            }
            else
            {
                passed = verdict is { Compiles: true, ConflictReason: null };
                if (!passed)
                    errors.AddRange(FailureLines(slice.SliceId, bisect: null, verdict, report.UnclassifiedCandidates));
            }

            foreach (var conflict in report.Conflicts.Where(line => line.StartsWith(slice.SliceId + ": ", StringComparison.Ordinal)))
                errors.Add(conflict[(slice.SliceId.Length + 2)..]);
            if (errors.Count > 0)
                passed = false;
            if (gateReasons.Length > 0)
            {
                passed = false;
                foreach (var reason in gateReasons)
                {
                    if (!errors.Contains(reason))
                        errors.Add(reason);
                }
            }

            var partners = ConflictPartnersOf(slice.SliceId, touchedBySlice).ToList();
            foreach (var line in OutOfScopeLines(slice, touchedBySlice, ownersByFile))
            {
                passed = false;
                if (!errors.Contains(line.Error))
                    errors.Add(line.Error);
                if (!partners.Contains(line.Owner, StringComparer.Ordinal))
                    partners.Add(line.Owner);
            }

            outcomes.Add(new SliceOutcome(
                slice.SliceId,
                passed,
                passed ? [] : [.. errors],
                [.. partners],
                [.. slice.Dependencies.Where(landedIds.Contains)]));
        }

        return outcomes;
    }

    /// <summary>Each file of the plan and the slices that own it, keyed by normalized path and owner.</summary>
    /// <param name="allSlices">Every slice of the plan, each with the files it owns.</param>
    /// <returns>Owning slice ids per normalized relative path.</returns>
    private static Dictionary<string, List<string>> OwnersByFile(IReadOnlyList<PlanReport.SliceEntry> allSlices)
    {
        var ownersByFile = new Dictionary<string, List<string>>(RelativePathComparer);
        foreach (var slice in allSlices)
        {
            foreach (var owned in slice.OwnedFiles)
            {
                var key = NormalizeRelativePath(owned);
                if (!ownersByFile.TryGetValue(key, out var owners))
                    ownersByFile[key] = owners = [];
                if (!owners.Contains(slice.SliceId, StringComparer.Ordinal))
                    owners.Add(slice.SliceId);
            }
        }

        return ownersByFile;
    }

    /// <summary>The edits <paramref name="slice"/> made to files another slice owns and it does not.</summary>
    /// <param name="slice">The judged slice.</param>
    /// <param name="touchedBySlice">Each judged slice's touched paths.</param>
    /// <param name="ownersByFile">Owning slice ids per normalized relative path.</param>
    /// <returns>One line per out-of-scope file and its owner, in touched-path order.</returns>
    private static IEnumerable<(string Error, string Owner)> OutOfScopeLines(
        PlanReport.SliceEntry slice,
        IReadOnlyDictionary<string, string[]> touchedBySlice,
        Dictionary<string, List<string>> ownersByFile)
    {
        if (!touchedBySlice.TryGetValue(slice.SliceId, out var touched))
            yield break;
        var mine = slice.OwnedFiles.Select(NormalizeRelativePath).ToHashSet(RelativePathComparer);
        foreach (var path in touched)
        {
            var key = NormalizeRelativePath(path);
            if (mine.Contains(key) || !ownersByFile.TryGetValue(key, out var owners))
                continue;
            foreach (var owner in owners.Where(owner => !string.Equals(owner, slice.SliceId, StringComparison.Ordinal)))
                yield return ($"out-of-scope edit: '{key}' is owned by slice '{owner}'", owner);
        }
    }

    /// <summary>The forward-slash spelling of a repository-relative path, so one file's spellings compare equally.</summary>
    /// <param name="path">A path from a diff line or a slice's owned files.</param>
    /// <returns>The path with forward slashes.</returns>
    private static string NormalizeRelativePath(string path) => path.Replace('\\', '/');

    /// <summary>The error lines one failing slice carries: its bisect reason, conflict, and caused-by verdict errors.</summary>
    /// <param name="sliceId">The failing slice.</param>
    /// <param name="bisect">The bisect outcome, or null when no bisect ran.</param>
    /// <param name="verdict">The slice's verdict, or null when the report holds none under its id.</param>
    /// <param name="unclassifiedCandidates">Candidates the bisect left unclassified, from the report.</param>
    /// <returns>The failure lines in report order, without duplicates.</returns>
    private static List<string> FailureLines(string sliceId, JudgeBisectReport? bisect, JudgeReport.CandidateVerdict? verdict, string[]? unclassifiedCandidates)
    {
        var lines = new List<string>();
        void Add(string? line)
        {
            if (!string.IsNullOrWhiteSpace(line) && !lines.Contains(line))
                lines.Add(line);
        }

        if (bisect is not null && bisect.FailureReasons.TryGetValue(sliceId, out var reason))
            Add(reason);
        if (verdict?.ConflictReason is { Length: > 0 } conflict)
            Add(conflict);
        if (verdict is not null)
        {
            foreach (var error in verdict.Errors)
                Add(FormatError(error));
        }

        if (lines.Count == 0 && unclassifiedCandidates is { Length: > 0 } && unclassifiedCandidates.Contains(sliceId))
        {
            Add("unclassified: the delta bisect budget ran out before this slice was isolated");
        }

        if (lines.Count == 0)
            Add("the slice does not pass the strict green landing rule");
        return lines;
    }

    /// <summary>One reported error as the ledger stores it, with the writer that caused it when the engine named one.</summary>
    /// <param name="error">The reported error with its optional <c>CausedBy</c> writer.</param>
    /// <returns>The formatted error line.</returns>
    internal static string FormatError(ReportedError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return error.CausedBy is { Length: > 0 } causer
            ? $"{error.Error} (caused by {causer})"
            : $"{error.Error}";
    }

    /// <summary>The judged slices sharing at least one touched file with <paramref name="sliceId"/>.</summary>
    /// <param name="sliceId">The slice to find partners for.</param>
    /// <param name="touchedBySlice">Each judged slice's touched paths.</param>
    /// <returns>The partner slice ids in judged order, without the slice itself.</returns>
    internal static string[] ConflictPartnersOf(string sliceId, IReadOnlyDictionary<string, string[]> touchedBySlice)
    {
        ArgumentNullException.ThrowIfNull(touchedBySlice);
        if (!touchedBySlice.TryGetValue(sliceId, out var mine))
            return [];
        var mineSet = mine.ToHashSet(StringComparer.Ordinal);
        return [.. touchedBySlice
            .Where(pair => !string.Equals(pair.Key, sliceId, StringComparison.Ordinal)
                && pair.Value.Any(mineSet.Contains))
            .Select(pair => pair.Key)];
    }

    /// <summary>The subset label a report lands under: the engine's label, or <c>greedy-green</c> for a proper green subset.</summary>
    /// <param name="report">The judge report whose bisect split the candidates.</param>
    /// <param name="candidateCount">How many candidates the report judged.</param>
    /// <returns>The label, or null when every judged candidate stands or fell together.</returns>
    internal static string? SubsetLabelOf(JudgeReport report, int candidateCount)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (report.SubsetLabel is { Length: > 0 } label)
            return label;
        if (report.Bisect is { } bisect && bisect.GreenSubset.Length > 0 && bisect.GreenSubset.Length < candidateCount)
            return "greedy-green";
        return null;
    }

    /// <summary>Renders one verification: the judge summary, each slice's outcome, and the rework brief pointer per failed slice.</summary>
    /// <param name="planId">Plan identifier.</param>
    /// <param name="report">The judge report over the verified slices.</param>
    /// <param name="outcomes">The recorded slice outcomes.</param>
    /// <returns>Clean when every slice verified, problems found when rework was queued.</returns>
    internal static OperationResult RenderVerify(string planId, JudgeReport report, IReadOnlyList<SliceOutcome> outcomes)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(outcomes);
        var text = new StringBuilder();
        text.Append($"fuse swarm verify {planId}: {report.Summary}");
        var verified = outcomes.Where(outcome => outcome.Passed).Select(outcome => outcome.SliceId).ToArray();
        var rework = outcomes.Where(outcome => !outcome.Passed).ToArray();
        if (verified.Length > 0)
            text.Append($"\n  verified: {string.Join(", ", verified)}");
        foreach (var outcome in rework)
        {
            text.Append($"\n  rework: {outcome.SliceId} ({outcome.Errors.Length} error(s))");
            foreach (var error in outcome.Errors)
                text.Append($"\n    {error}");
            if (outcome.ConflictPartners.Length > 0)
                text.Append($"\n    conflict partners: {string.Join(", ", outcome.ConflictPartners)}");
            if (outcome.LandedDeps.Length > 0)
                text.Append($"\n    landed deps: {string.Join(", ", outcome.LandedDeps)}");
            text.Append($"\n    rework brief: fuse plan status --rework {outcome.SliceId}");
        }

        if (SubsetLabelOf(report, outcomes.Count) is { } label)
            text.Append($"\n  subset: {label}");
        if (report.TestOutput is { Length: > 0 } testOutput)
            text.Append($"\n  tests: {testOutput.Split('\n')[0]}");
        return new OperationResult(rework.Length == 0 ? Outcome.Clean : Outcome.ProblemsFound, text.ToString());
    }
}
