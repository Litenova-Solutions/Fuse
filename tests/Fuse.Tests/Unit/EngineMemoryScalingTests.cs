using System.Globalization;
using Fuse.Client;
using Fuse.Engine.Routing;
using Fuse.Engine.Scheduling;
using Fuse.Telemetry;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Unit;

/// <summary>
///     The engine heap hard limit and the per-engine memory ceiling scale with physical RAM, GC memory
///     conservation adapts to the machine size, machine load and kernel pressure shed progressively, and the
///     compacting collection past the ceiling runs at most once every five seconds.
/// </summary>
public class EngineMemoryScalingTests
{
    private const long Gb = 1024L * 1024 * 1024;

    [Fact]
    public void ComputeHeapHardLimitBytes_scales_with_physical_ram()
    {
        Assert.Equal(768L * 1024 * 1024, EngineLauncher.ComputeHeapHardLimitBytes(1 * Gb));
        Assert.Equal(768L * 1024 * 1024, EngineLauncher.ComputeHeapHardLimitBytes(3 * Gb));
        Assert.Equal(1 * Gb, EngineLauncher.ComputeHeapHardLimitBytes(4 * Gb));
        Assert.Equal(2 * Gb, EngineLauncher.ComputeHeapHardLimitBytes(8 * Gb));
        Assert.Equal(8 * Gb, EngineLauncher.ComputeHeapHardLimitBytes(32 * Gb));
        Assert.Equal(16 * Gb, EngineLauncher.ComputeHeapHardLimitBytes(64 * Gb));
        Assert.Equal((125 * Gb) / 4, EngineLauncher.ComputeHeapHardLimitBytes(125 * Gb));
        Assert.Equal(32 * Gb, EngineLauncher.ComputeHeapHardLimitBytes(128 * Gb));
        Assert.Equal(32 * Gb, EngineLauncher.ComputeHeapHardLimitBytes(256 * Gb));
    }

    [Fact]
    public void ComputeHeapHardLimitBytes_falls_back_to_1_GB_when_physical_ram_is_unknown()
    {
        Assert.Equal(1 * Gb, EngineLauncher.ComputeHeapHardLimitBytes(0));
        Assert.Equal(1 * Gb, EngineLauncher.ComputeHeapHardLimitBytes(-1));
    }

    [Fact]
    public void GcEnvironmentOverrides_adapts_gc_conserve_memory_to_physical_ram()
    {
        Assert.Equal("9", EngineLauncher.GcEnvironmentOverrides(_ => null, 8 * Gb)["DOTNET_GCConserveMemory"]);
        Assert.Equal("9", EngineLauncher.GcEnvironmentOverrides(_ => null, 16 * Gb)["DOTNET_GCConserveMemory"]);
        Assert.Equal("9", EngineLauncher.GcEnvironmentOverrides(_ => null, 0)["DOTNET_GCConserveMemory"]);
        Assert.Equal("5", EngineLauncher.GcEnvironmentOverrides(_ => null, 16 * Gb + 1)["DOTNET_GCConserveMemory"]);
        Assert.Equal("5", EngineLauncher.GcEnvironmentOverrides(_ => null, 24 * Gb)["DOTNET_GCConserveMemory"]);
        Assert.Equal("5", EngineLauncher.GcEnvironmentOverrides(_ => null, 32 * Gb - 1)["DOTNET_GCConserveMemory"]);
        Assert.False(EngineLauncher.GcEnvironmentOverrides(_ => null, 32 * Gb).ContainsKey("DOTNET_GCConserveMemory"));
        Assert.False(EngineLauncher.GcEnvironmentOverrides(_ => null, 64 * Gb).ContainsKey("DOTNET_GCConserveMemory"));
    }

    [Fact]
    public void GcEnvironmentOverrides_sets_the_scaled_heap_hard_limit_and_dynamic_adaptation()
    {
        var defaults = EngineLauncher.GcEnvironmentOverrides(_ => null, 32 * Gb);
        Assert.Equal("0x" + (8 * Gb).ToString("x", CultureInfo.InvariantCulture), defaults["DOTNET_GCHeapHardLimit"]);
        Assert.Equal("1", defaults["DOTNET_GCDynamicAdaptationMode"]);
    }

