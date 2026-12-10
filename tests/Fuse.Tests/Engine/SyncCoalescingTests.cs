using Fuse.Workspace.Generations;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Engine;

public class SyncCoalescingTests
{
    [Fact]
    public async Task Sixteen_concurrent_pathless_syncs_run_at_most_two_rounds()
    {
        using var repo = FixtureRepo.CreateStandard();
        using var workspace = new RepoWorkspace(repo.Root, _ => { });
        await workspace.InitializeAsync(TestContext.Current.CancellationToken);
        var roundsBefore = workspace.PathlessSyncRounds;

        var syncs = Enumerable.Range(0, 16)
            .Select(_ => workspace.SyncAndPinAsync([], TestContext.Current.CancellationToken))
            .ToList();
        var generations = await Task.WhenAll(syncs);

        var rounds = workspace.PathlessSyncRounds - roundsBefore;
        Assert.True(rounds is >= 1 and <= 2, $"16 concurrent pathless syncs ran {rounds} rounds, at most 2");
        Assert.True(generations.Select(generation => generation.Number).Distinct().Count() <= 2, "every waiter shares the running or the queued sync");
    }

    [Fact]
    public async Task A_sync_with_known_paths_runs_its_own_round_and_confirms_its_files()
    {
        using var repo = FixtureRepo.CreateStandard();
        using var workspace = new RepoWorkspace(repo.Root, _ => { });
        await workspace.InitializeAsync(TestContext.Current.CancellationToken);
        repo.Replace("Lib/Calc.cs", "public int Add(int a, int b) => a + b;", "public int Add(int a, int b) => a - b;");
        var path = repo.PathOf("Lib/Calc.cs");
        var roundsBefore = workspace.PathlessSyncRounds;

        var pathless = Enumerable.Range(0, 16)
            .Select(_ => workspace.SyncAndPinAsync([], TestContext.Current.CancellationToken))
            .ToList();
        var known = await workspace.SyncAndPinAsync([path], TestContext.Current.CancellationToken);
        await Task.WhenAll(pathless);

        var rounds = workspace.PathlessSyncRounds - roundsBefore;
        Assert.True(rounds is >= 1 and <= 2, $"16 concurrent pathless syncs ran {rounds} rounds, at most 2");
        Assert.Contains(path, known.Changed);
    }

    [Fact]
    public async Task Sixteen_concurrent_known_path_syncs_run_at_most_two_rounds_and_confirm_every_path()
    {
        using var repo = FixtureRepo.CreateStandard();
        using var workspace = new RepoWorkspace(repo.Root, _ => { });
        await workspace.InitializeAsync(TestContext.Current.CancellationToken);
        string[] relativePaths =
        [
            "Lib/Calc.cs", "Lib/Greeting.cs", "Lib/Formatter.cs", "App/Program.cs",
            "App/Report.cs", "Lib.Tests/CalcTests.cs", "Lib.Tests/GreeterTests.cs", "App.Tests/ReportTests.cs",
        ];
        foreach (var relative in relativePaths)
            repo.Write(relative, repo.Read(relative) + "// coalescing probe\n");
        var paths = relativePaths.Select(repo.PathOf).ToList();
        var roundsBefore = workspace.KnownSyncRounds;

        var syncs = paths.SelectMany(path => new[] { path, path })
            .Select(path => workspace.SyncAndPinAsync([path], TestContext.Current.CancellationToken))
            .ToList();
        var generations = await Task.WhenAll(syncs);

        var rounds = workspace.KnownSyncRounds - roundsBefore;
        Assert.True(rounds is >= 1 and <= 2, $"16 concurrent known-path syncs ran {rounds} rounds, at most 2");
        Assert.True(generations.Select(generation => generation.Number).Distinct().Count() <= 2, "every waiter shares the running or the queued sync");
        var latest = generations.OrderByDescending(generation => generation.Number).First();
        foreach (var path in paths)
            Assert.Contains(path, latest.Changed);
        for (var i = 0; i < paths.Count; i++)
        {
            Assert.Contains(paths[i], generations[2 * i].Changed);
            Assert.Contains(paths[i], generations[2 * i + 1].Changed);
        }
    }

    [Fact]
    public async Task Known_path_syncs_arriving_while_the_writer_is_held_share_the_queued_round()
    {
        using var repo = FixtureRepo.CreateStandard();
        using var workspace = new RepoWorkspace(repo.Root, _ => { });
        await workspace.InitializeAsync(TestContext.Current.CancellationToken);
        repo.Replace("Lib/Calc.cs", "a + b", "a - b");
        var path = repo.PathOf("Lib/Calc.cs");
        var roundsBefore = workspace.KnownSyncRounds;
        using var hold = await workspace.HoldWriterForTestAsync(TestContext.Current.CancellationToken);

        var syncs = Enumerable.Range(0, 8)
            .Select(_ => workspace.SyncAndPinAsync([path], TestContext.Current.CancellationToken))
            .ToList();
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.All(syncs, sync => Assert.False(sync.IsCompleted));

        hold.Dispose();
        var generations = await Task.WhenAll(syncs);

        var rounds = workspace.KnownSyncRounds - roundsBefore;
        Assert.True(rounds is >= 1 and <= 2, $"8 known-path syncs behind a held writer ran {rounds} rounds, at most 2");
        Assert.All(generations, generation => Assert.Contains(path, generation.Changed));
    }

