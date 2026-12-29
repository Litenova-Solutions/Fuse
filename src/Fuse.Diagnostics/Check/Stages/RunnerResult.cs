using System.Diagnostics;
using Fuse.Check.Model;
using Fuse.Workspace.Generations;
namespace Fuse.Check.Pipeline;

/// <summary>
///     What <see cref="CompilationDiagnosticRunner"/> bound for one check, before the HEAD delta filter shapes the
///     answer: every introduced error in the targets, the additional-file owners and the candidates (frontend errors
///     excluded, the filter adds them), the reach that named the candidates, and the counts and timings the answer
///     and the engine log carry. <see cref="Timer"/> still runs; the filter reads it at its log line, as the check
///     did when binding, searching and attributing were one method.
/// </summary>
internal sealed class RunnerResult
{
    /// <summary>The generation the binding pinned last, whose graph names the projects the errors are in.</summary>
    public required Generation Generation { get; init; }

    /// <summary>The introduced errors bound in C#, unordered; the filter orders them.</summary>
    public required List<CompilerError> Errors { get; init; }

    /// <summary>The files the declaration changes reached; <see cref="Reach.None"/> when no target changed a declaration.</summary>
    public required Reach Reach { get; init; }

    /// <summary>How many files were bound: the targets, or every candidate the reach named.</summary>
    public required int FilesChecked { get; init; }

    /// <summary>True when there were too many candidates to bind one at a time, so whole projects were bound.</summary>
    public required bool WholeProjects { get; init; }

    /// <summary>Why each project was bound whole, in project-name order.</summary>
    public required IReadOnlyList<WholeProjectCause> WholeProjectCauses { get; init; }

    /// <summary>How many dependents of the projects with declaration changes the runner searched and bound.</summary>
    public required int DependentsCount { get; init; }

    /// <summary>Names of the projects that own a target with a declaration change.</summary>
    public required IReadOnlyList<string> DeclarationsChangedIn { get; init; }

    /// <summary>How many targets have declaration changes.</summary>
    public required int ChangedTargetsCount { get; init; }

    /// <summary>How long binding the targets took, in milliseconds.</summary>
    public required long TargetsMs { get; init; }

    /// <summary>Time spent updating, binding and running analyzers, and how many documents were bound, taken at the targets.</summary>
    public required (long UpdateMs, long CompilerMs, long AnalyzerMs, int Documents) BindParts { get; init; }

    /// <summary>The stopwatch over the whole binding, still running when the runner returns.</summary>
    public required Stopwatch Timer { get; init; }

    /// <summary>True when the runner bound nothing because the scope is frontend-only.</summary>
    public bool IsFrontendOnly { get; init; }
}
