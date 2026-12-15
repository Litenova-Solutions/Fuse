using Fuse.Engine.Build;
using Fuse.Engine.Scheduling;
using Fuse.Protocol.Swarm;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Unit;

/// <summary>
///     The scheduler lanes: interactive grants burst at most four in a row while a command waits, command
///     grants rotate across waiting sessions, heavy requests hold at most half the readers, each lane queue
///     drops a cancelled waiter without disturbing the rest, and the estimate follows the reserved reader,
///     the background limit of one, seeded cold-start medians and the queue as it ages.
/// </summary>
public class SchedulerFairnessTests
{
    [Fact]
    public async Task Interactive_grants_burst_at_most_four_while_a_command_waits()
    {
        using var scheduler = new Scheduler(1);
        var current = await scheduler.EnterAsync(SchedulerLane.Command, "Holder", 0, TestContext.Current.CancellationToken);
        var command = scheduler.EnterAsync(SchedulerLane.Command, "CommandWaiter", 0, TestContext.Current.CancellationToken, session: "alpha");
        var interactives = Enumerable.Range(0, 6)
            .Select(i => scheduler.EnterAsync(SchedulerLane.Interactive, $"Interactive{i}", 0, TestContext.Current.CancellationToken))
            .ToList();

        var order = new List<string>();
        for (var i = 0; i < Scheduler.InteractiveBurstCap; i++)
        {
            current.Dispose();
            current = await interactives[i].WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            order.Add(current.Holder);
        }

        current.Dispose();
        var commandLease = await command.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        order.Add(commandLease.Holder);
        Assert.False(interactives[Scheduler.InteractiveBurstCap].IsCompleted);
        commandLease.Dispose();

        var fifth = await interactives[Scheduler.InteractiveBurstCap].WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        order.Add(fifth.Holder);
        fifth.Dispose();
        var sixth = await interactives[Scheduler.InteractiveBurstCap + 1].WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        order.Add(sixth.Holder);
        sixth.Dispose();

        Assert.Equal(
            ["Interactive0", "Interactive1", "Interactive2", "Interactive3", "CommandWaiter", "Interactive4", "Interactive5"],
            order);
    }

    [Fact]
    public async Task Command_grants_rotate_across_waiting_sessions_before_repeating_a_session()
    {
        using var scheduler = new Scheduler(1);
        var current = await scheduler.EnterAsync(SchedulerLane.Command, "Holder", 0, TestContext.Current.CancellationToken);
        var alpha1 = scheduler.EnterAsync(SchedulerLane.Command, "Alpha1", 0, TestContext.Current.CancellationToken, session: "alpha");
        var alpha2 = scheduler.EnterAsync(SchedulerLane.Command, "Alpha2", 0, TestContext.Current.CancellationToken, session: "alpha");
        var alpha3 = scheduler.EnterAsync(SchedulerLane.Command, "Alpha3", 0, TestContext.Current.CancellationToken, session: "alpha");
        var beta1 = scheduler.EnterAsync(SchedulerLane.Command, "Beta1", 0, TestContext.Current.CancellationToken, session: "beta");
        var gamma1 = scheduler.EnterAsync(SchedulerLane.Command, "Gamma1", 0, TestContext.Current.CancellationToken, session: "gamma");

        var order = new List<string>();
        foreach (var next in new[] { alpha1, beta1, gamma1, alpha2, alpha3 })
        {
            current.Dispose();
            current = await next.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            order.Add(current.Holder);
        }

        current.Dispose();
        Assert.Equal(["Alpha1", "Beta1", "Gamma1", "Alpha2", "Alpha3"], order);
    }

