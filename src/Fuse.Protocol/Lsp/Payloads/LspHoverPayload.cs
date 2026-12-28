namespace Fuse.Protocol.Lsp.Payloads;

/// <summary>Markdown hover payload returned for a cursor location.</summary>
public sealed class LspHoverPayload
{
    /// <summary>Markdown text shown in the editor hover popup.</summary>
    public required string Markdown { get; init; }

    /// <summary>Optional 0-based highlighted token range.</summary>
    public LspRange? Range { get; init; }
}
