using Fuse.Dotnet.Test;
using Fuse.Engine.Background;
using Fuse.Engine.Scheduling;
using Fuse.Paths;
using Fuse.Protocol.Check;
using Fuse.Telemetry;
using Fuse.Testing.Model;
using Fuse.Testing.Model.Caching;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Engine;

/// <summary>
///     A clean check for a live session schedules a speculative background warm only when the memory budget
///     sheds no background work and the host headroom is roomy; the warm plans the session's affected tests,
///     executes only its shadow runs with a slice key, and stores each finished verdict in the slice cache. A
///     newer generation, a memory shed, foreground pressure, a cancel, or the 15-second execution timeout stops
///     it and stores nothing for the run it stopped. Through the background re-check, a clean kept answer warms
///     its session and an answer with errors does not.
/// </summary>
public class SpeculativeTestWarmerTests
{
    private const long Gb = 1L << 30;

    [Fact]
    public void Roomy_headroom_needs_more_than_twice_the_reserve_and_pressure_below_five_percent()
    {
        var snapshot = new OsMemorySnapshot(0, 100, 21);
        Assert.True(SpeculativeTestWarmer.HasRoomyHeadroom(snapshot, new OsMemoryPressure(4.9, 0, 0, 0), reserveBytes: 10));
        Assert.True(SpeculativeTestWarmer.HasRoomyHeadroom(snapshot, OsMemoryPressure.None, reserveBytes: 10));
        Assert.False(SpeculativeTestWarmer.HasRoomyHeadroom(new OsMemorySnapshot(0, 100, 20), OsMemoryPressure.None, reserveBytes: 10));
        Assert.False(SpeculativeTestWarmer.HasRoomyHeadroom(snapshot, new OsMemoryPressure(5.0, 0, 0, 0), reserveBytes: 10));
        Assert.False(SpeculativeTestWarmer.HasRoomyHeadroom(snapshot, OsMemoryPressure.None, reserveBytes: 0));
    }

    [Fact]
    public void The_speculative_execution_timeout_is_fifteen_seconds()
    {
        Assert.Equal(TimeSpan.FromSeconds(15), SpeculativeTestWarmer.DefaultExecutionTimeout);
    }

    [Fact]
    public async Task A_clean_check_on_a_roomy_host_warms_shadow_runs_and_stores_the_verdict()
    {
        TestScope? planned = null;
        using var harness = new Harness(
            plan: (scope, _) =>
            {
                planned = scope;
                return Task.FromResult(new TestPlanResult([ShadowRun()], 1, 1, "summary"));
            });
        Assert.True(harness.Warmer.TrySchedule(SessionFiles(), errorCount: 0, TestContext.Current.CancellationToken));
        await WaitForWarmAsync(harness.Warmer);

        Assert.Equal(["Lib.Tests"], harness.Executed);
        var stored = Assert.Single(harness.Stored);
        Assert.Equal("slice-key-1", stored.SliceKey);
        Assert.Equal("Lib.Tests/Lib.Tests.csproj", stored.ProjectPath);
        Assert.Equal("Lib.Tests", stored.ProjectName);
        Assert.Equal(3, stored.Passed);
        Assert.Equal(0, stored.Failed);
        Assert.Empty(stored.Failures);
        var affected = Assert.IsType<TestScope.Affected>(planned);
        Assert.Contains(PathOf("src/Fuse/Other.cs"), affected.LeftOut);
        Assert.DoesNotContain(PathOf("src/Fuse/Program.cs"), affected.LeftOut);
    }

    [Fact]
    public void A_check_with_errors_never_schedules_a_warm()
    {
        var plans = 0;
        using var harness = new Harness(
            plan: (scope, _) =>
            {
                plans++;
                return Task.FromResult(new TestPlanResult([ShadowRun()], 1, 1, "summary"));
            });
        Assert.False(harness.Warmer.TrySchedule(SessionFiles(), errorCount: 1, TestContext.Current.CancellationToken));
        Assert.False(harness.Warmer.IsRunning);
        Assert.Equal(0, plans);
        Assert.Empty(harness.Executed);
    }

