using Fuse.Protocol.Lsp;
namespace Fuse.Protocol.Requests;

internal abstract partial record EngineRequest
{
    /// <summary>Applies an interactive LSP document lifecycle event (<c>open</c>, <c>change</c>, <c>save</c>, <c>close</c>, <c>diagnostics</c>) and optionally returns current diagnostics.</summary>
    public sealed record LspSyncDocument(
        string ClientId,
        string Path,
        string Action,
        string? Text = null,
        int Version = 0,
        bool ComputeDiagnostics = true,
        LspTextEdit[]? Changes = null) : EngineRequest;

    /// <summary>Resolves LSP navigation targets (<c>definition</c>, <c>declaration</c>, <c>typeDefinition</c>, <c>implementation</c>, or <c>references</c>).</summary>
    public sealed record LspLocations(string ClientId, string Kind, string Path, int Line, int Character, bool IncludeDeclaration = false) : EngineRequest;

    /// <summary>Builds a Markdown hover card for the symbol at the given 0-based position.</summary>
    public sealed record LspHover(string ClientId, string Path, int Line, int Character) : EngineRequest;

    /// <summary>Returns hierarchical document symbols for one file.</summary>
    public sealed record LspDocumentSymbol(string ClientId, string Path) : EngineRequest;

    /// <summary>Searches workspace C# symbols and indexed assets matching <paramref name="Query"/>.</summary>
    public sealed record LspWorkspaceSymbol(string Query) : EngineRequest;

    /// <summary>Returns LSP 3.17 delta-encoded semantic tokens for a document or line range.</summary>
    public sealed record LspSemanticTokens(string ClientId, string Path, int? StartLine = null, int? EndLine = null) : EngineRequest;

    /// <summary>Returns inline inferred-type and parameter-name inlay hints for the given 0-based line range.</summary>
    public sealed record LspInlayHints(string ClientId, string Path, int StartLine, int EndLine) : EngineRequest;

    /// <summary>Returns Code Lenses (implementations, references, frontend callers) for one document.</summary>
    public sealed record LspCodeLens(string ClientId, string Path) : EngineRequest;

    /// <summary>Resolves LSP Call Hierarchy (<c>prepare</c>, <c>incoming</c>, or <c>outgoing</c>).</summary>
    public sealed record LspCallHierarchy(string ClientId, string Stage, string Path, int Line, int Character, string? SymbolId = null) : EngineRequest;

    /// <summary>Prepares or plans a compiler-verified rename as LSP workspace edits without touching disk.</summary>
    public sealed record LspRename(string ClientId, string Path, int Line, int Character, string? NewName = null, bool PrepareOnly = false) : EngineRequest;

    /// <summary>Returns verified quick-fixes and refactoring code actions for the given 0-based range.</summary>
    public sealed record LspCodeAction(string ClientId, string Path, LspRange Range) : EngineRequest;
}
