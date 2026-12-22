using Fuse.Dotnet.Processes;
using Fuse.Telemetry;
namespace Fuse.Tests.Unit;

public class MachineMemoryBudgetTests
{
    private const long Mb = 1024L * 1024;
    private const long Gb = 1024L * 1024 * 1024;

    [Fact]
    public void Engine_ceiling_matches_quarter_ram_clamped_and_honors_explicit_limit_and_fallback()
    {
        Assert.Equal(1 * Gb, MachineMemoryBudget.ResolveEngineCeilingBytes(0));
        Assert.Equal(1 * Gb, MachineMemoryBudget.ResolveEngineCeilingBytes(-1));
        Assert.Equal(768 * Mb, MachineMemoryBudget.ResolveEngineCeilingBytes(2 * Gb));
        Assert.Equal(4 * Gb, MachineMemoryBudget.ResolveEngineCeilingBytes(16 * Gb));
        Assert.Equal(8 * Gb, MachineMemoryBudget.ResolveEngineCeilingBytes(32 * Gb));
        Assert.Equal(16 * Gb, MachineMemoryBudget.ResolveEngineCeilingBytes(64 * Gb));
        Assert.Equal(32 * Gb, MachineMemoryBudget.ResolveEngineCeilingBytes(128 * Gb));
        Assert.Equal(3 * Gb, MachineMemoryBudget.ResolveEngineCeilingBytes(64 * Gb, activeEngineCount: 1, configuredHardLimit: 3 * Gb));
    }

    [Fact]
    public void Engine_ceiling_scales_down_when_multiple_engines_share_the_machine()
    {
        var one = MachineMemoryBudget.ResolveEngineCeilingBytes(32 * Gb, activeEngineCount: 1);
        var four = MachineMemoryBudget.ResolveEngineCeilingBytes(32 * Gb, activeEngineCount: 4);
        var many = MachineMemoryBudget.ResolveEngineCeilingBytes(32 * Gb, activeEngineCount: 64);

        Assert.Equal(8 * Gb, one);
        Assert.True(four < one);
        Assert.InRange(four, MachineMemoryBudget.MinEngineCeilingBytes, one);
        Assert.Equal(MachineMemoryBudget.MinEngineCeilingBytes, many);
    }

    [Fact]
    public void Combined_sidecar_budget_fits_small_ci_runners_and_caps_on_large_hosts()
    {
        var ci = MachineMemoryBudget.CombinedSidecarBudgetBytes(4 * Gb, 10 * Gb);
        Assert.InRange(ci, 512 * Mb, 2 * Gb);

        var large = MachineMemoryBudget.CombinedSidecarBudgetBytes(16 * Gb, 100 * Gb);
        Assert.Equal(6 * Gb, large);

        var tight = MachineMemoryBudget.CombinedSidecarBudgetBytes(4 * Gb, 512 * Mb);
        Assert.Equal(512 * Mb, tight);
    }

    [Fact]
    public void Atomic_engine_record_round_trips_five_columns_and_parses_legacy_four_columns()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"fuse-mem-record-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "engine.mem");
            var expected = new EngineMemoryRecord(12345, 512 * Mb, 900, 638900000000000000L, 128 * Mb);
            MachineMemoryBudget.AtomicWriteEngineRecord(path, expected);

            Assert.True(MachineMemoryBudget.TryParseEngineRecord(File.ReadAllText(path), out var parsed));
            Assert.Equal(expected, parsed);

            Assert.True(MachineMemoryBudget.TryParseEngineRecord("42\t1048576\t10\t1000", out var legacy));
            Assert.Equal(new EngineMemoryRecord(42, 1048576, 10, 1000, 0), legacy);

