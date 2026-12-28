namespace Fuse.Protocol.Graph;

/// <summary>Wire request for <c>fuse path &lt;from-symbol&gt; &lt;to-symbol&gt;</c>.</summary>
/// <param name="FromSymbol">Starting symbol name or canonical id.</param>
/// <param name="ToSymbol">Destination symbol name or canonical id.</param>
/// <param name="MaxDepth">Maximum edges per path (default 6, max 16).</param>
/// <param name="MaxPaths">Maximum paths returned (default 5, max 25).</param>
/// <param name="Kinds">Optional edge kinds to include (for example, <c>call</c>, <c>implementation</c>, <c>override</c>).</param>
internal sealed record SymbolPathRequest(
    string FromSymbol,
    string ToSymbol,
    int MaxDepth = 6,
    int MaxPaths = 5,
    string[]? Kinds = null);
