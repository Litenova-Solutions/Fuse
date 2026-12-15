using Fuse.Tests.Fixtures;
using Fuse.Workspace.Blueprints;
using Fuse.Workspace.Generations;
using Microsoft.CodeAnalysis;
namespace Fuse.Tests.Engine;

public class WorktreeResourceSharingTests
{
    [Fact]
    public async Task Opening_four_secondary_worktrees_shares_one_resource_cache_and_its_metadata_references()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var engine = await InProcessEngine.StartAsync();
        var workspace = engine.Workspace;
        var primaryApp = workspace.Graph.Projects.Single(p => p.Name == "App");
        await workspace.EnsureLoadedAsync([primaryApp], cancellationToken);
        var cache = workspace.ResourceCache;
        var metadataAfterPrimary = cache.MetadataCount;
        Assert.True(metadataAfterPrimary > 0, "loading the primary App project caches its metadata references");

        var worktrees = new List<WorktreeHarness>();
        try
        {
            for (var i = 0; i < 4; i++)
                worktrees.Add(WorktreeHarness.Add(engine.Repo, "share"));

            var overlays = new List<WorktreeOverlay> { workspace.PrimaryOverlay };
            foreach (var worktree in worktrees)
                overlays.Add(await worktree.RegisterAsync(workspace, cancellationToken));

            foreach (var overlay in overlays)
                Assert.Same(cache, overlay.ResourceCache);

            var distinctReferences = new HashSet<MetadataReference>(ReferenceEqualityComparer.Instance);
            var loadedCounts = new List<int>();
            foreach (var overlay in overlays)
            {
                var app = overlay.Graph.Projects.Single(p => p.Name == "App");
                var generation = await overlay.EnsureLoadedAndPinAsync([app], cancellationToken);
                var project = RepoWorkspace.ProjectsFor(generation.Current, app).Single();
                loadedCounts.Add(project.MetadataReferences.Count);
                foreach (var reference in project.MetadataReferences)
                    distinctReferences.Add(reference);
            }

            Assert.All(loadedCounts, count => Assert.Equal(loadedCounts[0], count));
            Assert.Equal(loadedCounts[0], distinctReferences.Count);
            Assert.Equal(metadataAfterPrimary, cache.MetadataCount);
        }
        finally
        {
            foreach (var worktree in worktrees)
                worktree.Dispose();
        }
    }

    [Fact]
    public async Task RepoWorkspace_constructor_forwards_a_shared_resource_cache_to_its_primary_overlay()
    {
        using var repo = FixtureRepo.CreateStandard();
        var cancellationToken = TestContext.Current.CancellationToken;
        using var primary = new RepoWorkspace(repo.Root, _ => { });
        await primary.InitializeAsync(cancellationToken);
        Assert.IsType<BlueprintResourceCache>(primary.ResourceCache);

        using var shared = new RepoWorkspace(repo.Root, _ => { }, primary.ResourceCache);
        await shared.InitializeAsync(cancellationToken);
        Assert.Same(primary.ResourceCache, shared.ResourceCache);
        Assert.Same(primary.ResourceCache, shared.PrimaryOverlay.ResourceCache);

        using var own = new RepoWorkspace(repo.Root, _ => { });
        await own.InitializeAsync(cancellationToken);
        Assert.NotSame(primary.ResourceCache, own.ResourceCache);
    }
}
