using Fuse.Identity;
using Fuse.Operations.Worktrees;
using Fuse.Tests.Fixtures;
namespace Fuse.Tests.Scale;

/// <summary>
///     Many git worktrees of one repository at once: sixteen secondary worktrees coexist on the CI
///     runners, and sixty-four and one hundred run under the heavy trait on a workstation. The fixture
///     repository carries no buildable projects, so adding a worktree is a <c>git worktree add</c>
///     with no restore behind it and every count stays a cheap in-process-scale assertion. Pool slot
///     naming over the full 256 range is proven without creating 256 directories.
/// </summary>
public class ManyWorktreesTests
{
    /// <summary>How many secondary worktrees the CI case holds at once.</summary>
    private const int CiWorktrees = 16;

    /// <summary>How many secondary worktrees the first heavy case holds at once.</summary>
    private const int HeavyWorktrees64 = 64;

    /// <summary>How many secondary worktrees the second heavy case holds at once.</summary>
    private const int HeavyWorktrees100 = 100;

    [Fact]
    public void Sixteen_git_worktrees_coexist_and_each_reads_the_same_head()
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["README.md"] = "shared head\n",
            ["Lib/Calc.cs"] = "namespace Lib;\n",
        });
        var worktrees = new List<WorktreeHarness>();
        try
        {
            for (var i = 0; i < CiWorktrees; i++)
                worktrees.Add(WorktreeHarness.Add(repo, $"many16-{i}"));

            Assert.Equal(CiWorktrees, worktrees.Select(w => w.Root.Path).Distinct(StringComparer.Ordinal).Count());
            Assert.All(worktrees, w => Assert.Equal("shared head\n", File.ReadAllText(Path.Combine(w.DirectoryPath, "README.md"))));

            var listed = WorktreeHarness.RunGit(repo.Path, "worktree", "list", "--porcelain")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Count(line => line.StartsWith("worktree ", StringComparison.Ordinal));
            Assert.Equal(CiWorktrees + 1, listed);
        }
        finally
        {
            foreach (var worktree in worktrees)
                worktree.Dispose();
        }
    }

    [Fact]
    public void Pool_slot_names_cover_1_to_256_and_refuse_outside()
    {
        for (var number = 1; number <= PlanLimits.MaxWorkers; number++)
        {
            var name = WorktreePool.SlotNameFor(number);
            Assert.True(WorktreePool.TrySlotNumber(name, out var roundTrip));
            Assert.Equal(number, roundTrip);
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => WorktreePool.SlotNameFor(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => WorktreePool.SlotNameFor(PlanLimits.MaxWorkers + 1));
        Assert.False(WorktreePool.TrySlotNumber("slot-0", out _));
        Assert.False(WorktreePool.TrySlotNumber("slot-257", out _));
        Assert.False(WorktreePool.TrySlotNumber("slot-01", out _));
        Assert.False(WorktreePool.TrySlotNumber(WorktreePool.IntegrationSlotName, out _));
        Assert.False(WorktreePool.TrySlotNumber("slot-1/../slot-2", out _));
    }

    [Fact]
    [Trait("Scale", "Heavy")]
    public void Sixty_four_git_worktrees_coexist_on_one_repository()
    {
        AssertManyWorktreesCoexist(HeavyWorktrees64);
    }

    [Fact]
    [Trait("Scale", "Heavy")]
    public void One_hundred_git_worktrees_coexist_on_one_repository()
    {
        AssertManyWorktreesCoexist(HeavyWorktrees100);
    }

    /// <summary>Adds <paramref name="count"/> secondary worktrees of one empty repository, proves each one reads the same files, then removes them all.</summary>
    /// <param name="count">How many worktrees to hold at once.</param>
    private static void AssertManyWorktreesCoexist(int count)
    {
        using var repo = FixtureRepo.CreateEmpty(new Dictionary<string, string>
        {
            ["README.md"] = "shared head\n",
        });
        var worktrees = new List<WorktreeHarness>();
        try
        {
            for (var i = 0; i < count; i++)
                worktrees.Add(WorktreeHarness.Add(repo, $"many{count}-{i}"));

            Assert.Equal(count, worktrees.Select(w => w.Root.Path).Distinct(StringComparer.Ordinal).Count());
            Assert.All(worktrees, w => Assert.Equal("shared head\n", File.ReadAllText(Path.Combine(w.DirectoryPath, "README.md"))));
        }
        finally
        {
            foreach (var worktree in worktrees)
                worktree.Dispose();
        }

        WorktreeHarness.Prune(repo.Path);
        var listed = WorktreeHarness.RunGit(repo.Path, "worktree", "list", "--porcelain")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Count(line => line.StartsWith("worktree ", StringComparison.Ordinal));
        Assert.Equal(1, listed);
    }
}
