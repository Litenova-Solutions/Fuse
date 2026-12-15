using Fuse.Check.Sessions;
using Fuse.Dotnet.Processes;
using Fuse.Identity;
using Fuse.Operations.Build.Admission;
using Fuse.Telemetry;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Pressure;

/// <summary>
///     Real memory pressure: on a Linux host where <c>systemd-run --user --scope</c> answers, a child
///     that allocates past its cgroup v2 <c>MemoryMax</c> is killed with exit 137, the contained-kill
///     message names only the child tree, and the admission slot is free for the next build. Where the
///     probe does not answer (Windows, macOS, an unprivileged container), the same assertions run
///     against the containment helper and the budget arithmetic, so every CI operating system proves
///     the logic without a false failure. A 256 MB heap hard limit sheds every derived cap to its
///     floor and still admits two hundred fifty-six sessions.
/// </summary>
public class RealCgroupAndHeapTests
{
    private const long Mb = 1024L * 1024;
    private const long Gb = 1024L * 1024 * 1024;

    /// <summary>The constrained heap hard limit the shed cases run under, in bytes: 256 MB.</summary>
    private const long ConstrainedHeapBytes = 256 * Mb;

    [Fact]
    public void Exit_137_is_the_contained_kill_and_its_message_names_only_the_child_tree()
    {
        Assert.True(BuildContainment.IsOutOfMemoryExit(BuildContainment.OutOfMemoryExitCode));
        Assert.Equal(137, BuildContainment.OutOfMemoryExitCode);
        Assert.False(BuildContainment.IsOutOfMemoryExit(1));
        Assert.False(BuildContainment.IsOutOfMemoryExit(0));

        var message = BuildContainment.DescribeMemoryLimitExit(137, output: "", memoryMaxBytes: ConstrainedHeapBytes);
        Assert.NotNull(message);
        Assert.Contains("child process was terminated for exceeding its memory limit", message, StringComparison.Ordinal);
        Assert.Contains($"({ConstrainedHeapBytes} bytes)", message, StringComparison.Ordinal);
        Assert.Contains("only that build tree was stopped, the host machine was not affected", message, StringComparison.Ordinal);

        Assert.True(BuildContainment.LooksLikeOutOfMemory("kernel: Killed process 4242 (dotnet) total-vm:900000kB"));
        Assert.True(BuildContainment.LooksLikeOutOfMemory("System.OutOfMemoryException: insufficient memory"));
        Assert.False(BuildContainment.LooksLikeOutOfMemory("build succeeded"));
        Assert.Null(BuildContainment.DescribeMemoryLimitExit(1, "build succeeded"));
        Assert.Null(BuildContainment.DescribeMemoryLimitExit(0, null));
    }

    [Fact]
    public void The_systemd_wrap_carries_memory_high_max_and_swap_off_and_bounds_clamp()
    {
        var (fileName, arguments) = BuildContainment.WrapWithSystemdRun("dotnet", ["build", "Lib.csproj"], 128 * Mb, ConstrainedHeapBytes);

        Assert.Equal("systemd-run", fileName);
        Assert.Contains("--user", arguments);
        Assert.Contains("--scope", arguments);
        Assert.Contains($"MemoryHigh={128 * Mb}", arguments);
        Assert.Contains($"MemoryMax={ConstrainedHeapBytes}", arguments);
        Assert.Contains("MemorySwapMax=0", arguments);
        Assert.Contains("--", arguments);
        Assert.Contains("dotnet", arguments);
        Assert.Contains("Lib.csproj", arguments);

        var (soft, hard) = BuildContainment.NormalizeMemoryBounds(512 * Mb, ConstrainedHeapBytes);
        Assert.Equal(ConstrainedHeapBytes, hard);
        Assert.Equal(ConstrainedHeapBytes, soft);

        var (unsetSoft, unsetHard) = BuildContainment.NormalizeMemoryBounds(0, -1);
        Assert.Null(unsetSoft);
        Assert.Null(unsetHard);
    }

