namespace Fuse.Workspace.Indexing;

/// <summary>A symbol indexed as a vertex in the call and dependency graph.</summary>
/// <param name="Id">Canonical symbol key (documentation comment id or qualified signature).</param>
/// <param name="DisplayName">Human-readable qualified name (for example, <c>App.OrderService.Place</c>).</param>
/// <param name="SimpleName">Unqualified type or member name used for fast lookup.</param>
/// <param name="Kind">Symbol kind such as <c>method</c>, <c>property</c>, <c>class</c>, or <c>interface</c>.</param>
/// <param name="Project">Owning project name.</param>
/// <param name="FilePath">Repository-relative declaring file path.</param>
/// <param name="Line">1-based declaring line number.</param>
/// <param name="Column">1-based declaring column number.</param>
internal sealed record IndexedNode(
    string Id,
    string DisplayName,
    string SimpleName,
    string Kind,
    string Project,
    string FilePath,
    int Line,
    int Column);
