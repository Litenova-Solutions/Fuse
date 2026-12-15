using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Fuse.Dotnet.Processes;
using Fuse.Telemetry;
namespace Fuse.Evals;

/// <summary>
///     What simultaneous callers cost on a benchmark repository: waves of callers from distinct sessions, as
///     post-edit checks, scoped checks, stops and test plans, fired together, with a <c>fuse status</c> probe per
///     caller fired with each wave. The gated levels are 1, 10, 25 and 50 callers on a hosted 4-vCPU runner; 100
///     and 200 run locally or under <c>--heavy</c>. Each wave records the callers' wall times, the queue time and
///     engine time of its requests from their phase lines, the errors it reported, its timeouts, its <c>Busy</c>
///     answers, completed calls per second and the engine's peak working set; the suite records the cold-start
///     time before the waves and the engine's idle working set after them, waited for by polling the engine
///     process until its idle release lands. Hooks stay silent on timeouts and <c>Busy</c> answers, so those come
///     from the structured refusal lines in the engine log. It needs no truth: a test-plan caller runs
///     <c>fuse test</c> as an agent does, and its plan is in its phase line.
/// </summary>
internal static class ConcurrencySuite
{
    /// <summary>The gated caller counts on a hosted runner, and the heavy counts a local or <c>--heavy</c> run adds.</summary>
    private static readonly int[] GatedCounts = [1, 10, 25, 50];
    private static readonly int[] HeavyCounts = [100, 200];

    /// <summary>
    ///     The caller counts a run measures: <paramref name="callers"/> parsed as a comma list when given, else the
    ///     gated counts with the heavy counts added when <paramref name="heavy"/> holds or the run is not on GitHub
    ///     Actions, so a hosted 4-vCPU runner never meets the 100 and 200 caller waves.
    /// </summary>
    public static int[] CallerCountsFor(string? callers, bool heavy)
    {
        if (callers is { Length: > 0 })
        {
            var parsed = callers.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(c => int.Parse(c, CultureInfo.InvariantCulture)).Where(c => c > 0).Distinct().Order().ToArray();
            if (parsed.Length > 0)
                return parsed;
        }

        var onActions = Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true";
        return heavy || !onActions ? [.. GatedCounts, .. HeavyCounts] : GatedCounts;
    }

    /// <summary>The forms a wave's callers take, in the order they are handed out, so a wave of four holds one of each.</summary>
    private static readonly string[] Kinds = ["post-edit", "scoped", "stop", "test-plan"];

    private const string PostEdit = "post-edit";
    private const string Scoped = "scoped";
    private const string Stop = "stop";
    private const string TestPlan = "test-plan";

