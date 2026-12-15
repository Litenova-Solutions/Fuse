using Fuse.Planning.Model;
namespace Fuse.Planning;

/// <summary>
///     A conflict-free partition of files into topological waves of disjoint worker slices, as the wave
///     partitioner computes it. Wave 0 holds the shared contract files; every later wave holds slices that may
///     run in parallel because no slice in a wave depends on another slice in the same wave. An oversized
///     strongly connected component is split by cutting its weakest dependency edges, recorded in
///     <see cref="CutEdges"/> so no dependency vanishes silently.
/// </summary>
/// <param name="Summary">One-line summary naming total files, waves, worker slices, and shared contracts.</param>
/// <param name="TotalFiles">Total files partitioned.</param>
/// <param name="SharedContracts">Repository-relative paths of shared contract files placed in Wave 0.</param>
/// <param name="Waves">Topological waves in execution order (Wave 0 contracts first, then parallel implementation waves).</param>
/// <param name="SessionsTsv">Ready-to-use <c>name&lt;TAB&gt;pattern</c> lines for <c>fuse session begin --from</c>.</param>
/// <param name="GuardsTsv">Ready-to-use <c>guard&lt;TAB&gt;pattern</c> lines for freezing the shared contracts.</param>
/// <param name="CutEdges">Dependency edges cut while splitting oversized strongly connected components.</param>
/// <param name="UnownedFiles">Scoped files not assigned to any slice.</param>
/// <param name="TreeHash">Canonical hash over the partitioned files, normalized across path case and line endings.</param>
internal sealed record PartitionPlan(
    string Summary,
    int TotalFiles,
    string[]? SharedContracts = null,
    PartitionWave[]? Waves = null,
    string[]? SessionsTsv = null,
    string[]? GuardsTsv = null,
    CutEdge[]? CutEdges = null,
    string[]? UnownedFiles = null,
    string? TreeHash = null)
{
    /// <summary>One-line summary.</summary>
    public string Summary { get; init; } = Summary ?? "";

    /// <summary>Shared contract file paths.</summary>
    public string[] SharedContracts { get; init; } = SharedContracts ?? [];

    /// <summary>Ordered waves.</summary>
    public PartitionWave[] Waves { get; init; } = Waves ?? [];

    /// <summary>Ready-to-use session registration lines.</summary>
    public string[] SessionsTsv { get; init; } = SessionsTsv ?? [];

    /// <summary>Ready-to-use guard freeze lines.</summary>
    public string[] GuardsTsv { get; init; } = GuardsTsv ?? [];

    /// <summary>Dependency edges cut while splitting oversized components.</summary>
    public CutEdge[] CutEdges { get; init; } = CutEdges ?? [];

    /// <summary>Scoped files not assigned to any slice.</summary>
    public string[] UnownedFiles { get; init; } = UnownedFiles ?? [];

    /// <summary>Canonical tree hash over the partitioned files.</summary>
    public string TreeHash { get; init; } = TreeHash ?? "";
}
