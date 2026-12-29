using Fuse.Dotnet.Processes;
using Fuse.Operations;
using Fuse.Operations.Build;
using Fuse.Operations.Build.Admission;
using Fuse.Telemetry;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Unit;

/// <summary>
///     Isolated builds are admitted machine-wide under a memory-derived budget, reuse their worker's artifact slot,
///     and build with capped nodes and no node reuse, so a swarm of workers cannot multiply into an out-of-memory
///     crash or rebuild shared projects cold in every private folder.
/// </summary>
public class BuildAdmissionGateTests
{
    private const long Gb = 1024L * 1024 * 1024;

    // ----- BuildProcessBudget.Compute -----

    [Fact]
    public void Reserve_clamps_between_two_and_twelve_gb_and_scales_down_on_small_machines()
    {
        Assert.Equal(2 * Gb, Budget(total: 16 * Gb, available: 16 * Gb, processors: 32).ReserveBytes);
        Assert.Equal(64L * Gb / 10, Budget(total: 64 * Gb, available: 64 * Gb, processors: 32).ReserveBytes);
        Assert.Equal(12 * Gb, Budget(total: 128 * Gb, available: 128 * Gb, processors: 32).ReserveBytes);
        Assert.Equal(1 * Gb, Budget(total: 4 * Gb, available: 4 * Gb, processors: 32).ReserveBytes);
        Assert.Equal(OsMemoryReader.ComputeReserveBytes(0), Budget(total: 0, available: 0, processors: 32).ReserveBytes);
    }

    [Fact]
    public void Concurrency_comes_from_free_memory_and_is_capped_by_processors()
    {
        // 32 processors cap at 8 builds; free memory over the reserve holds about 20 estimated trees.
        Assert.Equal(8, Budget(total: 64 * Gb, available: 64 * Gb, processors: 32).MaxConcurrentBuilds);
        // 16 processors cap at 4 builds however much memory is free.
        Assert.Equal(4, Budget(total: 64 * Gb, available: 64 * Gb, processors: 16).MaxConcurrentBuilds);
        // 4 processors allow one build.
        Assert.Equal(1, Budget(total: 64 * Gb, available: 64 * Gb, processors: 4).MaxConcurrentBuilds);
        // Little free memory over the reserve admits fewer: (6-2)/3 = 1 tree, plus one active slot makes 2, capped at 8.
        var little = BuildProcessBudget.Compute(Snapshot(total: 16 * Gb, load: 10 * Gb, available: 6 * Gb), OsMemoryPressure.None, 32, activeSlots: 1);
        Assert.Equal(2, little.MaxConcurrentBuilds);
    }

    [Theory]
    [InlineData(2, 16, 0.0, 0.0)]
    [InlineData(12, 128, 0.0, 0.0)]
    [InlineData(12, 64, 15.0, 0.0)]
    [InlineData(12, 64, 0.0, 5.0)]
    public void Concurrency_is_one_when_memory_or_pressure_is_exhausted(long availableGb, long totalGb, double someAvg10, double fullAvg10)
    {
        var mem = Snapshot(total: totalGb * Gb, load: 0, available: availableGb * Gb);
        var pressure = new OsMemoryPressure(someAvg10, 0, fullAvg10, 0);
        Assert.Equal(1, BuildProcessBudget.Compute(mem, pressure, 32, activeSlots: 0).MaxConcurrentBuilds);
        Assert.True(BuildProcessBudget.IsMemoryExhausted(mem, pressure));
    }

    [Fact]
    public void Nodes_per_build_share_processors_across_concurrent_builds_and_active_slots()
    {
        // 32 processors over 8 concurrent builds (no active slots) give 4 nodes each.
        Assert.Equal(4, Budget(total: 64 * Gb, available: 64 * Gb, processors: 32).NodesPerBuild);
        // 32 processors with 8 active slots give 4 nodes even when this build is the only one admitted next.
        var busy = BuildProcessBudget.Compute(Snapshot(total: 64 * Gb, load: 0, available: 64 * Gb), OsMemoryPressure.None, 32, activeSlots: 8);
        Assert.Equal(4, busy.NodesPerBuild);
        // At least one node however processors are counted.
        Assert.Equal(1, Budget(total: 64 * Gb, available: 64 * Gb, processors: 1).NodesPerBuild);
        Assert.Equal(1, Budget(total: 64 * Gb, available: 64 * Gb, processors: 0).NodesPerBuild);
    }