    [Fact]
    public void Launch_options_pin_the_gc_heap_to_the_hard_ceiling_without_overriding_the_caller()
    {
        var pinned = BuildContainment.CreateLaunchOptions(
            128 * Mb, ConstrainedHeapBytes,
            environmentOverrides: null,
            systemdRunAvailable: false, isLinux: true, isWindows: false);
        Assert.Equal(ConstrainedHeapBytes.ToString(System.Globalization.CultureInfo.InvariantCulture), pinned.EnvironmentOverrides!["DOTNET_GCHeapHardLimit"]);
        Assert.Null(pinned.WrapCommand);

        var callerPinned = BuildContainment.CreateLaunchOptions(
            128 * Mb, ConstrainedHeapBytes,
            environmentOverrides: new Dictionary<string, string> { ["COMPlus_GCHeapHardLimit"] = "12345" },
            systemdRunAvailable: false, isLinux: true, isWindows: false);
        Assert.Equal("12345", callerPinned.EnvironmentOverrides!["COMPlus_GCHeapHardLimit"]);
        Assert.False(callerPinned.EnvironmentOverrides.ContainsKey("DOTNET_GCHeapHardLimit"));

        var wrapped = BuildContainment.CreateLaunchOptions(
            128 * Mb, ConstrainedHeapBytes,
            environmentOverrides: null,
            systemdRunAvailable: true, isLinux: true, isWindows: false);
        Assert.NotNull(wrapped.WrapCommand);
        var (fileName, _) = wrapped.WrapCommand!("dotnet", ["build"]);
        Assert.Equal("systemd-run", fileName);
    }

