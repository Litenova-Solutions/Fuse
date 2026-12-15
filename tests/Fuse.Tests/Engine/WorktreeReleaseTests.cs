using Fuse.Engine.Routing;
using Fuse.Engine.Scheduling;
using Fuse.Protocol.Analysis;
using Fuse.Protocol.Requests;
using Fuse.Protocol.Transport;
using Fuse.Telemetry;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Engine;

/// <summary>
///     Releasing a secondary worktree closes its watcher and its git reader so the directory deletes, while the
///     primary keeps answering; a later request for the worktree starts a fresh router.
/// </summary>
public class WorktreeReleaseTests
{
    [Fact]
    public async Task Release_closes_the_worktree_and_the_primary_keeps_answering()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var repo = FixtureRepo.CreateStandard();
        var log = new EngineLog(repo.Root.StateDirectory);
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var scheduler = new Scheduler(Scheduler.DefaultReaderCount);
        var router = new RequestRouter(repo.Root, log, scheduler, new MemoryBudget());
        WorktreeHarness? wt2 = null;
        try
        {
            await router.InitializeAsync(shutdown.Token);
            Assert.Empty((await CheckAsync(router, worktreeRoot: null)).Report.Errors);

            wt2 = WorktreeHarness.Add(repo, "release");
            Assert.Empty((await CheckAsync(router, wt2.Root.Path)).Report.Errors);

            Assert.True(router.TryReleaseWorktree(wt2.Root.Path));
            Assert.False(router.TryReleaseWorktree(repo.Root.Path));
            Assert.False(router.TryReleaseWorktree(null));
            Assert.False(router.TryReleaseWorktree(""));

            // A later request for the released worktree starts a fresh router for it.
            Assert.Empty((await CheckAsync(router, wt2.Root.Path)).Report.Errors);
            Assert.True(router.TryReleaseWorktree(wt2.Root.Path));

            Assert.True(await WorktreeHarness.DeleteWithRetriesAsync(wt2.DirectoryPath, cancellationToken), "the released worktree directory never deleted");
            Assert.False(Directory.Exists(wt2.DirectoryPath));

            Assert.Empty((await CheckAsync(router, worktreeRoot: null)).Report.Errors);
        }
        finally
        {
            await shutdown.CancelAsync();
            await router.WaitForPreloadAsync();
            router.Dispose();
            wt2?.Dispose();
        }
    }

    private static async Task<EngineResponse.CheckAnswered> CheckAsync(RequestRouter router, string? worktreeRoot) =>
        Assert.IsType<EngineResponse.CheckAnswered>(await router.HandleAsync(
            new EngineRequest.CheckChanges(WaitForLoad: true) { BuildId = EngineVersion.Build, WorktreeRoot = worktreeRoot },
            TestContext.Current.CancellationToken));
}
