namespace Fuse.Protocol.Lsp.Payloads;

/// <summary>Shared LSP 3.17 semantic token legend used by both <c>Fuse.Ide</c> and <c>fuse lsp</c>.</summary>
public static class LspSemanticTokenLegend
{
    /// <summary>Ordered LSP semantic token type names whose indices encode semantic token data.</summary>
    public static readonly string[] TokenTypes =
    [
        "namespace",
        "type",
        "class",
        "interface",
        "struct",
        "enum",
        "enumMember",
        "typeParameter",
        "method",
        "property",
        "field",
        "variable",
        "parameter",
        "keyword",
        "controlKeyword",
        "string",
        "number",
        "comment",
        "operator",
        "delegate",
    ];

    /// <summary>Ordered LSP semantic token modifier bit names.</summary>
    public static readonly string[] TokenModifiers =
    [
        "declaration",
        "definition",
        "readonly",
        "static",
        "abstract",
    ];
}