    /// <summary>Measures every count in <paramref name="callerCounts"/> on <paramref name="repo"/> and returns the result file's content.</summary>
    public static async Task<object> RunAsync(EvalRepo repo, SolutionInfo solution, int[]? callerCounts = null)
    {
        var counts = callerCounts ?? CallerCountsFor(null, heavy: false);
        if (!await repo.IsCleanAsync())
            throw new InvalidOperationException($"{repo.Root} has uncommitted changes; the suite needs a clean tree");
        var build = await repo.BuildAsync();
        if (build.ExitCode != 0)
            throw new InvalidOperationException($"HEAD does not build: {string.Join("; ", build.Errors.Take(3))}");
        var targets = Targets(solution, counts.Max());
        if (targets.Count == 0)
            throw new InvalidOperationException($"the concurrency suite needs a file with a method body; found none in {solution.Root}");
        // The bytes are kept as well: a file with a byte order mark does not survive a text round trip, and the next suite
        // to run on this repository needs a clean tree.
        var originals = targets.ToDictionary(f => f, File.ReadAllBytes, StringComparer.OrdinalIgnoreCase);
        var texts = originals.ToDictionary(p => p.Key, p => File.ReadAllText(p.Key), StringComparer.OrdinalIgnoreCase);
        try
        {
            await repo.KillEngineAsync();
            var cold = await repo.FuseTimedAsync("check");
            Console.WriteLine($"[concurrency] cold check of a clean tree: {cold.Milliseconds:0} ms");

            // One edited check before the waves, so the first wave measures a warm engine, as the later waves find it.
            await File.WriteAllTextAsync(targets[0], MultiAgentScenario.TextEdit(texts[targets[0]], "900"));
            await repo.FuseTimedAsync("check", targets[0]);
            File.WriteAllBytes(targets[0], originals[targets[0]]);
            await repo.FuseAsync("check");

            var reader = new IncrementalLogReader(repo);
            var levels = new List<ConcurrencyLevel>();
            var throughput = new Dictionary<int, double>();
            var signalMismatches = 0;
            for (var wave = 0; wave < counts.Length; wave++)
            {
                var (level, mismatches) = await WaveAsync(repo, reader, targets, texts, originals, counts[wave], wave + 1);
                levels.Add(level);
                throughput[counts[wave]] = LatencyStats.CallsPerSecond(counts[wave], level.WallMs);
                signalMismatches += mismatches;
            }

            // An engine returns the memory its requests freed once idle for 30 s, and looks every 15 s. Polling the
            // engine process and its log waits for that release without sending the status requests that would
            // restart the idle clock on every poll.
            var (idleWaitMs, idle, _) = await WaitForIdleAsync(repo);
            var treeClean = await repo.IsCleanAsync();
            var gateFailures = GateFailures(levels, signalMismatches, treeClean);
            var summary = new
            {
                suite = "concurrency",
                repo = repo.Name,
                commit = await repo.HeadAsync(),
                fuseBuild = await repo.VersionAsync(),
                runner = Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" ? "github-actions" : "local",
                callerCounts = counts,
                coldStartMs = cold.Milliseconds,
                levels,
                throughputByCallers = throughput,
                signalMismatches,
                enginePeakWorkingSetMb = levels.Count > 0 ? levels.Max(l => l.EnginePeakWorkingSetMb) : 0,
                engineIdleWorkingSetMb = Math.Round(idle, 1),
                idleWaitMs = Math.Round(idleWaitMs, 1),
                treeCleanAfter = treeClean,
                gatePassed = gateFailures.Count == 0,
                gateFailures,
            };
            Console.WriteLine($"[concurrency] cold start {cold.Milliseconds:0} ms; engine peak {summary.enginePeakWorkingSetMb:0} MB, {idle:0} MB once idle after {idleWaitMs:0} ms; gate {(gateFailures.Count == 0 ? "passed" : "failed: " + string.Join("; ", gateFailures))}");
            return summary;
        }
        finally
        {
            foreach (var (file, bytes) in originals)
                File.WriteAllBytes(file, bytes);
        }
    }

