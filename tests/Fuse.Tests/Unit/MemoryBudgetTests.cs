using Fuse.Engine.Scheduling;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Unit;

/// <summary>
///     The per-engine memory budget sheds in its fixed order as pressure rises and refuses past its ceiling,
///     and the machine budget yields the engine that has been idle the longest first.
/// </summary>
public class MemoryBudgetTests
{
    [Fact]
    public void Under_the_shed_threshold_nothing_is_shed()
    {
        var budget = new MemoryBudget(ceilingBytes: 1000, workingSet: () => 500, memoryLoad: () => 0, totalAvailable: () => 0);

        var snapshot = budget.Assess();

        Assert.False(snapshot.IsPastCeiling);
        Assert.Empty(snapshot.Shed);
        Assert.Equal(500, snapshot.WorkingSetBytes);
        Assert.Equal(1000, snapshot.CeilingBytes);
    }

    [Fact]
    public void Pressure_sheds_in_the_fixed_order()
    {
        var workingSet = 750L;
        var time = new FakeTimeProvider();
        var budget = new MemoryBudget(ceilingBytes: 1000, workingSet: () => workingSet, memoryLoad: () => 0, totalAvailable: () => 0, timeProvider: time);

        Assert.Equal([MemoryBudget.ShedStep.Background], budget.Assess().Shed);

        time.Advance(TimeSpan.FromMilliseconds(251));
        workingSet = 960;
        Assert.Equal(
            [MemoryBudget.ShedStep.Background, MemoryBudget.ShedStep.KeptAnswersAndCaches, MemoryBudget.ShedStep.SessionViews, MemoryBudget.ShedStep.FrontendWorkers, MemoryBudget.ShedStep.HeadCompilations, MemoryBudget.ShedStep.IdleConeProjects],
            budget.Assess().Shed);
        Assert.False(budget.Assess().IsPastCeiling);

        time.Advance(TimeSpan.FromMilliseconds(251));
        workingSet = 1000;
        Assert.True(budget.Assess().IsPastCeiling);
    }

    [Fact]
    public void A_full_machine_sheds_caches_views_and_idle_projects_without_refusing_callers()
    {
        var budget = new MemoryBudget(ceilingBytes: 100 * 1024 * 1024, workingSet: () => 1024, memoryLoad: () => 960, totalAvailable: () => 1000, timeProvider: new FakeTimeProvider());

        var snapshot = budget.Assess();

        Assert.Equal(
            [
                MemoryBudget.ShedStep.Background,
                MemoryBudget.ShedStep.KeptAnswersAndCaches,
                MemoryBudget.ShedStep.SessionViews,
                MemoryBudget.ShedStep.FrontendWorkers,
                MemoryBudget.ShedStep.HeadCompilations,
                MemoryBudget.ShedStep.IdleConeProjects,
            ],
            snapshot.Shed);
        Assert.False(snapshot.IsPastCeiling);
        Assert.Equal(960, snapshot.MemoryLoadBytes);
    }

    [Fact]
    public void Machine_memory_pressure_sheds_progressively_by_load_ratio()
    {
        var load = 840L;
        var time = new FakeTimeProvider();
        var budget = new MemoryBudget(ceilingBytes: 100_000_000, workingSet: () => 1024, memoryLoad: () => load, totalAvailable: () => 1000, timeProvider: time);
        Assert.Empty(budget.Assess().Shed);

        time.Advance(TimeSpan.FromMilliseconds(251));
        load = 850;
        Assert.Equal([MemoryBudget.ShedStep.Background], budget.Assess().Shed);

        time.Advance(TimeSpan.FromMilliseconds(251));
        load = 890;
        Assert.Equal(
            [MemoryBudget.ShedStep.Background, MemoryBudget.ShedStep.KeptAnswersAndCaches, MemoryBudget.ShedStep.SessionViews],
            budget.Assess().Shed);

        time.Advance(TimeSpan.FromMilliseconds(251));
        load = 920;
        Assert.Equal(
            [MemoryBudget.ShedStep.Background, MemoryBudget.ShedStep.KeptAnswersAndCaches, MemoryBudget.ShedStep.SessionViews, MemoryBudget.ShedStep.FrontendWorkers, MemoryBudget.ShedStep.HeadCompilations],
            budget.Assess().Shed);
    }

    [Fact]
    public void The_idlest_engine_yields_first_when_the_machine_runs_short()
    {
        var engines = new[]
        {
            new MemoryBudget.EngineRecord(11, 600, TimeSpan.FromMinutes(2)),
            new MemoryBudget.EngineRecord(22, 500, TimeSpan.FromMinutes(10)),
        };

        Assert.True(MemoryBudget.ShouldExitIdlest(engines, pid: 22, totalAvailable: 1000));
        Assert.False(MemoryBudget.ShouldExitIdlest(engines, pid: 11, totalAvailable: 1000));
        Assert.False(MemoryBudget.ShouldExitIdlest(engines, pid: 22, totalAvailable: 100000));
    }

    [Fact]
    public void A_record_written_for_the_machine_reads_back()
    {
        var repositories = Path.Combine(Path.GetTempPath(), "fuse-memory-" + Guid.NewGuid().ToString("N"));
        var state = Path.Combine(repositories, "one");
        try
        {
            var budget = new MemoryBudget(ceilingBytes: 1000, workingSet: () => 4321, memoryLoad: () => 0, totalAvailable: () => 0);
            budget.Record(state, TimeSpan.FromSeconds(90));

            var record = Assert.Single(MemoryBudget.ReadMachine(repositories));
            Assert.Equal(Environment.ProcessId, record.Pid);
            Assert.Equal(4321, record.WorkingSetBytes);
            Assert.Equal(TimeSpan.FromSeconds(90), record.Idle);
        }
        finally
        {
            if (Directory.Exists(repositories))
                Directory.Delete(repositories, recursive: true);
        }
    }
}
