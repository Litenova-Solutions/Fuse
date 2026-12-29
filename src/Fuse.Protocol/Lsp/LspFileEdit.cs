namespace Fuse.Protocol.Lsp;

/// <summary>A file-grouped set of LSP text edits returned by rename or codeAction.</summary>
public sealed class LspFileEdit
{
    /// <summary>Absolute file path to edit.</summary>
    public required string FilePath { get; init; }

    /// <summary>Non-overlapping text edits for <see cref="FilePath"/>.</summary>
    public required LspTextEdit[] Edits { get; init; }
}