    /// <summary>
    ///     One wave: a body edit in each caller's file, then every caller and one status probe per caller released
    ///     together. Callers that share a file on a repository with fewer editable files than callers share its edit;
    ///     their sessions stay distinct. The files are restored afterwards, and a check of the restored tree lets
    ///     the engine forget the sessions that wrote them.
    /// </summary>
    private static async Task<(ConcurrencyLevel Level, int SignalMismatches)> WaveAsync(EvalRepo repo, IncrementalLogReader reader, List<string> targets, Dictionary<string, string> texts, Dictionary<string, byte[]> originals, int callers, int wave)
    {
        var used = Enumerable.Range(0, callers).Select(i => targets[i % targets.Count]).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        try
        {
            foreach (var file in used)
                await File.WriteAllTextAsync(file, MultiAgentScenario.TextEdit(texts[file], (100 + wave).ToString(CultureInfo.InvariantCulture)));
            await Task.Delay(500);
            var logMark = reader.Snapshot();
            var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = new List<Task<ConcurrencyCall>>();
            for (var i = 0; i < callers; i++)
                calls.Add(CallAsync(repo, Kinds[i % Kinds.Length], $"eval-concurrency-{callers}-{i + 1}", targets[i % targets.Count], start.Task));
            var probes = Enumerable.Range(0, callers).Select(_ => StatusAsync(repo, start.Task)).ToList();
            var watch = Stopwatch.StartNew();
            start.SetResult(true);
            var results = await Task.WhenAll(calls);
            var status = await Task.WhenAll(probes);
            var wallMs = watch.Elapsed.TotalMilliseconds;

            var lines = reader.ReadSince(logMark);
            // One pass over the wave's new log lines: every phase line is read once and matched by the request id
            // it carries, instead of rescanning the whole log for the newest unseen line after every call.
            var phases = new List<RequestPhases>();
            foreach (var line in lines)
            {
                if (PhaseLine.TryParse(line, out var id, out var kind, out var gateHolder, out var linePhases))
                    phases.Add(new RequestPhases(id, kind, linePhases, gateHolder));
            }

            // Hooks report neither timeouts nor Busy answers in their output, so their signals are read back from
            // the engine log by session; commands carry theirs in their output, as CallAsync recorded them. The
            // structured refusal lines are the count of record; the substring reader runs beside them, and a
            // disagreement is reported rather than silently read as no signals.
            var sessions = results.Select(c => c.Session).ToList();
            var structured = StructuredSignals.Parse(lines, sessions);
            var signals = ConcurrencySignals.Parse(lines, sessions);
            var mismatches = sessions.Count(session =>
                structured.TimedOutSessions.Contains(session) != signals.TimedOutSessions.Contains(session)
                || structured.BusySessions.Contains(session) != signals.BusySessions.Contains(session));
            var reconciled = results.Select(c => c.Kind is PostEdit or Stop
                ? c with
                {
                    TimedOut = structured.TimedOutSessions.Contains(c.Session),
                    Busy = structured.BusySessions.Contains(c.Session),
                    Unanswered = structured.TimedOutSessions.Contains(c.Session) || structured.BusySessions.Contains(c.Session),
                }
                : c).ToArray();
            var engines = await repo.EngineProcessesAsync();
            var peak = engines.Count > 0 ? Math.Round(engines.Max(e => e.PeakWorkingSet) / (1024.0 * 1024.0), 1) : 0;
            var callerPhases = phases.Where(p => CallerKind(p.Kind) is not null).ToList();
            var level = new ConcurrencyLevel(
                callers,
                wallMs,
                LatencyStats.Of([.. reconciled.Select(c => c.WallMs)]),
                LatencyStats.Of(GateTimes(callerPhases)),
                LatencyStats.Of(EngineTimes(callerPhases)),
                GateByHolder(callerPhases),
                [.. reconciled],
                reconciled.Sum(c => c.Errors),
                reconciled.Count(c => c.TimedOut),
                reconciled.Count(c => c.Busy),
                reconciled.Count(c => c.Unanswered),
                reconciled.Count(c => c.Kind == Stop && c.TimedOut),
                status.Count(p => p.TimedOut),
                ByKind(reconciled, phases),
                StatusOf(status, phases),
                peak);
            Console.WriteLine($"[concurrency] {callers} caller(s) in {wallMs:0} ms ({LatencyStats.CallsPerSecond(callers, wallMs):0.00} calls/sec): queue P50 {level.Queue.P50:0} / P95 {level.Queue.P95:0} / P99 {level.Queue.P99:0} ms, engine P50 {level.Engine.P50:0} / P95 {level.Engine.P95:0} / P99 {level.Engine.P99:0} ms, {level.Errors} error(s), {level.Timeouts} timeout(s), {level.BusyAnswers} Busy answer(s), {level.Unanswered} unanswered, status {level.StatusTimeouts} timeout(s), engine peak {peak:0} MB");
            return (level, mismatches);
        }
        finally
        {
            foreach (var file in used)
                File.WriteAllBytes(file, originals[file]);
            // A check of the restored tree lets the engine forget the sessions that wrote these files.
            await repo.FuseAsync("check");
        }
    }