    [Fact]
    public void GcEnvironmentOverrides_preserves_caller_gc_settings()
    {
        var conserve = EngineLauncher.GcEnvironmentOverrides(
            name => name == "DOTNET_GCConserveMemory" ? "3" : null,
            8 * Gb);
        Assert.False(conserve.ContainsKey("DOTNET_GCConserveMemory"));

        var legacyConserve = EngineLauncher.GcEnvironmentOverrides(
            name => name == "COMPlus_GCConserveMemory" ? "3" : null,
            8 * Gb);
        Assert.False(legacyConserve.ContainsKey("DOTNET_GCConserveMemory"));

        var heapLimit = EngineLauncher.GcEnvironmentOverrides(
            name => name == "DOTNET_GCHeapHardLimit" ? "0x40000000" : null,
            64 * Gb);
        Assert.False(heapLimit.ContainsKey("DOTNET_GCHeapHardLimit"));

        var legacyHeapLimit = EngineLauncher.GcEnvironmentOverrides(
            name => name == "COMPlus_GCHeapHardLimit" ? "0x40000000" : null,
            64 * Gb);
        Assert.False(legacyHeapLimit.ContainsKey("DOTNET_GCHeapHardLimit"));

        var adaptation = EngineLauncher.GcEnvironmentOverrides(
            name => name == "DOTNET_GCDynamicAdaptationMode" ? "0" : null,
            8 * Gb);
        Assert.False(adaptation.ContainsKey("DOTNET_GCDynamicAdaptationMode"));
    }

    [Fact]
    public void ResolveDefaultCeilingBytes_honors_an_explicitly_configured_heap_hard_limit()
    {
        Assert.Equal(
            16 * Gb,
            MemoryBudget.ResolveDefaultCeilingBytes(
                name => name == "DOTNET_GCHeapHardLimit" ? "0x400000000" : null,
                128 * Gb));
        Assert.Equal(
            8 * Gb,
            MemoryBudget.ResolveDefaultCeilingBytes(
                name => name == "COMPlus_GCHeapHardLimit" ? "8589934592" : null,
                128 * Gb));
        Assert.Equal(
            16 * Gb,
            MemoryBudget.ResolveDefaultCeilingBytes(
                name => name == "DOTNET_GCHeapHardLimitPercent" ? "25" : null,
                64 * Gb));
        Assert.Equal(
            1 * Gb,
            MemoryBudget.ResolveDefaultCeilingBytes(
                name => name == "DOTNET_GCHeapHardLimit" ? "1073741824" : null,
                64 * Gb));
    }

    [Fact]
    public void ResolveDefaultCeilingBytes_scales_with_physical_ram_when_nothing_is_configured()
    {
        Assert.Equal(768L * 1024 * 1024, MemoryBudget.ResolveDefaultCeilingBytes(_ => null, 1 * Gb));
        Assert.Equal(2 * Gb, MemoryBudget.ResolveDefaultCeilingBytes(_ => null, 8 * Gb));
        Assert.Equal(8 * Gb, MemoryBudget.ResolveDefaultCeilingBytes(_ => null, 32 * Gb));
        Assert.Equal(16 * Gb, MemoryBudget.ResolveDefaultCeilingBytes(_ => null, 64 * Gb));
        Assert.Equal(32 * Gb, MemoryBudget.ResolveDefaultCeilingBytes(_ => null, 128 * Gb));
        Assert.Equal(32 * Gb, MemoryBudget.ResolveDefaultCeilingBytes(_ => null, 256 * Gb));
    }

    [Fact]
    public void ResolveDefaultCeilingBytes_falls_back_to_1_GB_when_physical_ram_is_unknown()
    {
        Assert.Equal(1 * Gb, MemoryBudget.ResolveDefaultCeilingBytes(_ => null, 0));
        Assert.Equal(1 * Gb, MemoryBudget.ResolveDefaultCeilingBytes(_ => null, -5));
    }

    [Fact]
    public void The_default_budget_ceiling_is_the_resolved_default_ceiling()
    {
        Assert.Equal(MemoryBudget.ResolveDefaultCeilingBytes(), new MemoryBudget().CeilingBytes);
        Assert.True(new MemoryBudget().CeilingBytes > 0);
    }

