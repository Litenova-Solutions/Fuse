using System.ComponentModel;
using System.Diagnostics;
using Fuse.Dotnet.Processes;
using Fuse.Operations.Build.Admission;
namespace Fuse.Tests.Unit;

public class BuildContainmentTests
{
    private const long Gb = 1024L * 1024 * 1024;

    [Fact]
    public void NormalizeMemoryBounds_clamps_soft_to_hard_and_drops_non_positive_bounds()
    {
        Assert.Equal((null, null), BuildContainment.NormalizeMemoryBounds(null, null));
        Assert.Equal((null, null), BuildContainment.NormalizeMemoryBounds(0, -1));
        Assert.Equal((2 * Gb, 4 * Gb), BuildContainment.NormalizeMemoryBounds(2 * Gb, 4 * Gb));
        Assert.Equal((4 * Gb, 4 * Gb), BuildContainment.NormalizeMemoryBounds(9 * Gb, 4 * Gb));
        Assert.Equal((2 * Gb, null), BuildContainment.NormalizeMemoryBounds(2 * Gb, null));
        Assert.Equal((null, 4 * Gb), BuildContainment.NormalizeMemoryBounds(null, 4 * Gb));
    }

    [Fact]
    public void WrapWithSystemdRun_builds_scope_command_with_both_bounds_and_no_swap()
    {
        var (fileName, arguments) = BuildContainment.WrapWithSystemdRun("dotnet", ["build", "-m:2"], 2 * Gb, 4 * Gb);

        Assert.Equal("systemd-run", fileName);
        Assert.Equal(
            [
                "--user", "--scope", "--quiet", "--collect",
                "-p", $"MemoryHigh={2 * Gb}",
                "-p", $"MemoryMax={4 * Gb}",
                "-p", "MemorySwapMax=0", "--", "dotnet", "build", "-m:2",
            ],
            arguments);
    }

    [Fact]
    public void WrapWithSystemdRun_omits_unset_bounds_and_clamps_soft_to_hard()
    {
        var (softOnlyFile, softOnlyArgs) = BuildContainment.WrapWithSystemdRun("dotnet", ["build"], 2 * Gb, null);
        Assert.Equal("systemd-run", softOnlyFile);
        Assert.Contains($"MemoryHigh={2 * Gb}", softOnlyArgs);
        Assert.DoesNotContain(softOnlyArgs, a => a.StartsWith("MemoryMax=", StringComparison.Ordinal));
        Assert.Contains("MemorySwapMax=0", softOnlyArgs);

        var (_, hardOnlyArgs) = BuildContainment.WrapWithSystemdRun("dotnet", ["build"], null, 4 * Gb);
        Assert.DoesNotContain(hardOnlyArgs, a => a.StartsWith("MemoryHigh=", StringComparison.Ordinal));
        Assert.Contains($"MemoryMax={4 * Gb}", hardOnlyArgs);

        var (_, clampedArgs) = BuildContainment.WrapWithSystemdRun("dotnet", ["build"], 9 * Gb, 4 * Gb);
        Assert.Contains($"MemoryHigh={4 * Gb}", clampedArgs);
        Assert.Contains($"MemoryMax={4 * Gb}", clampedArgs);
    }

    [Fact]
    public void CreateLaunchOptions_linux_available_wraps_and_sets_gc_heap_hard_limit()
    {
        var options = BuildContainment.CreateLaunchOptions(
            2 * Gb, 4 * Gb, environmentOverrides: null,
            systemdRunAvailable: true, isLinux: true, isWindows: false);

        Assert.Equal(2 * Gb, options.MemoryHighBytes);
        Assert.Equal(4 * Gb, options.MemoryMaxBytes);
        Assert.Null(options.AttachContainment);
        Assert.Equal((4 * Gb).ToString(), options.EnvironmentOverrides?["DOTNET_GCHeapHardLimit"]);

        Assert.NotNull(options.WrapCommand);
        var (fileName, arguments) = options.WrapCommand!("dotnet", ["--version"]);
        Assert.Equal("systemd-run", fileName);
        Assert.Equal("--", arguments[^3]);
        Assert.Equal("dotnet", arguments[^2]);
        Assert.Equal("--version", arguments[^1]);
    }

