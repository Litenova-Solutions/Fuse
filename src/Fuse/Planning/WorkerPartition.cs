namespace Fuse.Planning;

/// <summary>One disjoint worker slice inside a wave: the files one worker owns exclusively.</summary>
/// <param name="Name">Deterministic slice name such as <c>w1-slice-1</c> or <c>w0-contracts</c>.</param>
/// <param name="Projects">Projects represented in this slice.</param>
/// <param name="Files">Repository-relative file paths owned exclusively by this slice.</param>
/// <param name="Patterns">Path patterns suitable for <c>fuse session begin</c> (the owned files, uncompressed).</param>
/// <param name="Cost">Estimated work weight of the slice: the summed line counts of its files, at least one per file.</param>
/// <param name="Dependencies">Names of the slices that own this slice's direct dependencies and must land first.</param>
/// <param name="StableKey">Content-derived key over the owned file set, stable across recompilations of an unchanged slice.</param>
internal sealed record WorkerPartition(
    string Name,
    string[]? Projects = null,
    string[]? Files = null,
    string[]? Patterns = null,
    int Cost = 0,
    string[]? Dependencies = null,
    string StableKey = "")
{
    /// <summary>Worker slice name.</summary>
    public string Name { get; init; } = Name ?? "";

    /// <summary>Projects represented in this slice.</summary>
    public string[] Projects { get; init; } = Projects ?? [];

    /// <summary>Files owned by this slice.</summary>
    public string[] Files { get; init; } = Files ?? [];

    /// <summary>Session ownership patterns.</summary>
    public string[] Patterns { get; init; } = Patterns ?? [];

    /// <summary>Names of upstream slices this slice depends on.</summary>
    public string[] Dependencies { get; init; } = Dependencies ?? [];

    /// <summary>Content-derived stable key of the owned file set.</summary>
    public string StableKey { get; init; } = StableKey ?? "";
}
