using Fuse.Check.Analyzers;
using Fuse.Check.Diagnostics;
using Fuse.Check.Model;
using Fuse.Check.Pipeline;
using Fuse.Check.Sessions;
using Fuse.Protocol.Requests;
using Fuse.Testing.Caching;
using Fuse.Testing.Model.Caching;
using Fuse.Tests.Fixtures;
using Fuse.Workspace.Views;
using Microsoft.CodeAnalysis;
namespace Fuse.Tests.Unit;

/// <summary>
///     The cache bounds a swarm of sessions shares: the kept answers and file hashes a check reuses, the
///     session views kept, the files attribution decides between sessions, and the candidates one judge
///     call scores. The session-view limit scales with the engine memory ceiling, and a binding loop's
///     inner parallelism divides the logical cores across the readers running at once. The diagnostic and
///     slice test caches hold their entries least recently used first past their bounds.
/// </summary>
public class SwarmCacheBoundsTests
{
    private static readonly CheckResult EmptyResult = new([], 0, [], [], 0, false, 0, 0, 0);

    [Fact]
    public void The_kept_answer_and_file_hash_bounds_cover_a_swarm_of_editors()
    {
        Assert.Equal(2048, KeptCheck.MaxFileHashEntries);
        Assert.True(KeptCheck.MaxFileHashEntries >= 4 * KeptCheck.MaxChangedFiles);
        Assert.Equal(500, KeptCheck.MaxChangedFiles);
        Assert.Equal(64, KeptCheck.MaxEntries);
        Assert.Equal(64, new KeptCheck().KeptLimit);
    }

    [Fact]
    public void The_answer_unused_the_longest_goes_past_the_raised_cap()
    {
        var kept = new KeptCheck();
        for (var i = 0; i < KeptCheck.MaxEntries + 1; i++)
            kept.Keep($"kept-{i}", EmptyResult);

        Assert.False(kept.TryGet("kept-0", out _));
        Assert.True(kept.TryGet("kept-1", out _));
        Assert.True(kept.TryGet($"kept-{KeptCheck.MaxEntries}", out _));
    }

    [Fact]
    public void The_judge_bounds_cover_a_swarm_of_candidates()
    {
        Assert.Equal(256, JudgeLimits.MaxCandidates);
        Assert.Equal(128 * 1024 * 1024, JudgeLimits.MaxTotalDiffBytes);
        Assert.Equal(2 * 1024 * 1024, JudgeLimits.MaxDiffBytes);
    }

    [Fact]
    public void Attribution_decides_five_times_the_files_it_decided_for_one_session()
    {
        Assert.Equal(200, SessionAttribution.MaxDecidedFiles);
    }

    [Theory]
    [InlineData(0L, 16)]
    [InlineData(-1L, 16)]
    [InlineData(1L * 1024 * 1024, 16)]
    [InlineData(768L * 1024 * 1024, 16)]
    [InlineData(2L * 1024 * 1024 * 1024, 16)]
    [InlineData(4L * 1024 * 1024 * 1024, 32)]
    [InlineData(8L * 1024 * 1024 * 1024, 64)]
    [InlineData(16L * 1024 * 1024 * 1024, 128)]
    [InlineData(1024L * 1024 * 1024 * 1024, 256)]
    public void The_kept_limit_scales_with_the_memory_ceiling(long ceilingBytes, int expected)
    {
        Assert.Equal(expected, SessionViews.MaxKeptForCeilingBytes(ceilingBytes));
        Assert.Equal(expected, new SessionViews(ceilingBytes).KeptLimit);
    }

    [Fact]
    public void An_unspecified_ceiling_keeps_the_default_number_of_views()
    {
        Assert.Equal(16, SessionViews.DefaultMaxKept);
        Assert.Equal(SessionViews.DefaultMaxKept, SessionViews.MaxKept);
        Assert.Equal(16, new SessionViews().KeptLimit);
        Assert.Equal(16, new SessionViews(0).KeptLimit);
    }

    [Fact]
    public void The_resolved_default_ceiling_keeps_a_bounded_number_of_views()
    {
        var ceilingBytes = SessionViews.ResolveDefaultCeilingBytes();

        Assert.True(ceilingBytes > 0);
        var limit = SessionViews.MaxKeptForCeilingBytes(ceilingBytes);
        Assert.InRange(limit, SessionViews.MinMaxKept, SessionViews.MaxMaxKept);
        Assert.Equal(limit, new SessionViews(ceilingBytes).KeptLimit);
    }

