namespace Fuse.Navigation.Abstractions.Model;

/// <summary>The syntax-only outline of a set of C# files.</summary>
public sealed class CodeOutlineResult
{
    /// <summary>True when the outline holds one compact line per declared type with members omitted.</summary>
    public required bool TypesOnly { get; init; }

    /// <summary>Number of C# files outlined.</summary>
    public required int FileCount { get; init; }

    /// <summary>Total declared types across all outlined files, counting nested types.</summary>
    public required int TypeCount { get; init; }

    /// <summary>Outlined files in the order their paths were given.</summary>
    public required IReadOnlyList<CodeOutlineFile> Files { get; init; }
}
