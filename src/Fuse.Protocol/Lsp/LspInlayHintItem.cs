namespace Fuse.Protocol.Lsp;

/// <summary>One LSP inlay hint (inferred type or parameter name) rendered inline in the editor.</summary>
public sealed class LspInlayHintItem
{
    /// <summary>0-based line number.</summary>
    public required int Line { get; init; }

    /// <summary>0-based character offset.</summary>
    public required int Character { get; init; }

    /// <summary>Hint label text (for example, <c>: Country</c> or <c>on:</c>).</summary>
    public required string Label { get; init; }

    /// <summary>LSP InlayHintKind: 1 = Type, 2 = Parameter.</summary>
    public required int Kind { get; init; }

    /// <summary>Whether to add subtle spacing before the hint.</summary>
    public bool PaddingLeft { get; init; }

    /// <summary>Whether to add subtle spacing after the hint.</summary>
    public bool PaddingRight { get; init; }
}
