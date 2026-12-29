namespace Fuse.Protocol.Lsp;

/// <summary>One Code Lens item displayed above a C# declaration in the editor.</summary>
public sealed class LspCodeLensItem
{
    /// <summary>0-based declaration range the lens attaches to.</summary>
    public required LspRange Range { get; init; }

    /// <summary>Display text such as <c>14 derived types</c> or <c>28 references</c>.</summary>
    public required string Title { get; init; }

    /// <summary>Optional LSP command identifier such as <c>editor.action.showReferences</c>.</summary>
    public string Command { get; init; } = "";

    /// <summary>Absolute path of the document declaring the lens, used for command URI arguments.</summary>
    public string FilePath { get; init; } = "";

    /// <summary>Optional target locations opened when the editor executes <see cref="Command"/>.</summary>
    public LspLocation[] Locations { get; init; } = [];
}
