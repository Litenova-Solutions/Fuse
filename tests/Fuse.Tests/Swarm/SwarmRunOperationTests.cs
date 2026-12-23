using System.Text.Json;
using System.Text.Json.Nodes;
using Fuse.Operations;
using Fuse.Operations.Plan;
using Fuse.Operations.Swarm.Runner;
using Fuse.Paths;
using Fuse.Protocol.Swarm;
using Fuse.Protocol.Transport;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Swarm;

/// <summary>
///     Covers <c>fuse swarm run</c>: the argument surface, the exact runner presets and the post-hook tokenizer, the
///     worker prompt with its rework section, and the continuous DAG loop over a fake plan, fake workers, fake
///     verification and fake landing, so no process starts and no engine answers.
/// </summary>
public class SwarmRunOperationTests
{
    private const string Plan = "plan-run";

    [Fact]
    public void Run_arguments_parse_every_option()
    {
        var parsed = Assert.IsType<ParseResult<SwarmRunArguments>.Parsed>(
            SwarmRunArguments.Parse(
            [
                Plan, "--runner", "agentastic,muse", "--workers", "8", "--brief", "brief.md", "--rework", "4",
                "--post-hook", "dotnet format {worktree}", "--stall-seconds", "60", "--timeout-seconds", "900",
                "--land", "--apply", "--no-tests", "--json",
            ])).Value;

        Assert.Equal(Plan, parsed.PlanId);
        Assert.Equal(["agentastic", "muse"], parsed.Runners.ToArray());
        Assert.Equal(8, parsed.Workers);
        Assert.Equal("brief.md", parsed.BriefPath);
        Assert.Equal(4, parsed.MaxRework);
        Assert.Equal("dotnet format {worktree}", parsed.PostHook);
        Assert.Equal(60, parsed.StallSeconds);
        Assert.Equal(900, parsed.TimeoutSeconds);
        Assert.True(parsed.Land);
        Assert.True(parsed.Apply);
        Assert.True(parsed.NoTests);
        Assert.True(parsed.Json);
    }

    [Fact]
    public void Run_arguments_default_the_optional_bounds()
    {
        var parsed = Assert.IsType<ParseResult<SwarmRunArguments>.Parsed>(
            SwarmRunArguments.Parse([Plan, "--runner=cmd:my-agent"])).Value;

        Assert.Null(parsed.Workers);
        Assert.Null(parsed.BriefPath);
        Assert.Null(parsed.PostHook);
        Assert.Equal(SwarmRunArguments.DefaultRework, parsed.MaxRework);
        Assert.Equal(SwarmRunArguments.DefaultStallSeconds, parsed.StallSeconds);
        Assert.Equal(SwarmRunArguments.DefaultTimeoutSeconds, parsed.TimeoutSeconds);
        Assert.False(parsed.Land);
        Assert.False(parsed.Apply);
        Assert.False(parsed.NoTests);
        Assert.False(parsed.Json);
        Assert.Equal(["cmd:my-agent"], parsed.Runners.ToArray());
    }

    [Fact]
    public void Run_arguments_refuse_a_runner_or_bound_they_cannot_honour()
    {
        string[][] refused =
        [
            [],
            [Plan],
            ["../outside", "--runner", "agentastic"],
            [Plan, "--runner", "mystery"],
            [Plan, "--runner", "cmd:"],
            [Plan, "--runner", "agentastic", "--apply"],
            [Plan, "--runner", "agentastic", "--workers", "0"],
            [Plan, "--runner", "agentastic", "--workers", "257"],
            [Plan, "--runner", "agentastic", "--workers", "soon"],
            [Plan, "--runner", "agentastic", "--rework", "6"],
            [Plan, "--runner", "agentastic", "--stall-seconds", "10"],
            [Plan, "--runner", "agentastic", "--timeout-seconds", "30"],
            [Plan, "--runner", "agentastic", "--bogus"],
            [Plan, Plan, "--runner", "agentastic"],
        ];

        foreach (var args in refused)
            Assert.IsType<ParseResult<SwarmRunArguments>.Refused>(SwarmRunArguments.Parse(args));
    }