    [Fact]
    public void CreateLaunchOptions_linux_unavailable_falls_back_to_direct_spawn_with_gc_limit()
    {
        var options = BuildContainment.CreateLaunchOptions(
            2 * Gb, 4 * Gb, environmentOverrides: null,
            systemdRunAvailable: false, isLinux: true, isWindows: false);

        Assert.Null(options.WrapCommand);
        Assert.Null(options.AttachContainment);
        Assert.Equal(2 * Gb, options.MemoryHighBytes);
        Assert.Equal(4 * Gb, options.MemoryMaxBytes);
        Assert.Equal((4 * Gb).ToString(), options.EnvironmentOverrides?["DOTNET_GCHeapHardLimit"]);
    }

    [Fact]
    public void CreateLaunchOptions_windows_attaches_job_object_and_never_wraps()
    {
        var options = BuildContainment.CreateLaunchOptions(
            2 * Gb, 4 * Gb, environmentOverrides: null,
            systemdRunAvailable: false, isLinux: false, isWindows: true);

        Assert.Null(options.WrapCommand);
        Assert.NotNull(options.AttachContainment);
        Assert.Equal((4 * Gb).ToString(), options.EnvironmentOverrides?["DOTNET_GCHeapHardLimit"]);
    }

    [Fact]
    public void CreateLaunchOptions_without_bounds_carries_only_the_caller_environment()
    {
        var environment = new Dictionary<string, string> { ["Custom"] = "1" };
        var options = BuildContainment.CreateLaunchOptions(
            null, null, environmentOverrides: environment,
            systemdRunAvailable: true, isLinux: true, isWindows: true);

        Assert.Null(options.MemoryHighBytes);
        Assert.Null(options.MemoryMaxBytes);
        Assert.Null(options.WrapCommand);
        Assert.Null(options.AttachContainment);
        Assert.Same(environment, options.EnvironmentOverrides);
    }

    [Fact]
    public void CreateLaunchOptions_soft_only_on_windows_does_not_attach_a_job_object()
    {
        var options = BuildContainment.CreateLaunchOptions(
            2 * Gb, null, environmentOverrides: null,
            systemdRunAvailable: false, isLinux: false, isWindows: true);

        Assert.Equal(2 * Gb, options.MemoryHighBytes);
        Assert.Null(options.MemoryMaxBytes);
        Assert.Null(options.AttachContainment);
        Assert.Null(options.EnvironmentOverrides);
    }

    [Fact]
    public void CreateLaunchOptions_respects_a_caller_pinned_gc_heap_hard_limit()
    {
        var environment = new Dictionary<string, string> { ["DOTNET_GCHeapHardLimit"] = "1073741824" };
        var options = BuildContainment.CreateLaunchOptions(
            2 * Gb, 4 * Gb, environmentOverrides: environment,
            systemdRunAvailable: false, isLinux: true, isWindows: false);

        Assert.Equal("1073741824", options.EnvironmentOverrides?["DOTNET_GCHeapHardLimit"]);
        Assert.Equal("1073741824", environment["DOTNET_GCHeapHardLimit"]);
    }

    [Fact]
    public void CreateLaunchOptions_copies_the_caller_environment_instead_of_mutating_it()
    {
        var environment = new Dictionary<string, string> { ["Custom"] = "1" };
        var options = BuildContainment.CreateLaunchOptions(
            null, 4 * Gb, environmentOverrides: environment,
            systemdRunAvailable: false, isLinux: true, isWindows: false);

        Assert.Equal("1", options.EnvironmentOverrides?["Custom"]);
        Assert.Equal((4 * Gb).ToString(), options.EnvironmentOverrides?["DOTNET_GCHeapHardLimit"]);
        Assert.False(environment.ContainsKey("DOTNET_GCHeapHardLimit"));
    }

    [Fact]
    public void ProbeSystemdRun_uses_the_scoped_memory_probe_command()
    {
        string? seenFile = null;
        string[]? seenArguments = null;
        var available = BuildContainment.ProbeSystemdRun((file, arguments) =>
        {
            seenFile = file;
            seenArguments = arguments;
            return 0;
        });

        Assert.True(available);
        Assert.Equal("systemd-run", seenFile);
        Assert.Equal(BuildContainment.CreateProbeArguments(), seenArguments);
        Assert.Contains("--scope", seenArguments!);
        Assert.Contains(seenArguments!, a => a.StartsWith("MemoryHigh=", StringComparison.Ordinal));
        Assert.Contains(seenArguments!, a => a.StartsWith("MemoryMax=", StringComparison.Ordinal));
    }

