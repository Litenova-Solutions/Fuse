using Fuse.Dotnet.Processes;
using Fuse.Operations.Worktrees;
using Fuse.Planning;
using Fuse.Planning.Model;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Scale;

/// <summary>
///     Planning crash recovery over the fsynced ledger: a claim whose claimant died mid-claim
///     reconciles back to ready after its lease runs out on a clock the test moves, a torn final
///     ledger line is ignored on replay and truncated before the next append, a concurrent
///     <c>next</c> storm claims every slice exactly once, teardown releases a worktree overlay before
///     removing the worktree (the order a Windows removal needs), and a case-folded overlap is proven
///     for a case-insensitive volume while the same spellings stay disjoint under ordinal comparison.
/// </summary>
public class PlanningCrashTests
{
    /// <summary>The plan identifier every case writes under its own store root.</summary>
    private const string PlanId = "crash-plan";

    /// <summary>A fake but well-formed base commit id for compiled plans.</summary>
    private const string BaseOid = "1111111111111111111111111111111111111111";

    [Fact]
    public async Task A_claim_whose_claimant_died_mid_claim_reconciles_to_ready_and_is_reclaimed()
    {
        var plansRoot = NewPlansRoot();
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        CompiledPlan plan;
        string claimedSlice;
        try
        {
            var store = new PlanLedgerStore(plansRoot, () => now);
            plan = await store.WriteNewPlanAsync(PlanWith(4), TestContext.Current.CancellationToken);
            var claim = await store.ClaimNextAsync(PlanId, "claim-key-1", "slot-1", null, pid: 999_999, processStartTicks: 42, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(claim.Claimed);
            claimedSlice = claim.Slice!.SliceId;
            // The claimant process is gone and its lease has run out: disposing the store without a
            // release is the kill, and a fresh store over the same root is the restart.
            store.Dispose();
            now += PlanLedgerStore.ClaimLeaseDuration + TimeSpan.FromHours(1);

            var reopened = new PlanLedgerStore(plansRoot, () => now);
            try
            {
                var reconciled = await reopened.ReconcileAsync(PlanId, liveWorktreePaths: [], TestContext.Current.CancellationToken);
                Assert.Equal("pending", reconciled.States[claimedSlice].Status);

                var reclaim = await reopened.ClaimNextAsync(PlanId, "claim-key-2", "slot-1", null, pid: Environment.ProcessId, processStartTicks: null, cancellationToken: TestContext.Current.CancellationToken);
                Assert.True(reclaim.Claimed);
                Assert.Equal(claimedSlice, reclaim.Slice!.SliceId);
            }
            finally
            {
                reopened.Dispose();
            }
        }
        finally
        {
            DeleteQuietly(plansRoot);
        }

        Assert.Equal(PlanId, plan.PlanId);
    }

    [Fact]
    public async Task A_torn_ledger_tail_is_ignored_on_replay_and_truncated_before_the_next_append()
    {
        var plansRoot = NewPlansRoot();
        try
        {
            var store = new PlanLedgerStore(plansRoot);
            await store.WriteNewPlanAsync(PlanWith(3), TestContext.Current.CancellationToken);
            var first = await store.ClaimNextAsync(PlanId, "claim-key-1", "slot-1", null, pid: null, processStartTicks: null, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(first.Claimed);

            // A crash mid-append leaves a partial final line with no newline: the bytes a killed
            // writer can actually leave behind.
            var ledger = Path.Combine(store.DirectoryFor(PlanId), "ledger.jsonl");
            await File.AppendAllTextAsync(ledger, "{\"kind\":\"Claimed\",\"seq\":99,\"sliceId\":\"w0-s2\"", TestContext.Current.CancellationToken);

            var snapshot = await store.ReadLedgerAsync(PlanId, TestContext.Current.CancellationToken);
            Assert.True(snapshot.TornTailBytes > 0, "the torn tail was not named");
            Assert.Equal(2, snapshot.Events.Count);

            var replay = await store.ReplayAsync(PlanId, TestContext.Current.CancellationToken);
            Assert.Equal("claimed", replay.States[first.Slice!.SliceId].Status);
            Assert.True(replay.TornTailBytes > 0);

            var second = await store.ClaimNextAsync(PlanId, "claim-key-2", "slot-2", null, pid: null, processStartTicks: null, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(second.Claimed);
            Assert.NotEqual(first.Slice!.SliceId, second.Slice!.SliceId);

            var healed = await store.ReadLedgerAsync(PlanId, TestContext.Current.CancellationToken);
            Assert.Equal(0, healed.TornTailBytes);
            Assert.Equal(3, healed.Events.Count);
            store.Dispose();
        }
        finally
        {
            DeleteQuietly(plansRoot);
        }
    }

    [Fact]
    public async Task A_concurrent_next_storm_claims_every_slice_exactly_once()
    {
        var plansRoot = NewPlansRoot();
        try
        {
            var store = new PlanLedgerStore(plansRoot);
            const int slices = 64;
            await store.WriteNewPlanAsync(PlanWith(slices), TestContext.Current.CancellationToken);
            var cancellationToken = TestContext.Current.CancellationToken;

            var outcomes = await Task.WhenAll(Enumerable.Range(0, slices).Select(i =>
                store.ClaimNextAsync(PlanId, $"storm-{i}", $"slot-{i + 1}", null, pid: null, processStartTicks: null, cancellationToken: cancellationToken)));

            Assert.All(outcomes, outcome => Assert.True(outcome.Claimed, outcome.RefusalReason));
            Assert.Equal(slices, outcomes.Select(o => o.Slice!.SliceId).Distinct(StringComparer.Ordinal).Count());
            Assert.Equal(slices, outcomes.Select(o => o.State!.SlotName).Distinct(StringComparer.Ordinal).Count());

            var exhausted = await store.ClaimNextAsync(PlanId, "storm-extra", "slot-65", null, pid: null, processStartTicks: null, cancellationToken: cancellationToken);
            Assert.False(exhausted.Claimed);
            Assert.Contains("no ready slice", exhausted.RefusalReason, StringComparison.Ordinal);
            store.Dispose();
        }
        finally
        {
            DeleteQuietly(plansRoot);
        }
    }

    [Fact]
    public async Task Teardown_releases_the_overlay_before_removing_the_worktree()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["README.md"] = "pool\n",
        });
        var head = WorktreeHarness.RunGit(repo.Path, "rev-parse", "HEAD").Trim();
        var order = new List<string>();
        var pool = new WorktreePool(
            repo.Root,
            ProcessRunner.Default,
            sharedStateDirectory: Path.Combine(Path.GetTempPath(), "fuse-pool-" + Guid.NewGuid().ToString("N")),
            releaseOverlay: (worktreePath, _) =>
            {
                // Recording presence at release time is the order proof: the overlay must go while
                // the directory still exists, or a Windows removal meets a locked tree.
                lock (order)
                    order.Add(Directory.Exists(worktreePath) ? "released-while-present" : "released-after-removal");
                return Task.CompletedTask;
            });
        try
        {
            var slotPath = pool.SlotPath(PlanId, "slot-1");
            Directory.CreateDirectory(Path.GetDirectoryName(slotPath)!);
            WorktreeHarness.RunGit(repo.Path, "worktree", "add", "--detach", slotPath, head);
            Assert.True(Directory.Exists(slotPath));

            var error = await pool.RemoveSlotAsync(PlanId, "slot-1", TestContext.Current.CancellationToken);

            Assert.Null(error);
            Assert.Equal(["released-while-present"], order);
            Assert.False(Directory.Exists(slotPath));
        }
        finally
        {
            try
            {
                if (Directory.Exists(pool.PoolBaseDirectory))
                    Directory.Delete(Path.GetDirectoryName(pool.PoolBaseDirectory)!, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    [Fact]
    public async Task A_torn_down_plan_refuses_every_later_claim()
    {
        var plansRoot = NewPlansRoot();
        try
        {
            var store = new PlanLedgerStore(plansRoot);
            await store.WriteNewPlanAsync(PlanWith(2), TestContext.Current.CancellationToken);
            var cancellationToken = TestContext.Current.CancellationToken;
            var claim = await store.ClaimNextAsync(PlanId, "claim-key-1", "slot-1", null, pid: null, processStartTicks: null, cancellationToken: cancellationToken);
            Assert.True(claim.Claimed);

            var tornDown = await store.TeardownAsync(PlanId, cancellationToken: cancellationToken);
            Assert.True(tornDown.TornDown);

            var refused = await store.ClaimNextAsync(PlanId, "claim-key-2", "slot-2", null, pid: null, processStartTicks: null, cancellationToken: cancellationToken);
            Assert.False(refused.Claimed);
            Assert.Contains("torn down", refused.RefusalReason, StringComparison.Ordinal);
            store.Dispose();
        }
        finally
        {
            DeleteQuietly(plansRoot);
        }
    }

    [Fact]
    public void A_case_folded_overlap_is_proven_only_under_case_insensitive_comparison()
    {
        // The macOS APFS shape: spellings that differ only in case name the same file, so the prover
        // must fold case, while an ordinal volume keeps them disjoint.
        Assert.True(GlobOverlapProver.Overlaps("Lib/**", "lib/Calc.cs", caseSensitive: false));
        Assert.True(GlobOverlapProver.Overlaps("SRC/*.cs", "src/Calc.cs", caseSensitive: false));
        Assert.False(GlobOverlapProver.Overlaps("Lib/**", "lib/Calc.cs", caseSensitive: true));

        var overlap = GlobOverlapProver.FindOverlap(["App/**", "Lib/**"], ["lib/Extra.cs"], caseSensitive: false);
        Assert.Equal(("Lib/**", "lib/Extra.cs"), overlap);

        Assert.False(GlobOverlapProver.Validate("../escape.cs", out var traversal));
        Assert.Contains("path traversal refuses", traversal, StringComparison.Ordinal);
        Assert.False(GlobOverlapProver.Validate("!Lib/**", out var negation));
        Assert.Contains("negation", negation, StringComparison.Ordinal);
    }

    /// <summary>A fresh plans root under the temp directory for one store.</summary>
    private static string NewPlansRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "fuse-plans-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    /// <summary>A compiled plan of <paramref name="sliceCount"/> independent wave-zero slices, one file each.</summary>
    /// <param name="sliceCount">How many slices the plan holds.</param>
    private static CompiledPlan PlanWith(int sliceCount) => new(
        PlanId,
        BaseOid,
        new string('a', 64),
        AuthoredSpecHash: null,
        Workers: sliceCount,
        Slices: Enumerable.Range(1, sliceCount)
            .Select(i => new PlannedSlice(
                $"w0-s{i}",
                $"stable-{i}",
                0,
                "backend",
                1,
                Dependencies: [],
                OwnedFiles: [$"Lib/File{i}.cs"],
                CompressedPatterns: [$"Lib/File{i}.cs"],
                Projects: ["Lib"]))
            .ToArray(),
        CutEdges: [],
        UnownedFiles: []);

    /// <summary>Deletes a temp plans root, best effort.</summary>
    /// <param name="directory">The directory to delete.</param>
    private static void DeleteQuietly(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