    /// <summary>The wall, queue, engine and answer counts of each form of caller in a wave.</summary>
    private static Dictionary<string, ConcurrencyKindStats> ByKind(ConcurrencyCall[] results, List<RequestPhases> phases)
    {
        var byKind = new Dictionary<string, ConcurrencyKindStats>(StringComparer.Ordinal);
        foreach (var kind in Kinds)
        {
            var calls = results.Where(c => c.Kind == kind).ToList();
            var requests = phases.Where(p => CallerKind(p.Kind) == kind).ToList();
            byKind[kind] = new ConcurrencyKindStats(
                calls.Count,
                LatencyStats.Of([.. calls.Select(c => c.WallMs)]),
                LatencyStats.Of(GateTimes(requests)),
                LatencyStats.Of(EngineTimes(requests)),
                calls.Sum(c => c.Errors),
                calls.Count(c => c.TimedOut),
                calls.Count(c => c.Busy),
                calls.Count(c => c.Unanswered));
        }

        return byKind;
    }

    /// <summary>The status probes of a wave, with the queue and engine times of their <c>Status</c> requests.</summary>
    private static ConcurrencyStatus StatusOf((double Ms, bool TimedOut, bool Busy, bool Unanswered)[] probes, List<RequestPhases> phases)
    {
        var requests = phases.Where(p => p.Kind == "Status").ToList();
        return new ConcurrencyStatus(
            probes.Length,
            LatencyStats.Of([.. probes.Select(p => p.Ms)]),
            LatencyStats.Of(GateTimes(requests)),
            LatencyStats.Of(EngineTimes(requests)),
            probes.Count(p => p.TimedOut),
            probes.Count(p => p.Busy),
            probes.Count(p => p.Unanswered));
    }

    /// <summary>What held the request lock longest during each wait in a wave, with the waits behind it.</summary>
    private static Dictionary<string, LatencyStats> GateByHolder(List<RequestPhases> phases) =>
        phases.Where(p => p.GateHolder is not null && p.Phases.ContainsKey(Phase.Gate))
            .GroupBy(p => p.GateHolder!, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => LatencyStats.Of([.. g.Select(p => p.Phases[Phase.Gate])]), StringComparer.Ordinal);

    /// <summary>The <c>gate</c> times of <paramref name="phases"/>: how long each request waited for the request lock.</summary>
    private static List<double> GateTimes(IEnumerable<RequestPhases> phases) =>
        [.. phases.Where(p => p.Phases.ContainsKey(Phase.Gate)).Select(p => p.Phases[Phase.Gate])];

    /// <summary>The <c>total</c> times of <paramref name="phases"/>: how long the engine spent on each request.</summary>
    private static List<double> EngineTimes(IEnumerable<RequestPhases> phases) =>
        [.. phases.Where(p => p.Total is not null).Select(p => p.Total!.Value)];

    /// <summary>
    ///     The form of caller a phase line's case came from, or null for a case no caller in a wave sends. Each form
    ///     sends one case: a post-edit hook sends <c>CheckFiles</c>, a scoped check <c>CheckPaths</c>, a stop hook
    ///     <c>CheckChanges</c>, and a test plan <c>PlanAffectedTests</c>.
    /// </summary>
    private static string? CallerKind(string kind) => kind switch
    {
        "CheckFiles" => PostEdit,
        "CheckPaths" => Scoped,
        "CheckChanges" => Stop,
        "PlanAffectedTests" => TestPlan,
        "PlanAllTests" => TestPlan,
        _ => null,
    };

