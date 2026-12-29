namespace Fuse.Protocol.Lsp;

/// <summary>One LSP text edit replacing a 0-based range with new text.</summary>
public sealed class LspTextEdit
{
    /// <summary>0-based range to replace.</summary>
    public required LspRange Range { get; init; }

    /// <summary>Replacement text.</summary>
    public required string NewText { get; init; }
}