    [Fact]
    public void Past_its_scaled_limit_the_view_unused_the_longest_goes()
    {
        using var workspace = new AdhocWorkspace();
        var solution = workspace.CurrentSolution;

        Solution Next()
        {
            var info = ProjectInfo.Create(ProjectId.CreateNewId(), VersionStamp.Default, "P", "P", LanguageNames.CSharp);
            solution = solution.AddProject(info);
            return solution;
        }

        var store = new SessionViews(768L * 1024 * 1024);
        Assert.Equal(SessionViews.MinMaxKept, store.KeptLimit);
        var source = Next();
        for (var i = 0; i < store.KeptLimit + 1; i++)
            store.Add(source, $"set-{i}", [], Next());

        Assert.Equal(store.KeptLimit, store.Count);
        Assert.False(store.TryTake(source, "set-0", out _));
        Assert.True(store.TryTake(source, $"set-{store.KeptLimit}", out _));
    }

    [Fact]
    public void The_adaptive_inner_parallelism_divides_the_cores_across_the_active_readers()
    {
        var cores = Environment.ProcessorCount;

        Assert.Equal(cores, IntroducedErrors.AdaptiveInnerParallelism(1));
        Assert.Equal(cores, IntroducedErrors.AdaptiveInnerParallelism(0));
        Assert.Equal(cores, IntroducedErrors.AdaptiveInnerParallelism(-3));
        Assert.Equal(Math.Max(1, cores / 31), IntroducedErrors.AdaptiveInnerParallelism(31));
        Assert.Equal(1, IntroducedErrors.AdaptiveInnerParallelism(100_000));
    }

    [Fact]
    public void A_given_inner_parallelism_budget_is_clamped_to_the_cores()
    {
        var cores = Environment.ProcessorCount;

        Assert.Equal(cores, IntroducedErrors.ResolveInnerParallelism(null));
        Assert.Equal(1, IntroducedErrors.ResolveInnerParallelism(() => 0));
        Assert.Equal(1, IntroducedErrors.ResolveInnerParallelism(() => -2));
        Assert.Equal(Math.Clamp(3, 1, Math.Max(1, cores)), IntroducedErrors.ResolveInnerParallelism(() => 3));
        Assert.Equal(cores, IntroducedErrors.ResolveInnerParallelism(() => int.MaxValue));
    }

    [Theory]
    [InlineData(0L, 64)]
    [InlineData(-1L, 64)]
    [InlineData(2L * 1024 * 1024 * 1024, 64)]
    [InlineData(8L * 1024 * 1024 * 1024, 256)]
    [InlineData(32L * 1024 * 1024 * 1024, 512)]
    [InlineData(1024L * 1024 * 1024 * 1024, 512)]
    public void The_kept_answer_limit_scales_with_the_memory_ceiling(long ceilingBytes, int expected)
    {
        Assert.Equal(expected, KeptCheck.KeptLimitForCeilingBytes(ceilingBytes));
        Assert.Equal(expected, new KeptCheck(ceilingBytes).KeptLimit);
    }

    [Fact]
    public void Past_a_scaled_cap_the_answer_unused_the_longest_goes()
    {
        var kept = new KeptCheck(8L * 1024 * 1024 * 1024);
        Assert.Equal(256, kept.KeptLimit);
        for (var i = 0; i < kept.KeptLimit + 1; i++)
            kept.Keep($"kept-{i}", EmptyResult);

        Assert.False(kept.TryGet("kept-0", out _));
        Assert.True(kept.TryGet("kept-1", out _));
        Assert.True(kept.TryGet($"kept-{kept.KeptLimit}", out _));
    }