    /// <summary>One caller, released by <paramref name="start"/> with the rest of its wave, as <paramref name="kind"/> from <paramref name="session"/>.</summary>
    private static async Task<ConcurrencyCall> CallAsync(EvalRepo repo, string kind, string session, string file, Task start)
    {
        await start;
        var watch = Stopwatch.StartNew();
        string output;
        int exitCode;
        int errors;
        if (kind == PostEdit)
        {
            var result = await repo.FuseHookAsync("claude", "post-edit", PostEditPayload(repo, session, file));
            output = result.Output;
            exitCode = result.ExitCode;
            errors = EvalRepo.ParseFuseErrors(output).Count;
        }
        else if (kind == Stop)
        {
            var result = await repo.FuseHookAsync("claude", "stop", StopPayload(repo, session));
            output = result.Output;
            exitCode = result.ExitCode;
            var (_, reason) = EvalRepo.ParseStopBlock(output);
            errors = EvalRepo.ParseFuseErrors(reason).Count;
        }
        else if (kind == Scoped)
        {
            var run = await FuseSessionAsync(repo, session, ["check", Path.GetDirectoryName(file)!]);
            output = run.Output;
            exitCode = run.ExitCode;
            errors = EvalRepo.ParseFuseErrors(output).Count;
        }
        else
        {
            var run = await repo.FuseTimedAsync("test", "--session", session);
            output = run.Output;
            exitCode = run.ExitCode;
            errors = TestPlanCounts.RunCounts(output).Failed + EvalRepo.ParseFuseErrors(output).Count;
        }

        // A hook stays silent on a timeout and on a Busy answer, so its output carries neither; the wave reads
        // those signals back from the engine log and reconciles the hook callers there.
        var timedOut = kind is PostEdit or Stop ? false : IsTimedOut(output);
        var busy = kind is PostEdit or Stop ? false : IsBusy(output);
        // A post-edit hook reports its errors with exit code 2 to wake the agent, which is an answer, not an unanswered one.
        var unanswered = kind is PostEdit or Stop ? false : exitCode == 2 || timedOut;
        return new ConcurrencyCall(
            kind,
            session,
            Path.GetRelativePath(repo.Root, file).Replace('\\', '/'),
            watch.Elapsed.TotalMilliseconds,
            exitCode,
            errors,
            timedOut,
            busy,
            unanswered);
    }

    /// <summary>One <c>fuse status</c> probe, released by <paramref name="start"/> with a wave.</summary>
    private static async Task<(double Ms, bool TimedOut, bool Busy, bool Unanswered)> StatusAsync(EvalRepo repo, Task start)
    {
        await start;
        var run = await repo.FuseTimedAsync("status");
        var timedOut = IsTimedOut(run.Output);
        return (run.Milliseconds, timedOut, IsBusy(run.Output), run.ExitCode == 2 || timedOut);
    }

    /// <summary>
    ///     Runs fuse as <paramref name="session"/> through <c>FUSE_SESSION</c>, for the caller forms the command line
    ///     names no session for, as a post-edit hook credits its files. It runs the way
    ///     <see cref="EvalRepo.FuseHookAsync"/> runs a hook, with the session in the process's environment.
    /// </summary>
    private static async Task<FuseRun> FuseSessionAsync(EvalRepo repo, string session, string[] args)
    {
        var watch = Stopwatch.StartNew();
        var psi = new ProcessStartInfo(repo.Fuse)
        {
            WorkingDirectory = repo.Root,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in args)
            psi.ArgumentList.Add(argument);
        psi.Environment["FUSE_SESSION"] = session;
        Process process;
        try
        {
            process = Process.Start(psi)!;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return new FuseRun(new ProcessResult(-1, $"could not start {repo.Fuse}: {e.Message}"), watch.Elapsed.TotalMilliseconds);
        }

        using var started = process;
        var output = started.StandardOutput.ReadToEndAsync();
        var error = started.StandardError.ReadToEndAsync();
        started.StandardInput.Close();
        await started.WaitForExitAsync();
        return new FuseRun(new ProcessResult(started.ExitCode, await output + await error), watch.Elapsed.TotalMilliseconds);
    }

