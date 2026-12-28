namespace Fuse.Protocol.Lsp;

/// <summary>One LSP quick-fix or refactoring code action carrying its precomputed workspace edits.</summary>
public sealed class LspCodeActionItem
{
    /// <summary>Action title displayed in the editor menu.</summary>
    public required string Title { get; init; }

    /// <summary>LSP CodeActionKind such as <c>quickfix</c> or <c>refactor</c>.</summary>
    public required string Kind { get; init; }

    /// <summary>Workspace edits applied by the editor when chosen.</summary>
    public required LspFileEdit[] Edits { get; init; }
}