    [Fact]
    public void The_diagnostic_cache_bounds_baseline_files_by_least_recent_use()
    {
        var cache = new DiagnosticCache(() => 0, new CompilationAnalyses());
        var root = FixtureRepo.CheckoutRoot;
        Assert.Equal(4096, DiagnosticCache.MaxFileEntries);
        for (var i = 0; i < DiagnosticCache.MaxFileEntries; i++)
            cache.StoreBaselineFile(1, root.PathOf($"Lib/F{i}.cs"), [], compilationWide: true);

        Assert.True(cache.TryGetBaselineFile(1, root.PathOf("Lib/F0.cs"), compilationWide: true, out _));
        cache.StoreBaselineFile(1, root.PathOf($"Lib/F{DiagnosticCache.MaxFileEntries}.cs"), [], compilationWide: true);

        Assert.True(cache.TryGetBaselineFile(1, root.PathOf("Lib/F0.cs"), compilationWide: true, out _));
        Assert.False(cache.TryGetBaselineFile(1, root.PathOf("Lib/F1.cs"), compilationWide: true, out _));
    }

    [Fact]
    public void The_diagnostic_cache_bounds_baseline_projects_by_least_recent_use()
    {
        var cache = new DiagnosticCache(() => 0, new CompilationAnalyses());
        Assert.Equal(2048, DiagnosticCache.MaxProjectEntries);
        var projects = Enumerable.Range(0, DiagnosticCache.MaxProjectEntries).Select(_ => ProjectId.CreateNewId()).ToList();
        foreach (var project in projects)
            cache.StoreBaselineProject(1, project, []);

        cache.StoreBaselineProject(1, ProjectId.CreateNewId(), []);

        Assert.False(cache.TryGetBaselineProject(1, projects[0], out _));
        Assert.True(cache.TryGetBaselineProject(1, projects[1], out _));
    }

    [Fact]
    public void The_diagnostic_cache_bounds_working_tree_files_by_least_recent_use()
    {
        var cache = new DiagnosticCache(() => 0, new CompilationAnalyses());
        var key = new DiagnosticCache.FileKey("checksum", 1, 0);
        var project = ProjectId.CreateNewId();
        var documents = Enumerable.Range(0, DiagnosticCache.MaxFileEntries + 1).Select(_ => DocumentId.CreateNewId(project)).ToList();
        foreach (var document in documents)
            cache.StoreCurrentFile(document, key, []);

        Assert.False(cache.TryGetCurrentFile(documents[0], key, out _));
        Assert.True(cache.TryGetCurrentFile(documents[1], key, out _));
        Assert.True(cache.TryGetCurrentFile(documents[^1], key, out _));
    }

    [Theory]
    [InlineData(0L, 512)]
    [InlineData(-1L, 512)]
    [InlineData(8L * 1024 * 1024 * 1024, 512)]
    [InlineData(16L * 1024 * 1024 * 1024, 1024)]
    [InlineData(64L * 1024 * 1024 * 1024, 4096)]
    [InlineData(1024L * 1024 * 1024 * 1024, 4096)]
    public void The_slice_test_cache_limit_scales_with_the_memory_ceiling(long ceilingBytes, int expected)
    {
        Assert.Equal(expected, SliceTestCache.MemoryLimitForCeilingBytes(ceilingBytes));
        var directory = Path.Combine(Path.GetTempPath(), "fuse-slice-bounds-" + Guid.NewGuid().ToString("N"));
        try
        {
            Assert.Equal(expected, new SliceTestCache(directory, ceilingBytes: ceilingBytes).MemoryLimit);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void The_slice_test_cache_evicts_the_entry_used_least_recently_in_memory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "fuse-slice-bounds-" + Guid.NewGuid().ToString("N"));
        try
        {
            var cache = new SliceTestCache(directory);
            Assert.Equal(SliceTestCache.MaxMemoryEntries, cache.MemoryLimit);
            for (var i = 0; i < cache.MemoryLimit; i++)
                cache.Store(new SliceCacheResult($"k{i}", "P.csproj", "P", "net10.0", 1, 0, 0, 0, DateTime.UtcNow, []));

            Assert.NotNull(cache.TryGet("k0"));
            cache.Store(new SliceCacheResult($"k{cache.MemoryLimit}", "P.csproj", "P", "net10.0", 1, 0, 0, 0, DateTime.UtcNow, []));

            // With the stored results gone, only what memory kept can answer: k0 was used again, so k1 went.
            Directory.Delete(SliceTestCache.DirectoryFor(directory), recursive: true);
            Assert.NotNull(cache.TryGet("k0"));
            Assert.Null(cache.TryGet("k1"));
            Assert.NotNull(cache.TryGet($"k{cache.MemoryLimit}"));
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }
}
