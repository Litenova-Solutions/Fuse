namespace Fuse.Protocol.Navigation;

/// <summary>Wire request for <c>fuse outline</c>.</summary>
/// <param name="Paths">Repository-relative or absolute files, directories, or glob patterns to outline.</param>
/// <param name="Project">Optional project name or project file path to outline.</param>
/// <param name="TypesOnly">True to emit one summary line per declared type instead of full member skeletons.</param>
internal sealed record OutlineRequest(string[] Paths, string? Project = null, bool TypesOnly = false)
{
    /// <summary>Paths to outline, never null after deserialization.</summary>
    public string[] Paths { get; init; } = Paths ?? [];
}
