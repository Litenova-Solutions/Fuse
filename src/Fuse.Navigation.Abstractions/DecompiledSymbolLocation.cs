namespace Fuse.Navigation.Abstractions;

/// <summary>Location inside a decompiled external metadata source file cached on disk.</summary>
public sealed class DecompiledSymbolLocation
{
    /// <summary>Absolute path of the cached read-only decompiled C# file.</summary>
    public required string FilePath { get; init; }

    /// <summary>0-based line number of the symbol declaration inside the decompiled file.</summary>
    public required int Line { get; init; }

    /// <summary>0-based column offset of the symbol declaration inside the decompiled file.</summary>
    public required int Column { get; init; }
}
