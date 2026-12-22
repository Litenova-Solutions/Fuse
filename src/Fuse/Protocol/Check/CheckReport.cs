namespace Fuse.Protocol.Check;

/// <summary>The errors introduced by the working-tree changes, and how far the check reached, as the client receives them.</summary>
/// <param name="Errors">Working-tree errors absent at HEAD, ordered by file and position, with the cause to print under each error that has one.</param>
/// <param name="FilesChecked">Number of target and candidate files the check examined.</param>
/// <param name="Projects">Names of the projects the introduced errors are in.</param>
/// <param name="DeclarationsChangedIn">Projects whose declarations changed, which is what triggers checking dependents.</param>
/// <param name="DependentProjectsChecked">Number of dependent projects searched for breaks.</param>
/// <param name="CheckedWholeProjects">True when the candidate count exceeded the threshold and whole projects were checked.</param>
/// <param name="ErrorCount">How many errors the check found, which is more than <paramref name="Errors"/> holds when they were capped.</param>
/// <param name="ErrorFileCount">How many files those errors are in.</param>
/// <param name="LeftToOtherSessions">How many errors other sessions' edits caused, left out of the errors and counts above.</param>
internal sealed record CheckReport(
    ReportedError[] Errors,
    int FilesChecked,
    string[] Projects,
    string[] DeclarationsChangedIn,
    int DependentProjectsChecked,
    bool CheckedWholeProjects,
    int ErrorCount,
    int ErrorFileCount,
    int LeftToOtherSessions)
{
    /// <summary>How many lines a changed non-generated C# file holds before the answer names it as large.</summary>
    public const int LargeFileLines = 1500;

    /// <summary>How many files or whole projects were answered before their analyzers finished; their compiler errors are complete.</summary>
    public int AnalyzersUnfinished { get; init; }

    /// <summary>The compilation-wide analyzers the check left out, by assembly and type name.</summary>
    public string[] CompilationWideLeftOut { get; init; } = [];

    /// <summary>How many files with errors were told to the session without deciding whose edits caused them.</summary>
    public int FilesNotAttributed { get; init; }

    /// <summary>How many changed files are not C# sources, which the check does not read. A line without it reads as 0.</summary>
    public int NonCSharpChanged { get; init; }

    /// <summary>The first changed non-C# files by sorted relative path, so the answer can name them. A line without the list reads as one that names none.</summary>
    public string[] NonCSharpSample { get; init; } = [];

    /// <summary>The paths a scoped check was scoped to, repository-relative with forward slashes, in the order named.</summary>
    public string[] ScopedPaths { get; init; } = [];

    /// <summary>Why each project was bound whole, in project-name order.</summary>
    public ReportedWholeProject[] WholeProjects { get; init; } = [];

    /// <summary>The tree stamp the check ended on, when the request asked for it; null otherwise.</summary>
    public string? Tree { get; init; }

    /// <summary>How many changed sources <see cref="Tree"/> hashes.</summary>
    public int TreeFiles { get; init; }

    /// <summary>
    ///     The live session registrations when the request named no session, named without the stored prefix. Empty
    ///     when the request named a session or none is live. A line without the list reads as one that names none.
    /// </summary>
    public string[] LiveSessions { get; init; } = [];

    /// <summary>
    ///     The largest changed non-generated C# file, repository-relative with forward slashes, or null when none is
    ///     1,500 lines or more. A line without it reads as one that names none.
    /// </summary>
    public string? LargestTargetFile { get; init; }

    /// <summary>How many lines <see cref="LargestTargetFile"/> holds, or null when it names none.</summary>
    public int? LargestTargetLines { get; init; }

    /// <summary>How long the check waited for a reader, in milliseconds; 0 when the answer carries no phase times.</summary>
    public long QueueMs { get; init; }

    /// <summary>How long folding the changed files into the views took, in milliseconds; 0 when the answer carries no phase times.</summary>
    public long SyncMs { get; init; }

    /// <summary>How long loading owning and dependent projects took, in milliseconds; 0 when the answer carries no phase times.</summary>
    public long LoadMs { get; init; }

    /// <summary>How long binding target and candidate compilations took, in milliseconds; 0 when the answer carries no phase times.</summary>
    public long BindMs { get; init; }

    /// <summary>How long the analyzers ran while binding the targets, in milliseconds; 0 when the answer carries no phase times.</summary>
    public long AnalyzerMs { get; init; }
}
