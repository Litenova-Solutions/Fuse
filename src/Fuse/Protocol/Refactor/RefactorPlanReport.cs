using Fuse.Protocol.Check;
namespace Fuse.Protocol.Refactor;

/// <summary>Wire answer for <c>fuse refactor</c>: verified edits, moves, conflicts, introduced errors, and advisories.</summary>
internal sealed record RefactorPlanReport(
    bool IsClean,
    string Summary,
    PlannedMove[] Moves,
    PlannedEdit[] Edits,
    string[] Deletes,
    ReportedRefactorConflict[] Conflicts,
    ReportedError[] IntroducedErrors,
    string[] OtherFileMentions,
    string? UnifiedDiff,
    long ElapsedMs)
{
    /// <summary>Planned file moves, never null after deserialization.</summary>
    public PlannedMove[] Moves { get; init; } = Moves ?? [];

    /// <summary>Planned file edits, never null after deserialization.</summary>
    public PlannedEdit[] Edits { get; init; } = Edits ?? [];

    /// <summary>Planned file deletions, never null after deserialization.</summary>
    public string[] Deletes { get; init; } = Deletes ?? [];

    /// <summary>Hard conflicts preventing safe application, never null after deserialization.</summary>
    public ReportedRefactorConflict[] Conflicts { get; init; } = Conflicts ?? [];

    /// <summary>Compiler and analyzer errors introduced by the transformed solution, never null after deserialization.</summary>
    public ReportedError[] IntroducedErrors { get; init; } = IntroducedErrors ?? [];

    /// <summary>Read-only advisory paths of non-C# files mentioning old names, never null after deserialization.</summary>
    public string[] OtherFileMentions { get; init; } = OtherFileMentions ?? [];
}
