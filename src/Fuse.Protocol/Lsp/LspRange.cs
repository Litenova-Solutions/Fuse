namespace Fuse.Protocol.Lsp;

/// <summary>0-based LSP source range shared by navigation, hover, rename, and diagnostics.</summary>
public sealed class LspRange
{
    /// <summary>0-based inclusive start line.</summary>
    public required int StartLine { get; init; }

    /// <summary>0-based inclusive start character offset.</summary>
    public required int StartCharacter { get; init; }

    /// <summary>0-based inclusive end line.</summary>
    public required int EndLine { get; init; }

    /// <summary>0-based exclusive end character offset.</summary>
    public required int EndCharacter { get; init; }
}
