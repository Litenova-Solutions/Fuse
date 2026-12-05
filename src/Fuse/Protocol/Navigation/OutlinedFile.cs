namespace Fuse.Protocol.Navigation;

/// <summary>One outlined C# source file.</summary>
/// <param name="Path">Repository-relative file path.</param>
/// <param name="Namespace">Primary declared namespace, or null when global.</param>
/// <param name="Declarations">Top-level declarations in source order.</param>
internal sealed record OutlinedFile(
    string Path,
    string? Namespace,
    OutlinedDeclaration[] Declarations)
{
    /// <summary>Top-level declarations in source order, never null after deserialization.</summary>
    public OutlinedDeclaration[] Declarations { get; init; } = Declarations ?? [];
}
