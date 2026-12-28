namespace Fuse.Protocol.Lsp;

/// <summary>One Code Lens item displayed above a C# declaration in the editor.</summary>
public sealed class LspCodeLensItem
{
    /// <summary>0-based declaration range the lens attaches to.</summary>
    public required LspRange Range { get; init; }

    /// <summary>Display text such as <c>2 implementations | 8 references | 1 frontend caller</c>.</summary>
    public required string Title { get; init; }

    /// <summary>Optional LSP command identifier.</summary>
    public string Command { get; init; } = "";
}