    [Fact]
    public void Presets_build_the_exact_argument_lists()
    {
        var agentastic = SwarmRunnerPreset.Resolve("agentastic", "/w/work", "plan-run-a", "/p/prompt.md", "/p/done.json", "a");
        Assert.Equal("agentastic", agentastic.Executable);
        Assert.Equal(
            [
                "exec", "-m", "agentastic:code-free", "--effort", "high", "-C", "/w/work", "-s", "danger-full-access",
                "-c", "approval_policy=\"never\"", "--ephemeral", "--no-subagents", "--no-read-memories", "--json",
                "-o", "/p/done.json", "-",
            ],
            agentastic.Arguments);
        Assert.True(agentastic.PromptViaStdin);
        Assert.Equal("plan-run-a", agentastic.EnvironmentVariables["FUSE_SESSION"]);

        var muse = SwarmRunnerPreset.Resolve("muse", "/w/work", "plan-run-a", "/p/prompt.md", "/p/done.json", "a");
        Assert.Equal("muse", muse.Executable);
        Assert.Equal(["exec", "--yolo", "--model", "muse-ember-1.1", "--effort", "max", "--prompt-file", "/p/prompt.md"], muse.Arguments);
        Assert.False(muse.PromptViaStdin);
        Assert.Equal("plan-run-a", muse.EnvironmentVariables["FUSE_SESSION"]);

        var opencode = SwarmRunnerPreset.Resolve("opencode", "/w/work", "plan-run-a", "/p/prompt.md", "/p/done.json", "a");
        Assert.Equal("opencode", opencode.Executable);
        Assert.Equal(["run", "--dir", "/w/work"], opencode.Arguments);
        Assert.True(opencode.PromptViaStdin);

        var command = SwarmRunnerPreset.Resolve("cmd:my-agent", "/w/work", "plan-run-a", "/p/prompt.md", "/p/done.json", "a");
        Assert.Equal("my-agent", command.Executable);
        Assert.Equal(["/p/prompt.md", "/w/work", "a", "/p/done.json"], command.Arguments);
        Assert.True(command.PromptViaStdin);
        Assert.Equal("plan-run-a", command.EnvironmentVariables["FUSE_SESSION"]);
    }

    [Fact]
    public void Split_hook_command_honours_quotes_and_expands_placeholders()
    {
        var (fileName, arguments) = SwarmRunnerPreset.SplitHookCommand(
            "dotnet format \"{worktree}/Lib/A.cs\" --include {slice} --project {project} --module={module}",
            "/w/slice",
            "slice-a",
            "src/Lib/Lib.csproj",
            "Lib");

        Assert.Equal("dotnet", fileName);
        Assert.Equal(["format", "/w/slice/Lib/A.cs", "--include", "slice-a", "--project", "src/Lib/Lib.csproj", "--module=Lib"], arguments);
    }

    [Fact]
    public void Claim_progress_line_falls_back_to_the_worktree_folder_name()
    {
        var withSlot = new PlanReport.ClaimEntry("slice-a", 1, "backend", "slot-1", "/w/slice", "plan-run-slice-a", "base");
        Assert.Equal("[swarm] claimed slice-a in slot-1 (attempt 1)", SwarmRunOperation.ClaimProgressLine(withSlot, 1));

        var emptySlot = new PlanReport.ClaimEntry("slice-a", 1, "backend", "", "/w/slice", "plan-run-slice-a", "base");
        Assert.Equal("[swarm] claimed slice-a in slice (attempt 2)", SwarmRunOperation.ClaimProgressLine(emptySlot, 2));

        var nullSlot = new PlanReport.ClaimEntry("slice-a", 1, "backend", null!, "/w/slice/", "plan-run-slice-a", "base");
        Assert.Equal("[swarm] claimed slice-a in slice (attempt 1)", SwarmRunOperation.ClaimProgressLine(nullSlot, 1));

        var noLocation = new PlanReport.ClaimEntry("slice-a", 1, "backend", "", null!, "plan-run-slice-a", "base");
        Assert.Equal("[swarm] claimed slice-a (attempt 1)", SwarmRunOperation.ClaimProgressLine(noLocation, 1));
        Assert.DoesNotContain("  ", SwarmRunOperation.ClaimProgressLine(noLocation, 1), StringComparison.Ordinal);
    }

