using System.Text.Json;
using Fuse.Client;
using Fuse.Dotnet.Processes;
using Fuse.Failures;
using Fuse.Operations;
using Fuse.Operations.Plan;
using Fuse.Operations.Swarm;
using Fuse.Operations.Worktrees;
using Fuse.Paths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
using Fuse.Protocol.Swarm;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Planning;

/// <summary>
///     The managed worktree pool and the <c>fuse plan</c> / <c>fuse worktree</c> client commands: lazy slot creation,
///     first-claim restore and offline frontend install, reset-and-clean reuse that preserves ignored output,
///     overlay-first removal, argument refusals, rendering, and the three-step claim transaction of
///     <c>fuse plan next</c> against a fake engine transport and a fake process runner, plus one real-git slot
///     lifecycle.
/// </summary>
public class WorktreePoolAndPlanCliTests
{
    private const string Oid = "0123456789abcdef0123456789abcdef01234567";

    private static RepoRoot Root => FixtureRepo.CheckoutRoot;

    [Theory]
    [InlineData("p1")]
    [InlineData("plan-2026")]
    [InlineData("a.b_c-d")]
    [InlineData("A")]
    public void Plan_ids_the_pool_accepts(string planId)
    {
        Assert.True(WorktreePool.IsValidPlanId(planId));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("-lead")]
    [InlineData(".lead")]
    [InlineData("a/b")]
    [InlineData("a..b")]
    [InlineData("trail.")]
    [InlineData("has space")]
    [InlineData("semi;colon")]
    public void Plan_ids_the_pool_refuses(string? planId)
    {
        Assert.False(WorktreePool.IsValidPlanId(planId));
    }

    [Fact]
    public void A_plan_id_over_the_limit_is_refused()
    {
        Assert.False(WorktreePool.IsValidPlanId(new string('a', WorktreePool.MaxPlanIdLength + 1)));
        Assert.True(WorktreePool.IsValidPlanId(new string('a', WorktreePool.MaxPlanIdLength)));
    }

    [Theory]
    [InlineData("slot-1", 1)]
    [InlineData("slot-256", 256)]
    public void Slot_names_round_trip(string slotName, int number)
    {
        Assert.True(WorktreePool.TrySlotNumber(slotName, out var parsed));
        Assert.Equal(number, parsed);
        Assert.Equal(slotName, WorktreePool.SlotNameFor(number));
    }

    [Theory]
    [InlineData("slot-0")]
    [InlineData("slot-257")]
    [InlineData("slot-01")]
    [InlineData("slot-")]
    [InlineData("Slot-1")]
    [InlineData("integration")]
    [InlineData("../slot-1")]
    [InlineData(null)]
    public void Slot_names_the_pool_refuses(string? slotName)
    {
        Assert.False(WorktreePool.TrySlotNumber(slotName, out _));
    }

