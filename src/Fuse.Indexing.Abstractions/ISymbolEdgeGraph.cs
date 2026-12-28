namespace Fuse.Indexing.Abstractions;

/// <summary>Queries incoming callers and outgoing callees from the persistent symbol edge graph.</summary>
public interface ISymbolEdgeGraph
{
    /// <summary>Returns incoming caller edges targeting <paramref name="symbolId"/>.</summary>
    IReadOnlyList<SymbolCallEdge> GetIncomingCalls(string symbolId);

    /// <summary>Returns outgoing callee edges originating from <paramref name="symbolId"/>.</summary>
    IReadOnlyList<SymbolCallEdge> GetOutgoingCalls(string symbolId);
}