    [Fact]
    public void Prompt_includes_the_brief_the_owned_files_and_the_rework_diagnostics()
    {
        var claim = new PlanReport.ClaimEntry("slice-a", 1, "backend", "slot-1", "/w/slice", "plan-run-slice-a", "base") { OwnedFiles = ["Lib/A.cs"] };
        var first = SwarmPromptComposer.Compose("Make the parser faster.", Plan, claim, attempt: 1, [], []);
        Assert.Contains("Make the parser faster.", first, StringComparison.Ordinal);
        Assert.Contains("Lib/A.cs", first, StringComparison.Ordinal);
        Assert.Contains("plan-run-slice-a", first, StringComparison.Ordinal);
        Assert.DoesNotContain("Rework Round", first, StringComparison.Ordinal);

        var second = SwarmPromptComposer.Compose(
            "Make the parser faster.",
            Plan,
            claim,
            attempt: 2,
            ["Lib/A.cs(3,5): error CS0103: The name 'Missing' does not exist"],
            ["slice-b"]);
        Assert.Contains("## Rework Round 2", second, StringComparison.Ordinal);
        Assert.Contains("The name 'Missing' does not exist", second, StringComparison.Ordinal);
        Assert.Contains("slice-b", second, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_saturates_the_workers_and_lands_each_wave_to_unlock_the_next()
    {
        var plan = new FakePlan(
            Plan,
            workers: 4,
            ("a", 0, []),
            ("b", 0, []),
            ("c", 0, []),
            ("d", 0, []),
            ("e", 1, ["a", "b", "c", "d"]));
        var workers = new FakeWorkers();
        var args = Arguments(plan.Workers, land: true, json: true);

        var result = await SwarmRunOperation.RunAsync(
            FixtureRepo.CheckoutRoot, args, plan.RunAsync, workers.RunAsync, plan.VerifyAsync, plan.LandAsync, TestContext.Current.CancellationToken);

        Assert.True(result.Outcome == Outcome.Clean, result.Text);
        Assert.True(workers.PeakConcurrency >= 2, $"peak concurrency was {workers.PeakConcurrency}");
        Assert.Equal(5, plan.Slices.Count(slice => plan.StatusOf(slice.Id) == "landed"));
        var report = JsonNode.Parse(result.Text)!;
        Assert.Equal(5, (int?)report["verifiedSlices"]);
        Assert.Equal(5, (int?)report["landedSlices"]);
        Assert.True((int?)report["peakConcurrency"] >= 2);
        Assert.Empty(report["escalatedSlices"]!.AsArray());
    }

    [Fact]
    public async Task Run_reworks_a_blamed_slice_and_verifies_it_on_the_second_attempt()
    {
        var plan = new FakePlan(Plan, workers: 1, ("a", 0, []));
        plan.Verdicts["a"] = attempt => attempt > 1;
        var workers = new FakeWorkers();
        var args = Arguments(1, land: true, json: true);

        var result = await SwarmRunOperation.RunAsync(
            FixtureRepo.CheckoutRoot, args, plan.RunAsync, workers.RunAsync, plan.VerifyAsync, plan.LandAsync, TestContext.Current.CancellationToken);

        Assert.True(result.Outcome == Outcome.Clean, result.Text);
        Assert.Equal("landed", plan.StatusOf("a"));
        Assert.Equal(2, workers.Invocations.Count);
        Assert.Contains("## Rework Round 2", workers.Invocations[1].PromptText, StringComparison.Ordinal);
        Assert.Contains("error CS0103", workers.Invocations[1].PromptText, StringComparison.Ordinal);
        var report = JsonNode.Parse(result.Text)!;
        Assert.Equal(1, (int?)report["reworkedSlices"]);
        Assert.Equal(1, (int?)report["landedSlices"]);
    }

    [Fact]
    public async Task Run_escalates_a_slice_that_spends_its_rework_budget()
    {
        var plan = new FakePlan(Plan, workers: 1, ("a", 0, []));
        plan.Verdicts["a"] = _ => false;
        var workers = new FakeWorkers();
        var args = Arguments(1, land: false, json: true, maxRework: 1);

        var result = await SwarmRunOperation.RunAsync(
            FixtureRepo.CheckoutRoot, args, plan.RunAsync, workers.RunAsync, plan.VerifyAsync, plan.LandAsync, TestContext.Current.CancellationToken);

        Assert.Equal(Outcome.ProblemsFound, result.Outcome);
        var escalated = JsonNode.Parse(result.Text)!["escalatedSlices"]!.AsArray();
        Assert.Single(escalated);
        Assert.Equal("a", (string?)escalated[0]!["sliceId"]);
        Assert.Equal(2, (int?)escalated[0]!["attempts"]);
        Assert.Equal("rework budget exhausted", (string?)escalated[0]!["reason"]);
        Assert.Equal("Lib/a.cs(1,1): error CS0103", (string?)escalated[0]!["errors"]![0]);
    }

    [Fact]
    public async Task Run_falls_back_to_the_next_runner_on_a_quota_failure()
    {
        var plan = new FakePlan(Plan, workers: 1, ("a", 0, []));
        var workers = new FakeWorkers { QuotaOnFirstRunner = true };
        var args = Arguments(1, land: true, json: false) with { Runners = ["agentastic", "muse"] };

        var result = await SwarmRunOperation.RunAsync(
            FixtureRepo.CheckoutRoot, args, plan.RunAsync, workers.RunAsync, plan.VerifyAsync, plan.LandAsync, TestContext.Current.CancellationToken);

        Assert.Equal(Outcome.Clean, result.Outcome);
        Console.WriteLine(result.Text);
        Assert.Equal("landed", plan.StatusOf("a"));
        Assert.Equal(2, workers.Invocations.Count);
        Assert.Equal("agentastic", workers.Invocations[0].RunnerToken);
        Assert.Equal("muse", workers.Invocations[1].RunnerToken);
    }

    [Fact]
    public async Task Run_holds_same_project_slices_until_every_sibling_exits_then_verifies_them_together()
    {
        var timeline = new Timeline();
        var plan = new FakePlan(Plan, workers: 2, timeline, ("a", 0, []), ("b", 0, []))
            .WithProjects("a", "App.csproj")
            .WithProjects("b", "App.csproj");
        var workers = new FakeWorkers(timeline);
        workers.Delays["a"] = 10;
        workers.Delays["b"] = 80;
        var lines = new List<string>();
        var args = Arguments(2, land: true, json: true);

        var result = await SwarmRunOperation.RunAsync(
            FixtureRepo.CheckoutRoot, args, plan.RunAsync, workers.RunAsync, plan.VerifyAsync, plan.LandAsync, TestContext.Current.CancellationToken, lines.Add);

        Assert.True(result.Outcome == Outcome.Clean, result.Text);
        Assert.Equal("landed", plan.StatusOf("a"));
        Assert.Equal("landed", plan.StatusOf("b"));
        Assert.Single(plan.VerifyBatches);
        Assert.Equal(["a", "b"], plan.VerifyBatches[0].OrderBy(id => id, StringComparer.Ordinal).ToArray());
        Assert.Contains(lines, line => line.Contains("waiting a for 1 sibling", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Run_streams_different_project_slices_so_one_lands_while_the_other_still_runs()
    {
        var timeline = new Timeline();
        var plan = new FakePlan(Plan, workers: 2, timeline, ("a", 0, []), ("b", 0, []))
            .WithProjects("a", "A.csproj")
            .WithProjects("b", "B.csproj");
        var workers = new FakeWorkers(timeline);
        workers.Delays["a"] = 10;
        workers.Delays["b"] = 250;
        var args = Arguments(2, land: true, json: true);

        var result = await SwarmRunOperation.RunAsync(
            FixtureRepo.CheckoutRoot, args, plan.RunAsync, workers.RunAsync, plan.VerifyAsync, plan.LandAsync, TestContext.Current.CancellationToken);

        Assert.True(result.Outcome == Outcome.Clean, result.Text);
        Assert.Equal("landed", plan.StatusOf("a"));
        Assert.Equal("landed", plan.StatusOf("b"));
        Assert.Contains(plan.VerifyBatches, batch => batch.SequenceEqual(["a"]));
        var landA = timeline.IndexOf("land:a");
        var exitB = timeline.IndexOf("exit:b");
        Assert.True(landA >= 0 && exitB >= 0, string.Join(",", timeline.Snapshot()));
        Assert.True(landA < exitB, $"a landed at {landA} but b exited at {exitB}: {string.Join(",", timeline.Snapshot())}");
    }

    [Fact]
    public async Task Run_retries_only_the_slice_whose_verify_goes_unanswered_and_lets_siblings_finish()
    {
        var plan = new FakePlan(Plan, workers: 2, ("a", 0, []), ("b", 0, []))
            .WithProjects("a", "A.csproj")
            .WithProjects("b", "B.csproj");
        plan.UnansweredVerifyOnce.Add("a");
        var workers = new FakeWorkers();
        workers.Delays["a"] = 10;
        workers.Delays["b"] = 250;
        var args = Arguments(2, land: true, json: true, maxRework: 1);

        var result = await SwarmRunOperation.RunAsync(
            FixtureRepo.CheckoutRoot, args, plan.RunAsync, workers.RunAsync, plan.VerifyAsync, plan.LandAsync, TestContext.Current.CancellationToken);

        Assert.True(result.Outcome == Outcome.Clean, result.Text);
        Assert.Equal("landed", plan.StatusOf("a"));
        Assert.Equal("landed", plan.StatusOf("b"));
        Assert.Equal(2, workers.Invocations.Count(invocation => invocation.SliceId == "a"));
        Assert.Equal(1, workers.Invocations.Count(invocation => invocation.SliceId == "b"));
        var report = JsonNode.Parse(result.Text)!;
        Assert.Equal(1, (int?)report["reworkedSlices"]);
        Assert.Empty(report["escalatedSlices"]!.AsArray());
    }

    [Fact]
    public async Task Run_resumes_by_landing_verified_slices_and_releasing_stale_claims_before_new_work()
    {
        var timeline = new Timeline();
        var plan = new FakePlan(Plan, workers: 1, timeline, ("old", 0, []), ("stale", 0, []), ("fresh", 0, []))
            .WithProjects("old", "Old.csproj")
            .WithProjects("stale", "Stale.csproj")
            .WithProjects("fresh", "Fresh.csproj");
        plan.Seed("old", "verified");
        plan.Seed("stale", "claimed");
        var workers = new FakeWorkers(timeline);
        var args = Arguments(1, land: true, json: true);

        var result = await SwarmRunOperation.RunAsync(
            FixtureRepo.CheckoutRoot, args, plan.RunAsync, workers.RunAsync, plan.VerifyAsync, plan.LandAsync, TestContext.Current.CancellationToken);

        Assert.True(result.Outcome == Outcome.Clean, result.Text);
        Assert.Equal("landed", plan.StatusOf("old"));
        Assert.Equal("landed", plan.StatusOf("stale"));
        Assert.Equal("landed", plan.StatusOf("fresh"));
        Assert.Contains(plan.ReleaseCalls, call => call.SliceId == "stale" && call.Reason.Contains("resume", StringComparison.Ordinal));
        Assert.DoesNotContain(workers.Invocations, invocation => invocation.SliceId == "old");
        Assert.Contains(workers.Invocations, invocation => invocation.SliceId == "stale");
        var landOld = timeline.IndexOf("land:old");
        var claimStale = timeline.IndexOf("claim:stale");
        Assert.True(landOld >= 0 && claimStale >= 0, string.Join(",", timeline.Snapshot()));
        Assert.True(landOld < claimStale, $"old landed at {landOld} but stale claimed at {claimStale}");
    }

    [Fact]
    public async Task Run_reports_progress_lines_through_the_callback()
    {
        var plan = new FakePlan(Plan, workers: 1, ("a", 0, []));
        var workers = new FakeWorkers();
        var lines = new List<string>();
        var args = Arguments(1, land: true, json: false);

        var result = await SwarmRunOperation.RunAsync(
            FixtureRepo.CheckoutRoot, args, plan.RunAsync, workers.RunAsync, plan.VerifyAsync, plan.LandAsync, TestContext.Current.CancellationToken, lines.Add);

        Assert.True(result.Outcome == Outcome.Clean, result.Text);
        Assert.Contains(lines, line => line.StartsWith("[swarm] claimed a in ", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.StartsWith("[swarm] exited a in ", StringComparison.Ordinal));
        Assert.Contains("[swarm] verified a", lines);
        Assert.Contains("[swarm] landed a", lines);
    }

    private static SwarmRunArguments Arguments(int workers, bool land, bool json, int maxRework = 2) =>
        new(Plan, ["agentastic"], workers, null, maxRework, null, 300, 1200, land, Apply: false, NoTests: false, json);

    private sealed record FakeSlice(string Id, int Wave, string[] Dependencies);

    /// <summary>A thread-safe event log shared by the plan and the workers, so a test can order landings against exits.</summary>
    private sealed class Timeline
    {
        private readonly object _gate = new();
        private readonly List<string> _events = [];

        public void Record(string value)
        {
            lock (_gate)
                _events.Add(value);
        }

        public int IndexOf(string value)
        {
            lock (_gate)
                return _events.IndexOf(value);
        }

        public string[] Snapshot()
        {
            lock (_gate)
                return [.. _events];
        }
    }

    /// <summary>A compiled plan in memory: claims ready slices in the ledger's order, verifies a batch and lands them.</summary>
    private sealed class FakePlan
    {
        private readonly object _gate = new();
        private readonly string _planId;
        private readonly Timeline _timeline;
        private readonly Dictionary<string, string> _status = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string[]> _projects = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _attempts = new(StringComparer.Ordinal);

        public FakePlan(string planId, int workers, params (string Id, int Wave, string[] Dependencies)[] slices)
            : this(planId, workers, new Timeline(), slices)
        {
        }

        public FakePlan(string planId, int workers, Timeline timeline, params (string Id, int Wave, string[] Dependencies)[] slices)
        {
            _planId = planId;
            _timeline = timeline;
            Workers = workers;
            foreach (var (id, wave, dependencies) in slices)
            {
                Slices.Add(new FakeSlice(id, wave, dependencies));
                _status[id] = "pending";
            }
        }

        public int Workers { get; }

        public List<FakeSlice> Slices { get; } = [];

        public Dictionary<string, Func<int, bool>> Verdicts { get; } = new(StringComparer.Ordinal);

        public HashSet<string> UnansweredVerifyOnce { get; } = new(StringComparer.Ordinal);

        public List<string[]> VerifyBatches { get; } = [];

        public List<(string SliceId, string Reason)> ReleaseCalls { get; } = [];

        public FakePlan WithProjects(string sliceId, params string[] projects)
        {
            _projects[sliceId] = projects;
            return this;
        }

        public void Seed(string sliceId, string status)
        {
            lock (_gate)
                _status[sliceId] = status;
        }

        public string StatusOf(string id)
        {
            lock (_gate)
                return _status[id];
        }

        public Task<OperationResult> RunAsync(RepoRoot root, PlanArguments args, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                return Task.FromResult(args.Command switch
                {
                    "status" => new OperationResult(Outcome.Clean, JsonSerializer.Serialize(Report(), ProtocolJson.Default.PlanReport)),
                    "next" => Claim(),
                    "release" => Release(args.SliceId!, args.Reason ?? ""),
                    _ => throw new InvalidOperationException($"unexpected plan command {args.Command}"),
                });
            }
        }

        public Task<OperationResult> VerifyAsync(RepoRoot root, SwarmRunArguments args, IReadOnlyList<string> sliceIds, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                var batch = sliceIds.ToArray();
                VerifyBatches.Add(batch);
                var unanswered = batch.Where(UnansweredVerifyOnce.Contains).ToArray();
                if (unanswered.Length > 0)
                {
                    foreach (var id in unanswered)
                        UnansweredVerifyOnce.Remove(id);
                    return Task.FromResult(new OperationResult(Outcome.Unanswered, "the verify engine did not answer"));
                }

                foreach (var id in batch)
                {
                    if (_status[id] != "claimed")
                        continue;
                    var pass = !Verdicts.TryGetValue(id, out var verdict) || verdict(AttemptsOf(id));
                    _status[id] = pass ? "verified" : "rework";
                }
            }

            return Task.FromResult(new OperationResult(Outcome.Clean, "verified"));
        }

        public Task<OperationResult> LandAsync(RepoRoot root, SwarmRunArguments args, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                foreach (var slice in Slices.Where(slice => _status[slice.Id] == "verified"))
                {
                    _status[slice.Id] = "landed";
                    _timeline.Record("land:" + slice.Id);
                }
            }

            return Task.FromResult(new OperationResult(Outcome.Clean, "landed"));
        }

        private int AttemptsOf(string id) => _attempts.GetValueOrDefault(id);

        private PlanReport Report()
        {
            var slices = Slices
                .Select(slice => new PlanReport.SliceEntry(slice.Id, "key-" + slice.Id, slice.Wave, "backend", 1, _status[slice.Id])
                {
                    Dependencies = slice.Dependencies,
                    OwnedFiles = [$"Lib/{slice.Id}.cs"],
                    Projects = _projects.GetValueOrDefault(slice.Id) ?? [],
                    ReworkErrors = _status[slice.Id] == "rework" ? [$"Lib/{slice.Id}.cs(1,1): error CS0103"] : [],
                })
                .ToArray();
            return new PlanReport("status", _planId, Workers: Workers, Slices: slices);
        }

        private OperationResult Claim()
        {
            var candidate = Slices
                .Where(slice => _status[slice.Id] is "pending" or "rework")
                .Where(slice => slice.Dependencies.All(dependency => _status[dependency] == "landed"))
                .OrderByDescending(slice => _status[slice.Id] == "rework")
                .ThenBy(slice => slice.Wave)
                .ThenBy(slice => slice.Id, StringComparer.Ordinal)
                .FirstOrDefault();
            if (candidate is null)
                return new OperationResult(Outcome.Clean, "{\"sliceId\":null,\"worktreePath\":null,\"sessionName\":null,\"ownedFiles\":[],\"brief\":null}");
            _status[candidate.Id] = "claimed";
            _attempts[candidate.Id] = AttemptsOf(candidate.Id) + 1;
            _timeline.Record("claim:" + candidate.Id);
            var entry = new PlanReport.ClaimEntry(
                candidate.Id,
                candidate.Wave,
                "backend",
                $"slot-{candidate.Id}",
                Path.Combine(Path.GetTempPath(), "fuse-swarm-run-tests", _planId, candidate.Id),
                $"{_planId}-{candidate.Id}",
                "base-oid")
            {
                OwnedFiles = [$"Lib/{candidate.Id}.cs"],
            };
            return new OperationResult(Outcome.Clean, JsonSerializer.Serialize(entry, ProtocolJson.Default.ClaimEntry));
        }

        private OperationResult Release(string sliceId, string reason)
        {
            ReleaseCalls.Add((sliceId, reason));
            if (_status[sliceId] == "claimed")
                _status[sliceId] = "pending";
            return new OperationResult(Outcome.Clean, "released");
        }
    }

    /// <summary>A worker stand-in that runs concurrently and records every attempt, its runner and its peak concurrency.</summary>
    private sealed class FakeWorkers
    {
        private const int DefaultDelayMs = 40;

        private readonly object _gate = new();
        private readonly Timeline _timeline;
        private int _current;
        private int _peak;

        public FakeWorkers(Timeline? timeline = null)
        {
            _timeline = timeline ?? new Timeline();
        }

        public List<SwarmWorkerInvocation> Invocations { get; } = [];

        public Dictionary<string, int> Delays { get; } = new(StringComparer.Ordinal);

        public int PeakConcurrency => Volatile.Read(ref _peak);

        public bool QuotaOnFirstRunner { get; init; }

        public async Task<SwarmWorkerOutcome> RunAsync(SwarmWorkerInvocation invocation, CancellationToken cancellationToken)
        {
            lock (_gate)
                Invocations.Add(invocation);
            var current = Interlocked.Increment(ref _current);
            lock (_gate)
                _peak = Math.Max(_peak, current);
            try
            {
                var delay = Delays.GetValueOrDefault(invocation.SliceId, DefaultDelayMs);
                await Task.Delay(delay, cancellationToken);
                _timeline.Record("exit:" + invocation.SliceId);
                var quota = QuotaOnFirstRunner && invocation.RunnerToken == "agentastic";
                return new SwarmWorkerOutcome(quota ? 1 : 0, false, false, quota, invocation.LogPath, invocation.DonePath, delay);
            }
            finally
            {
                Interlocked.Decrement(ref _current);
            }
        }
    }
}
