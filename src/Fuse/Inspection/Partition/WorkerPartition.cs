namespace Fuse.Inspection.Partition;

/// <summary>One disjoint worker slice inside a wave: the files one worker owns exclusively.</summary>
/// <param name="Name">Deterministic session name such as <c>w1-slice-1</c>.</param>
/// <param name="Projects">Projects represented in this slice.</param>
/// <param name="Files">Repository-relative file paths owned exclusively by this slice.</param>
/// <param name="Patterns">Path patterns suitable for <c>fuse session begin</c>.</param>
internal sealed record WorkerPartition(
    string Name,
    string[]? Projects = null,
    string[]? Files = null,
    string[]? Patterns = null)
{
    /// <summary>Worker slice session name.</summary>
    public string Name { get; init; } = Name ?? "";

    /// <summary>Projects represented in this slice.</summary>
    public string[] Projects { get; init; } = Projects ?? [];

    /// <summary>Files owned by this slice.</summary>
    public string[] Files { get; init; } = Files ?? [];

    /// <summary>Session ownership patterns.</summary>
    public string[] Patterns { get; init; } = Patterns ?? [];
}
