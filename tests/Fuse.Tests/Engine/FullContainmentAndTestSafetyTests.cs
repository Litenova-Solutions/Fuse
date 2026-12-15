using System.Globalization;
using System.Security.Cryptography;
using Fuse.Dotnet.Build;
using Fuse.Dotnet.Processes;
using Fuse.Engine.Build;
using Fuse.Operations.Build;
using Fuse.Operations.Build.Admission;
using Fuse.Operations.Test;
using Fuse.Telemetry;
using Fuse.Testing.Caching;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Engine;

/// <summary>
///     Every build and test host path is gated and contained: non-isolated builds take a machine-wide slot and
///     run under shared containment without losing their build servers, test slots carry the soft and hard
///     bytes their hosts run under, both gates refuse on one 120-second deadline for either low band, the
///     settled-mtime rule keeps a fresh rewrite from being answered by a kept hash, and the dynamic test map
///     stays consistent while recording and resolving run at the same time.
/// </summary>
public class FullContainmentAndTestSafetyTests
{
    private const long Gb = 1024L * 1024 * 1024;

    private static OsMemorySnapshot Snapshot(long total, long load, long available) => new(load, total, available);

    private static OsMemorySnapshot Roomy64() => Snapshot(64 * Gb, 4 * Gb, 60 * Gb);

    [Fact]
    public void Build_and_test_gates_share_the_same_120_second_refusal_deadline()
    {
        Assert.Equal(TimeSpan.FromSeconds(120), BuildAdmissionGate.MemoryRefusalWait);
        Assert.Equal(BuildAdmissionGate.MemoryRefusalWait, TestAdmissionGate.MemoryWaitTimeout);
    }

    [Fact]
    public async Task Build_gate_refuses_in_the_middle_band_after_the_refusal_wait()
    {
        var dir = NewTempDirectory("fuse-build-gate-middle-");
        try
        {
            var reserve = OsMemoryReader.ComputeReserveBytes(16 * Gb);
            var middleAvailable = reserve * 3 / 4;
            Assert.True(middleAvailable >= reserve / 2, "the chosen band sits between half the reserve and the reserve");

            var refused = await BuildAdmissionGate.AcquireAsync(
                dir,
                () => Snapshot(total: 16 * Gb, load: 16 * Gb - middleAvailable, available: middleAvailable),
                () => OsMemoryPressure.None,
                processorCount: 32,
                memoryRefusalWait: TimeSpan.FromMilliseconds(300),
                onWait: null,
                delayAsync: (_, _) => Task.CompletedTask,
                CancellationToken.None);

            Assert.False(refused.IsHeld);
            Assert.True(refused.IsRefused);
            Assert.Contains("not enough free memory", refused.Refusal, StringComparison.Ordinal);
            refused.Dispose();
        }
        finally
        {
            DeleteDirectory(dir);
        }
    }