    [Fact]
    public void Child_heap_limit_splits_memory_left_over_the_reserve_and_clamps_between_one_and_eight_gb()
    {
        // (64 - 6.4) / (8 * 2) is about 3.6 GB, inside the clamp.
        var split = Budget(total: 64 * Gb, available: 64 * Gb, processors: 32);
        Assert.InRange(split.ChildHeapHardLimitBytes, 1 * Gb, 8 * Gb);
        Assert.Equal(Math.Clamp((64 * Gb - split.ReserveBytes) / 16, 1 * Gb, 8 * Gb), split.ChildHeapHardLimitBytes);
        // A machine at its reserve still hands each child the 1 GB floor.
        var exhausted = Budget(total: 2 * Gb, available: 0, processors: 32);
        Assert.Equal(1 * Gb, exhausted.ChildHeapHardLimitBytes);
        // A huge machine never hands one child more than 8 GB.
        Assert.Equal(8 * Gb, Budget(total: 512 * Gb, available: 512 * Gb, processors: 4).ChildHeapHardLimitBytes);
    }

    [Fact]
    public void Estimated_build_size_is_three_gb()
    {
        Assert.Equal(3 * Gb, Budget(total: 64 * Gb, available: 64 * Gb, processors: 32).EstimatedBuildBytes);
    }

    // ----- BuildOperation.MemoryTight(OsMemorySnapshot, OsMemoryPressure) -----

    [Fact]
    public void Roomy_memory_is_not_tight()
    {
        var mem = Snapshot(total: 64 * Gb, load: 10 * Gb, available: 54 * Gb);
        Assert.False(BuildOperation.MemoryTight(mem, OsMemoryPressure.None));
    }

    [Fact]
    public void Load_at_or_past_eighty_percent_is_tight_even_with_memory_over_the_reserve()
    {
        var mem = Snapshot(total: 64 * Gb, load: 52 * Gb, available: 12 * Gb);
        Assert.True(mem.LoadRatio >= 0.80);
        Assert.True(BuildOperation.MemoryTight(mem, OsMemoryPressure.None));
    }

    [Fact]
    public void Available_under_the_reserve_is_tight_even_at_low_load()
    {
        var mem = Snapshot(total: 64 * Gb, load: 10 * Gb, available: 5 * Gb);
        Assert.True(BuildOperation.MemoryTight(mem, OsMemoryPressure.None));
    }

    [Theory]
    [InlineData(15.0)]
    [InlineData(40.0)]
    public void Elevated_some_pressure_is_tight(double someAvg10)
    {
        var mem = Snapshot(total: 64 * Gb, load: 10 * Gb, available: 54 * Gb);
        Assert.True(BuildOperation.MemoryTight(mem, new OsMemoryPressure(someAvg10, 0, 0, 0)));
    }

    [Fact]
    public void Live_memory_tight_agrees_with_a_fresh_os_read_below_the_thresholds()
    {
        // On a roomy machine both readings are roomy; the live overload adds no rule of its own.
        var mem = OsMemoryReader.Read();
        var pressure = OsMemoryReader.ReadPressure();
        if (!BuildOperation.MemoryTight(mem, pressure))
            Assert.False(BuildOperation.MemoryTight());
    }

    // ----- BuildAdmissionGate.AcquireAsync -----

    [Fact]
    public async Task Gate_takes_the_first_slot_and_reuses_it_after_release()
    {
        var dir = NewSlotsDirectory();
        try
        {
            var first = await AcquireAsync(dir, processors: 4);
            Assert.True(first.IsHeld);
            Assert.False(first.IsRefused);
            Assert.Equal(0, first.SlotIndex);
            Assert.Equal(1, first.Budget.MaxConcurrentBuilds);
            first.Dispose();
            Assert.False(first.IsHeld);

            var again = await AcquireAsync(dir, processors: 4);
            Assert.True(again.IsHeld);
            Assert.Equal(0, again.SlotIndex);
            again.Dispose();
        }
        finally
        {
            DeleteDirectory(dir);
        }
    }

