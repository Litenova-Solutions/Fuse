namespace Fuse.Protocol.Graph;

/// <summary>Wire answer for <c>fuse path &lt;from-symbol&gt; &lt;to-symbol&gt;</c>.</summary>
/// <param name="FromSymbol">Resolved starting symbol display name (or the queried text when none matched).</param>
/// <param name="ToSymbol">Resolved target symbol display name (or the queried text when none matched).</param>
/// <param name="Paths">Shortest cycle-free paths found from <paramref name="FromSymbol"/> to <paramref name="ToSymbol"/>.</param>
/// <param name="MaxDepth">Hop limit applied to the search.</param>
/// <param name="ElapsedMs">Server execution time in milliseconds.</param>
/// <param name="HasSyntaxEdges">True when any returned path includes a syntax-only fallback edge.</param>
internal sealed record SymbolPathReport(
    string FromSymbol,
    string ToSymbol,
    SymbolPathReport.PathEntry[] Paths,
    int MaxDepth,
    long ElapsedMs,
    bool HasSyntaxEdges)
{
    /// <summary>Shortest cycle-free paths found, never null after deserialization.</summary>
    public PathEntry[] Paths { get; init; } = Paths ?? [];

    /// <summary>One directed path from the starting symbol to the destination symbol.</summary>
    /// <param name="HopCount">Number of directed edges in this path.</param>
    /// <param name="AllSemantic">True when every edge in this path was verified by a Roslyn semantic model.</param>
    /// <param name="Steps">Ordered edge steps along this path.</param>
    public sealed record PathEntry(
        int HopCount,
        bool AllSemantic,
        PathStep[] Steps)
    {
        /// <summary>Ordered edge steps along this path, never null after deserialization.</summary>
        public PathStep[] Steps { get; init; } = Steps ?? [];
    }

    /// <summary>One directed edge step in a resolved path.</summary>
    /// <param name="FromSymbol">Source symbol display name.</param>
    /// <param name="ToSymbol">Target symbol display name.</param>
    /// <param name="EdgeKind">Edge kind label (<c>call</c>, <c>implementation</c>, <c>override</c>, <c>type</c>, <c>read</c>, <c>write</c>, <c>attribute</c>).</param>
    /// <param name="Confidence"><c>semantic</c> for Roslyn-verified edges, or <c>syntax</c> for syntax-only fallback edges.</param>
    /// <param name="Path">Repository-relative file path where the edge occurs.</param>
    /// <param name="Line">1-based line number.</param>
    /// <param name="Column">1-based column number.</param>
    public sealed record PathStep(
        string FromSymbol,
        string ToSymbol,
        string EdgeKind,
        string Confidence,
        string Path,
        int Line,
        int Column);
}
