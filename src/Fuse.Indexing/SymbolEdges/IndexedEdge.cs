namespace Fuse.Workspace.Indexing;

/// <summary>One directed edge between two indexed symbols.</summary>
/// <param name="FromId">Canonical id of the source symbol.</param>
/// <param name="ToId">Canonical id of the target symbol.</param>
/// <param name="Kind">Relationship kind.</param>
/// <param name="FilePath">Repository-relative file path where the reference occurs.</param>
/// <param name="Line">1-based line number of the edge site.</param>
/// <param name="Column">1-based column number of the edge site.</param>
/// <param name="IsSemantic">True when verified by a Roslyn semantic model; false for a syntax fallback edge.</param>
internal sealed record IndexedEdge(
    string FromId,
    string ToId,
    SymbolEdgeKind Kind,
    string FilePath,
    int Line,
    int Column,
    bool IsSemantic);
