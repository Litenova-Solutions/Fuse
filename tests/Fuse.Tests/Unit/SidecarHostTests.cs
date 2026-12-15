using Fuse.Languages.Frontend;
namespace Fuse.Tests.Unit;

public class SidecarHostTests
{
    [Fact]
    public void NodeLocator_parses_major_versions_and_locates_node_20_plus()
    {
        Assert.Equal(22, NodeLocator.ParseMajorVersion("v22.14.0\n"));
        Assert.Equal(20, NodeLocator.ParseMajorVersion("20.11.1"));
        Assert.Null(NodeLocator.ParseMajorVersion(""));
        Assert.Null(NodeLocator.ParseMajorVersion("not-a-version"));

        var probe = NodeLocator.Locate();
        if (probe.IsAvailable)
            Assert.True(probe.MajorVersion >= NodeLocator.MinimumMajorVersion);
        else
            Assert.False(string.IsNullOrWhiteSpace(probe.Advisory));
    }

    [Fact]
    public void WorkerExtractor_extracts_all_four_embedded_mjs_scripts_idempotently()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"fuse-workers-test-{Guid.NewGuid():N}");
        try
        {
            var extracted = WorkerExtractor.EnsureExtracted(dir);
            Assert.Equal(dir, extracted);
            foreach (var name in WorkerExtractor.WorkerFiles)
            {
                var full = Path.Combine(dir, name);
                Assert.True(File.Exists(full), $"missing extracted worker: {name}");
                Assert.True(new FileInfo(full).Length > 0);
            }

            // Second call keeps matching files untouched without error.
            var before = File.GetLastWriteTimeUtc(Path.Combine(dir, "frontend-worker.mjs"));
            WorkerExtractor.EnsureExtracted(dir);
            Assert.Equal(before, File.GetLastWriteTimeUtc(Path.Combine(dir, "frontend-worker.mjs")));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task SidecarProcess_and_FrontendWorkerPool_serve_ping_and_stats_and_shed()
    {
        var node = NodeLocator.Locate();
        Assert.SkipUnless(node.IsAvailable, "Node.js 20+ required");

        var dir = Path.Combine(Path.GetTempPath(), $"fuse-sidecar-test-{Guid.NewGuid():N}");
        try
        {
            using var pool = new FrontendWorkerPool(workersDirectoryOverride: dir);
            Assert.InRange(pool.MaxTotalWorkers, 2, 8);
            Assert.True(pool.PerWorkerHeapBytes >= 256L * 1024 * 1024);

            using var ping = await pool.CallAsync("frontend-worker.mjs", "test-shard", Environment.CurrentDirectory, "ping", null, TestContext.Current.CancellationToken);
            Assert.True(ping.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(ping.RootElement.GetProperty("result").GetProperty("pong").GetBoolean());

            using var stats = await pool.CallAsync("frontend-worker.mjs", "test-shard", Environment.CurrentDirectory, "stats", null, TestContext.Current.CancellationToken);
            Assert.True(stats.RootElement.GetProperty("result").GetProperty("rssBytes").GetInt64() > 0);

            await pool.ShedAsync(TestContext.Current.CancellationToken);
            Assert.Equal(0, pool.TotalMemoryUsageBytes());
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }
}