    [Fact]
    public async Task Build_gate_retry_rounds_find_the_slot_a_holder_releases()
    {
        var dir = NewTempDirectory("fuse-build-gate-retry-");
        var holders = new List<FileStream>();
        try
        {
            for (var slot = 0; slot < 8; slot++)
                holders.Add(new FileStream(Path.Combine(dir, $"slot-{slot}.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));

            var acquiring = BuildAdmissionGate.AcquireAsync(
                dir,
                () => Snapshot(total: 16 * Gb, load: 1 * Gb, available: 15 * Gb),
                () => OsMemoryPressure.None,
                processorCount: 32,
                memoryRefusalWait: TimeSpan.FromSeconds(120),
                onWait: null,
                delayAsync: null,
                CancellationToken.None);
            await Task.Delay(TimeSpan.FromMilliseconds(150), TestContext.Current.CancellationToken);
            holders[5].Dispose();
            holders.RemoveAt(5);

            var finished = await Task.WhenAny(acquiring, Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            Assert.Same(acquiring, finished);
            var gate = await acquiring;
            Assert.True(gate.IsHeld);
            Assert.Equal(5, gate.SlotIndex);
            gate.Dispose();
        }
        finally
        {
            foreach (var holder in holders)
                holder.Dispose();
            DeleteDirectory(dir);
        }
    }

    [Fact]
    public async Task A_held_test_slot_carries_containment_bytes_and_launch_options()
    {
        var dir = NewTempDirectory("fuse-test-slot-bytes-");
        try
        {
            var slot = await TestAdmissionGate.AcquireAsync(
                dir, 32, () => Roomy64(), () => OsMemoryPressure.None, () => false,
                onWait: null, waitTimeout: null, pollDelay: TimeSpan.FromMilliseconds(10), CancellationToken.None);
            Assert.NotNull(slot);
            Assert.True(slot.IsHeld);
            Assert.True(slot.SoftBytes > 0);
            Assert.True(slot.HardBytes > slot.SoftBytes);

            var launch = slot.LaunchOptions();
            Assert.Equal(slot.HardBytes, launch.MemoryMaxBytes);
            Assert.Equal(slot.SoftBytes, launch.MemoryHighBytes);
            Assert.Equal(
                slot.HardBytes.ToString(CultureInfo.InvariantCulture),
                launch.EnvironmentOverrides?["DOTNET_GCHeapHardLimit"]);
            slot.Dispose();
        }
        finally
        {
            DeleteDirectory(dir);
        }
    }

    [Fact]
    public async Task An_unheld_test_slot_still_carries_containment_bytes()
    {
        var dir = NewTempDirectory("fuse-test-slot-unheld-");
        try
        {
            var blocker = Path.Combine(dir, "not-a-directory");
            File.WriteAllText(blocker, "");
            var slot = await TestAdmissionGate.AcquireAsync(
                blocker, 8, () => Roomy64(), () => OsMemoryPressure.None, () => false,
                onWait: null, waitTimeout: null, pollDelay: TimeSpan.FromMilliseconds(10), CancellationToken.None);
            Assert.NotNull(slot);
            Assert.False(slot.IsHeld);
            Assert.Contains("could not be opened", slot.Reason, StringComparison.Ordinal);
            Assert.True(slot.HardBytes > 0);
            Assert.True(slot.SoftBytes > 0 && slot.SoftBytes < slot.HardBytes);
            Assert.Equal(slot.HardBytes, slot.LaunchOptions().MemoryMaxBytes);
            slot.Dispose();
        }
        finally
        {
            DeleteDirectory(dir);
        }
    }

    [Fact]
    public void Contained_build_launch_options_keep_build_servers_while_isolated_ones_disable_them()
    {
        var budget = BuildProcessBudget.Compute(Roomy64(), OsMemoryPressure.None, 32, activeSlots: 0);

        var contained = BuildAdmissionGate.ContainedLaunchOptions(budget);
        Assert.Equal(budget.HardContainmentBytes, contained.MemoryMaxBytes);
        Assert.True(contained.MemoryHighBytes is > 0 && contained.MemoryHighBytes <= contained.MemoryMaxBytes);
        Assert.False(contained.EnvironmentOverrides?.ContainsKey("DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER") ?? true);
        Assert.Equal(
            budget.HardContainmentBytes.ToString(CultureInfo.InvariantCulture),
            contained.EnvironmentOverrides?["DOTNET_GCHeapHardLimit"]);

        var isolated = BuildAdmissionGate.LaunchOptions(budget);
        Assert.Equal("1", isolated.EnvironmentOverrides?["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"]);
        Assert.Equal("1", isolated.EnvironmentOverrides?["MSBUILDDISABLENODEREUSE"]);
    }

    [Fact]
    public void Coalesced_launch_options_come_from_the_shared_containment()
    {
        var mem = Roomy64();
        var options = CoalescedBuildCoordinator.LaunchOptions(mem);
        var heap = CoalescedBuildCoordinator.ChildHeapHardLimitBytes(mem);
        Assert.Equal(Math.Min(16 * Gb, heap * 2), options.MemoryMaxBytes);
        Assert.True(options.MemoryHighBytes is > 0 && options.MemoryHighBytes <= options.MemoryMaxBytes);
        Assert.Equal(heap.ToString(CultureInfo.InvariantCulture), options.EnvironmentOverrides?["DOTNET_GCHeapHardLimit"]);
        Assert.Equal("1", options.EnvironmentOverrides?["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"]);
    }

    [Fact]
    public void Slice_hash_rehashes_a_same_length_rewrite_inside_the_settled_window()
    {
        var dir = NewTempDirectory("fuse-slice-settled-");
        try
        {
            var cache = new SliceTestCache(Path.Combine(dir, "state"));
            var path = Path.Combine(dir, "input.bin");
            File.WriteAllText(path, "aaaa");
            var first = cache.HashFile(path);
            Assert.Equal(ExpectedHash("aaaa"), first);

            File.WriteAllText(path, "bbbb");
            var second = cache.HashFile(path);
            Assert.Equal(ExpectedHash("bbbb"), second);
            Assert.NotEqual(first, second);

            var settled = DateTime.UtcNow.AddSeconds(-10);
            File.SetLastWriteTimeUtc(path, settled);
            Assert.Equal(second, cache.HashFile(path));
            var settledStamp = File.GetLastWriteTimeUtc(path);
            File.WriteAllText(path, "cccc");
            File.SetLastWriteTimeUtc(path, settledStamp);
            Assert.Equal(second, cache.HashFile(path));
        }
        finally
        {
            DeleteDirectory(dir);
        }
    }

    [Fact]
    public async Task Dynamic_map_resolvers_stay_consistent_while_recording_runs()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Lib.csproj"] = "<Project />" });
        var dir = NewTempDirectory("fuse-dynamic-map-");
        try
        {
            var map = new DynamicTestMap(Path.Combine(dir, "state"));
            map.RecordMappings(
                "Tests/Tests.csproj", repo.Root, methodToTests: null,
                typeToTests: new Dictionary<string, IReadOnlyCollection<string>> { ["Ns.Type0"] = ["TestA"] },
                fileToTests: null);
            Assert.True(map.TryResolveForType("Ns.Type0", null, repo.Root, out var seeded));
            Assert.Contains("Tests/Tests.csproj", seeded.Keys);

            var workers = new List<Task>();
            for (var w = 0; w < 4; w++)
            {
                var writer = w;
                workers.Add(Task.Run(() =>
                {
                    for (var i = 0; i < 100; i++)
                    {
                        map.RecordMappings(
                            "Tests/Tests.csproj", repo.Root, methodToTests: null,
                            typeToTests: new Dictionary<string, IReadOnlyCollection<string>> { [$"Ns.Type{(writer + i) % 8}"] = [$"Test{(writer + i) % 8}"] },
                            fileToTests: null);
                    }
                }, TestContext.Current.CancellationToken));
                workers.Add(Task.Run(() =>
                {
                    for (var i = 0; i < 100; i++)
                        map.TryResolveForType($"Ns.Type{i % 8}", null, repo.Root, out _);
                }, TestContext.Current.CancellationToken));
            }

            await Task.WhenAll(workers);
            Assert.True(map.TryResolveForType("Ns.Type0", null, repo.Root, out _));
        }
        finally
        {
            DeleteDirectory(dir);
        }
    }

    [Fact]
    public void Results_directory_name_is_a_full_32_character_guid()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Lib.csproj"] = "<Project />" });
        var name = Path.GetFileName(DotnetTestRunner.ResultsDirectoryFor(repo.Root));
        Assert.Equal(32, name.Length);
        Assert.True(name.All(Uri.IsHexDigit), name);
    }

    [Theory]
    [InlineData("-pVersion=1.0", true)]
    [InlineData("-p:Version=1.0", true)]
    [InlineData("-tRebuild", true)]
    [InlineData("-t:Rebuild", true)]
    [InlineData("-cRelease", true)]
    [InlineData("-tl:off", false)]
    [InlineData("-tl", false)]
    [InlineData("-clp:ErrorsOnly;NoSummary", false)]
    public void Glued_p_and_t_switches_are_custom_but_the_terminal_logger_is_not(string token, bool expected)
    {
        Assert.Equal(expected, BuildOperation.HasCustomMsBuildSwitch([token]));
    }

    [Fact]
    public void Full_memory_pressure_counts_as_tight()
    {
        var roomy = Roomy64();
        Assert.True(BuildOperation.MemoryTight(roomy, new OsMemoryPressure(0, 0, 5.0, 0)));
        Assert.False(BuildOperation.MemoryTight(roomy, new OsMemoryPressure(0, 0, 4.9, 0)));
    }

    [Fact]
    public void Test_map_files_filter_by_name_before_the_cap()
    {
        var dir = NewTempDirectory("fuse-test-maps-");
        try
        {
            for (var i = 0; i < 100; i++)
                File.WriteAllText(Path.Combine(dir, $"filler-{i:000}.tmp"), "x");
            File.WriteAllText(Path.Combine(dir, "runs.testmap.json"), "{}");
            var testResults = Path.Combine(dir, "TestResults");
            Directory.CreateDirectory(testResults);
            File.WriteAllText(Path.Combine(testResults, "more.test-map.txt"), "{}");

            var files = ShadowTestRunner.TestMapFiles(dir).Select(Path.GetFileName).ToList();
            Assert.Contains("runs.testmap.json", files);
            Assert.Contains("more.test-map.txt", files);
            Assert.True(files.Count <= 64);
        }
        finally
        {
            DeleteDirectory(dir);
        }
    }

    [Fact]
    public void Parallel_reuse_writes_leave_a_readable_record_and_no_temp_files()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Lib.csproj"] = "<Project />" });
        var stamp = ("treehash", "fullhash", "assetshash", 0);
        Parallel.For(0, 16, i =>
        {
            var runs = new List<(string Label, int ExitCode, double Seconds, IReadOnlyList<BuildDiagnostic> Errors, IReadOnlyList<BuildWarning> Warnings, int WarningsCount, IReadOnlyList<(string Command, List<string> Lines)> Commands, string? Times, string Tail, string? RestoreTarget)>
            {
                ($"build {i}", 0, 0.1, [], [], 0, [], null, "", null),
            };
            BuildResultsFile.WriteReuse(repo.Root, stamp, BuildResultsFile.WholeScope, [], [], ".", DateTime.UtcNow, runs, null, null);
        });

        Assert.NotNull(BuildResultsFile.ReadReuse(repo.Root));
        var leftovers = Directory.EnumerateFiles(repo.Root.StateDirectory).Where(f => f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.Empty(leftovers);
    }

    /// <summary>The SHA-256 hex of <paramref name="text"/> as the slice cache writes it.</summary>
    private static string ExpectedHash(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));

    /// <summary>A fresh temp directory with the given name prefix.</summary>
    private static string NewTempDirectory(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>Deletes <paramref name="dir"/> when present, ignoring a cleanup failure.</summary>
    private static void DeleteDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
