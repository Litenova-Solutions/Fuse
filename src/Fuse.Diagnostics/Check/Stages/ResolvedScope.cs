using Fuse.Check.Model;
using Fuse.Graph;
using Fuse.Paths;
using Fuse.Workspace.Generations;
namespace Fuse.Check.Pipeline;

/// <summary>
///     What <see cref="CheckScopeResolver"/> settled for one check before anything binds: the pinned generation, the
///     targets and frontend files in scope, the changed additional files and their owning projects, the kept-answer
///     key when one applies, and the answer for a scope that needs no binding. A frontend-only scope carries no
///     targets and no additional owners; the runner then binds nothing and the filter answers from the backend alone.
/// </summary>
internal sealed class ResolvedScope
{
    /// <summary>The generation the check pins, after the sync and any freshness patch.</summary>
    public required Generation Generation { get; init; }

    /// <summary>The paths a scoped check was scoped to, repository-relative in the order named; empty unless the scope names paths.</summary>
    public required IReadOnlyList<string> ScopedPaths { get; init; }

    /// <summary>The C# targets of the scope, each once.</summary>
    public required IReadOnlyList<RepoPath> Targets { get; init; }

    /// <summary>The frontend files in scope, already restricted to a registered session's files when one applies.</summary>
    public required IReadOnlyList<RepoPath> ScopedFrontendFiles { get; init; }

    /// <summary>The registered session's kept files, restricting its answer, or null when no registration applies.</summary>
    public HashSet<RepoPath>? SessionKeep { get; init; }

    /// <summary>The additional files that differ from HEAD, which the analyzers of their owning projects read.</summary>
    public required IReadOnlyList<RepoPath> AdditionalFiles { get; init; }

    /// <summary>The projects that pass a changed additional file to their analyzers.</summary>
    public required IReadOnlyList<ProjectNode> AdditionalOwners { get; init; }

    /// <summary>The kept-answer key for this check, or null when no kept answer applies.</summary>
    public string? KeptKey { get; init; }

    /// <summary>The answer for a scope that needs no binding, or null when the check binds.</summary>
    public CheckResult? EarlyResult { get; init; }

    /// <summary>True when the scope covers frontend files and no C# target or additional-file owner.</summary>
    public bool IsFrontendOnly { get; init; }
}