    [Fact]
    public async Task Heavy_requests_hold_at_most_half_the_readers_while_light_commands_still_run()
    {
        using var scheduler = new Scheduler(4);
        Assert.Equal(2, scheduler.HeavyLimit);
        Assert.True(Scheduler.IsHeavyHolder("Judge"));
        Assert.True(Scheduler.IsHeavyHolder("PlanRefactor"));
        Assert.True(Scheduler.IsHeavyHolder("Partition"));
        Assert.False(Scheduler.IsHeavyHolder("CheckFiles"));

        var firstHeavy = await scheduler.EnterAsync(SchedulerLane.Command, "Judge", 0, TestContext.Current.CancellationToken);
        var secondHeavy = await scheduler.EnterAsync(SchedulerLane.Command, "Judge", 0, TestContext.Current.CancellationToken);
        var thirdHeavy = scheduler.EnterAsync(SchedulerLane.Command, "Judge", 0, TestContext.Current.CancellationToken);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.False(thirdHeavy.IsCompleted);
        Assert.Equal(2, scheduler.RunningCount);

        var light = await scheduler.EnterAsync(SchedulerLane.Command, "CheckPaths", 0, TestContext.Current.CancellationToken, session: "light");
        Assert.Equal(3, scheduler.RunningCount);
        Assert.False(thirdHeavy.IsCompleted);

        firstHeavy.Dispose();
        var thirdLease = await thirdHeavy.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(3, scheduler.RunningCount);

        secondHeavy.Dispose();
        light.Dispose();
        thirdLease.Dispose();
    }

    [Fact]
    public async Task A_cancelled_waiter_leaves_its_lane_queue_and_the_rest_keep_their_order()
    {
        using var scheduler = new Scheduler(1);
        var holder = await scheduler.EnterAsync(SchedulerLane.Command, "Holder", 0, TestContext.Current.CancellationToken);
        using var leaving = new CancellationTokenSource();
        var first = scheduler.EnterAsync(SchedulerLane.Interactive, "First", 0, TestContext.Current.CancellationToken);
        var cancelled = scheduler.EnterAsync(SchedulerLane.Interactive, "Cancelled", 0, leaving.Token);
        var third = scheduler.EnterAsync(SchedulerLane.Interactive, "Third", 0, TestContext.Current.CancellationToken);
        Assert.Equal(3, scheduler.QueuedCountFor(SchedulerLane.Interactive));
        Assert.Equal(3, scheduler.QueuedCount);

        await leaving.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.Equal(2, scheduler.QueuedCountFor(SchedulerLane.Interactive));

        holder.Dispose();
        var firstLease = await first.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal("First", firstLease.Holder);
        firstLease.Dispose();
        var thirdLease = await third.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal("Third", thirdLease.Holder);
        thirdLease.Dispose();
    }

    [Fact]
    public async Task The_background_estimate_divides_by_a_background_limit_of_one()
    {
        using var scheduler = new Scheduler(3);
        scheduler.RecordDuration(SchedulerLane.Background, TimeSpan.FromSeconds(1));
        var first = await scheduler.EnterAsync(SchedulerLane.Background, "Warm1", 0, TestContext.Current.CancellationToken);
        var second = scheduler.EnterAsync(SchedulerLane.Background, "Warm2", 0, TestContext.Current.CancellationToken);
        var third = scheduler.EnterAsync(SchedulerLane.Background, "Warm3", 0, TestContext.Current.CancellationToken);

        var (position, estimate) = scheduler.EstimateFor(SchedulerLane.Background);
        Assert.Equal(3, position);
        Assert.Equal(3000, estimate);

        first.Dispose();
        var secondLease = await second.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        secondLease.Dispose();
        var thirdLease = await third.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        thirdLease.Dispose();
    }

    [Fact]
    public async Task The_command_estimate_leaves_the_reserved_reader_out_of_its_concurrency()
    {
        using var scheduler = new Scheduler(3);
        scheduler.RecordDuration(SchedulerLane.Command, TimeSpan.FromSeconds(1));
        var first = await scheduler.EnterAsync(SchedulerLane.Command, "C1", 0, TestContext.Current.CancellationToken);
        var second = await scheduler.EnterAsync(SchedulerLane.Command, "C2", 0, TestContext.Current.CancellationToken);
        var third = scheduler.EnterAsync(SchedulerLane.Command, "C3", 0, TestContext.Current.CancellationToken);
        var fourth = scheduler.EnterAsync(SchedulerLane.Command, "C4", 0, TestContext.Current.CancellationToken);

        var (position, estimate) = scheduler.EstimateFor(SchedulerLane.Command);
        Assert.Equal(3, position);
        Assert.Equal(2000, estimate);

        first.Dispose();
        var thirdLease = await third.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(2, scheduler.EstimateFor(SchedulerLane.Command).Position);
        Assert.Equal(1000, scheduler.EstimateFor(SchedulerLane.Command).EstimatedWaitMs);

        second.Dispose();
        var fourthLease = await fourth.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        thirdLease.Dispose();
        fourthLease.Dispose();
    }

