using Fuse.Check.Diagnostics;
using Fuse.Check.Model;
using Fuse.Check.Pipeline;
using Fuse.Check.Sessions;
using Fuse.Protocol.Requests;
using Fuse.Workspace.Views;
using Microsoft.CodeAnalysis;
namespace Fuse.Tests.Unit;

/// <summary>
///     The cache bounds a swarm of sessions shares: the kept answers and file hashes a check reuses, the
///     session views kept, the files attribution decides between sessions, and the candidates one judge
///     call scores. The session-view limit scales with the engine memory ceiling, and a binding loop's
///     inner parallelism divides the logical cores across the readers running at once.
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
    [InlineData(0L, 32)]
    [InlineData(-1L, 32)]
    [InlineData(1L * 1024 * 1024, 8)]
    [InlineData(768L * 1024 * 1024, 8)]
    [InlineData(2L * 1024 * 1024 * 1024, 8)]
    [InlineData(4L * 1024 * 1024 * 1024, 16)]
    [InlineData(8L * 1024 * 1024 * 1024, 32)]
    [InlineData(16L * 1024 * 1024 * 1024, 64)]
    [InlineData(1024L * 1024 * 1024 * 1024, 64)]
    public void The_kept_limit_scales_with_the_memory_ceiling(long ceilingBytes, int expected)
    {
        Assert.Equal(expected, SessionViews.MaxKeptForCeilingBytes(ceilingBytes));
        Assert.Equal(expected, new SessionViews(ceilingBytes).KeptLimit);
    }

    [Fact]
    public void An_unspecified_ceiling_keeps_the_default_number_of_views()
    {
        Assert.Equal(32, SessionViews.DefaultMaxKept);
        Assert.Equal(SessionViews.DefaultMaxKept, SessionViews.MaxKept);
        Assert.Equal(32, new SessionViews().KeptLimit);
        Assert.Equal(32, new SessionViews(0).KeptLimit);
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
}
