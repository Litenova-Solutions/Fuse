using Fuse.Protocol.Lsp;
using Fuse.Protocol.Lsp.Payloads;
namespace Fuse.Ide.Abstractions;

/// <summary>
///     Unified review-first IDE intelligence facade consumed by <c>Fuse.Engine</c> LSP request handlers.
///     All operations run against an immutable pinned workspace generation plus the caller's open-buffer overlay
///     and never write to disk.
/// </summary>
public interface IIdeIntelligenceService
{
    /// <summary>Applies an LSP document lifecycle event (<c>open</c>, <c>change</c>, <c>save</c>, <c>close</c>, <c>diagnostics</c>) and optionally returns current diagnostics.</summary>
    Task<IReadOnlyList<LspDiagnosticItem>> SyncDocumentAsync(
        string clientId,
        string filePath,
        string action,
        string? text,
        int version,
        CancellationToken cancellationToken,
        bool computeDiagnostics = true,
        IReadOnlyList<LspTextEdit>? changes = null);

    /// <summary>Resolves <c>definition</c>, <c>declaration</c>, <c>typeDefinition</c>, <c>implementation</c>, or <c>references</c>.</summary>
    Task<IReadOnlyList<LspLocation>> ResolveLocationsAsync(string clientId, string kind, string filePath, int line, int character, bool includeDeclaration, CancellationToken cancellationToken);

    /// <summary>Builds a Markdown hover card for the symbol at the given 0-based position.</summary>
    Task<LspHoverPayload?> GetHoverAsync(string clientId, string filePath, int line, int character, CancellationToken cancellationToken);

    /// <summary>Returns hierarchical document symbols for <paramref name="filePath"/>.</summary>
    Task<IReadOnlyList<LspSymbolItem>> GetDocumentSymbolsAsync(string clientId, string filePath, CancellationToken cancellationToken);

    /// <summary>Searches workspace C# symbols and indexed assets matching <paramref name="query"/>.</summary>
    Task<IReadOnlyList<LspSymbolItem>> SearchWorkspaceSymbolsAsync(string query, CancellationToken cancellationToken);

    /// <summary>Returns LSP 3.17 delta-encoded semantic tokens for a document or line range.</summary>
    Task<int[]> GetSemanticTokensAsync(string clientId, string filePath, int? startLine, int? endLine, CancellationToken cancellationToken);

    /// <summary>Returns inline inferred-type and parameter-name inlay hints for the given 0-based line range.</summary>
    Task<IReadOnlyList<LspInlayHintItem>> GetInlayHintsAsync(string clientId, string filePath, int startLine, int endLine, CancellationToken cancellationToken);

    /// <summary>Returns Code Lenses (implementations, references, frontend callers) for <paramref name="filePath"/>.</summary>
    Task<IReadOnlyList<LspCodeLensItem>> GetCodeLensesAsync(string clientId, string filePath, CancellationToken cancellationToken);

    /// <summary>Resolves Call Hierarchy (<c>prepare</c>, <c>incoming</c>, or <c>outgoing</c>).</summary>
    Task<IReadOnlyList<LspCallHierarchyNode>> ResolveCallHierarchyAsync(string clientId, string stage, string filePath, int line, int character, string? symbolId, CancellationToken cancellationToken);

    /// <summary>Prepares or plans a compiler-verified rename as LSP workspace edits without touching disk.</summary>
    Task<LspRenamePayload?> PlanRenameAsync(string clientId, string filePath, int line, int character, string? newName, bool prepareOnly, CancellationToken cancellationToken);

    /// <summary>Returns verified quick-fixes and refactoring code actions for the given range.</summary>
    Task<IReadOnlyList<LspCodeActionItem>> GetCodeActionsAsync(string clientId, string filePath, LspRange range, CancellationToken cancellationToken);
}
