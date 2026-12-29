using Fuse.Paths;
namespace Fuse.Refactor.Model;

/// <summary>One hard conflict recorded while planning a refactoring.</summary>
/// <param name="Kind">Conflict category.</param>
/// <param name="Path">Canonical repository path where the conflict occurred.</param>
/// <param name="Message">Human-readable explanation naming the fix or conflicting owner.</param>
internal sealed record RefactorConflict(
    RefactorConflictKind Kind,
    RepoPath Path,
    string Message);
