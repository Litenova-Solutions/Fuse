using Fuse.Paths;
namespace Fuse.Testing.Abstractions;

/// <summary>What planning the affected tests for a change set found: the projects, the counts, and one sentence why.</summary>
public sealed class TestPlanSummary
{
    /// <summary>Repository-relative test project paths that hold a planned run.</summary>
    public required IReadOnlyList<RepoPath> AffectedProjects { get; init; }

    /// <summary>Test methods selected, counted from the test sources without discovery.</summary>
    public required int SelectedTests { get; init; }

    /// <summary>Test methods in the repository, counted the same way.</summary>
    public required int TotalTests { get; init; }

    /// <summary>One sentence stating what was selected and why.</summary>
    public required string Summary { get; init; }
}
