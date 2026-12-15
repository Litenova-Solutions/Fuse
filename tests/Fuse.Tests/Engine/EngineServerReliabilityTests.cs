using System.Diagnostics;
using Fuse.Engine.Background;
using Fuse.Engine.Routing;
using Fuse.Engine.Scheduling;
using Fuse.Engine.Server;
using Fuse.Inspection.Brief;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Swarm;
using Fuse.Telemetry;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Engine;

/// <summary>
///     The engine server reliability work: the channel-backed log and its rotation, sanitized phase lines, memory
///     pressure shedding and assessment caching, watch matching by display name, the brief fields the wire carries,
///     full-GUID speculative results folders, accept backoff, concurrent shutdown waits, the Unix linger tail and
///     watch streams that never count as active work.
/// </summary>
public class EngineServerReliabilityTests
{
    private const long Mb = 1024L * 1024;

    [Fact]
    public void EngineLog_writes_timestamped_lines_and_drops_lines_after_dispose()
    {
        var directory = NewTempDirectory();
        try
        {
            var log = new EngineLog(directory);
            log.Write("first line");
            log.Write("second line");
            log.Flush();
            log.Dispose();
            log.Write("after dispose");

            var lines = File.ReadAllLines(log.FilePath);
            Assert.Equal(2, lines.Length);
            Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} first line$", lines[0]);
            Assert.EndsWith("second line", lines[1], StringComparison.Ordinal);
            Assert.DoesNotContain(lines, line => line.Contains("after dispose", StringComparison.Ordinal));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public void EngineLog_concurrent_writes_all_land()
    {
        var directory = NewTempDirectory();
        try
        {
            var log = new EngineLog(directory);
            Parallel.For(0, 200, i => log.Write($"line {i}"));
            log.Dispose();

            var lines = File.ReadAllLines(log.FilePath);
            Assert.Equal(200, lines.Length);
            for (var i = 0; i < 200; i++)
                Assert.Contains(lines, line => line.EndsWith($"line {i}", StringComparison.Ordinal));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public void EngineLog_rotates_past_four_megabytes_while_running()
    {
        var directory = NewTempDirectory();
        try
        {
            var log = new EngineLog(directory);
            var padding = new string('x', 8000);
            for (var i = 0; i < 700; i++)
                log.Write($"line {i} {padding}");
            log.Dispose();

            var rotated = log.FilePath + ".1";
            Assert.True(File.Exists(rotated), "the rotated log is missing");
            var rotatedBytes = new FileInfo(rotated).Length;
            var currentBytes = new FileInfo(log.FilePath).Length;
            Assert.True(rotatedBytes > 3 * Mb, $"rotated log is only {rotatedBytes} bytes");
            Assert.True(rotatedBytes + currentBytes > 4 * Mb, "the two logs together are smaller than what was written");

            var lines = File.ReadAllLines(rotated).Concat(File.ReadAllLines(log.FilePath)).ToArray();
            Assert.Equal(700, lines.Length);
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public void EngineLog_rotates_an_oversized_file_at_open()
    {
        var directory = NewTempDirectory();
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "engine.log");
            File.WriteAllBytes(path, new byte[(4 * Mb) + 1]);

            var log = new EngineLog(directory);
            log.Dispose();

            Assert.Equal((4 * Mb) + 1, new FileInfo(path + ".1").Length);
            Assert.Equal(0, new FileInfo(path).Length);
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public void PhaseLine_sanitizes_whitespace_and_controls_in_every_token()
    {
        var line = PhaseLine.Format("id with space", "kind\nfake=1", [("bad phase", 1.5), ("ok", 2.0)], "holder\r\nx");

        Assert.DoesNotContain('\n', line);
        Assert.DoesNotContain('\r', line);
        Assert.True(PhaseLine.TryParse(line, out var id, out var kind, out var gateHolder, out var phases));
        Assert.Equal("id_with_space", id);
        Assert.Equal("kind_fake=1", kind);
        Assert.Equal("holder__x", gateHolder);
        Assert.Equal(1.5, phases["bad_phase"]);
        Assert.Equal(2.0, phases["ok"]);
        Assert.Equal("clean-token_1", PhaseLine.Sanitize("clean-token_1"));
        Assert.Equal("a_b_c", PhaseLine.Sanitize("a\tb c"));
    }

    [Fact]
    public void MemoryBudget_full_avg10_sheds_background_at_five_percent_and_each_later_step_after_it()
    {
        Assert.Empty(BudgetWithFullPressure(4.9).Assess().Shed);
        Assert.Equal([MemoryBudget.ShedStep.Background], BudgetWithFullPressure(5.0).Assess().Shed);

        var atTen = BudgetWithFullPressure(10.0).Assess().Shed;
        Assert.Contains(MemoryBudget.ShedStep.KeptAnswersAndCaches, atTen);
        Assert.Contains(MemoryBudget.ShedStep.SessionViews, atTen);
        Assert.Contains(MemoryBudget.ShedStep.FrontendWorkers, atTen);
        Assert.DoesNotContain(MemoryBudget.ShedStep.HeadCompilations, atTen);

        Assert.Equal(
            [
                MemoryBudget.ShedStep.Background,
                MemoryBudget.ShedStep.KeptAnswersAndCaches,
                MemoryBudget.ShedStep.SessionViews,
                MemoryBudget.ShedStep.FrontendWorkers,
                MemoryBudget.ShedStep.HeadCompilations,
                MemoryBudget.ShedStep.IdleConeProjects,
            ],
            BudgetWithFullPressure(20.0).Assess().Shed);
    }

    [Fact]
    public void MemoryBudget_shed_order_places_frontend_workers_between_session_views_and_head_compilations()
    {
        var at950 = BudgetAtWorkingSet(950).Assess().Shed;
        Assert.Equal(
            [
                MemoryBudget.ShedStep.Background,
                MemoryBudget.ShedStep.KeptAnswersAndCaches,
                MemoryBudget.ShedStep.SessionViews,
                MemoryBudget.ShedStep.FrontendWorkers,
                MemoryBudget.ShedStep.HeadCompilations,
                MemoryBudget.ShedStep.IdleConeProjects,
            ],
            at950);

        var at880 = BudgetAtWorkingSet(880).Assess().Shed;
        Assert.Contains(MemoryBudget.ShedStep.FrontendWorkers, at880);
        Assert.DoesNotContain(MemoryBudget.ShedStep.HeadCompilations, at880);
    }

    [Fact]
    public void MemoryBudget_assessment_is_cached_for_250_ms()
    {
        var time = new FakeTimeProvider();
        var workingSet = 500L;
        var budget = new MemoryBudget(
            ceilingBytes: 1000,
            workingSet: () => workingSet,
            memoryLoad: () => 0,
            totalAvailable: () => 0,
            timeProvider: time);

        var first = budget.Assess();
        workingSet = 960;
        var cached = budget.Assess();
        Assert.Same(first, cached);
        Assert.Equal(500, cached.WorkingSetBytes);

        time.Advance(TimeSpan.FromMilliseconds(249));
        Assert.Same(first, budget.Assess());

        time.Advance(TimeSpan.FromMilliseconds(2));
        var fresh = budget.Assess();
        Assert.NotSame(first, fresh);
        Assert.Equal(960, fresh.WorkingSetBytes);
        Assert.Contains(MemoryBudget.ShedStep.Background, fresh.Shed);
    }

    [Fact]
    public void MemoryBudget_record_round_trips_sidecar_rss_and_still_reads_a_legacy_record()
    {
        var repositories = NewTempDirectory();
        var time = new FakeTimeProvider();
        try
        {
            var state = Path.Combine(repositories, "one");
            var budget = new MemoryBudget(
                ceilingBytes: 1000,
                workingSet: () => 4321,
                memoryLoad: () => 0,
                totalAvailable: () => 0,
                timeProvider: time);
            budget.Record(state, TimeSpan.FromSeconds(90), sidecarRssBytes: 777);

            var written = Assert.Single(Directory.GetFiles(state));
            var parts = File.ReadAllText(written).Split('\t');
            Assert.Equal(5, parts.Length);
            Assert.Equal("777", parts[4]);

            var legacyState = Path.Combine(repositories, "legacy");
            Directory.CreateDirectory(legacyState);
            File.WriteAllText(
                Path.Combine(legacyState, Path.GetFileName(written)),
                $"42\t2048\t5000\t{time.GetUtcNow().UtcTicks}");

            var records = MemoryBudget.ReadMachine(repositories, time);
            Assert.Equal(2, records.Count);
            var current = Assert.Single(records, record => record.Pid == Environment.ProcessId);
            Assert.Equal(4321, current.WorkingSetBytes);
            Assert.Equal(TimeSpan.FromSeconds(90), current.Idle);
            Assert.Equal(777, current.SidecarRssBytes);
            var legacy = Assert.Single(records, record => record.Pid == 42);
            Assert.Equal(0, legacy.SidecarRssBytes);
        }
        finally
        {
            DeleteDirectory(repositories);
        }
    }

    [Fact]
    public void MemoryBudget_machine_short_counts_sidecar_rss()
    {
        var engines = new[]
        {
            new MemoryBudget.EngineRecord(11, 600, TimeSpan.FromMinutes(10), SidecarRssBytes: 300),
            new MemoryBudget.EngineRecord(22, 100, TimeSpan.FromMinutes(1)),
        };

        Assert.True(MemoryBudget.IsMachineShort(engines, totalAvailable: 1000));
        Assert.True(MemoryBudget.ShouldExitIdlest(engines, pid: 11, totalAvailable: 1000));
        Assert.False(MemoryBudget.ShouldExitIdlest(engines, pid: 22, totalAvailable: 1000));
    }

    private static MemoryBudget BudgetWithFullPressure(double fullAvg10) => new(
        ceilingBytes: 100 * Mb,
        workingSet: () => 1024,
        memoryLoad: () => 0,
        totalAvailable: () => 0,
        memoryPressure: () => new OsMemoryPressure(0, 0, fullAvg10, 0));

    private static MemoryBudget BudgetAtWorkingSet(long workingSet) => new(
        ceilingBytes: 1000,
        workingSet: () => workingSet,
        memoryLoad: () => 0,
        totalAvailable: () => 0);

    [Fact]
    public async Task WatchHub_display_name_subscription_reads_stored_id_events()
    {
        var hub = new WatchHub();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var stream = hub.SubscribeAsync("worker-a", all: false, cancellation.Token);
        hub.Publish(new WatchEvent.CheckUpdated { Session = "registered:worker-a", Generation = 7 });
        hub.Publish(new WatchEvent.CheckUpdated { Session = "registered:other", Generation = 8 });

        await using var enumerator = stream.GetAsyncEnumerator(cancellation.Token);
        Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Equal(7, ((WatchEvent.CheckUpdated)enumerator.Current).Generation);
        cancellation.Cancel();
    }

    [Fact]
    public async Task WatchHub_stored_id_subscription_reads_display_name_events()
    {
        var hub = new WatchHub();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var stream = hub.SubscribeAsync("registered:worker-b", all: false, cancellation.Token);
        hub.Publish(new WatchEvent.CheckUpdated { Session = "worker-b", Generation = 3 });

        await using var enumerator = stream.GetAsyncEnumerator(cancellation.Token);
        Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Equal(3, ((WatchEvent.CheckUpdated)enumerator.Current).Generation);
        cancellation.Cancel();
    }

    [Fact]
    public void FeatureReports_maps_the_brief_target_frameworks_and_dependencies()
    {
        var brief = new SliceContextBrief(
            BudgetBytes: 4096,
            UsedBytes: 100,
            Truncated: false,
            OwnedFiles: ["src/Lib/Calc.cs"],
            OwningProjects: ["Lib"],
            TargetFrameworks: ["Lib: net10.0"],
            ProjectReferences: ["Lib->Core"],
            AllowedDependencies: ["Core"],
            DisallowedDependencies: ["Other"],
            ActiveGuards: ["src/Lib/**"],
            ReferencedSymbols: [new BriefSymbolEntry("Core.Calc", "Core", "Core/Calc.cs", 2, ["public int Add(int a, int b)"])],
            TestFixtures: [new BriefTestFixture("Lib.Tests.CalcTests", "Lib.Tests", "Lib.Tests/CalcTests.cs", ["public void Adds()"])]);

        var report = FeatureReports.ToBriefReport(brief);

        Assert.Equal(["Lib: net10.0"], report.TargetFrameworks);
        Assert.Equal(["Core"], report.AllowedDependencies);
        Assert.Equal(["Other"], report.DisallowedDependencies);
        Assert.Null(report.ContractSurface);
        Assert.Equal("Lib->Core", Assert.Single(report.ProjectReferences));

        var defaults = new BriefReport(10, 0, false);
        Assert.Empty(defaults.TargetFrameworks);
        Assert.Empty(defaults.AllowedDependencies);
        Assert.Empty(defaults.DisallowedDependencies);
        Assert.Null(defaults.ContractSurface);
        var withSurface = new BriefReport(10, 0, false, ContractSurface: ["GET /items"]);
        Assert.NotNull(withSurface.ContractSurface);
        Assert.Equal(["GET /items"], withSurface.ContractSurface);
    }

    [Fact]
    public void SpeculativeTestWarmer_results_folder_names_are_full_guids()
    {
        var first = SpeculativeTestWarmer.NewResultsDirectoryName();
        var second = SpeculativeTestWarmer.NewResultsDirectoryName();

        Assert.Equal(32, first.Length);
        Assert.True(Guid.TryParseExact(first, "N", out _));
        Assert.NotEqual(first, second);
    }

    [Fact]
    public void EngineServer_accept_backoff_doubles_to_its_cap()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(50), EngineServer.NextAcceptBackoff(0));
        Assert.Equal(TimeSpan.FromMilliseconds(50), EngineServer.NextAcceptBackoff(1));
        Assert.Equal(TimeSpan.FromMilliseconds(100), EngineServer.NextAcceptBackoff(2));
        Assert.Equal(TimeSpan.FromMilliseconds(200), EngineServer.NextAcceptBackoff(3));
        Assert.Equal(TimeSpan.FromMilliseconds(400), EngineServer.NextAcceptBackoff(4));
        Assert.Equal(TimeSpan.FromMilliseconds(800), EngineServer.NextAcceptBackoff(5));
        Assert.Equal(TimeSpan.FromMilliseconds(800), EngineServer.NextAcceptBackoff(100));
    }

    [Fact]
    public async Task EngineServer_await_all_within_runs_waits_concurrently_under_one_budget()
    {
        Assert.True(await EngineServer.AwaitAllWithinAsync([], TimeSpan.FromMilliseconds(1)));

        var timer = Stopwatch.StartNew();
        Assert.True(await EngineServer.AwaitAllWithinAsync(
            [
                Task.Delay(500, TestContext.Current.CancellationToken),
                Task.Delay(500, TestContext.Current.CancellationToken),
                Task.Delay(500, TestContext.Current.CancellationToken),
                Task.Delay(500, TestContext.Current.CancellationToken),
            ],
            TimeSpan.FromSeconds(5)));
        timer.Stop();
        Assert.True(timer.Elapsed < TimeSpan.FromMilliseconds(1500), $"waits ran sequentially for {timer.Elapsed}");

        var never = new TaskCompletionSource().Task;
        Assert.False(await EngineServer.AwaitAllWithinAsync([never], TimeSpan.FromMilliseconds(50)));
    }

    [Fact]
    public async Task EngineServer_linger_tail_is_unix_only_and_a_zero_tail_returns_at_once()
    {
        Assert.Equal(OperatingSystem.IsWindows(), EngineServer.ResponseLingerTail == TimeSpan.Zero);

        var never = new TaskCompletionSource().Task;
        await EngineServer.AwaitResponseTailAsync(never, TimeSpan.Zero).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await EngineServer.AwaitResponseTailAsync(Task.CompletedTask, TimeSpan.FromSeconds(60)).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public void EngineServer_watch_stream_does_not_count_as_active_work()
    {
        var time = new ManualClock();
        var clock = new IdleClock(time);
        EngineServer.WatchStreamBegan(clock);

        Assert.Equal(0, clock.ActiveCount);
        time.Advance(IdleClock.ExitAfterShortened);
        Assert.True(clock.ShouldExitShortened);

        var busyTime = new ManualClock();
        var busy = new IdleClock(busyTime);
        busy.Begin();
        Assert.Equal(1, busy.ActiveCount);
        busyTime.Advance(IdleClock.ExitAfter + TimeSpan.FromMinutes(1));
        Assert.False(busy.ShouldExit);
    }

    [Fact]
    public void InspectionRoute_compacting_collection_is_claimed_at_most_once_per_five_seconds()
    {
        var tick = 0L;
        Assert.True(InspectionRoute.ClaimCompaction(ref tick, 1000));
        Assert.False(InspectionRoute.ClaimCompaction(ref tick, 5999));
        Assert.True(InspectionRoute.ClaimCompaction(ref tick, 6000));
        Assert.Equal(6000, tick);
    }

    private static string NewTempDirectory() =>
        Path.Combine(Path.GetTempPath(), "fuse-reliability-" + Guid.NewGuid().ToString("N"));

    private static void DeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A state directory a test could not delete is in the temp directory, which the system cleans.
        }
    }

    /// <summary>A clock the idle-clock cases move by hand, on the timestamp the clock reads.</summary>
    private sealed class ManualClock : TimeProvider
    {
        private long _now;

        public override long GetTimestamp() => _now;

        public void Advance(TimeSpan by) => _now += (long)(by.TotalSeconds * TimestampFrequency);
    }
}
