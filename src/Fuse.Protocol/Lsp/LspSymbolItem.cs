namespace Fuse.Protocol.Lsp;

/// <summary>Hierarchical document symbol returned by <c>textDocument/documentSymbol</c> or <c>workspace/symbol</c>.</summary>
public sealed class LspSymbolItem
{
    /// <summary>Symbol display name.</summary>
    public required string Name { get; init; }

    /// <summary>Optional signature or container detail.</summary>
    public string? Detail { get; init; }

    /// <summary>LSP SymbolKind integer (5=Class, 6=Method, 7=Property, 8=Field, 10=Enum, 11=Interface, 23=Struct).</summary>
    public required int Kind { get; init; }

    /// <summary>Absolute file path for workspace symbols, or null when scoped to the current document.</summary>
    public string? FilePath { get; init; }

    /// <summary>Full declaration span.</summary>
    public required LspRange Range { get; init; }

    /// <summary>Identifier name selection span.</summary>
    public required LspRange SelectionRange { get; init; }

    /// <summary>Nested member symbols.</summary>
    public LspSymbolItem[] Children { get; init; } = [];
}
