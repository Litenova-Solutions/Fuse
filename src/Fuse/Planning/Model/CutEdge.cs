namespace Fuse.Planning.Model;

/// <summary>One dependency edge explicitly cut when splitting an oversized strongly connected component during planning.</summary>
/// <param name="FromPath">Repository-relative source file of the cut edge.</param>
/// <param name="ToPath">Repository-relative target file of the cut edge.</param>
/// <param name="Reason">Why this edge was chosen as the cut (for example, <c>syntax_only</c>, <c>weakest_weight</c>).</param>
internal sealed record CutEdge(string FromPath, string ToPath, string Reason);