    [Fact]
    public async Task A_cold_lane_estimates_from_its_seed_without_refusing_the_first_waiter()
    {
        using var scheduler = new Scheduler(2);
        Assert.Equal(250, scheduler.MedianMsFor(SchedulerLane.Interactive));
        Assert.Equal(1000, scheduler.MedianMsFor(SchedulerLane.Command));
        Assert.Equal(2000, scheduler.MedianMsFor(SchedulerLane.Background));

        var command = await scheduler.EnterAsync(SchedulerLane.Command, "Holder", 0, TestContext.Current.CancellationToken);
        var interactive = await scheduler.EnterAsync(SchedulerLane.Interactive, "Holder2", 0, TestContext.Current.CancellationToken);
        var (position, estimate) = scheduler.EstimateFor(SchedulerLane.Command);
        Assert.Equal(1, position);
        Assert.Equal(1000, estimate);

        var queued = scheduler.EnterAsync(SchedulerLane.Command, "Queued", waitMs: 1, TestContext.Current.CancellationToken);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.False(queued.IsCompleted);

        command.Dispose();
        (await queued.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)).Dispose();
        interactive.Dispose();
    }

    [Fact]
    public async Task Inner_parallelism_divides_the_cores_across_running_readers()
    {
        using var scheduler = new Scheduler(2);
        Assert.Equal(Math.Max(1, Environment.ProcessorCount), scheduler.InnerParallelism);
        var first = await scheduler.EnterAsync(SchedulerLane.Interactive, "One", 0, TestContext.Current.CancellationToken);
        var second = await scheduler.EnterAsync(SchedulerLane.Interactive, "Two", 0, TestContext.Current.CancellationToken);
        Assert.Equal(Math.Max(1, Environment.ProcessorCount / 2), scheduler.InnerParallelism);
        first.Dispose();
        second.Dispose();
    }
}

/// <summary>
///     The coalesced build pipelines: two batches build at once, a batch packs best-fit to 32 projects instead
///     of stopping at the first caller that does not fit, a caller cancelled before launch leaves nothing to
///     build, and project references are cached by a stamp an edited project file replaces.
/// </summary>
public class CoalescedPipelineTests
{
    [Fact]
    public async Task Two_batches_build_in_overlapping_pipelines()
    {
        using var repo = CreateRepo();
        var running = 0;
        var maxRunning = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var coordinator = new CoalescedBuildCoordinator(
            repo.Root,
            coalescingWindow: TimeSpan.FromMilliseconds(50),
            runBuild: async (_, token) =>
            {
                var now = Interlocked.Increment(ref running);
                int snapshot;
                while (now > (snapshot = Volatile.Read(ref maxRunning)))
                    Interlocked.CompareExchange(ref maxRunning, now, snapshot);
                started.TrySetResult();
                await Task.Delay(600, token);
                Interlocked.Decrement(ref running);
                return Outcome(0, "", "");
            });

        var first = coordinator.VerifyAsync(Request(repo, "src/A/A.csproj"), TestContext.Current.CancellationToken);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        var second = coordinator.VerifyAsync(Request(repo, "src/B/B.csproj"), TestContext.Current.CancellationToken);
        var reports = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

        Assert.All(reports, report => Assert.True(report.Succeeded));
        Assert.Equal(2, maxRunning);
    }

