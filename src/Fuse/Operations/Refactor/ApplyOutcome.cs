namespace Fuse.Operations.Refactor;

/// <summary>
///     What applying a planned refactoring to the working tree gives: the counts of files it changed, or the refusal
///     that stopped it before any file was written. The operation prints the refusal message and exits with its code.
/// </summary>
internal abstract record ApplyOutcome
{
    private ApplyOutcome()
    {
    }

    /// <summary>The apply changed files on disk.</summary>
    /// <param name="EditedFiles">How many files received text edits.</param>
    /// <param name="MovedFiles">How many files moved to a new path.</param>
    /// <param name="DeletedFiles">How many files were deleted.</param>
    public sealed record Applied(int EditedFiles, int MovedFiles, int DeletedFiles) : ApplyOutcome;

    /// <summary>The apply wrote nothing; the message says why.</summary>
    /// <param name="Message">The line to print, starting with <c>fuse:</c>.</param>
    /// <param name="ExitCode">The process exit code: 1 for a plan with conflicts or introduced errors, 2 for a disk or argument failure.</param>
    public sealed record Refused(string Message, int ExitCode) : ApplyOutcome;
}