    [Fact]
    public void Machine_load_sheds_progressively_from_85_percent()
    {
        Assert.Empty(MachineBudget(load: 840, total: 1000, someAvg10: 0).Assess().Shed);
        Assert.Equal(
            [MemoryBudget.ShedStep.Background],
            MachineBudget(load: 850, total: 1000, someAvg10: 0).Assess().Shed);
        Assert.Equal(
            [MemoryBudget.ShedStep.Background],
            MachineBudget(load: 879, total: 1000, someAvg10: 0).Assess().Shed);
        Assert.Equal(
            [MemoryBudget.ShedStep.Background, MemoryBudget.ShedStep.KeptAnswersAndCaches, MemoryBudget.ShedStep.SessionViews],
            MachineBudget(load: 880, total: 1000, someAvg10: 0).Assess().Shed);
        Assert.Equal(
            [MemoryBudget.ShedStep.Background, MemoryBudget.ShedStep.KeptAnswersAndCaches, MemoryBudget.ShedStep.SessionViews, MemoryBudget.ShedStep.FrontendWorkers],
            MachineBudget(load: 919, total: 1000, someAvg10: 0).Assess().Shed);
        Assert.Equal(
            [MemoryBudget.ShedStep.Background, MemoryBudget.ShedStep.KeptAnswersAndCaches, MemoryBudget.ShedStep.SessionViews, MemoryBudget.ShedStep.FrontendWorkers, MemoryBudget.ShedStep.HeadCompilations],
            MachineBudget(load: 920, total: 1000, someAvg10: 0).Assess().Shed);
        Assert.Equal(
            [MemoryBudget.ShedStep.Background, MemoryBudget.ShedStep.KeptAnswersAndCaches, MemoryBudget.ShedStep.SessionViews, MemoryBudget.ShedStep.FrontendWorkers, MemoryBudget.ShedStep.HeadCompilations],
            MachineBudget(load: 949, total: 1000, someAvg10: 0).Assess().Shed);
        Assert.Equal(
            [MemoryBudget.ShedStep.Background, MemoryBudget.ShedStep.KeptAnswersAndCaches, MemoryBudget.ShedStep.SessionViews, MemoryBudget.ShedStep.FrontendWorkers, MemoryBudget.ShedStep.HeadCompilations, MemoryBudget.ShedStep.IdleConeProjects],
            MachineBudget(load: 950, total: 1000, someAvg10: 0).Assess().Shed);
        Assert.False(MachineBudget(load: 990, total: 1000, someAvg10: 0).Assess().IsPastCeiling);
    }

    [Fact]
    public void Kernel_memory_pressure_sheds_background_then_caches_and_views_without_refusing_callers()
    {
        Assert.Empty(MachineBudget(load: 500, total: 1000, someAvg10: 14.9).Assess().Shed);
        Assert.Equal(
            [MemoryBudget.ShedStep.Background],
            MachineBudget(load: 500, total: 1000, someAvg10: 15.0).Assess().Shed);
        Assert.Equal(
            [MemoryBudget.ShedStep.Background],
            MachineBudget(load: 500, total: 1000, someAvg10: 24.9).Assess().Shed);
        Assert.Equal(
            [MemoryBudget.ShedStep.Background, MemoryBudget.ShedStep.KeptAnswersAndCaches, MemoryBudget.ShedStep.SessionViews, MemoryBudget.ShedStep.FrontendWorkers],
            MachineBudget(load: 500, total: 1000, someAvg10: 25.0).Assess().Shed);

        var extreme = MachineBudget(load: 500, total: 1000, someAvg10: 100.0).Assess();
        Assert.Equal(
            [MemoryBudget.ShedStep.Background, MemoryBudget.ShedStep.KeptAnswersAndCaches, MemoryBudget.ShedStep.SessionViews, MemoryBudget.ShedStep.FrontendWorkers],
            extreme.Shed);
        Assert.False(extreme.IsPastCeiling);
    }

