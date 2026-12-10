namespace Fuse.Inspection.Brief;

/// <summary>One external type or interface the slice references or implements, with its compact member signatures.</summary>
/// <param name="Symbol">Fully qualified type name.</param>
/// <param name="Project">Owning project or assembly name.</param>
/// <param name="File">Repository-relative declaring file path, or empty for a metadata type.</param>
/// <param name="ReferenceCount">How many times the owned files reference this symbol.</param>
/// <param name="Members">Compact member signature lines, in source order.</param>
internal sealed record BriefSymbolEntry(
    string Symbol,
    string Project,
    string File,
    int ReferenceCount,
    IReadOnlyList<string>? Members = null)
{
    /// <summary>Fully qualified type name.</summary>
    public IReadOnlyList<string> Members { get; init; } = Members ?? [];

    /// <summary>Owning project or assembly name.</summary>
    public string Project { get; init; } = Project ?? "";

    /// <summary>Repository-relative declaring file path.</summary>
    public string File { get; init; } = File ?? "";
}