    [Fact]
    public async Task Gate_waits_with_one_notice_while_the_only_slot_is_held_then_cancels()
    {
        var dir = NewSlotsDirectory();
        try
        {
            var notices = new List<string>();
            using var held = await AcquireAsync(dir, processors: 4);
            Assert.True(held.IsHeld);

            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(700));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                BuildAdmissionGate.AcquireAsync(
                    dir,
                    () => Snapshot(total: 16 * Gb, load: 1 * Gb, available: 15 * Gb),
                    () => OsMemoryPressure.None,
                    processorCount: 4,
                    memoryRefusalWait: TimeSpan.FromSeconds(120),
                    onWait: line => { lock (notices) notices.Add(line); },
                    delayAsync: null,
                    timeout.Token));

            Assert.Equal([BuildAdmissionGate.WaitingLine], notices);
        }
        finally
        {
            DeleteDirectory(dir);
        }
    }

    [Fact]
    public async Task Gate_refuses_after_critically_low_memory_outlasts_the_wait()
    {
        var dir = NewSlotsDirectory();
        try
        {
            var notices = new List<string>();
            var refused = await BuildAdmissionGate.AcquireAsync(
                dir,
                () => Snapshot(total: 16 * Gb, load: 16 * Gb, available: 0),
                () => OsMemoryPressure.None,
                processorCount: 32,
                memoryRefusalWait: TimeSpan.FromMilliseconds(400),
                onWait: line => notices.Add(line),
                delayAsync: (_, _) => Task.CompletedTask,
                CancellationToken.None);

            Assert.False(refused.IsHeld);
            Assert.True(refused.IsRefused);
            Assert.Equal(-1, refused.SlotIndex);
            Assert.Contains("not enough free memory", refused.Refusal, StringComparison.Ordinal);
            Assert.Equal(Outcome.Unanswered, refused.RefusalResult?.Outcome);
            Assert.Equal([BuildAdmissionGate.WaitingLine], notices);
            refused.Dispose();
        }
        finally
        {
            DeleteDirectory(dir);
        }
    }

    [Fact]
    public async Task Gate_counts_active_slots_from_held_slot_files()
    {
        var dir = NewSlotsDirectory();
        try
        {
            Assert.Equal(0, BuildAdmissionGate.CountActiveSlots(dir));
            using var held = await AcquireAsync(dir, processors: 32);
            Assert.True(held.IsHeld);
            Assert.Equal(1, BuildAdmissionGate.CountActiveSlots(dir));
            held.Dispose();
            Assert.Equal(0, BuildAdmissionGate.CountActiveSlots(dir));
        }
        finally
        {
            DeleteDirectory(dir);
        }
    }

    [Fact]
    public async Task Gate_without_a_usable_slots_folder_holds_no_slot_and_names_the_reason()
    {
        var blocker = Path.Combine(Path.GetTempPath(), $"fuse-gate-blocker-{Guid.NewGuid():N}");
        File.WriteAllText(blocker, "");
        try
        {
            var gate = await BuildAdmissionGate.AcquireAsync(
                Path.Combine(blocker, "build-slots"),
                () => Snapshot(total: 16 * Gb, load: 1 * Gb, available: 15 * Gb),
                () => OsMemoryPressure.None,
                processorCount: 32,
                memoryRefusalWait: TimeSpan.FromSeconds(120),
                onWait: null,
                delayAsync: null,
                CancellationToken.None);

            Assert.False(gate.IsHeld);
            Assert.False(gate.IsRefused);
            Assert.NotNull(gate.Reason);
            gate.Dispose();
        }
        finally
        {
            File.Delete(blocker);
        }
    }

    // ----- Isolated build arguments and environment -----

    [Fact]
    public void Isolated_arguments_gain_node_cap_and_no_node_reuse()
    {
        var budget = Budget(total: 64 * Gb, available: 64 * Gb, processors: 32);
        var applied = BuildAdmissionGate.ApplyNodeArguments(["build", "App.csproj"], budget);
        Assert.Contains($"-m:{budget.NodesPerBuild}", applied);
        Assert.Contains("-nr:false", applied);
        Assert.Equal(4, applied.Count);
    }

    [Theory]
    [InlineData("-m:8")]
    [InlineData("-m")]
    [InlineData("-maxcpucount:8")]
    [InlineData("--maxcpucount=8")]
    public void User_node_count_stands_and_only_node_reuse_is_added(string userSwitch)
    {
        var budget = Budget(total: 64 * Gb, available: 64 * Gb, processors: 32);
        var applied = BuildAdmissionGate.ApplyNodeArguments(["build", userSwitch], budget);
        Assert.Contains(userSwitch, applied);
        Assert.DoesNotContain(applied, argument => argument.StartsWith("-m:", StringComparison.Ordinal) && argument != userSwitch);
        Assert.Contains("-nr:false", applied);
    }

    [Theory]
    [InlineData("-nr:false")]
    [InlineData("-nr:true")]
    [InlineData("-nodeReuse:false")]
    [InlineData("--nodeReuse=true")]
    public void User_node_reuse_stands_and_only_node_count_is_added(string userSwitch)
    {
        var budget = Budget(total: 64 * Gb, available: 64 * Gb, processors: 32);
        var applied = BuildAdmissionGate.ApplyNodeArguments(["build", userSwitch], budget);
        Assert.Contains(userSwitch, applied);
        Assert.Contains(applied, argument => argument.StartsWith("-m:", StringComparison.Ordinal));
        Assert.Single(applied, argument => argument.Contains("nr", StringComparison.OrdinalIgnoreCase) || argument.Contains("nodeReuse", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Isolated_environment_disables_the_build_server_and_node_reuse_and_caps_the_child_heap()
    {
        var budget = Budget(total: 64 * Gb, available: 64 * Gb, processors: 32);
        var overrides = BuildAdmissionGate.EnvironmentOverrides(budget);
        Assert.Equal("1", overrides["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"]);
        Assert.Equal("1", overrides["MSBUILDDISABLENODEREUSE"]);
        Assert.Equal(budget.ChildHeapHardLimitBytes.ToString(System.Globalization.CultureInfo.InvariantCulture), overrides["DOTNET_GCHeapHardLimit"]);

        var launch = BuildAdmissionGate.LaunchOptions(budget);
        Assert.Equal(overrides["DOTNET_GCHeapHardLimit"], launch.EnvironmentOverrides?["DOTNET_GCHeapHardLimit"]);
    }

    // ----- Worker-keyed artifact reuse (BuildLock) -----

    [Fact]
    public void Secondary_worktree_detection_distinguishes_primary_and_secondary_roots()
    {
        Assert.False(BuildLock.IsSecondaryWorktree("/repo", "/repo/.git"));
        Assert.False(BuildLock.IsSecondaryWorktree("/repo/", "/repo/.git/"));
        Assert.True(BuildLock.IsSecondaryWorktree("/repo-wt", "/repo/.git"));
        Assert.False(BuildLock.IsSecondaryWorktree("/repo", null));
    }

    [Fact]
    public void Worker_key_comes_from_the_session_else_the_secondary_worktree_else_none()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Lib.csproj"] = "<Project />" });

        Assert.Equal("session:worker-1", BuildLock.DeriveWorkerKey(repo.Root, "worker-1"));
        Assert.Null(BuildLock.DeriveWorkerKey(repo.Root, null));
        Assert.Null(BuildLock.DeriveWorkerKey(repo.Root, ""));
        Assert.Null(BuildLock.DeriveWorkerKey(repo.Root, new string('x', 300)));
    }

    [Fact]
    public void Same_worker_key_reuses_one_artifact_slot_and_a_different_key_gets_another()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Lib.csproj"] = "<Project />" });
        var firstKey = BuildLock.DeriveWorkerKey(repo.Root, "worker-1");
        var secondKey = BuildLock.DeriveWorkerKey(repo.Root, "worker-2");

        string? firstPath;
        using (var first = BuildLock.AcquireIsolated(repo.Root, firstKey))
        {
            Assert.True(first.IsHeld);
            firstPath = first.ArtifactsPath;
        }

        Assert.True(Directory.Exists(firstPath));
        using (var again = BuildLock.AcquireIsolated(repo.Root, firstKey))
            Assert.Equal(firstPath, again.ArtifactsPath);
        using (var other = BuildLock.AcquireIsolated(repo.Root, secondKey))
            Assert.NotEqual(firstPath, other.ArtifactsPath);
    }

    // ----- Shared-slot pruning age -----

    [Fact]
    public void Shared_slot_older_than_four_hours_is_pruned_only_when_artifacts_exceed_the_large_threshold()
    {
        Assert.Equal(20L * Gb, BuildLock.LargeArtifactsThresholdBytes);

        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Lib.csproj"] = "<Project />" });
        var aged = MakeAgedSlot(repo, "aged-five-hours", TimeSpan.FromHours(5));
        const long threshold = 4096;

        using (var kept = BuildLock.AcquireIsolated(repo.Root, workerKey: null, largeArtifactsThresholdBytes: threshold))
            Assert.True(kept.IsHeld);
        Assert.True(Directory.Exists(aged), "a five-hour-old slot survives at the 24-hour age");

        MakeArtifactsFile(repo, "bulk", "bulk.bin", 8192);
        using (var pruned = BuildLock.AcquireIsolated(repo.Root, workerKey: null, largeArtifactsThresholdBytes: threshold))
            Assert.True(pruned.IsHeld);
        Assert.False(Directory.Exists(aged), "past the large-artifacts threshold the shared age is 4 hours");
    }

    [Fact]
    public void Artifacts_size_threshold_counts_files_under_every_slot()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Lib.csproj"] = "<Project />" });
        var parent = Path.Combine(repo.Root.StateDirectory, "artifacts");
        Assert.False(BuildLock.ArtifactsSizeExceeds(parent, thresholdBytes: 4));

        MakeArtifactsFile(repo, "slot-a", "a.bin", 4096);
        Assert.False(BuildLock.ArtifactsSizeExceeds(parent, thresholdBytes: 6000));

        MakeArtifactsFile(repo, "slot-b", "b.bin", 4096);
        Assert.True(BuildLock.ArtifactsSizeExceeds(parent, thresholdBytes: 6000));
    }

    /// <summary>One budget from round gigabytes, with no active slots and no pressure.</summary>
    private static BuildProcessBudget Budget(long total, long available, int processors) =>
        BuildProcessBudget.Compute(Snapshot(total: total, load: total - available, available: available), OsMemoryPressure.None, processors, activeSlots: 0);

    /// <summary>One memory snapshot in bytes.</summary>
    private static OsMemorySnapshot Snapshot(long total, long load, long available) => new(load, total, available);

    /// <summary>Acquires a gate in <paramref name="dir"/> reporting roomy memory on <paramref name="processors"/> processors.</summary>
    private static Task<BuildAdmissionGate> AcquireAsync(string dir, int processors) =>
        BuildAdmissionGate.AcquireAsync(
            dir,
            () => Snapshot(total: 16 * Gb, load: 1 * Gb, available: 15 * Gb),
            () => OsMemoryPressure.None,
            processorCount: processors,
            memoryRefusalWait: TimeSpan.FromSeconds(120),
            onWait: null,
            delayAsync: null,
            CancellationToken.None);

    /// <summary>An empty slots folder in a fresh temp directory, for one gate test.</summary>
    private static string NewSlotsDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"fuse-build-slots-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>Deletes <paramref name="dir"/> and its parent temp entry when present.</summary>
    private static void DeleteDirectory(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>An unheld slot folder aged <paramref name="age"/> under the repository's artifacts folder.</summary>
    private static string MakeAgedSlot(FixtureRepo repo, string name, TimeSpan age)
    {
        var slot = Path.Combine(repo.Root.StateDirectory, "artifacts", name);
        Directory.CreateDirectory(slot);
        File.WriteAllText(Path.Combine(slot, "Lib.dll"), "output");
        File.WriteAllText(Path.Combine(slot, "artifacts.lock"), "");
        Directory.SetLastWriteTimeUtc(slot, DateTime.UtcNow - age);
        return slot;
    }

    /// <summary>A byte file of <paramref name="byteCount"/> bytes under slot <paramref name="slotName"/>.</summary>
    private static void MakeArtifactsFile(FixtureRepo repo, string slotName, string fileName, int byteCount)
    {
        var slot = Path.Combine(repo.Root.StateDirectory, "artifacts", slotName);
        Directory.CreateDirectory(slot);
        File.WriteAllBytes(Path.Combine(slot, fileName), new byte[byteCount]);
    }
}
