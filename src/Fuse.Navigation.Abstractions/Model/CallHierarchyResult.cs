namespace Fuse.Navigation.Abstractions.Model;

/// <summary>The incoming callers and outgoing callees of one method.</summary>
public sealed class CallHierarchyResult
{
    /// <summary>Minimally qualified display name of the method the hierarchy was built for.</summary>
    public required string SymbolDisplayName { get; init; }

    /// <summary>Call sites that call the method, ordered by file path, line, and column.</summary>
    public required IReadOnlyList<CallHierarchyEntry> IncomingCalls { get; init; }

    /// <summary>Calls made from the method declaration, in source order.</summary>
    public required IReadOnlyList<CallHierarchyEntry> OutgoingCalls { get; init; }
}
