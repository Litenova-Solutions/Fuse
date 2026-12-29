namespace Fuse.Navigation.Abstractions.Model;

/// <summary>One outlined C# source file.</summary>
public sealed class CodeOutlineFile
{
    /// <summary>Absolute path of the outlined file.</summary>
    public required string FilePath { get; init; }

    /// <summary>Primary namespace declared in the file, or null when the declarations are global.</summary>
    public string? Namespace { get; init; }

    /// <summary>Top-level declarations in source order.</summary>
    public required IReadOnlyList<CodeOutlineDeclaration> Declarations { get; init; }
}