    /// <summary>The Claude Code post-edit payload for <paramref name="file"/>, from <paramref name="session"/>.</summary>
    private static string PostEditPayload(EvalRepo repo, string session, string file) =>
        System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["hook_event_name"] = "PostToolUse",
            ["tool_name"] = "Edit",
            ["cwd"] = repo.Root,
            ["session_id"] = session,
            ["tool_input"] = new Dictionary<string, string> { ["file_path"] = file },
        });

    /// <summary>The Claude Code stop payload from <paramref name="session"/>.</summary>
    private static string StopPayload(EvalRepo repo, string session) =>
        System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["hook_event_name"] = "Stop",
            ["cwd"] = repo.Root,
            ["session_id"] = session,
        });

    /// <summary>Whether a command answer says the engine did not answer in time, as a command's timeout and a status probe's wait both word it. Hooks stay silent, so theirs come from the engine log.</summary>
    private static bool IsTimedOut(string output) =>
        output.Contains("did not answer", StringComparison.OrdinalIgnoreCase) || output.Contains("timed out", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a command answer is a <c>Busy</c> answer. Hooks give <c>Busy</c> answers silently, so theirs come from the engine log.</summary>
    private static bool IsBusy(string output) => output.Contains("busy", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    ///     Up to <paramref name="needed"/> files a body edit changes, one at a time from each code project in turn,
    ///     so a wave's callers spread over projects before they share one, and the largest wave runs with a
    ///     distinct file per caller where the repository has that many editable files. At most one hundred files
    ///     of a project, or <paramref name="needed"/> when that is more, are read, which is where its first
    ///     editable files are.
    /// </summary>
    private static List<string> Targets(SolutionInfo solution, int needed)
    {
        var limit = Math.Max(20, needed);
        var queues = new List<Queue<string>>();
        foreach (var group in solution.CodeSources().GroupBy(f => solution.ProjectOf(f) ?? Path.GetDirectoryName(f)!, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var queue = new Queue<string>(group.Order(StringComparer.Ordinal).Take(Math.Max(100, needed)).Where(Editable));
            if (queue.Count > 0)
                queues.Add(queue);
        }

        var result = new List<string>();
        while (result.Count < limit && queues.Any(q => q.Count > 0))
        {
            foreach (var queue in queues)
            {
                if (result.Count == limit)
                    break;
                if (queue.Count > 0)
                    result.Add(queue.Dequeue());
            }
        }

        return result;
    }

    /// <summary>
    ///     The gate failures of the measured waves: no unanswered and no timed-out answers at the gated levels,
    ///     bounded timeout and unanswered rates at the heavy levels, no status-probe timeouts, agreement between
    ///     the structured and substring signal readers, and a clean tree after the suite.
    /// </summary>
    private static List<string> GateFailures(List<ConcurrencyLevel> levels, int signalMismatches, bool treeClean)
    {
        var failures = new List<string>();
        foreach (var level in levels)
        {
            var timeoutRate = level.Callers == 0 ? 0 : (double)level.Timeouts / level.Callers;
            var unansweredRate = level.Callers == 0 ? 0 : (double)level.Unanswered / level.Callers;
            if (level.Callers <= 50)
            {
                if (level.Unanswered > 0)
                    failures.Add($"{level.Callers} caller(s): {level.Unanswered} unanswered");
                if (level.Timeouts > 0)
                    failures.Add($"{level.Callers} caller(s): {level.Timeouts} timeout(s)");
                if (level.StatusTimeouts > 0)
                    failures.Add($"{level.Callers} caller(s): {level.StatusTimeouts} status timeout(s)");
            }
            else if (level.Callers <= 100)
            {
                if (level.Unanswered > 0)
                    failures.Add($"{level.Callers} caller(s): {level.Unanswered} unanswered");
                if (timeoutRate > 0.01)
                    failures.Add($"{level.Callers} caller(s): timeout rate {timeoutRate:0.00} over 0.01");
            }
            else if (unansweredRate > 0.01)
            {
                failures.Add($"{level.Callers} caller(s): unanswered rate {unansweredRate:0.00} over 0.01");
            }
        }

        if (signalMismatches > 0)
            failures.Add($"{signalMismatches} session(s) where the structured and substring signal readers disagree");
        if (!treeClean)
            failures.Add("the tree is not clean after the suite");
        return failures;
    }

    /// <summary>
    ///     Waits until the engine has returned the memory its requests freed: polls the engine process working set
    ///     and the log's idle-release line once a second, at most ninety seconds, without sending the status
    ///     requests that would restart the engine's idle clock on every poll. Returns the wait in milliseconds,
    ///     the idle working set in megabytes, and whether an idle release was seen during the wait.
    /// </summary>
    internal static async Task<(double WaitMs, double IdleMb, bool Released)> WaitForIdleAsync(EvalRepo repo)
    {
        var reader = new IncrementalLogReader(repo);
        var mark = reader.Snapshot();
        var watch = Stopwatch.StartNew();
        var released = false;
        var stable = 0;
        long last = -1;
        var idle = 0.0;
        while (watch.Elapsed < TimeSpan.FromSeconds(90))
        {
            if (!released && reader.ReadSince(mark).Any(line => line.Contains("idle release:", StringComparison.Ordinal)))
                released = true;
            var engines = await repo.EngineProcessesAsync();
            var workingSet = engines.Count > 0 ? engines.Max(e => e.WorkingSet) : 0;
            idle = workingSet / (1024.0 * 1024.0);
            if (workingSet == last)
                stable++;
            else
            {
                last = workingSet;
                stable = 0;
            }

            if (stable >= 3 && (released || watch.Elapsed >= TimeSpan.FromSeconds(50)))
                break;
            await Task.Delay(TimeSpan.FromSeconds(1));
        }

        return (watch.Elapsed.TotalMilliseconds, idle, released);
    }

    /// <summary>
    ///     The Busy and Timeout answers of a wave read from the structured refusal lines the engine writes
    ///     (<c>&lt;kind&gt; unanswered &lt;code&gt; session=&lt;session&gt; ...</c>), matched to the callers by the session
    ///     field, never by a substring anywhere in the line.
    /// </summary>
    private sealed record StructuredSignals(HashSet<string> TimedOutSessions, HashSet<string> BusySessions)
    {
        /// <summary>Reads the structured refusal lines in <paramref name="lines"/> for <paramref name="sessions"/>.</summary>
        public static StructuredSignals Parse(IReadOnlyList<string> lines, IReadOnlyCollection<string> sessions)
        {
            var timedOut = new HashSet<string>(StringComparer.Ordinal);
            var busy = new HashSet<string>(StringComparer.Ordinal);
            var wanted = new HashSet<string>(sessions, StringComparer.Ordinal);
            foreach (var line in lines)
            {
                var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (tokens.Length < 4 || tokens[1] != "unanswered")
                    continue;
                var session = tokens.FirstOrDefault(t => t.StartsWith("session=", StringComparison.Ordinal))?["session=".Length..];
                if (session is null || !wanted.Contains(session))
                    continue;
                if (tokens[2] == "Busy")
                    busy.Add(session);
                else if (tokens[2] == "Timeout")
                    timedOut.Add(session);
            }

            return new StructuredSignals(timedOut, busy);
        }
    }

    /// <summary>
    ///     A tail reader over one repository's engine log: each read returns only the complete lines written since
    ///     the last snapshot's byte offset, with the leading timestamp stripped, so a wave reads its own lines once
    ///     instead of rereading the whole log after every call. A file that shrank under the offset is read again
    ///     from the start.
    /// </summary>
    private sealed class IncrementalLogReader(EvalRepo repo)
    {
        private static readonly Regex TimestampPattern = new(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d+ ", RegexOptions.CultureInvariant);

        private readonly string _path = Path.Combine(repo.StateDirectory, "engine.log");

        /// <summary>The byte offset the next read starts from.</summary>
        public long Snapshot() => File.Exists(_path) ? new FileInfo(_path).Length : 0;

        /// <summary>The complete lines written after <paramref name="offset"/>, timestamps stripped; a last line without its line break is left for the next read.</summary>
        public List<string> ReadSince(long offset)
        {
            if (!File.Exists(_path))
                return [];
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length < offset)
                offset = 0;
            stream.Seek(offset, SeekOrigin.Begin);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var text = reader.ReadToEnd();
            if (!text.EndsWith('\n'))
                text = text[..(text.LastIndexOf('\n') + 1)];
            return [.. text.Split('\n').Select(line => TimestampPattern.Replace(line.TrimEnd('\r'), "", 1).Trim()).Where(line => line.Length > 0)];
        }
    }

    /// <summary>Whether a body edit would change <paramref name="file"/>, which needs a method with a body.</summary>
    private static bool Editable(string file)
    {
        var text = File.ReadAllText(file);
        return MultiAgentScenario.TextEdit(text, "1") != text;
    }
}