    [Fact]
    public void The_shared_os_snapshot_path_sheds_by_machine_load_and_pressure()
    {
        var byLoad = new MemoryBudget(
            ceilingBytes: 100 * 1024 * 1024,
            workingSet: () => 1024,
            osSnapshot: () => new OsMemorySnapshot(880, 1000, 120),
            memoryPressure: () => OsMemoryPressure.None);
        Assert.Equal(
            [MemoryBudget.ShedStep.Background, MemoryBudget.ShedStep.KeptAnswersAndCaches, MemoryBudget.ShedStep.SessionViews],
            byLoad.Assess().Shed);

        var byPressure = new MemoryBudget(
            ceilingBytes: 100 * 1024 * 1024,
            workingSet: () => 1024,
            osSnapshot: () => new OsMemorySnapshot(100, 1000, 900),
            memoryPressure: () => new OsMemoryPressure(30.0, 0, 0, 0));
        Assert.Equal(
            [MemoryBudget.ShedStep.Background, MemoryBudget.ShedStep.KeptAnswersAndCaches, MemoryBudget.ShedStep.SessionViews, MemoryBudget.ShedStep.FrontendWorkers],
            byPressure.Assess().Shed);
    }

    [Fact]
    public void Ceiling_pressure_still_sheds_in_the_fixed_order_and_refuses_at_the_ceiling()
    {
        var workingSet = 699L;
        var time = new FakeTimeProvider();
        var budget = new MemoryBudget(
            ceilingBytes: 1000,
            workingSet: () => workingSet,
            memoryLoad: () => 0,
            totalAvailable: () => 0,
            timeProvider: time,
            memoryPressure: () => OsMemoryPressure.None);
        Assert.Empty(budget.Assess().Shed);

        time.Advance(TimeSpan.FromMilliseconds(251));
        workingSet = 700;
        Assert.Equal([MemoryBudget.ShedStep.Background], budget.Assess().Shed);

        time.Advance(TimeSpan.FromMilliseconds(251));
        workingSet = 800;
        Assert.Equal(
            [MemoryBudget.ShedStep.Background, MemoryBudget.ShedStep.KeptAnswersAndCaches],
            budget.Assess().Shed);

        time.Advance(TimeSpan.FromMilliseconds(251));
        workingSet = 850;
        Assert.Equal(
            [MemoryBudget.ShedStep.Background, MemoryBudget.ShedStep.KeptAnswersAndCaches, MemoryBudget.ShedStep.SessionViews],
            budget.Assess().Shed);

        time.Advance(TimeSpan.FromMilliseconds(251));
        workingSet = 900;
        Assert.Equal(
            [MemoryBudget.ShedStep.Background, MemoryBudget.ShedStep.KeptAnswersAndCaches, MemoryBudget.ShedStep.SessionViews, MemoryBudget.ShedStep.FrontendWorkers, MemoryBudget.ShedStep.HeadCompilations],
            budget.Assess().Shed);

        time.Advance(TimeSpan.FromMilliseconds(251));
        workingSet = 950;
        Assert.Equal(
            [MemoryBudget.ShedStep.Background, MemoryBudget.ShedStep.KeptAnswersAndCaches, MemoryBudget.ShedStep.SessionViews, MemoryBudget.ShedStep.FrontendWorkers, MemoryBudget.ShedStep.HeadCompilations, MemoryBudget.ShedStep.IdleConeProjects],
            budget.Assess().Shed);
        Assert.False(budget.Assess().IsPastCeiling);

        time.Advance(TimeSpan.FromMilliseconds(251));
        workingSet = 1000;
        Assert.True(budget.Assess().IsPastCeiling);
    }

    [Fact]
    public void ClaimCompaction_allows_one_compaction_every_five_seconds()
    {
        var last = 0L;
        Assert.True(InspectionRoute.ClaimCompaction(ref last, 10_000));
        Assert.Equal(10_000, last);

        Assert.False(InspectionRoute.ClaimCompaction(ref last, 10_000));
        Assert.False(InspectionRoute.ClaimCompaction(ref last, 14_999));
        Assert.Equal(10_000, last);

        Assert.True(InspectionRoute.ClaimCompaction(ref last, 15_000));
        Assert.Equal(15_000, last);

        Assert.False(InspectionRoute.ClaimCompaction(ref last, 14_000));
        Assert.Equal(15_000, last);
    }

    private static MemoryBudget MachineBudget(long load, long total, double someAvg10) =>
        new(
            ceilingBytes: 100 * 1024 * 1024,
            workingSet: () => 1024,
            memoryLoad: () => load,
            totalAvailable: () => total,
            memoryPressure: () => new OsMemoryPressure(someAvg10, 0, 0, 0));
}