    [Fact]
    public async Task Cancelling_one_known_path_waiter_does_not_cancel_the_shared_round()
    {
        using var repo = FixtureRepo.CreateStandard();
        using var workspace = new RepoWorkspace(repo.Root, _ => { });
        await workspace.InitializeAsync(TestContext.Current.CancellationToken);
        repo.Replace("Lib/Calc.cs", "a + b", "a - b");
        var path = repo.PathOf("Lib/Calc.cs");
        using var hold = await workspace.HoldWriterForTestAsync(TestContext.Current.CancellationToken);
        using var waiterLifetime = new CancellationTokenSource();
        var cancelled = workspace.SyncAndPinAsync([path], waiterLifetime.Token);
        var survivor = workspace.SyncAndPinAsync([path], TestContext.Current.CancellationToken);

        waiterLifetime.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);

        hold.Dispose();
        var generation = await survivor;
        Assert.Contains(path, generation.Changed);
        Assert.Contains(path, workspace.PinGeneration().Changed);
    }

    [Fact]
    public async Task Small_known_sync_updates_only_its_path_delta()
    {
        using var repo = FixtureRepo.CreateStandard();
        using var workspace = new RepoWorkspace(repo.Root, _ => { });
        await workspace.InitializeAsync(TestContext.Current.CancellationToken);
        var overlay = workspace.PrimaryOverlay;
        var refreshesBefore = overlay.IncrementalDeltaRefreshes;
        repo.Replace("Lib/Calc.cs", "a + b", "a - b");
        var path = repo.PathOf("Lib/Calc.cs");

        await overlay.SyncAndPinAsync([path], TestContext.Current.CancellationToken);

        Assert.Equal(refreshesBefore + 1, overlay.IncrementalDeltaRefreshes);
        Assert.Equal(1, overlay.DeltaCount);
        Assert.True(overlay.TryGetDelta(path, out var text));
        Assert.Contains("a - b", text!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Small_known_sync_that_restores_HEAD_content_removes_the_delta_incrementally()
    {
        using var repo = FixtureRepo.CreateStandard();
        using var workspace = new RepoWorkspace(repo.Root, _ => { });
        await workspace.InitializeAsync(TestContext.Current.CancellationToken);
        var overlay = workspace.PrimaryOverlay;
        var original = repo.Read("Lib/Calc.cs");
        repo.Replace("Lib/Calc.cs", "a + b", "a - b");
        var path = repo.PathOf("Lib/Calc.cs");
        await overlay.SyncAndPinAsync([path], TestContext.Current.CancellationToken);
        Assert.Equal(1, overlay.DeltaCount);
        var refreshesBefore = overlay.IncrementalDeltaRefreshes;
        repo.Write("Lib/Calc.cs", original);

        await overlay.SyncAndPinAsync([path], TestContext.Current.CancellationToken);

        Assert.Equal(refreshesBefore + 1, overlay.IncrementalDeltaRefreshes);
        Assert.Equal(0, overlay.DeltaCount);
        Assert.False(overlay.TryGetDelta(path, out _));
    }

    [Fact]
    public async Task Sync_after_HEAD_moves_refreshes_every_delta()
    {
        using var repo = FixtureRepo.CreateStandard();
        using var workspace = new RepoWorkspace(repo.Root, _ => { });
        await workspace.InitializeAsync(TestContext.Current.CancellationToken);
        var overlay = workspace.PrimaryOverlay;
        repo.Replace("Lib/Calc.cs", "a + b", "a - b");
        var path = repo.PathOf("Lib/Calc.cs");
        await overlay.SyncAndPinAsync([path], TestContext.Current.CancellationToken);
        Assert.Equal(1, overlay.DeltaCount);
        var headBefore = overlay.Tracker.Head;
        var refreshesBefore = overlay.IncrementalDeltaRefreshes;
        repo.Commit("coalescing probe");

        var generation = await overlay.SyncAndPinAsync([path], TestContext.Current.CancellationToken);

        Assert.NotEqual(headBefore, generation.Head);
        Assert.Equal(refreshesBefore, overlay.IncrementalDeltaRefreshes);
        Assert.Equal(0, overlay.DeltaCount);
        Assert.DoesNotContain(path, generation.Changed);
    }

    [Fact]
    public async Task Known_sync_past_the_incremental_bound_refreshes_every_delta()
    {
        using var repo = FixtureRepo.CreateStandard();
        using var workspace = new RepoWorkspace(repo.Root, _ => { });
        await workspace.InitializeAsync(TestContext.Current.CancellationToken);
        var overlay = workspace.PrimaryOverlay;
        var refreshesBefore = overlay.IncrementalDeltaRefreshes;
        repo.Replace("Lib/Calc.cs", "a + b", "a - b");
        var path = repo.PathOf("Lib/Calc.cs");
        var paths = Enumerable.Repeat(path, 33).ToArray();

        await overlay.SyncAndPinAsync(paths, TestContext.Current.CancellationToken);

        Assert.Equal(refreshesBefore, overlay.IncrementalDeltaRefreshes);
        Assert.Equal(1, overlay.DeltaCount);
        Assert.True(overlay.TryGetDelta(path, out var text));
        Assert.Contains("a - b", text!.ToString(), StringComparison.Ordinal);
    }
}