            Assert.False(MachineMemoryBudget.TryParseEngineRecord("", out _));
            Assert.False(MachineMemoryBudget.TryParseEngineRecord("bad\tline", out _));
            Assert.False(MachineMemoryBudget.TryParseEngineRecord("1\t-5\t0\t0\t0", out _));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData(4, 4, 32, 0)]
    [InlineData(8, 6, 32, 4)]
    [InlineData(12, 10, 32, 4)]
    [InlineData(16, 14, 32, 6)]
    [InlineData(32, 28, 32, 8)]
    [InlineData(64, 60, 32, 0)]
    [InlineData(128, 120, 64, 0)]
    public void Build_process_budget_never_oversubscribes_usable_ram(long totalGb, long availGb, int processors, int activeSlots)
    {
        var total = totalGb * Gb;
        var avail = availGb * Gb;
        var budget = BuildProcessBudget.Compute(
            new OsMemorySnapshot(total - avail, total, avail),
            OsMemoryPressure.None,
            processors,
            activeSlots);
        var usable = Math.Max(0, total - budget.ReserveBytes);
        var combinedHard = budget.HardContainmentBytes * budget.MaxConcurrentBuilds;

        Assert.True(
            combinedHard <= Math.Max(budget.HardContainmentBytes, usable),
            $"HardContainmentBytes ({budget.HardContainmentBytes}) * MaxConcurrentBuilds ({budget.MaxConcurrentBuilds}) = {combinedHard} exceeded usable {usable}");
    }

    [Fact]
    public async Task ProcessRunner_truncates_output_at_configured_limit_and_drains_child()
    {
        var (file, args) = OperatingSystem.IsWindows()
            ? ("cmd.exe", new[] { "/c", "for /L %i in (1,1,200) do @echo 0123456789abcdef0123456789abcdef" })
            : ("/bin/sh", new[] { "-c", "i=0; while [ $i -lt 200 ]; do echo 0123456789abcdef0123456789abcdef; i=$((i+1)); done" });

        var options = new ProcessLaunchOptions(MaxCapturedOutputBytes: 256);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var result = await ProcessRunner.RunAsync(file, args, Environment.CurrentDirectory, null, options, cts.Token);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(ProcessRunner.TruncationMarker, result.Output);
        Assert.True(result.Output.Length < 512, $"expected truncated output under 512 chars, got {result.Output.Length}");
    }

    [Fact]
    public async Task ProcessRunner_scrubs_node_variables_when_requested_but_keeps_explicit_overrides()
    {
        var priorOptions = Environment.GetEnvironmentVariable("NODE_OPTIONS");
        var priorPath = Environment.GetEnvironmentVariable("NODE_PATH");
        try
        {
            Environment.SetEnvironmentVariable("NODE_OPTIONS", "--max-old-space-size=123");
            Environment.SetEnvironmentVariable("NODE_PATH", "/tmp/fake-node-path");

            var (file, args) = OperatingSystem.IsWindows()
                ? ("cmd.exe", new[] { "/c", "echo OPT=%NODE_OPTIONS% PATH=%NODE_PATH%" })
                : ("/bin/sh", new[] { "-c", "printf 'OPT=%s PATH=%s\n' \"$NODE_OPTIONS\" \"$NODE_PATH\"" });

            var scrubbed = new ProcessLaunchOptions(ScrubNodeVariables: true);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var result = await ProcessRunner.RunAsync(file, args, Environment.CurrentDirectory, null, scrubbed, cts.Token);

            Assert.Equal(0, result.ExitCode);
            Assert.DoesNotContain("--max-old-space-size=123", result.Output);
            Assert.DoesNotContain("/tmp/fake-node-path", result.Output);

            var withOverride = new ProcessLaunchOptions(
                EnvironmentOverrides: new Dictionary<string, string> { ["NODE_OPTIONS"] = "--max-old-space-size=512" },
                ScrubNodeVariables: true);
            var overrideResult = await ProcessRunner.RunAsync(file, args, Environment.CurrentDirectory, null, withOverride, cts.Token);

            Assert.Equal(0, overrideResult.ExitCode);
            Assert.Contains("--max-old-space-size=512", overrideResult.Output);
            Assert.DoesNotContain("/tmp/fake-node-path", overrideResult.Output);
        }
        finally
        {
            Environment.SetEnvironmentVariable("NODE_OPTIONS", priorOptions);
            Environment.SetEnvironmentVariable("NODE_PATH", priorPath);
        }
    }
}
