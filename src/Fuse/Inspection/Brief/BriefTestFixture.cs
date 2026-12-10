namespace Fuse.Inspection.Brief;

/// <summary>One public or internal helper type or base class declared in an owning test project.</summary>
/// <param name="TypeName">Qualified helper or fixture type name.</param>
/// <param name="Project">Owning test project name.</param>
/// <param name="File">Repository-relative file path.</param>
/// <param name="Members">Key helper method and property signatures, in source order.</param>
internal sealed record BriefTestFixture(
    string TypeName,
    string Project,
    string File,
    IReadOnlyList<string>? Members = null)
{
    /// <summary>Key helper signatures.</summary>
    public IReadOnlyList<string> Members { get; init; } = Members ?? [];

    /// <summary>Owning test project name.</summary>
    public string Project { get; init; } = Project ?? "";

    /// <summary>Repository-relative file path.</summary>
    public string File { get; init; } = File ?? "";
}