    [Fact]
    public void A_memory_shed_refuses_the_warm()
    {
        using var harness = new Harness(budget: SheddingBudget(() => true));
        Assert.False(harness.Warmer.TrySchedule(SessionFiles(), errorCount: 0, TestContext.Current.CancellationToken));
        Assert.False(harness.Warmer.IsRunning);
        Assert.Empty(harness.Executed);
    }

    [Fact]
    public void Host_headroom_that_is_not_roomy_refuses_the_warm()
    {
        using var harness = new Harness(snapshot: () => new OsMemorySnapshot(63 * Gb, 64 * Gb, Gb));
        Assert.False(harness.Warmer.TrySchedule(SessionFiles(), errorCount: 0, TestContext.Current.CancellationToken));
        Assert.Empty(harness.Executed);
    }

    [Fact]
    public void Elevated_memory_pressure_refuses_the_warm()
    {
        using var harness = new Harness(pressure: () => new OsMemoryPressure(5.0, 0, 0, 0));
        Assert.False(harness.Warmer.TrySchedule(SessionFiles(), errorCount: 0, TestContext.Current.CancellationToken));
        Assert.Empty(harness.Executed);
    }

    [Fact]
    public void A_session_with_no_files_or_a_cancelled_shutdown_never_warms()
    {
        using var harness = new Harness();
        var noFiles = new BackgroundCheck.SessionFiles("worker-1", 1, []);
        Assert.False(harness.Warmer.TrySchedule(noFiles, errorCount: 0, TestContext.Current.CancellationToken));
        using var shutdown = new CancellationTokenSource();
        shutdown.Cancel();
        Assert.False(harness.Warmer.TrySchedule(SessionFiles(), errorCount: 0, shutdown.Token));
        Assert.Empty(harness.Executed);
    }

    [Fact]
    public async Task Build_container_cached_and_keyless_runs_are_skipped_and_only_the_eligible_shadow_run_stores()
    {
        var runs = new[]
        {
            BuildRun("Build.Tests", "Build.Tests/Build.Tests.csproj", "build-key"),
            ShadowRun("Container.Tests", "Container.Tests/Container.Tests.csproj", "container-key"),
            CachedRun("Cached.Tests", "Cached.Tests/Cached.Tests.csproj", "cached-key"),
            UncachedRun("Keyless.Tests", "Keyless.Tests/Keyless.Tests.csproj"),
            ShadowRun("Lib.Tests", "Lib.Tests/Lib.Tests.csproj", "slice-key-1"),
        };
        using var harness = new Harness(
            plan: (_, _) => Task.FromResult(new TestPlanResult(runs, 5, 5, "summary")),
            containerDependent: project => project.Relative.StartsWith("Container.Tests", StringComparison.Ordinal));
        Assert.True(harness.Warmer.TrySchedule(SessionFiles(), errorCount: 0, TestContext.Current.CancellationToken));
        await WaitForWarmAsync(harness.Warmer);

        Assert.Equal(["Lib.Tests"], harness.Executed);
        Assert.Equal("slice-key-1", Assert.Single(harness.Stored).SliceKey);
    }

    [Fact]
    public async Task A_failed_verdict_is_stored_with_its_failures()
    {
        using var harness = new Harness(
            execute: (_, _) => Task.FromResult<TestRunSummary?>(new TestRunSummary(
                1,
                1,
                0,
                [new TestFailure("Lib.Tests.CalcTests.Adds", "Expected 3, got 4", ["at Lib.Tests.CalcTests.Adds() in Lib/Calc.cs:line 12"])])));
        Assert.True(harness.Warmer.TrySchedule(SessionFiles(), errorCount: 0, TestContext.Current.CancellationToken));
        await WaitForWarmAsync(harness.Warmer);

        var stored = Assert.Single(harness.Stored);
        Assert.Equal(1, stored.Passed);
        Assert.Equal(1, stored.Failed);
        var failure = Assert.Single(stored.Failures);
        Assert.Equal("Lib.Tests.CalcTests.Adds", failure.Name);
        Assert.Equal("Expected 3, got 4", failure.Message);
        Assert.Equal(["at Lib.Tests.CalcTests.Adds() in Lib/Calc.cs:line 12"], failure.Frames);
    }

