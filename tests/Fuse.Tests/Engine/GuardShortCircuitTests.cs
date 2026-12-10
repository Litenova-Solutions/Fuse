using Fuse.Check.Analyzers;
using Fuse.Check.Model;
using Fuse.Check.Pipeline;
using Fuse.Engine.Routing;
using Fuse.Engine.Scheduling;
using Fuse.Engine.Server;
using Fuse.Paths;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
using Fuse.Protocol.Transport;
using Fuse.Telemetry;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Engine;

/// <summary>
///     Guard publication and the pinned generation: with no frozen guard or no subscriber a check diffs nothing and
///     publishes no guard violation; with both, only a changed declaration under a frozen pattern publishes; and a
///     check handed the generation its caller just synced answers over it without syncing again.
/// </summary>
public class GuardShortCircuitTests
{
    [Fact]
    public async Task Guard_publication_needs_a_frozen_guard_and_a_subscriber()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string> { ["Lib/Calc.cs"] = "public class Calc {}\n" });
        var guards = new SurfaceGuardStore(repo.Root);
        var hub = new WatchHub();

        Assert.False(guards.HasGuards);
        Assert.False(hub.HasSubscribers);
        Assert.False(CheckRoute.GuardPublicationNeeded(guards, hub));
        Assert.False(CheckRoute.GuardPublicationNeeded(guards, null));

        guards.Apply(new FreezeGuardRequest("contracts", false, ["Lib/**"]));

        Assert.True(guards.HasGuards);
        Assert.False(CheckRoute.GuardPublicationNeeded(guards, hub));
        Assert.False(CheckRoute.GuardPublicationNeeded(guards, null));

        using var subscription = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await using var reader = hub.SubscribeAsync(session: null, all: true, subscription.Token).GetAsyncEnumerator(subscription.Token);

        Assert.True(hub.HasSubscribers);
        Assert.True(CheckRoute.GuardPublicationNeeded(guards, hub));

        subscription.Cancel();
        var deadline = Environment.TickCount64 + 5000;
        while (hub.HasSubscribers && Environment.TickCount64 < deadline)
            await Task.Delay(10, TestContext.Current.CancellationToken);
        Assert.False(hub.HasSubscribers);
        Assert.False(CheckRoute.GuardPublicationNeeded(guards, hub));
    }

    [Fact]
    public void Only_changed_files_under_a_frozen_pattern_are_guarded()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["Lib/Calc.cs"] = "public class Calc {}\n",
            ["App/Report.cs"] = "public class Report {}\n",
        });
        var guards = new SurfaceGuardStore(repo.Root);
        var changed = new List<RepoPath> { repo.PathOf("Lib/Calc.cs"), repo.PathOf("App/Report.cs") };

        Assert.Empty(CheckRoute.GuardedChangedFiles(guards, changed));

        guards.Apply(new FreezeGuardRequest("contracts", false, ["Lib/**"]));

        Assert.Equal([repo.PathOf("Lib/Calc.cs")], CheckRoute.GuardedChangedFiles(guards, changed));
        Assert.Empty(CheckRoute.GuardedChangedFiles(guards, [repo.PathOf("App/Report.cs")]));
    }

    [Fact]
    public async Task A_guarded_declaration_change_publishes_and_an_unguarded_one_does_not()
    {
        using var repo = FixtureRepo.CreateStandard();
        var hub = new WatchHub();
        var (router, shutdown) = await StartRouterAsync(repo, hub);
        try
        {
            Assert.IsType<EngineResponse.Acknowledged>(
                await SendAsync(router, new EngineRequest.SessionGuard(new FreezeGuardRequest("contracts", false, ["Lib/**"]))));

            using var subscription = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            await using var reader = hub.SubscribeAsync(session: null, all: true, subscription.Token).GetAsyncEnumerator(subscription.Token);

            repo.Replace("Lib/Calc.cs", "public int Add(", "public int Plus(");
            repo.Replace("App/Report.cs", "public static string Line(", "public static string Text(");

            var answered = Assert.IsType<EngineResponse.CheckAnswered>(await SendAsync(
                router,
                new EngineRequest.CheckFiles([repo.Full("Lib/Calc.cs"), repo.Full("App/Report.cs")], WaitForLoad: true)));
            Assert.NotEmpty(answered.Report.Errors);

            var published = new List<WatchEvent.GuardViolated>();
            var first = Assert.IsType<WatchEvent.GuardViolated>(
                await ReadEventAsync(reader, subscription, TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            published.Add(first);
            while (await ReadEventAsync(reader, subscription, TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken) is { } next)
                published.Add(Assert.IsType<WatchEvent.GuardViolated>(next));

            Assert.All(published, item =>
            {
                Assert.Equal("contracts", item.GuardName);
                Assert.Equal("Lib/**", item.ViolatedPattern);
                Assert.Contains("Lib/Calc.cs", item.Message, StringComparison.Ordinal);
                Assert.DoesNotContain("App/Report.cs", item.Message, StringComparison.Ordinal);
            });
        }
        finally
        {
            await StopRouterAsync(router, shutdown);
        }
    }

    [Fact]
    public async Task With_no_frozen_guard_a_declaration_change_publishes_nothing()
    {
        using var repo = FixtureRepo.CreateStandard();
        var hub = new WatchHub();
        var (router, shutdown) = await StartRouterAsync(repo, hub);
        try
        {
            using var subscription = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            await using var reader = hub.SubscribeAsync(session: null, all: true, subscription.Token).GetAsyncEnumerator(subscription.Token);

            repo.Replace("Lib/Calc.cs", "public int Add(", "public int Plus(");

            var answered = Assert.IsType<EngineResponse.CheckAnswered>(await SendAsync(
                router,
                new EngineRequest.CheckFiles([repo.Full("Lib/Calc.cs")], WaitForLoad: true)));
            Assert.NotEmpty(answered.Report.Errors);

            Assert.Null(await ReadEventAsync(reader, subscription, TimeSpan.FromMilliseconds(750), TestContext.Current.CancellationToken));
        }
        finally
        {
            await StopRouterAsync(router, shutdown);
        }
    }

    [Fact]
    public async Task A_check_with_a_pinned_generation_answers_over_it_and_without_one_syncs()
    {
        using var repo = FixtureRepo.CreateStandard();
        await using var engine = await InProcessEngine.StartAsync(repo);
        var cancellationToken = TestContext.Current.CancellationToken;
        var path = repo.PathOf("Lib/Calc.cs");

        Assert.Empty((await engine.CheckAsync("Lib/Calc.cs")).Errors);
        await engine.SyncAsync("Lib/Calc.cs");
        var pinned = engine.Workspace.PinGeneration();

        repo.Replace("Lib/Calc.cs", "a * b", "a * b + missingVar");

        var overPinned = await engine.Checker.CheckAsync(
            new CheckScope.Files([path]), null, AnalyzerRun.Full, PhaseTimes.None, CheckOptions.Default, cancellationToken, pinned: pinned);
        Assert.Empty(overPinned.Errors);

        var synced = await engine.Checker.CheckAsync(
            new CheckScope.Files([path]), null, AnalyzerRun.Full, PhaseTimes.None, CheckOptions.Default, cancellationToken);
        Assert.Contains(synced.Errors, error => error.Error.Id == "CS0103");
    }

    /// <summary>Starts a router over <paramref name="repo"/> publishing to <paramref name="hub"/>, initialized as the engine initializes it.</summary>
    private static async Task<(RequestRouter Router, CancellationTokenSource Shutdown)> StartRouterAsync(FixtureRepo repo, WatchHub hub)
    {
        var log = new EngineLog(repo.Root.StateDirectory);
        var shutdown = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var router = new RequestRouter(repo.Root, log, new Scheduler(Scheduler.DefaultReaderCount), new MemoryBudget(), hub);
        await router.InitializeAsync(shutdown.Token);
        return (router, shutdown);
    }

    /// <summary>Stops a router from <see cref="StartRouterAsync"/>: cancels its shutdown token, waits for its background work, and disposes it.</summary>
    private static async Task StopRouterAsync(RequestRouter router, CancellationTokenSource shutdown)
    {
        await shutdown.CancelAsync();
        await router.WaitForPreloadAsync();
        router.Dispose();
        shutdown.Dispose();
    }

    /// <summary>Sends one request to <paramref name="router"/>, with the build id a client sends.</summary>
    private static async Task<EngineResponse> SendAsync(RequestRouter router, EngineRequest request) =>
        await router.HandleAsync(request with { BuildId = EngineVersion.Build }, TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(120), TestContext.Current.CancellationToken);

    /// <summary>
    ///     The next event <paramref name="reader"/> reads within <paramref name="window"/>, or null when none arrives
    ///     in time: the subscription is then cancelled, which ends the pending read.
    /// </summary>
    private static async Task<WatchEvent?> ReadEventAsync(IAsyncEnumerator<WatchEvent> reader, CancellationTokenSource subscription, TimeSpan window, CancellationToken cancellationToken)
    {
        var pending = reader.MoveNextAsync().AsTask();
        try
        {
            return await pending.WaitAsync(window, cancellationToken).ConfigureAwait(false) ? reader.Current : null;
        }
        catch (TimeoutException)
        {
            subscription.Cancel();
            try
            {
                await pending.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Cancelling the subscription ended the pending read, as a timeout with no event must.
            }

            return null;
        }
    }
}
