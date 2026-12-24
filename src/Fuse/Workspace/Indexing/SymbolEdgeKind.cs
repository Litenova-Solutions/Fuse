namespace Fuse.Workspace.Indexing;

/// <summary>
///     The kind of directed relationship recorded between two symbols in <see cref="SymbolEdgeIndex"/>.
/// </summary>
internal enum SymbolEdgeKind
{
    /// <summary>An invocation or constructor call from one member to another.</summary>
    Call = 0,

    /// <summary>An interface type or member mapped to its concrete implementing type or member.</summary>
    Implementation = 1,

    /// <summary>A virtual or abstract base member mapped to its overriding derived member.</summary>
    Override = 2,

    /// <summary>A type usage in a base list, signature, field, property, local, or generic argument.</summary>
    TypeReference = 3,

    /// <summary>A read of a field or property.</summary>
    FieldOrPropertyRead = 4,

    /// <summary>A write or mutation of a field or property.</summary>
    Write = 5,

    /// <summary>An attribute applied to a declaration.</summary>
    Attribute = 6,
}