    [Fact]
    public async Task A_run_that_times_out_stores_nothing()
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var harness = new Harness(
            execute: async (_, token) =>
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    return new TestRunSummary(1, 0, 0, []);
                }
                catch (OperationCanceledException)
                {
                    cancelled.TrySetResult();
                    throw;
                }
            },
            executionTimeout: TimeSpan.FromMilliseconds(100));
        Assert.True(harness.Warmer.TrySchedule(SessionFiles(), errorCount: 0, TestContext.Current.CancellationToken));
        await WaitForWarmAsync(harness.Warmer);

        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        Assert.Empty(harness.Stored);
        Assert.Contains(harness.Logs, line => line.Contains("timed out", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_newer_generation_cancels_the_warm()
    {
        var (started, cancelled) = BlockingSignals();
        using var harness = new Harness(execute: BlockingOnce(started, cancelled));
        Assert.True(harness.Warmer.TrySchedule(SessionFiles(), errorCount: 0, TestContext.Current.CancellationToken));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

        harness.Scheduler.PublishGeneration(2);
        await WaitForWarmAsync(harness.Warmer);

        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        Assert.Empty(harness.Stored);
    }

    [Fact]
    public async Task A_memory_shed_during_the_warm_cancels_it()
    {
        var shed = false;
        var (started, cancelled) = BlockingSignals();
        using var harness = new Harness(
            budget: SheddingBudget(() => shed),
            execute: BlockingOnce(started, cancelled));
        Assert.True(harness.Warmer.TrySchedule(SessionFiles(), errorCount: 0, TestContext.Current.CancellationToken));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

        shed = true;
        await WaitForWarmAsync(harness.Warmer);

        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        Assert.Empty(harness.Stored);
    }

    [Fact]
    public async Task Foreground_pressure_cancels_the_warm()
    {
        var (started, cancelled) = BlockingSignals();
        using var harness = new Harness(
            scheduler: new Scheduler(readerCount: 1),
            execute: BlockingOnce(started, cancelled));
        Assert.True(harness.Warmer.TrySchedule(SessionFiles(), errorCount: 0, TestContext.Current.CancellationToken));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

        var waiting = harness.Scheduler.EnterAsync(
            SchedulerLane.Interactive, "CheckFiles", waitMs: 0, TestContext.Current.CancellationToken);
        await WaitForWarmAsync(harness.Warmer);

        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        Assert.Empty(harness.Stored);
        using var lease = await waiting.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task CancelCurrent_stops_the_warm()
    {
        var (started, cancelled) = BlockingSignals();
        using var harness = new Harness(execute: BlockingOnce(started, cancelled));
        Assert.True(harness.Warmer.TrySchedule(SessionFiles(), errorCount: 0, TestContext.Current.CancellationToken));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

        harness.Warmer.CancelCurrent();
        await WaitForWarmAsync(harness.Warmer);

        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        Assert.Empty(harness.Stored);
    }

    [Fact]
    public async Task The_same_clean_check_does_not_warm_twice()
    {
        var signals = BlockingSignals();
        using var harness = new Harness(execute: (run, token) => BlockingOnce(signals.Started, signals.Cancelled)(run, token));
        var session = SessionFiles();
        Assert.True(harness.Warmer.TrySchedule(session, errorCount: 0, TestContext.Current.CancellationToken));
        await signals.Started.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        Assert.False(harness.Warmer.TrySchedule(session, errorCount: 0, TestContext.Current.CancellationToken));

        harness.Warmer.CancelCurrent();
        await WaitForWarmAsync(harness.Warmer);
        await signals.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

        // The cancelled warm stored nothing, so the same clean check may warm again; the retry is cancelled too.
        signals = BlockingSignals();
        Assert.True(harness.Warmer.TrySchedule(session, errorCount: 0, TestContext.Current.CancellationToken));
        await signals.Started.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        harness.Warmer.CancelCurrent();
        await WaitForWarmAsync(harness.Warmer);
        await signals.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        Assert.Empty(harness.Stored);
    }

    [Fact]
    public async Task A_completed_warm_is_not_repeated_for_the_same_session_generation_and_files()
    {
        using var harness = new Harness();
        var session = SessionFiles();
        Assert.True(harness.Warmer.TrySchedule(session, errorCount: 0, TestContext.Current.CancellationToken));
        await WaitForWarmAsync(harness.Warmer);

        Assert.False(harness.Warmer.TrySchedule(session, errorCount: 0, TestContext.Current.CancellationToken));
        Assert.Equal(["Lib.Tests"], harness.Executed);
        Assert.True(harness.Warmer.TrySchedule(SessionFiles(generation: 2), errorCount: 0, TestContext.Current.CancellationToken));
        await WaitForWarmAsync(harness.Warmer);
        Assert.Equal(["Lib.Tests", "Lib.Tests"], harness.Executed);
    }

    [Fact]
    public async Task A_run_with_no_tests_stores_nothing_and_may_warm_again()
    {
        using var harness = new Harness(execute: (_, _) => Task.FromResult<TestRunSummary?>(TestRunSummary.Empty));
        Assert.True(harness.Warmer.TrySchedule(SessionFiles(), errorCount: 0, TestContext.Current.CancellationToken));
        await WaitForWarmAsync(harness.Warmer);

        Assert.Empty(harness.Stored);
        Assert.True(harness.Warmer.TrySchedule(SessionFiles(), errorCount: 0, TestContext.Current.CancellationToken));
        await WaitForWarmAsync(harness.Warmer);
        Assert.Equal(["Lib.Tests", "Lib.Tests"], harness.Executed);
        Assert.Empty(harness.Stored);
    }

    [Fact]
    public async Task A_clean_background_recheck_warms_its_session()
    {
        var state = NewStateDirectory();
        try
        {
            using var harness = new Harness();
            using var background = BackgroundWith(harness, new AnswerStore(state), errorCount: 0);
            background.Schedule(1, TestContext.Current.CancellationToken);
            await background.WaitAsync().WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            await WaitForWarmAsync(harness.Warmer);

            Assert.Equal(["Lib.Tests"], harness.Executed);
            Assert.Equal("slice-key-1", Assert.Single(harness.Stored).SliceKey);
        }
        finally
        {
            DeleteDirectory(state);
        }
    }

    [Fact]
    public async Task A_background_recheck_with_errors_does_not_warm_its_session()
    {
        var state = NewStateDirectory();
        try
        {
            using var harness = new Harness();
            using var background = BackgroundWith(harness, new AnswerStore(state), errorCount: 1);
            background.Schedule(1, TestContext.Current.CancellationToken);
            await background.WaitAsync().WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

            Assert.False(harness.Warmer.IsRunning);
            Assert.Empty(harness.Executed);
            Assert.Empty(harness.Stored);
        }
        finally
        {
            DeleteDirectory(state);
        }
    }

    /// <summary>A background re-check that keeps one answer per session under its key, as the router's run does, with the warmer attached.</summary>
    private static BackgroundCheck BackgroundWith(Harness harness, AnswerStore store, int errorCount) =>
        new(
            () => [SessionFiles()],
            session => "key-" + session.Session,
            store,
            (session, _) =>
            {
                store.Keep(
                    "key-" + session.Session,
                    session.Session,
                    session.Generation,
                    "0123456789ab",
                    new CheckReport([], 1, [], [], 0, false, errorCount, 0, 0));
                return Task.CompletedTask;
            },
            _ => { },
            TimeSpan.Zero,
            warmer: harness.Warmer);

    private static async Task WaitForWarmAsync(SpeculativeTestWarmer warmer) =>
        await warmer.WaitAsync().WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

    private static (TaskCompletionSource Started, TaskCompletionSource Cancelled) BlockingSignals() =>
        (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

    /// <summary>An execution that signals it started, then waits until its token cancels it.</summary>
    private static Func<PlannedRun, CancellationToken, Task<TestRunSummary?>> BlockingOnce(
        TaskCompletionSource started,
        TaskCompletionSource cancelled) =>
        async (_, token) =>
        {
            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return new TestRunSummary(1, 0, 0, []);
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult();
                throw;
            }
        };

    private static MemoryBudget SheddingBudget(Func<bool> shed) =>
        new(ceilingBytes: 1000, workingSet: () => shed() ? 900 : 0, memoryLoad: () => 0, totalAvailable: () => 0);

    private static MemoryBudget NeverSheddingBudget() =>
        new(ceilingBytes: 1L << 60, workingSet: () => 0, memoryLoad: () => 0, totalAvailable: () => 1L << 60);

    private static BackgroundCheck.SessionFiles SessionFiles(string session = "worker-1", long generation = 1) =>
        new(session, generation, [PathOf("src/Fuse/Program.cs")]);

    private static RepoPath PathOf(string relative) => FixtureRepo.CheckoutRoot.PathOf(relative);

    private static PlannedRun ShadowRun(string name = "Lib.Tests", string project = "Lib.Tests/Lib.Tests.csproj", string key = "slice-key-1") =>
        new(PathOf(project), name, new RunMode.Shadow($"/state/shadow/{name}/{name}.dll"), null, new TestRunnerPlan.VsTest(null))
        {
            Cache = new SliceCacheState.Pending(key),
        };

    private static PlannedRun BuildRun(string name, string project, string key) =>
        new(PathOf(project), name, new RunMode.Build(), null, new TestRunnerPlan.VsTest(null))
        {
            Cache = new SliceCacheState.Pending(key),
        };

    private static PlannedRun CachedRun(string name, string project, string key) =>
        new(PathOf(project), name, new RunMode.Shadow($"/state/shadow/{name}/{name}.dll"), null, new TestRunnerPlan.VsTest(null))
        {
            Cache = new SliceCacheState.Cached(key, new SliceCacheResult(key, project, name, "", 1, 0, 0, 1, DateTime.UtcNow, [])),
        };

    private static PlannedRun UncachedRun(string name, string project) =>
        new(PathOf(project), name, new RunMode.Shadow($"/state/shadow/{name}/{name}.dll"), null, new TestRunnerPlan.VsTest(null));

    private static OsMemorySnapshot RoomySnapshot() => new(32 * Gb, 64 * Gb, 32 * Gb);

    private static string NewStateDirectory()
    {
        var state = Path.Combine(Path.GetTempPath(), "fuse-speculative-warmer-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(state);
        return state;
    }

    private static void DeleteDirectory(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A state directory a test could not delete is in the temp directory, which the system cleans.
        }
    }

    /// <summary>One warmer over delegate plan, execution and store steps a test replaces, with the verdicts and log lines it produced.</summary>
    private sealed class Harness : IDisposable
    {
        public Harness(
            Scheduler? scheduler = null,
            MemoryBudget? budget = null,
            Func<TestScope, CancellationToken, Task<TestPlanResult>>? plan = null,
            Func<PlannedRun, CancellationToken, Task<TestRunSummary?>>? execute = null,
            Func<RepoPath, bool>? containerDependent = null,
            Func<OsMemorySnapshot>? snapshot = null,
            Func<OsMemoryPressure>? pressure = null,
            TimeSpan? executionTimeout = null)
        {
            Scheduler = scheduler ?? new Scheduler(readerCount: 2);
            var executeRun = execute ?? DefaultExecute;
            Warmer = new SpeculativeTestWarmer(
                Scheduler,
                budget ?? NeverSheddingBudget(),
                plan ?? DefaultPlan,
                (run, token) =>
                {
                    lock (Executed)
                        Executed.Add(run.Name);
                    return executeRun(run, token);
                },
                result =>
                {
                    lock (Stored)
                        Stored.Add(result);
                },
                containerDependent ?? (_ => false),
                () => [PathOf("src/Fuse/Program.cs"), PathOf("src/Fuse/Other.cs")],
                line =>
                {
                    lock (Logs)
                        Logs.Add(line);
                },
                snapshot ?? RoomySnapshot,
                pressure ?? (() => OsMemoryPressure.None),
                reserveBytes: null,
                executionTimeout: executionTimeout);
        }

        public Scheduler Scheduler { get; }

        public SpeculativeTestWarmer Warmer { get; }

        public List<SliceCacheResult> Stored { get; } = [];

        public List<string> Executed { get; } = [];

        public List<string> Logs { get; } = [];

        public void Dispose()
        {
            Warmer.Dispose();
            Scheduler.Dispose();
        }

        private static Task<TestPlanResult> DefaultPlan(TestScope scope, CancellationToken cancellationToken) =>
            Task.FromResult(new TestPlanResult([ShadowRun()], 1, 1, "summary"));

        private static Task<TestRunSummary?> DefaultExecute(PlannedRun run, CancellationToken cancellationToken) =>
            Task.FromResult<TestRunSummary?>(new TestRunSummary(3, 0, 0, []));
    }
}
