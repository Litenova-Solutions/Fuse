namespace Fuse.Refactoring.Abstractions;

/// <summary>One 0-based text replacement span returned by an in-memory refactoring plan.</summary>
public sealed class TextReplacement
{
    /// <summary>0-based inclusive start line.</summary>
    public required int StartLine { get; init; }

    /// <summary>0-based inclusive start character offset.</summary>
    public required int StartCharacter { get; init; }

    /// <summary>0-based inclusive end line.</summary>
    public required int EndLine { get; init; }

    /// <summary>0-based exclusive end character offset.</summary>
    public required int EndCharacter { get; init; }

    /// <summary>Replacement text to insert.</summary>
    public required string NewText { get; init; }
}
