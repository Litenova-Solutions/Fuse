using Fuse.Paths;
namespace Fuse.Refactoring.Abstractions;

/// <summary>An immutable in-memory refactoring plan: text replacements per file, never written to disk.</summary>
public sealed class WorkspaceEditPlan
{
    /// <summary>The planned text replacements, keyed by the canonical repository path of each edited file.</summary>
    public required IReadOnlyDictionary<RepoPath, IReadOnlyList<TextReplacement>> Edits { get; init; }
}