    [Fact]
    public async Task A_real_cgroup_memory_max_kills_only_the_child_and_frees_the_slot()
    {
        Assert.SkipUnless(
            OperatingSystem.IsLinux() && BuildContainment.IsSystemdRunAvailable(),
            "no user systemd scope on this host; the containment helper cases above prove the same logic");
        AssertNodeOnPath();

        var slots = Path.Combine(Path.GetTempPath(), "fuse-pressure-slots-" + Guid.NewGuid().ToString("N"));
        try
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            static OsMemorySnapshot HealthyMemory() => new(4 * Gb, 16 * Gb, 12 * Gb);
            static OsMemoryPressure HealthyPressure() => new(0, 0, 0, 0);
            var gate = await BuildAdmissionGate.AcquireAsync(
                slots,
                HealthyMemory,
                HealthyPressure,
                processorCount: 4,
                memoryRefusalWait: TimeSpan.FromSeconds(5),
                onWait: null,
                delayAsync: null,
                cancellationToken);
            Assert.True(gate.IsHeld, $"no build slot was free to hold ({gate.Refusal ?? gate.Reason})");

            // The hog touches 512 MB of pages under a 128 MB MemoryMax: the kernel kills the scope
            // tree, never the host, and systemd-run answers 137.
            var options = BuildContainment.CreateLaunchOptions(64 * Mb, 128 * Mb);
            var hog = await ProcessRunner.RunAsync(
                "node",
                ["-e", "const b = Buffer.alloc(512 * 1024 * 1024); for (let i = 0; i < b.length; i += 4096) b[i] = 1; setTimeout(() => {}, 30000);"],
                Path.GetTempPath(),
                TimeSpan.FromSeconds(60),
                options,
                cancellationToken);
            Assert.Equal(137, hog.ExitCode);
            var message = BuildContainment.DescribeMemoryLimitExit(hog, 128 * Mb);
            Assert.NotNull(message);
            Assert.Contains("only that build tree was stopped", message, StringComparison.Ordinal);

            // Releasing the admission slot frees it for the next build: the OS held the slot file,
            // so dispose alone must return it.
            var slotIndex = gate.SlotIndex;
            gate.Dispose();
            Assert.Equal(0, BuildAdmissionGate.CountActiveSlots(slots));

            var next = await BuildAdmissionGate.AcquireAsync(
                slots,
                HealthyMemory,
                HealthyPressure,
                processorCount: 4,
                memoryRefusalWait: TimeSpan.FromSeconds(5),
                onWait: null,
                delayAsync: null,
                cancellationToken);
            try
            {
                Assert.True(next.IsHeld, $"the slot was not freed after the contained kill ({next.Refusal ?? next.Reason})");
                Assert.Equal(slotIndex, next.SlotIndex);
            }
            finally
            {
                next.Dispose();
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(slots))
                    Directory.Delete(slots, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    [Fact]
    public async Task A_child_under_a_256mb_heap_hard_limit_still_runs()
    {
        var options = new ProcessLaunchOptions(
            EnvironmentOverrides: new Dictionary<string, string> { ["DOTNET_GCHeapHardLimit"] = ConstrainedHeapBytes.ToString(System.Globalization.CultureInfo.InvariantCulture) });
        var result = await ProcessRunner.RunAsync(
            "dotnet",
            ["--version"],
            Path.GetTempPath(),
            TimeSpan.FromSeconds(60),
            options,
            TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(".", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_256mb_heap_hard_limit_sheds_every_derived_cap_to_its_floor()
    {
        var ceiling = MachineMemoryBudget.ResolveEngineCeilingBytes(16 * Gb, activeEngineCount: 1, configuredHardLimit: ConstrainedHeapBytes);
        Assert.Equal(ConstrainedHeapBytes, ceiling);

        Assert.Equal(PlanLimits.MinSessionViews, PlanLimits.SessionViewsCap(ceiling));
        Assert.Equal(PlanLimits.MinKeptAnswers, PlanLimits.KeptAnswersCap(ceiling));
        Assert.Equal(PlanLimits.MinSliceTestCacheEntries, PlanLimits.SliceTestCacheCap(ceiling));
        Assert.Equal(512 * Mb, MachineMemoryBudget.CombinedSidecarBudgetBytes(ceiling, 64 * Gb));

        // With available memory at or under the reserve, admission clamps to one build however
        // many cores ask, and elevated PSI stalls clamp the same way on a roomy machine.
        var squeezed = BuildProcessBudget.Compute(
            new OsMemorySnapshot(LoadBytes: 4 * Gb - 100 * Mb, TotalBytes: 4 * Gb, AvailableBytes: 100 * Mb),
            OsMemoryPressure.None,
            processorCount: 32,
            activeSlots: 0);
        Assert.Equal(1, squeezed.MaxConcurrentBuilds);
        Assert.True(squeezed.HardContainmentBytes * squeezed.MaxConcurrentBuilds <= 4 * Gb - squeezed.ReserveBytes + squeezed.HardContainmentBytes);

        var stalled = BuildProcessBudget.Compute(
            new OsMemorySnapshot(LoadBytes: 8 * Gb, TotalBytes: 64 * Gb, AvailableBytes: 56 * Gb),
            new OsMemoryPressure(SomeAvg10: 20.0, SomeAvg60: 20.0, FullAvg10: 6.0, FullAvg60: 6.0),
            processorCount: 32,
            activeSlots: 0);
        Assert.Equal(1, stalled.MaxConcurrentBuilds);
        Assert.True(BuildProcessBudget.IsMemoryExhausted(
            new OsMemorySnapshot(LoadBytes: 8 * Gb, TotalBytes: 64 * Gb, AvailableBytes: 56 * Gb),
            new OsMemoryPressure(SomeAvg10: 20.0, SomeAvg60: 20.0, FullAvg10: 6.0, FullAvg60: 6.0)));
    }

    [Fact]
    public void Two_hundred_fifty_six_sessions_still_register_when_ram_is_constrained()
    {
        // Degradation under a 256 MB ceiling sheds derived caches to their floors; it never refuses
        // the sessions themselves while the live bound (512) still has room.
        var ceiling = MachineMemoryBudget.ResolveEngineCeilingBytes(8 * Gb, activeEngineCount: 256, configuredHardLimit: ConstrainedHeapBytes);
        Assert.Equal(ConstrainedHeapBytes, ceiling);
        Assert.Equal(PlanLimits.MinSessionViews, PlanLimits.SessionViewsCap(ceiling));

        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["README.md"] = "constrained\n",
        });
        using var sessions = new SessionEdits(repo.Root, file: null, registrationsFile: null);
        sessions.BeginRegistrations(Enumerable.Range(0, 256)
            .Select(i => new SessionEdits.RegistrationSpec($"c{i}", [$"Lib/File{i}.cs"]))
            .ToArray());

        Assert.Equal(256, sessions.LiveRegistrations().Count);
        Assert.Equal(SessionId.MaxLiveRegistrations, PlanLimits.MaxLiveRegistrations);
    }

    /// <summary>Skips the current test unless <c>node</c> is on PATH.</summary>
    private static void AssertNodeOnPath()
    {
        var pathVariable = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var found = pathVariable
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(dir => File.Exists(Path.Combine(dir, OperatingSystem.IsWindows() ? "node.exe" : "node")));
        Assert.SkipUnless(found, "node is not on PATH; the real cgroup test needs node to allocate");
    }
}
