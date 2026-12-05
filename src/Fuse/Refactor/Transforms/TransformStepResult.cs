using Fuse.Paths;
using Fuse.Refactor.Model;
using Microsoft.CodeAnalysis;
namespace Fuse.Refactor.Transforms;

/// <summary>Output of one in-memory refactoring transform step over an immutable Roslyn <see cref="Solution"/>.</summary>
/// <param name="Solution">Transformed immutable solution snapshot.</param>
/// <param name="Moves">File moves planned by this step.</param>
/// <param name="Deletes">File deletions planned by this step.</param>
/// <param name="Conflicts">Hard conflicts detected during this step.</param>
/// <param name="OldNamesForAdvisoryScan">Old symbol or namespace names to scan for read-only non-C# advisories.</param>
internal sealed record TransformStepResult(
    Solution Solution,
    IReadOnlyList<(RepoPath Source, RepoPath Target)> Moves,
    IReadOnlyList<RepoPath> Deletes,
    IReadOnlyList<RefactorConflict> Conflicts,
    IReadOnlyList<string> OldNamesForAdvisoryScan);
