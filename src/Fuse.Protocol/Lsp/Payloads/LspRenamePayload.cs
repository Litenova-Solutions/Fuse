namespace Fuse.Protocol.Lsp.Payloads;

/// <summary>Result of <c>textDocument/prepareRename</c> or <c>textDocument/rename</c>.</summary>
public sealed class LspRenamePayload
{
    /// <summary>0-based range of the renameable identifier when preparing a rename.</summary>
    public LspRange? PrepareRange { get; init; }

    /// <summary>Current symbol placeholder name when preparing a rename.</summary>
    public string? Placeholder { get; init; }

    /// <summary>Verified file edits when planning a rename.</summary>
    public LspFileEdit[] Edits { get; init; } = [];
}