    [Fact]
    public async Task A_batch_packs_best_fit_past_a_caller_that_does_not_fit()
    {
        using var repo = CreateRepo(projectCount: 45);
        var calls = new List<IReadOnlyList<string>>();
        using var coordinator = new CoalescedBuildCoordinator(
            repo.Root,
            coalescingWindow: TimeSpan.FromMilliseconds(400),
            runBuild: (projects, _) =>
            {
                lock (calls)
                    calls.Add(projects);
                return Task.FromResult(Outcome(0, "", ""));
            });

        var first = coordinator.VerifyAsync(Projects(repo, 0, 20), TestContext.Current.CancellationToken);
        var second = coordinator.VerifyAsync(Projects(repo, 20, 13), TestContext.Current.CancellationToken);
        var third = coordinator.VerifyAsync(Projects(repo, 33, 12), TestContext.Current.CancellationToken);
        var reports = await Task.WhenAll(first, second, third).WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

        Assert.All(reports, report => Assert.True(report.Succeeded));
        Assert.Equal(2, calls.Count);
        Assert.Equal([13, 32], calls.Select(call => call.Count).OrderBy(count => count).ToList());
        var packed = calls.Single(call => call.Count == 32);
        Assert.Contains(packed, project => project.EndsWith("src/P00/P00.csproj", StringComparison.Ordinal));
        Assert.Contains(packed, project => project.EndsWith("src/P33/P33.csproj", StringComparison.Ordinal));
        Assert.DoesNotContain(packed, project => project.EndsWith("src/P20/P20.csproj", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_caller_cancelled_before_launch_never_starts_a_build()
    {
        using var repo = CreateRepo();
        var calls = 0;
        using var coordinator = new CoalescedBuildCoordinator(
            repo.Root,
            coalescingWindow: TimeSpan.FromMilliseconds(600),
            runBuild: (_, _) =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult(Outcome(0, "", ""));
            });
        using var leaving = new CancellationTokenSource();

        var waiting = coordinator.VerifyAsync(Request(repo, "src/A/A.csproj"), leaving.Token);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        await leaving.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        await Task.Delay(900, TestContext.Current.CancellationToken);

        Assert.Equal(0, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task Project_references_are_cached_until_the_project_file_changes()
    {
        using var repo = CreateRepo();
        CoalescedBuildCoordinator.ClearProjectReferencesCache();
        var output = $"{repo.Full("src/C/C.cs")}(10,5): error CS0117: c error";
        using var coordinator = new CoalescedBuildCoordinator(
            repo.Root,
            coalescingWindow: TimeSpan.FromMilliseconds(300),
            runBuild: (_, _) => Task.FromResult(Outcome(1, output, "")));

        var firstA = coordinator.VerifyAsync(Request(repo, "src/A/A.csproj"), TestContext.Current.CancellationToken);
        var firstC = coordinator.VerifyAsync(Request(repo, "src/C/C.csproj"), TestContext.Current.CancellationToken);
        var first = await Task.WhenAll(firstA, firstC).WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        Assert.Contains(first[0].Errors, error => error.Code == "CS0117");
        Assert.True(CoalescedBuildCoordinator.CachedProjectReferences >= 2);

        await File.WriteAllTextAsync(repo.Full("src/B/B.csproj"), "<Project></Project>", TestContext.Current.CancellationToken);

        var secondA = coordinator.VerifyAsync(Request(repo, "src/A/A.csproj"), TestContext.Current.CancellationToken);
        var secondC = coordinator.VerifyAsync(Request(repo, "src/C/C.csproj"), TestContext.Current.CancellationToken);
        var second = await Task.WhenAll(secondA, secondC).WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        Assert.DoesNotContain(second[0].Errors, error => error.Code == "CS0117");
        Assert.Contains(second[1].Errors, error => error.Code == "CS0117");
    }

    private static CoalescedBuildCoordinator.BuildOutcome Outcome(int exitCode, string output, string log) =>
        new(exitCode, output, log);

    private static BuildVerifyRequest Request(FixtureRepo repo, string project) =>
        new([repo.Full(project)]);

    private static BuildVerifyRequest Projects(FixtureRepo repo, int start, int count) =>
        new([.. Enumerable.Range(start, count).Select(i => repo.Full($"src/P{i:00}/P{i:00}.csproj"))]);

    /// <summary>A repository with A referencing B referencing C, plus numbered projects for the batch bounds.</summary>
    /// <param name="projectCount">How many numbered projects under <c>src/P00</c> and after to add.</param>
    private static FixtureRepo CreateRepo(int projectCount = 0)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["src/C/C.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>",
            ["src/C/C.cs"] = "public static class C { }",
            ["src/B/B.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><ProjectReference Include=\"../C/C.csproj\" /></ItemGroup></Project>",
            ["src/B/B.cs"] = "public static class B { }",
            ["src/A/A.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><ProjectReference Include=\"../B/B.csproj\" /></ItemGroup></Project>",
            ["src/A/A.cs"] = "public static class A { }",
        };
        for (var i = 0; i < projectCount; i++)
            files[$"src/P{i:00}/P{i:00}.csproj"] = "<Project/>";

        return FixtureRepo.CreateEmpty(files);
    }
}