    [Fact]
    public void SlotNameFor_refuses_out_of_range_numbers()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => WorktreePool.SlotNameFor(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => WorktreePool.SlotNameFor(257));
    }

    [Fact]
    public void Pool_layout_lives_in_shared_state_never_in_the_working_tree()
    {
        using var temp = new TempFolder();
        var pool = new WorktreePool(Root, new FakeRunner(_ => new ProcessResult(0, "")), temp.Root);
        var slot = pool.SlotPath("plan-1", "slot-2");
        var integration = pool.IntegrationPath("plan-1");
        var canonicalRoot = RepoRoot.Canonicalize(temp.Root);
        Assert.Equal(Path.Combine(canonicalRoot, "pool", "plan-1", "slot-2"), slot);
        Assert.Equal(Path.Combine(canonicalRoot, "pool", "plan-1", "integration"), integration);
        Assert.False(slot.StartsWith(Root.Path, StringComparison.Ordinal));
        Assert.False(integration.StartsWith(Root.Path, StringComparison.Ordinal));
        Assert.Throws<ArgumentException>(() => pool.PoolRoot("../escape"));
        Assert.Throws<ArgumentException>(() => pool.SlotPath("plan-1", "slot-0"));
    }

    [Fact]
    public void Restore_keys_ignore_output_and_package_folders()
    {
        using var temp = new TempFolder();
        Write(temp.Root, "Lib/Lib.csproj", "<Project />");
        Write(temp.Root, "web/package.json", "{}");
        var before = WorktreePool.RestoreKeysOf(temp.Root);
        Write(temp.Root, "Lib/obj/project.assets.json", "{}");
        Write(temp.Root, "Lib/bin/app.dll", "x");
        Write(temp.Root, "web/node_modules/pkg/index.js", "x");
        Assert.Equal(before, WorktreePool.RestoreKeysOf(temp.Root));

        Write(temp.Root, "Lib/Lib.csproj", "<Project><!-- changed --></Project>");
        var afterDotnet = WorktreePool.RestoreKeysOf(temp.Root);
        Assert.NotEqual(before.DotnetKey, afterDotnet.DotnetKey);
        Assert.Equal(before.FrontendKey, afterDotnet.FrontendKey);

        Write(temp.Root, "web/package.json", "{\"changed\":true}");
        var afterFrontend = WorktreePool.RestoreKeysOf(temp.Root);
        Assert.NotEqual(before.FrontendKey, afterFrontend.FrontendKey);
        Assert.Equal(afterDotnet.DotnetKey, afterFrontend.DotnetKey);
    }

    [Theory]
    [InlineData("-abc")]
    [InlineData("xyz")]
    [InlineData("0123")]
    [InlineData("")]
    public async Task EnsureSlot_refuses_a_non_commit_without_running_git(string oid)
    {
        using var temp = new TempFolder();
        var runner = new FakeRunner(_ => new ProcessResult(0, ""));
        var pool = new WorktreePool(Root, runner, temp.Root);
        var provision = await pool.EnsureSlotAsync("plan-1", "slot-1", oid, TestContext.Current.CancellationToken);
        Assert.Null(provision.Slot);
        Assert.Contains("not a commit id", provision.Error);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task EnsureSlot_refuses_bad_names_without_running_git()
    {
        using var temp = new TempFolder();
        var runner = new FakeRunner(_ => new ProcessResult(0, ""));
        var pool = new WorktreePool(Root, runner, temp.Root);
        var badPlan = await pool.EnsureSlotAsync("../x", "slot-1", Oid, TestContext.Current.CancellationToken);
        var badSlot = await pool.EnsureSlotAsync("plan-1", "slot-0", Oid, TestContext.Current.CancellationToken);
        Assert.Contains("plan id", badPlan.Error);
        Assert.Contains("slot name", badSlot.Error);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task First_claim_creates_the_slot_and_restores_it_once()
    {
        using var temp = new TempFolder();
        var git = new FakeGit();
        git.FilesOnAdd["Lib/Lib.csproj"] = "<Project />";
        git.FilesOnAdd["web/package.json"] = "{}";
        git.FilesOnAdd["web/pnpm-lock.yaml"] = "lock";
        var runner = new FakeRunner(call => git.Handle(call.File, call.Args));
        var pool = new WorktreePool(Root, runner, temp.Root);
        var slotPath = pool.SlotPath("plan-1", "slot-1");

        var provision = await pool.EnsureSlotAsync("plan-1", "slot-1", Oid, TestContext.Current.CancellationToken);

        Assert.Null(provision.Error);
        Assert.True(provision.Created);
        Assert.True(provision.Restored);
        Assert.Equal(slotPath, provision.Slot!.Path);
        Assert.True(runner.Called("git", "worktree", "add", "--detach", slotPath, Oid));
        var dotnet = Assert.Single(runner.Calls, call => call.File == "dotnet");
        Assert.Equal("restore", dotnet.Args[0]);
        Assert.Contains(Path.Combine(slotPath, "Lib", "Lib.csproj"), dotnet.Args);
        Assert.DoesNotContain("--locked-mode", dotnet.Args);
        var pnpm = Assert.Single(runner.Calls, call => call.File == "pnpm");
        Assert.Equal(["install", "--frozen-lockfile", "--prefer-offline"], pnpm.Args);
        Assert.Equal(Path.Combine(slotPath, "web"), pnpm.Directory);
        Assert.True(File.Exists(Path.Combine(temp.Root, "pool", "plan-1", "slot-1.restore.json")));
    }

    [Fact]
    public async Task First_claim_uses_locked_restore_when_a_lockfile_is_present()
    {
        using var temp = new TempFolder();
        var git = new FakeGit();
        git.FilesOnAdd["Lib/Lib.csproj"] = "<Project />";
        git.FilesOnAdd["Lib/packages.lock.json"] = "{}";
        var runner = new FakeRunner(call => git.Handle(call.File, call.Args));
        var pool = new WorktreePool(Root, runner, temp.Root);

        var provision = await pool.EnsureSlotAsync("plan-1", "slot-1", Oid, TestContext.Current.CancellationToken);

        Assert.Null(provision.Error);
        var dotnet = Assert.Single(runner.Calls, call => call.File == "dotnet");
        Assert.Contains("--locked-mode", dotnet.Args);
    }

    [Theory]
    [InlineData("pnpm-lock.yaml", "pnpm", "install --frozen-lockfile --prefer-offline")]
    [InlineData("package-lock.json", "npm", "ci")]
    [InlineData("yarn.lock", "yarn", "install --frozen-lockfile")]
    [InlineData("bun.lockb", "bun", "install --frozen-lockfile")]
    public async Task First_claim_installs_the_frontend_with_the_named_manager(string lockfile, string manager, string arguments)
    {
        using var temp = new TempFolder();
        var git = new FakeGit();
        git.FilesOnAdd["package.json"] = "{}";
        git.FilesOnAdd[lockfile] = "lock";
        var runner = new FakeRunner(call => git.Handle(call.File, call.Args));
        var pool = new WorktreePool(Root, runner, temp.Root);

        var provision = await pool.EnsureSlotAsync("plan-1", "slot-1", Oid, TestContext.Current.CancellationToken);

        Assert.Null(provision.Error);
        var install = Assert.Single(runner.Calls, call => call.File == manager);
        Assert.Equal(arguments.Split(' '), install.Args);
    }

    [Fact]
    public async Task Reuse_resets_and_cleans_without_x_and_keeps_the_restore_when_keys_are_unchanged()
    {
        using var temp = new TempFolder();
        var git = new FakeGit();
        git.FilesOnAdd["Lib/Lib.csproj"] = "<Project />";
        var order = new List<string>();
        var runner = new FakeRunner(call => git.Handle(call.File, call.Args)) { Order = order };
        var pool = new WorktreePool(Root, runner, temp.Root,
            (path, _) => { order.Add($"release {path}"); return Task.CompletedTask; });
        var slotPath = pool.SlotPath("plan-1", "slot-1");
        await pool.EnsureSlotAsync("plan-1", "slot-1", Oid, TestContext.Current.CancellationToken);
        Write(slotPath, "Lib/obj/project.assets.json", "{}");
        order.Clear();
        var mark = runner.Calls.Count;

        var provision = await pool.EnsureSlotAsync("plan-1", "slot-1", Oid, TestContext.Current.CancellationToken);

        Assert.Null(provision.Error);
        Assert.False(provision.Created);
        Assert.False(provision.Restored);
        var batch = runner.Calls.Skip(mark).ToList();
        Assert.Contains(batch, call => call.Args.SequenceEqual(["-C", slotPath, "reset", "--hard", Oid]));
        var clean = Assert.Single(batch, call => call.Args.Contains("clean"));
        Assert.Equal(["-C", slotPath, "clean", "-fd"], clean.Args);
        Assert.DoesNotContain(batch, call => call.File == "dotnet");
        var releaseAt = order.IndexOf($"release {slotPath}");
        var resetAt = order.IndexOf($"run git -C {slotPath} reset --hard {Oid}");
        Assert.True(releaseAt >= 0 && resetAt > releaseAt, $"overlay release must precede the reset: {string.Join(" | ", order)}");
    }

    [Fact]
    public async Task Reuse_restores_again_when_a_blueprint_input_changes()
    {
        using var temp = new TempFolder();
        var git = new FakeGit();
        git.FilesOnAdd["Lib/Lib.csproj"] = "<Project />";
        git.FilesOnAdd["package.json"] = "{}";
        git.FilesOnAdd["yarn.lock"] = "lock";
        var runner = new FakeRunner(call => git.Handle(call.File, call.Args));
        var pool = new WorktreePool(Root, runner, temp.Root);
        var slotPath = pool.SlotPath("plan-1", "slot-1");
        await pool.EnsureSlotAsync("plan-1", "slot-1", Oid, TestContext.Current.CancellationToken);
        Write(slotPath, "Lib/Lib.csproj", "<Project><!-- changed --></Project>");
        var mark = runner.Calls.Count;

        var provision = await pool.EnsureSlotAsync("plan-1", "slot-1", Oid, TestContext.Current.CancellationToken);

        Assert.Null(provision.Error);
        Assert.True(provision.Restored);
        var batch = runner.Calls.Skip(mark).ToList();
        Assert.Contains(batch, call => call.File == "dotnet");
        Assert.DoesNotContain(batch, call => call.File == "yarn");
    }

    [Fact]
    public async Task An_orphan_slot_directory_is_deleted_and_recreated()
    {
        using var temp = new TempFolder();
        var git = new FakeGit();
        git.FilesOnAdd["created.txt"] = "new";
        var order = new List<string>();
        var runner = new FakeRunner(call => git.Handle(call.File, call.Args)) { Order = order };
        var pool = new WorktreePool(Root, runner, temp.Root,
            (path, _) => { order.Add($"release {path}"); return Task.CompletedTask; });
        var slotPath = pool.SlotPath("plan-1", "slot-1");
        Write(slotPath, "stray.txt", "old");

        var provision = await pool.EnsureSlotAsync("plan-1", "slot-1", Oid, TestContext.Current.CancellationToken);

        Assert.Null(provision.Error);
        Assert.True(provision.Created);
        Assert.False(File.Exists(Path.Combine(slotPath, "stray.txt")));
        Assert.True(File.Exists(Path.Combine(slotPath, "created.txt")));
        var releaseAt = order.IndexOf($"release {slotPath}");
        var addAt = order.IndexOf($"run git worktree add --detach {slotPath} {Oid}");
        Assert.True(releaseAt >= 0 && addAt > releaseAt, $"overlay release must precede the recreate: {string.Join(" | ", order)}");
    }

    [Fact]
    public async Task A_failed_creation_reports_and_restores_nothing()
    {
        using var temp = new TempFolder();
        var git = new FakeGit { FailAdd = true };
        var runner = new FakeRunner(call => git.Handle(call.File, call.Args));
        var pool = new WorktreePool(Root, runner, temp.Root);

        var provision = await pool.EnsureSlotAsync("plan-1", "slot-1", Oid, TestContext.Current.CancellationToken);

        Assert.Null(provision.Slot);
        Assert.Contains("was not created", provision.Error);
        Assert.DoesNotContain(runner.Calls, call => call.File == "dotnet");
        Assert.False(File.Exists(Path.Combine(temp.Root, "pool", "plan-1", "slot-1.restore.json")));
    }

    [Fact]
    public async Task ListSlots_reconciles_directories_against_git_registrations()
    {
        using var temp = new TempFolder();
        var git = new FakeGit();
        var runner = new FakeRunner(call => git.Handle(call.File, call.Args));
        var pool = new WorktreePool(Root, runner, temp.Root);
        var slot1 = pool.SlotPath("plan-1", "slot-1");
        var slot2 = pool.SlotPath("plan-1", "slot-2");
        var slot3 = pool.SlotPath("plan-1", "slot-3");
        Write(slot1, "a.txt", "a");
        Write(slot2, "b.txt", "b");
        git.Registered.Add(slot1);
        git.Registered.Add(slot3);

        var (slots, error) = await pool.ListSlotsAsync("plan-1", TestContext.Current.CancellationToken);

        Assert.Null(error);
        Assert.Equal(["slot-1", "slot-2", "slot-3"], slots.Select(slot => slot.SlotName).ToArray());
        Assert.True(slots[0].Registered && slots[0].Exists);
        Assert.True(slots[1].IsOrphan);
        Assert.True(slots[2].IsStaleRegistration);
    }

    [Fact]
    public async Task Teardown_releases_each_overlay_before_its_remove()
    {
        using var temp = new TempFolder();
        var git = new FakeGit();
        var order = new List<string>();
        var runner = new FakeRunner(call => git.Handle(call.File, call.Args)) { Order = order };
        var pool = new WorktreePool(Root, runner, temp.Root,
            (path, _) => { order.Add($"release {path}"); return Task.CompletedTask; });
        var slotPath = pool.SlotPath("plan-1", "slot-1");
        var integrationPath = pool.IntegrationPath("plan-1");
        Write(slotPath, "a.txt", "a");
        Write(integrationPath, "b.txt", "b");
        git.Registered.Add(slotPath);
        git.Registered.Add(integrationPath);

        var error = await pool.TeardownPlanAsync("plan-1", TestContext.Current.CancellationToken);

        Assert.Null(error);
        Assert.False(Directory.Exists(pool.PoolRoot("plan-1")));
        foreach (var path in new[] { slotPath, integrationPath })
        {
            var releaseAt = order.IndexOf($"release {path}");
            var removeAt = order.IndexOf($"run git worktree remove --force {path}");
            Assert.True(releaseAt >= 0 && removeAt > releaseAt, $"overlay release must precede the remove of {path}: {string.Join(" | ", order)}");
        }
    }

    [Fact]
    public async Task Real_git_slot_lifecycle_preserves_ignored_output_on_reuse()
    {
        using var temp = new TempFolder();
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["tracked.txt"] = "one\n", [".gitignore"] = "bin/\nobj/\nnode_modules/\n" });
        var oid = FixtureRepo.Run(repo.Path, "git", "rev-parse", "HEAD").Trim();
        var pool = new WorktreePool(repo.Root, ProcessRunner.Default, temp.Root);
        var slotPath = pool.SlotPath("plan-1", "slot-1");
        try
        {
            var first = await pool.EnsureSlotAsync("plan-1", "slot-1", oid, TestContext.Current.CancellationToken);
            Assert.Null(first.Error);
            Assert.True(first.Created);
            Assert.Equal("one", File.ReadAllText(Path.Combine(slotPath, "tracked.txt")).Trim());
            Assert.True(File.Exists(Path.Combine(temp.Root, "pool", "plan-1", "slot-1.restore.json")));

            Write(slotPath, "obj/project.assets.json", "{}");
            Write(slotPath, "bin/app.txt", "bin");
            Write(slotPath, "node_modules/pkg/index.js", "js");
            File.WriteAllText(Path.Combine(slotPath, "tracked.txt"), "two");
            File.WriteAllText(Path.Combine(slotPath, "stray.txt"), "stray");

            var second = await pool.EnsureSlotAsync("plan-1", "slot-1", oid, TestContext.Current.CancellationToken);
            Assert.Null(second.Error);
            Assert.False(second.Created);
            Assert.Equal("one", File.ReadAllText(Path.Combine(slotPath, "tracked.txt")).Trim());
            Assert.False(File.Exists(Path.Combine(slotPath, "stray.txt")));
            Assert.True(File.Exists(Path.Combine(slotPath, "obj", "project.assets.json")));
            Assert.True(File.Exists(Path.Combine(slotPath, "bin", "app.txt")));
            Assert.True(File.Exists(Path.Combine(slotPath, "node_modules", "pkg", "index.js")));

            var teardown = await pool.TeardownPlanAsync("plan-1", TestContext.Current.CancellationToken);
            Assert.Null(teardown);
            Assert.False(Directory.Exists(slotPath));
            Assert.False(Directory.Exists(pool.PoolRoot("plan-1")));
        }
        finally
        {
            await pool.TeardownPlanAsync("plan-1", CancellationToken.None);
        }
    }

    [Fact]
    public void Compile_parses_defaults_positionals_and_options()
    {
        var bare = ((ParseResult<PlanArguments>.Parsed)PlanArguments.Parse(["compile"])).Value;
        Assert.Equal(PlanArguments.DefaultWorkers, bare.Workers);
        Assert.Null(bare.PlanId);
        Assert.Empty(bare.Scopes);

        var full = ((ParseResult<PlanArguments>.Parsed)PlanArguments.Parse(
            ["compile", "plan-1", "Lib", "--workers", "3", "--scope", "App", "--json"])).Value;
        Assert.Equal("plan-1", full.PlanId);
        Assert.Equal(3, full.Workers);
        Assert.Equal("Lib,App", string.Join(",", full.Scopes));
        Assert.True(full.Json);

        var named = ((ParseResult<PlanArguments>.Parsed)PlanArguments.Parse(
            ["compile", "--plan=plan-2", "--workers=2", "Lib"])).Value;
        Assert.Equal("plan-2", named.PlanId);
        Assert.Equal(2, named.Workers);
        Assert.Equal("Lib", string.Join(",", named.Scopes));
    }

    [Fact]
    public void Release_parses_both_forms_and_the_reason()
    {
        var positional = ((ParseResult<PlanArguments>.Parsed)PlanArguments.Parse(["release", "plan-1", "w0-s1"])).Value;
        Assert.Equal("plan-1", positional.PlanId);
        Assert.Equal("w0-s1", positional.SliceId);

        var named = ((ParseResult<PlanArguments>.Parsed)PlanArguments.Parse(
            ["release", "--plan", "plan-1", "w0-s1", "--reason", "worker stopped"])).Value;
        Assert.Equal("w0-s1", named.SliceId);
        Assert.Equal("worker stopped", named.Reason);
    }

    [Fact]
    public void Status_and_next_parse_their_options()
    {
        var status = ((ParseResult<PlanArguments>.Parsed)PlanArguments.Parse(["status", "plan-1", "--rework", "w1-s2"])).Value;
        Assert.Equal("w1-s2", status.ReworkSliceId);

        var next = ((ParseResult<PlanArguments>.Parsed)PlanArguments.Parse(["next", "plan-1"])).Value;
        Assert.Equal(BriefArguments.DefaultBudgetBytes, next.BudgetBytes);

        var afterSeparator = ((ParseResult<PlanArguments>.Parsed)PlanArguments.Parse(["next", "--", "plan-1"])).Value;
        Assert.Equal("plan-1", afterSeparator.PlanId);
    }

    [Theory]
    [InlineData("bogus", "not a fuse plan subcommand")]
    [InlineData("validate", "takes a plan id")]
    [InlineData("validate plan-1 extra", "exactly one plan id")]
    [InlineData("next plan-1 --workers 2", "--workers is a fuse plan compile option")]
    [InlineData("status plan-1 --budget 3000", "--budget is a fuse plan next option")]
    [InlineData("compile --workers 0", "--workers takes a count")]
    [InlineData("compile --workers 257", "--workers takes a count")]
    [InlineData("compile --workers many", "--workers takes a count")]
    [InlineData("next plan-1 --budget 10", "outside the range")]
    [InlineData("next plan-1 --budget 999999", "outside the range")]
    [InlineData("validate ../escape", "plan id")]
    [InlineData("validate plan-1 --unknown", "is not a fuse plan option")]
    [InlineData("release plan-1", "takes a plan id and a slice id")]
    [InlineData("teardown plan-1 --rework w0-s1", "--rework is a fuse plan status option")]
    public void Plan_argument_refusals_name_the_problem(string joinedArgs, string expected)
    {
        var refused = Assert.IsType<ParseResult<PlanArguments>.Refused>(PlanArguments.Parse(joinedArgs.Split(' ')));
        Assert.Contains(expected, refused.Message);
    }

    [Fact]
    public void A_missing_subcommand_is_refused()
    {
        var refused = Assert.IsType<ParseResult<PlanArguments>.Refused>(PlanArguments.Parse([]));
        Assert.Contains("takes a subcommand", refused.Message);
        Assert.Contains(PlanArguments.Usage, refused.Message);
    }

    [Fact]
    public void Render_compiled_names_waves_cut_edges_and_unowned_files()
    {
        var report = new PlanReport("compiled", "plan-1", BaseHeadOid: Oid, IntegrationOid: Oid, Workers: 2,
            Slices: [Slice("w0-s1", "ready", owned: ["Lib/A.cs"]), Slice("w1-s1", "pending", wave: 1, owned: ["Lib/B.cs"])],
            CutEdges: [new PlanReport.CutEdgeEntry("Lib/A.cs", "Lib/B.cs", "weakest_weight")],
            UnownedFiles: ["README.md"]);
        var result = PlanRenderer.Render(report, json: false);
        Assert.Equal(Outcome.Clean, result.Outcome);
        Assert.Contains("plan plan-1 compiled: 2 slice(s) in 2 wave(s), 2 worker(s)", result.Text);
        Assert.Contains("wave 1:", result.Text);
        Assert.Contains("Lib/A.cs -> Lib/B.cs (weakest_weight)", result.Text);
        Assert.Contains("unowned files:", result.Text);
        Assert.Contains("README.md", result.Text);

        var json = PlanRenderer.Render(report, json: true);
        using var document = JsonDocument.Parse(json.Text);
        Assert.Equal("compiled", document.RootElement.GetProperty("kind").GetString());
        Assert.Equal("plan-1", document.RootElement.GetProperty("planId").GetString());
        Assert.Equal(2, document.RootElement.GetProperty("slices").GetArrayLength());
    }

    [Fact]
    public void Render_failed_validation_is_problems_found()
    {
        var report = new PlanReport("validated", "plan-1", Valid: false, ValidationErrors: ["Lib/A.cs overlaps Lib/B.cs"]);
        var result = PlanRenderer.Render(report, json: false);
        Assert.Equal(Outcome.ProblemsFound, result.Outcome);
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("plan plan-1 is not valid", result.Text);
        Assert.Contains("validation errors:", result.Text);
        Assert.Contains("Lib/A.cs overlaps Lib/B.cs", result.Text);
    }

    [Fact]
    public void Render_status_shows_the_slot_lease_and_rework_detail()
    {
        var report = new PlanReport("status", "plan-1", Slices:
        [
            Slice("w0-s1", "claimed", owned: ["Lib/A.cs"], slot: "slot-1", worktree: "/pool/slot-1", session: "worker-1", pid: 4242),
            Slice("w0-s2", "rework", reworkErrors: ["CS1061: no Add"], partners: ["w0-s1"], landedDeps: ["w0-s0"]),
        ]);
        var result = PlanRenderer.Render(report, json: false);
        Assert.Contains("1 claimed, 1 rework", result.Text);
        Assert.Contains("slot: slot-1 at /pool/slot-1 (session worker-1, pid 4242)", result.Text);
        Assert.Contains("rework error: CS1061: no Add", result.Text);
        Assert.Contains("conflict partners: w0-s1", result.Text);
        Assert.Contains("landed deps: w0-s0", result.Text);
    }

    [Fact]
    public void RenderClaim_prints_the_slice_worktree_session_files_and_brief()
    {
        var claim = new PlanReport.ClaimEntry("w0-s1", 0, "backend", "slot-1", "/pool/slot-1", "worker-1", Oid,
            OwnedFiles: ["Lib/A.cs"]);
        var brief = new BriefReport(16384, 12, false, OwnedFiles: ["Lib/A.cs"]);
        var text = PlanRenderer.RenderClaim(claim, brief, json: false);
        Assert.Contains("claimed slice w0-s1 (wave 0, backend) in slot-1", text.Text);
        Assert.Contains("worktree: /pool/slot-1", text.Text);
        Assert.Contains("session: worker-1", text.Text);
        Assert.Contains("Lib/A.cs", text.Text);
        Assert.Contains("1 owned file(s)", text.Text);

        var json = PlanRenderer.RenderClaim(claim, brief, json: true);
        using var document = JsonDocument.Parse(json.Text);
        var root = document.RootElement;
        Assert.Equal("w0-s1", root.GetProperty("sliceId").GetString());
        Assert.Equal("/pool/slot-1", root.GetProperty("worktreePath").GetString());
        Assert.Equal("worker-1", root.GetProperty("sessionName").GetString());
        Assert.Equal("Lib/A.cs", root.GetProperty("ownedFiles")[0].GetString());
        Assert.Equal(16384, root.GetProperty("brief").GetProperty("budgetBytes").GetInt32());
    }

    [Fact]
    public async Task Next_claims_in_three_steps_and_returns_the_brief_from_the_slot()
    {
        using var temp = new TempFolder();
        var git = new FakeGit();
        git.FilesOnAdd["Lib/A.cs"] = "class A {}";
        var runner = new FakeRunner(call => git.Handle(call.File, call.Args));
        var pool = new WorktreePool(Root, runner, temp.Root);
        var slotPath = pool.SlotPath("plan-1", "slot-1");
        var transport = HappyNextTransport(slotPath);
        var args = ((ParseResult<PlanArguments>.Parsed)PlanArguments.Parse(["next", "plan-1"])).Value;

        var result = await PlanOperation.RunAsync(Root, args, transport, pool, TestContext.Current.CancellationToken);

        Assert.Equal(Outcome.Clean, result.Outcome);
        Assert.Contains("claimed slice w0-s1 (wave 0, backend) in slot-1", result.Text);
        Assert.Contains($"worktree: {slotPath}", result.Text);
        Assert.Contains("session: worker-1", result.Text);
        Assert.Contains("1 owned file(s)", result.Text);
        Assert.Equal("PlanStatus,PlanClaim,ContextBrief",
            string.Join(",", transport.Requests.Select(request => request.GetType().Name)));
        var claim = Assert.IsType<EngineRequest.PlanClaim>(transport.Requests[1]);
        Assert.Equal(32, claim.IdempotencyKey.Length);
        Assert.Equal("slot-1", claim.SlotName);
        Assert.Equal(slotPath, claim.WorktreePath);
        Assert.Null(claim.Pid);
        Assert.Null(claim.ProcessStartTicks);
        var brief = Assert.IsType<EngineRequest.ContextBrief>(transport.Requests[2]);
        Assert.Equal(slotPath, brief.WorktreeRoot);
        Assert.Equal(Path.GetFullPath(Path.Combine(slotPath, "Lib", "A.cs")), brief.Spec.Paths[0]);
        Assert.True(runner.Called("git", "worktree", "add", "--detach", slotPath, Oid));
    }

    [Fact]
    public async Task Next_json_returns_slice_worktree_session_files_and_brief()
    {
        using var temp = new TempFolder();
        var git = new FakeGit();
        git.FilesOnAdd["Lib/A.cs"] = "class A {}";
        var runner = new FakeRunner(call => git.Handle(call.File, call.Args));
        var pool = new WorktreePool(Root, runner, temp.Root);
        var slotPath = pool.SlotPath("plan-1", "slot-1");
        var transport = HappyNextTransport(slotPath);
        var args = ((ParseResult<PlanArguments>.Parsed)PlanArguments.Parse(["next", "plan-1", "--json"])).Value;

        var result = await PlanOperation.RunAsync(Root, args, transport, pool, TestContext.Current.CancellationToken);

        Assert.Equal(Outcome.Clean, result.Outcome);
        using var document = JsonDocument.Parse(result.Text);
        var root = document.RootElement;
        Assert.Equal("w0-s1", root.GetProperty("sliceId").GetString());
        Assert.Equal(slotPath, root.GetProperty("worktreePath").GetString());
        Assert.Equal("worker-1", root.GetProperty("sessionName").GetString());
        Assert.Equal("Lib/A.cs", root.GetProperty("ownedFiles")[0].GetString());
        Assert.Equal(16384, root.GetProperty("brief").GetProperty("budgetBytes").GetInt32());
    }

    [Fact]
    public async Task Next_with_no_ready_slice_claims_no_worktree()
    {
        using var temp = new TempFolder();
        var git = new FakeGit();
        var runner = new FakeRunner(call => git.Handle(call.File, call.Args));
        var pool = new WorktreePool(Root, runner, temp.Root);
        var transport = HappyNextTransport(pool.SlotPath("plan-1", "slot-1"), request => request is EngineRequest.PlanClaim
            ? Answered(new PlanReport("claimed", "plan-1", Message: "nothing is ready"))
            : null);
        var args = ((ParseResult<PlanArguments>.Parsed)PlanArguments.Parse(["next", "plan-1"])).Value;

        var result = await PlanOperation.RunAsync(Root, args, transport, pool, TestContext.Current.CancellationToken);

        Assert.Equal(Outcome.Clean, result.Outcome);
        Assert.Contains("fuse: plan plan-1: nothing is ready", result.Text);
        Assert.Equal(2, transport.Requests.Count);
        Assert.DoesNotContain(runner.Calls, call => call.Args.Contains("add"));
    }

    [Fact]
    public async Task Next_with_every_slot_claimed_sends_no_claim()
    {
        using var temp = new TempFolder();
        var runner = new FakeRunner(_ => new ProcessResult(0, ""));
        var pool = new WorktreePool(Root, runner, temp.Root);
        var transport = HappyNextTransport(pool.SlotPath("plan-1", "slot-1"), request => request is EngineRequest.PlanStatus
            ? Answered(new PlanReport("status", "plan-1", Workers: 1, Slices: [Slice("w0-s1", "claimed", slot: "slot-1")]))
            : null);
        var args = ((ParseResult<PlanArguments>.Parsed)PlanArguments.Parse(["next", "plan-1"])).Value;

        var result = await PlanOperation.RunAsync(Root, args, transport, pool, TestContext.Current.CancellationToken);

        Assert.Equal(Outcome.Clean, result.Outcome);
        Assert.Contains("no free worktree slot", result.Text);
        Assert.Single(transport.Requests);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task Next_releases_the_claim_when_the_slot_cannot_be_prepared()
    {
        using var temp = new TempFolder();
        var git = new FakeGit { FailAdd = true };
        var runner = new FakeRunner(call => git.Handle(call.File, call.Args));
        var pool = new WorktreePool(Root, runner, temp.Root);
        var transport = HappyNextTransport(pool.SlotPath("plan-1", "slot-1"), request => request is EngineRequest.PlanRelease
            ? Answered(new PlanReport("released", "plan-1", Slices: [Slice("w0-s1", "ready")]))
            : null);
        var args = ((ParseResult<PlanArguments>.Parsed)PlanArguments.Parse(["next", "plan-1"])).Value;

        var result = await PlanOperation.RunAsync(Root, args, transport, pool, TestContext.Current.CancellationToken);

        Assert.Equal(Outcome.Unanswered, result.Outcome);
        Assert.Contains("claimed slice w0-s1 in slot-1, but its worktree slot could not be prepared", result.Text);
        Assert.Contains("the claim was released", result.Text);
        Assert.Equal("PlanStatus,PlanClaim,PlanRelease",
            string.Join(",", transport.Requests.Select(request => request.GetType().Name)));
        Assert.Equal("w0-s1", Assert.IsType<EngineRequest.PlanRelease>(transport.Requests[2]).SliceId);
    }

    [Fact]
    public async Task Next_brief_failure_still_reports_the_claim()
    {
        using var temp = new TempFolder();
        var git = new FakeGit();
        git.FilesOnAdd["Lib/A.cs"] = "class A {}";
        var runner = new FakeRunner(call => git.Handle(call.File, call.Args));
        var pool = new WorktreePool(Root, runner, temp.Root);
        var slotPath = pool.SlotPath("plan-1", "slot-1");
        var transport = HappyNextTransport(slotPath, request => request is EngineRequest.ContextBrief
            ? new EngineResponse.Unanswered(ErrorCode.Internal, "the engine sent no brief")
            : null);
        var args = ((ParseResult<PlanArguments>.Parsed)PlanArguments.Parse(["next", "plan-1"])).Value;

        var result = await PlanOperation.RunAsync(Root, args, transport, pool, TestContext.Current.CancellationToken);

        Assert.Equal(Outcome.Unanswered, result.Outcome);
        Assert.Contains("claimed slice w0-s1 (wave 0, backend) in slot-1", result.Text);
        Assert.Contains($"worktree: {slotPath}", result.Text);
        Assert.Contains("the engine sent no brief", result.Text);
        Assert.Contains("fuse plan release plan-1 w0-s1", result.Text);
    }

    [Fact]
    public async Task Release_releases_the_slot_overlay_after_the_engine_answer()
    {
        using var temp = new TempFolder();
        var order = new List<string>();
        var runner = new FakeRunner(_ => new ProcessResult(0, ""));
        var pool = new WorktreePool(Root, runner, temp.Root,
            (path, _) => { order.Add($"overlay release {path}"); return Task.CompletedTask; });
        var slotPath = pool.SlotPath("plan-1", "slot-1");
        var transport = new FakeTransport(request =>
        {
            order.Add("engine release");
            return Answered(new PlanReport("released", "plan-1",
                Slices: [Slice("w0-s1", "ready", slot: "slot-1", worktree: slotPath)]));
        });
        var args = ((ParseResult<PlanArguments>.Parsed)PlanArguments.Parse(["release", "plan-1", "w0-s1"])).Value;

        var result = await PlanOperation.RunAsync(Root, args, transport, pool, TestContext.Current.CancellationToken);

        Assert.Equal(Outcome.Clean, result.Outcome);
        Assert.Equal(new[] { "engine release", $"overlay release {slotPath}" }, order.ToArray());
    }

    [Fact]
    public async Task Teardown_records_the_ledger_term_then_removes_the_pool_overlay_first()
    {
        using var temp = new TempFolder();
        var git = new FakeGit();
        var order = new List<string>();
        var runner = new FakeRunner(call => git.Handle(call.File, call.Args)) { Order = order };
        var pool = new WorktreePool(Root, runner, temp.Root,
            (path, _) => { order.Add($"release {path}"); return Task.CompletedTask; });
        var slotPath = pool.SlotPath("plan-1", "slot-1");
        var integrationPath = pool.IntegrationPath("plan-1");
        Write(slotPath, "a.txt", "a");
        Write(integrationPath, "b.txt", "b");
        git.Registered.Add(slotPath);
        git.Registered.Add(integrationPath);
        var transport = new FakeTransport(_ => Answered(new PlanReport("torn_down", "plan-1")));
        var args = ((ParseResult<PlanArguments>.Parsed)PlanArguments.Parse(["teardown", "plan-1"])).Value;

        var result = await PlanOperation.RunAsync(Root, args, transport, pool, TestContext.Current.CancellationToken);

        Assert.Equal(Outcome.Clean, result.Outcome);
        Assert.Contains("torn down", result.Text);
        Assert.Contains($"removed pool worktrees under {pool.PoolRoot("plan-1")}", result.Text);
        Assert.IsType<EngineRequest.PlanTeardown>(Assert.Single(transport.Requests));
        Assert.False(Directory.Exists(pool.PoolRoot("plan-1")));
        var releaseAt = order.IndexOf($"release {slotPath}");
        var removeAt = order.IndexOf($"run git worktree remove --force {slotPath}");
        Assert.True(releaseAt >= 0 && removeAt > releaseAt, $"overlay release must precede the remove: {string.Join(" | ", order)}");
    }

    [Fact]
    public async Task Compile_resolves_scopes_before_sending()
    {
        using var temp = new TempFolder();
        var runner = new FakeRunner(_ => new ProcessResult(0, ""));
        var pool = new WorktreePool(Root, runner, temp.Root);
        var transport = new FakeTransport(request =>
        {
            var compile = Assert.IsType<EngineRequest.PlanCompile>(request);
            return Answered(new PlanReport("compiled", compile.PlanId ?? "", Workers: compile.Workers));
        });
        var args = ((ParseResult<PlanArguments>.Parsed)PlanArguments.Parse(["compile", "plan-1", "Lib", "--workers", "2"])).Value;

        var result = await PlanOperation.RunAsync(Root, args, transport, pool, TestContext.Current.CancellationToken);

        Assert.Equal(Outcome.Clean, result.Outcome);
        Assert.Contains("compiled: 0 slice(s)", result.Text);
        var sent = Assert.IsType<EngineRequest.PlanCompile>(transport.Requests[0]);
        Assert.Equal("plan-1", sent.PlanId);
        Assert.Equal(2, sent.Workers);
        Assert.Equal(Path.GetFullPath("Lib"), sent.Scopes[0]);
    }

    [Fact]
    public async Task Validate_operation_reports_problems_found()
    {
        using var temp = new TempFolder();
        var runner = new FakeRunner(_ => new ProcessResult(0, ""));
        var pool = new WorktreePool(Root, runner, temp.Root);
        var transport = new FakeTransport(_ => Answered(
            new PlanReport("validated", "plan-1", Valid: false, ValidationErrors: ["overlap"])));
        var args = ((ParseResult<PlanArguments>.Parsed)PlanArguments.Parse(["validate", "plan-1"])).Value;

        var result = await PlanOperation.RunAsync(Root, args, transport, pool, TestContext.Current.CancellationToken);

        Assert.Equal(Outcome.ProblemsFound, result.Outcome);
        Assert.Equal(1, result.ExitCode);
    }

    [Theory]
    [InlineData("bogus", "not a fuse worktree subcommand")]
    [InlineData("list --force", "--force is a fuse worktree prune option")]
    [InlineData("prune --plan", "--plan takes a plan id")]
    [InlineData("list extra", "is not a fuse worktree argument")]
    [InlineData("list --nope", "is not a fuse worktree option")]
    [InlineData("list --plan ../x", "plan id")]
    public void Worktree_argument_refusals_name_the_problem(string joinedArgs, string expected)
    {
        var refused = Assert.IsType<ParseResult<WorktreeOperation.WorktreeArguments>.Refused>(
            WorktreeOperation.Parse(joinedArgs.Split(' ')));
        Assert.Contains(expected, refused.Message);
    }

    [Fact]
    public void A_missing_worktree_subcommand_is_refused()
    {
        var refused = Assert.IsType<ParseResult<WorktreeOperation.WorktreeArguments>.Refused>(
            WorktreeOperation.Parse([]));
        Assert.Contains(WorktreeOperation.Usage, refused.Message);
    }

    [Fact]
    public async Task Worktree_list_reconciles_slots_in_text_and_json()
    {
        using var temp = new TempFolder();
        var git = new FakeGit();
        var runner = new FakeRunner(call => git.Handle(call.File, call.Args));
        var pool = new WorktreePool(Root, runner, temp.Root);
        var slot1 = pool.SlotPath("plan-1", "slot-1");
        var slot2 = pool.SlotPath("plan-1", "slot-2");
        Write(slot1, "a.txt", "a");
        Write(slot2, "b.txt", "b");
        git.Registered.Add(slot1);

        var text = await WorktreeOperation.RunAsync(Root, ["list", "--plan", "plan-1"], pool, TestContext.Current.CancellationToken);
        Assert.Equal(Outcome.Clean, text.Outcome);
        Assert.Contains("2 worktree slot(s) in 1 plan pool(s)", text.Text);
        Assert.Contains($"slot-1 {slot1} (registered)", text.Text);
        Assert.Contains($"slot-2 {slot2} (not registered)", text.Text);

        var json = await WorktreeOperation.RunAsync(Root, ["list", "--plan", "plan-1", "--json"], pool, TestContext.Current.CancellationToken);
        using var document = JsonDocument.Parse(json.Text);
        var slots = document.RootElement.GetProperty("plans")[0].GetProperty("slots");
        Assert.True(slots[0].GetProperty("registered").GetBoolean());
        Assert.False(slots[1].GetProperty("registered").GetBoolean());
        Assert.True(slots[1].GetProperty("exists").GetBoolean());
    }

    [Fact]
    public async Task Worktree_prune_removes_orphans_only_without_force()
    {
        using var temp = new TempFolder();
        var git = new FakeGit();
        var order = new List<string>();
        var runner = new FakeRunner(call => git.Handle(call.File, call.Args)) { Order = order };
        var pool = new WorktreePool(Root, runner, temp.Root,
            (path, _) => { order.Add($"release {path}"); return Task.CompletedTask; });
        var slot1 = pool.SlotPath("plan-1", "slot-1");
        var slot2 = pool.SlotPath("plan-1", "slot-2");
        Write(slot1, "a.txt", "a");
        Write(slot2, "b.txt", "b");
        git.Registered.Add(slot1);

        var result = await WorktreeOperation.RunAsync(Root, ["prune", "--plan", "plan-1"], pool, TestContext.Current.CancellationToken);

        Assert.Equal(Outcome.Clean, result.Outcome);
        Assert.Contains("pruned 1 worktree slot(s)", result.Text);
        Assert.True(Directory.Exists(slot1));
        Assert.False(Directory.Exists(slot2));
        var releaseAt = order.IndexOf($"release {slot2}");
        var removeAt = order.IndexOf($"run git worktree remove --force {slot2}");
        Assert.True(releaseAt >= 0 && removeAt > releaseAt, $"overlay release must precede the remove: {string.Join(" | ", order)}");
    }

    [Fact]
    public async Task Worktree_prune_json_names_the_removed_slots()
    {
        using var temp = new TempFolder();
        var git = new FakeGit();
        var runner = new FakeRunner(call => git.Handle(call.File, call.Args));
        var pool = new WorktreePool(Root, runner, temp.Root);
        Write(pool.SlotPath("plan-1", "slot-2"), "b.txt", "b");

        var result = await WorktreeOperation.RunAsync(Root, ["prune", "--plan", "plan-1", "--json"], pool, TestContext.Current.CancellationToken);

        Assert.Equal(Outcome.Clean, result.Outcome);
        using var document = JsonDocument.Parse(result.Text);
        Assert.Equal("slot-2", document.RootElement.GetProperty("removed")[0].GetProperty("slot").GetString());
        Assert.Equal(0, document.RootElement.GetProperty("errors").GetArrayLength());
    }

    [Fact]
    public async Task Worktree_prune_force_removes_registered_slots_too()
    {
        using var temp = new TempFolder();
        var git = new FakeGit();
        var runner = new FakeRunner(call => git.Handle(call.File, call.Args));
        var pool = new WorktreePool(Root, runner, temp.Root);
        var slot1 = pool.SlotPath("plan-1", "slot-1");
        var slot2 = pool.SlotPath("plan-1", "slot-2");
        Write(slot1, "a.txt", "a");
        Write(slot2, "b.txt", "b");
        git.Registered.Add(slot1);

        var result = await WorktreeOperation.RunAsync(Root, ["prune", "--plan", "plan-1", "--force"], pool, TestContext.Current.CancellationToken);

        Assert.Equal(Outcome.Clean, result.Outcome);
        Assert.Contains("pruned 2 worktree slot(s)", result.Text);
        Assert.False(Directory.Exists(slot1));
        Assert.False(Directory.Exists(slot2));
    }

    [Fact]
    public async Task Worktree_prune_removes_nothing_when_git_cannot_be_asked()
    {
        using var temp = new TempFolder();
        var git = new FakeGit { FailList = true };
        var runner = new FakeRunner(call => git.Handle(call.File, call.Args));
        var pool = new WorktreePool(Root, runner, temp.Root);
        var slot1 = pool.SlotPath("plan-1", "slot-1");
        Write(slot1, "a.txt", "a");

        var result = await WorktreeOperation.RunAsync(Root, ["prune", "--plan", "plan-1"], pool, TestContext.Current.CancellationToken);

        Assert.Equal(Outcome.Unanswered, result.Outcome);
        Assert.Contains("git worktree list failed", result.Text);
        Assert.True(Directory.Exists(slot1));
        Assert.DoesNotContain(runner.Calls, call => call.Args.Contains("remove"));
    }

    /// <summary>A transport answering status, claim and brief for the happy claim path, with per-request overrides.</summary>
    /// <param name="slotPath">The slot path the claim names.</param>
    /// <param name="overrides">Answers for specific requests, or null to fall through to the happy path.</param>
    /// <returns>The fake transport.</returns>
    private static FakeTransport HappyNextTransport(string slotPath, Func<EngineRequest, EngineResponse?>? overrides = null) =>
        new(request =>
        {
            if (overrides?.Invoke(request) is { } overridden)
                return overridden;
            return request switch
            {
                EngineRequest.PlanStatus => Answered(new PlanReport("status", "plan-1",
                    BaseHeadOid: Oid, IntegrationOid: Oid, Workers: 2)),
                EngineRequest.PlanClaim => Answered(new PlanReport("claimed", "plan-1",
                    BaseHeadOid: Oid, IntegrationOid: Oid, Workers: 2,
                    Claim: new PlanReport.ClaimEntry("w0-s1", 0, "backend", "slot-1", slotPath, "worker-1", Oid,
                        OwnedFiles: ["Lib/A.cs"]))),
                EngineRequest.ContextBrief => new EngineResponse.BriefAnswered(
                    new BriefReport(16384, 12, false, OwnedFiles: ["Lib/A.cs"])),
                _ => throw new InvalidOperationException($"unexpected request {request.GetType().Name}"),
            };
        });

    private static EngineResponse.PlanReportAnswered Answered(PlanReport report) => new EngineResponse.PlanReportAnswered(report);

    private static PlanReport.SliceEntry Slice(
        string sliceId, string status, int wave = 0, string role = "backend", string[]? owned = null,
        string? slot = null, string? worktree = null, string? session = null, int? pid = null,
        string[]? reworkErrors = null, string[]? partners = null, string[]? landedDeps = null) =>
        new(sliceId, "key-" + sliceId, wave, role, 10, status,
            Dependencies: [], OwnedFiles: owned ?? [], CompressedPatterns: [], Projects: ["Lib"],
            SlotName: slot, WorktreePath: worktree, SessionName: session, Pid: pid,
            ReworkErrors: reworkErrors, ConflictPartners: partners, LandedDeps: landedDeps);

    private static void Write(string root, string relative, string content)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    /// <summary>A temporary folder removed on dispose.</summary>
    private sealed class TempFolder : IDisposable
    {
        public TempFolder()
        {
            Root = Path.Combine(Path.GetTempPath(), "fuse-pool-test-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                    Directory.Delete(Root, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>A process runner that records every call and answers through a handler.</summary>
    private sealed class FakeRunner(Func<(string File, string[] Args), ProcessResult> handler) : IProcessRunner
    {
        public List<(string File, string[] Args, string Directory)> Calls { get; } = [];

        public List<string>? Order { get; set; }

        public Task<ProcessResult> RunAsync(string fileName, IEnumerable<string> arguments, string workingDirectory, TimeSpan? inactivityTimeout, CancellationToken cancellationToken)
        {
            var args = arguments.ToArray();
            Calls.Add((fileName, args, workingDirectory));
            Order?.Add($"run {fileName} {string.Join(' ', args)}");
            return Task.FromResult(handler((fileName, args)));
        }

        public bool Called(string file, params string[] args) =>
            Calls.Any(call => call.File == file && call.Args.SequenceEqual(args));

        public bool CalledWith(string file, string argument) =>
            Calls.Any(call => call.File == file && call.Args.Contains(argument));
    }

    /// <summary>An engine transport that records every request and answers through a handler.</summary>
    private sealed class FakeTransport(Func<EngineRequest, EngineResponse> handler) : IEngineTransport
    {
        public List<EngineRequest> Requests { get; } = [];

        public Task<EngineResponse> SendAsync(RepoRoot root, EngineRequest request, TimeSpan timeout, Action<EngineResponse.Busy>? onBusy, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(handler(request));
        }
    }

    /// <summary>
    ///     A fake git that tracks its worktree registrations, creates the slot directory on <c>add</c> (writing the
    ///     files it was given), deletes it on <c>remove</c>, and answers <c>list</c>, <c>prune</c>, <c>reset</c> and
    ///     <c>clean</c> from its state.
    /// </summary>
    private sealed class FakeGit
    {
        public HashSet<string> Registered { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, string> FilesOnAdd { get; } = new(StringComparer.Ordinal);

        public bool FailAdd { get; set; }

        public bool FailList { get; set; }

        public ProcessResult Handle(string file, string[] args)
        {
            if (file == "dotnet" || file is "pnpm" or "npm" or "yarn" or "bun")
                return new ProcessResult(0, "");
            if (args is ["worktree", "list", "--porcelain"])
            {
                return FailList
                    ? new ProcessResult(1, "fatal: cannot list")
                    : new ProcessResult(0, string.Join("\n\n", Registered.Select(path => $"worktree {path}")) + (Registered.Count > 0 ? "\n" : ""));
            }

            if (args is ["worktree", "add", "--detach", var addPath, _])
            {
                if (FailAdd)
                    return new ProcessResult(1, "fatal: could not create worktree");
                Directory.CreateDirectory(addPath);
                foreach (var (relative, content) in FilesOnAdd)
                    Write(addPath, relative, content);
                Registered.Add(addPath);
                return new ProcessResult(0, "");
            }

            if (args is ["worktree", "remove", "--force", var removePath])
            {
                if (Directory.Exists(removePath))
                    Directory.Delete(removePath, recursive: true);
                Registered.Remove(removePath);
                return new ProcessResult(0, "");
            }

            return new ProcessResult(0, "");
        }
    }
}
