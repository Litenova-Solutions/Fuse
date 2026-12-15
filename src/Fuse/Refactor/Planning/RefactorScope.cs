using Fuse.Workspace.Generations;
using Microsoft.CodeAnalysis;
namespace Fuse.Refactor.Planning;

/// <summary>
/// The projects a refactoring binds from source: the generation the plan was computed against, the source
/// view with summary substitution removed for the scope, and the scope itself.
/// </summary>
/// <param name="Generation">The pinned generation whose graph and views the plan was computed against.</param>
/// <param name="SourceSolution">The source view with summary references restored for every scoped project, so Roslyn binds from source.</param>
/// <param name="ScopeProjectIds">The owning and dependent projects the plan touches, as the source view holds them.</param>
internal sealed record RefactorScope(
    Generation Generation,
    Solution SourceSolution,
    IReadOnlySet<ProjectId> ScopeProjectIds);
