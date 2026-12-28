namespace Fuse.Protocol.Lsp;

/// <summary>One Call Hierarchy item representing a callable symbol and its call sites.</summary>
public sealed class LspCallHierarchyNode
{
    /// <summary>Canonical symbol identifier used to fetch incoming or outgoing calls.</summary>
    public required string SymbolId { get; init; }

    /// <summary>Human-readable symbol name.</summary>
    public required string Name { get; init; }

    /// <summary>Owning project or container detail.</summary>
    public string? Detail { get; init; }

    /// <summary>LSP SymbolKind integer.</summary>
    public required int Kind { get; init; }

    /// <summary>Absolute file path of the declaring symbol.</summary>
    public required string FilePath { get; init; }

    /// <summary>0-based declaration range.</summary>
    public required LspRange Range { get; init; }

    /// <summary>0-based identifier selection range.</summary>
    public required LspRange SelectionRange { get; init; }

    /// <summary>Call-site ranges when returned as an incoming or outgoing call edge.</summary>
    public LspRange[] FromRanges { get; init; } = [];
}