    [Fact]
    public void ProbeSystemdRun_non_zero_exit_and_throwing_runner_count_as_unavailable()
    {
        Assert.False(BuildContainment.ProbeSystemdRun((_, _) => 1));
        Assert.False(BuildContainment.ProbeSystemdRun((_, _) => throw new Win32Exception("no systemd-run")));
        Assert.False(BuildContainment.ProbeSystemdRun((_, _) => throw new IOException("no user session")));
    }

    [Fact]
    public void IsSystemdRunAvailable_is_cached_and_never_throws()
    {
        var first = BuildContainment.IsSystemdRunAvailable();
        var second = BuildContainment.IsSystemdRunAvailable();
        Assert.Equal(first, second);
        if (!OperatingSystem.IsLinux())
            Assert.False(first);
    }

    [Fact]
    public void TryAttachWindowsJobObject_without_a_process_or_hard_bound_is_null_on_every_host()
    {
        Assert.Null(BuildContainment.TryAttachWindowsJobObject(null, 4 * Gb));
        using var notStarted = new Process();
        Assert.Null(BuildContainment.TryAttachWindowsJobObject(notStarted, null));
        Assert.Null(BuildContainment.TryAttachWindowsJobObject(notStarted, 0));
    }

    [Fact]
    public void TryAttachWindowsJobObject_refuses_a_process_that_never_started_without_throwing()
    {
        // On Windows the started-process handle throws and the job is closed; off Windows the platform gate
        // answers first. Either way the caller falls back to direct execution with the GC heap hard limit.
        using var notStarted = new Process();
        Assert.Null(BuildContainment.CreateAttachContainment(4 * Gb)(notStarted));
    }

    [Fact]
    public void Job_object_limit_flags_are_the_win32_job_memory_and_kill_on_close_bits()
    {
        Assert.Equal(0x0000_0200u, BuildContainment.JobObjectLimitJobMemory);
        Assert.Equal(0x0000_2000u, BuildContainment.JobObjectLimitKillOnJobClose);
        Assert.Equal(0u, BuildContainment.JobObjectLimitJobMemory & BuildContainment.JobObjectLimitKillOnJobClose);
    }

    [Fact]
    public void IsOutOfMemoryExit_matches_only_exit_code_137()
    {
        Assert.True(BuildContainment.IsOutOfMemoryExit(137));
        Assert.False(BuildContainment.IsOutOfMemoryExit(0));
        Assert.False(BuildContainment.IsOutOfMemoryExit(1));
        Assert.False(BuildContainment.IsOutOfMemoryExit(-1));
        Assert.False(BuildContainment.IsOutOfMemoryExit(139));
    }

    [Fact]
    public void DescribeMemoryLimitExit_names_exit_137_and_the_hard_ceiling()
    {
        var message = BuildContainment.DescribeMemoryLimitExit(137, "", 4 * Gb);

        Assert.NotNull(message);
        Assert.Contains("memory limit", message);
        Assert.Contains("137", message);
        Assert.Contains((4 * Gb).ToString(), message);
        Assert.Contains("host machine was not affected", message);
    }

    [Fact]
    public void DescribeMemoryLimitExit_reads_an_out_of_memory_kill_from_output_without_a_ceiling()
    {
        var fromOutput = BuildContainment.DescribeMemoryLimitExit(
            1, "Killed process 4242 (dotnet) total-vm:9000000kB");
        Assert.NotNull(fromOutput);
        Assert.Contains("memory limit", fromOutput);

        var fromResult = BuildContainment.DescribeMemoryLimitExit(
            new ProcessResult(137, "System.OutOfMemoryException: boom"));
        Assert.NotNull(fromResult);
    }

    [Fact]
    public void DescribeMemoryLimitExit_is_null_for_an_ordinary_failure()
    {
        Assert.Null(BuildContainment.DescribeMemoryLimitExit(1, "error CS0246: type not found"));
        Assert.Null(BuildContainment.DescribeMemoryLimitExit(0, "build succeeded"));
        Assert.Null(BuildContainment.DescribeMemoryLimitExit(new ProcessResult(-1, "could not start dotnet")));
    }

    [Fact]
    public async Task CreateLaunchOptions_runs_a_child_process_under_containment_on_this_host()
    {
        var options = BuildContainment.CreateLaunchOptions(2 * Gb, 8 * Gb);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        var result = await ProcessRunner.RunAsync(
            "dotnet", ["--version"], Environment.CurrentDirectory, null, options, timeout.Token);

        Assert.Equal(0, result.ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(result.Output));
        Assert.Null(BuildContainment.DescribeMemoryLimitExit(result, 8 * Gb));
    }
}
