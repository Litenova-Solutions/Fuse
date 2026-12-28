using Fuse.Check.Model;
using Fuse.Paths;
namespace Fuse.Refactor.Model;

/// <summary>Domain result of planning and verifying a semantic C# refactoring.</summary>
internal sealed record RefactorResult(
    bool IsClean,
    string Summary,
    IReadOnlyList<PlannedFileMove> Moves,
    IReadOnlyList<PlannedFileEdit> Edits,
    IReadOnlyList<RepoPath> Deletes,
    IReadOnlyList<RefactorConflict> Conflicts,
    IReadOnlyList<IntroducedError> IntroducedErrors,
    IReadOnlyList<string> OtherFileMentions,
    string? UnifiedDiff,
    long ElapsedMs);
