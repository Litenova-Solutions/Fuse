namespace Fuse.Inspection.Partition;

/// <summary>
///     A conflict-free partition of C# files into topological waves of disjoint worker slices, as <c>fuse partition</c>
///     computes it. Wave 0 holds the shared contract files; every later wave holds slices that may run in parallel
///     because no slice in a wave depends on another slice in the same wave.
/// </summary>
/// <param name="Summary">One-line summary naming total files, waves, worker slices, and shared contracts.</param>
/// <param name="TotalFiles">Total C# files partitioned.</param>
/// <param name="SharedContracts">Repository-relative paths of shared contract files placed in Wave 0.</param>
/// <param name="Waves">Topological waves in execution order (Wave 0 contracts first, then parallel implementation waves).</param>
/// <param name="SessionsTsv">Ready-to-use <c>name&lt;TAB&gt;pattern</c> lines for <c>fuse session begin --from</c>.</param>
/// <param name="GuardsTsv">Ready-to-use <c>guard&lt;TAB&gt;pattern</c> lines for freezing the shared contracts.</param>
internal sealed record PartitionPlan(
    string Summary,
    int TotalFiles,
    string[]? SharedContracts = null,
    PartitionWave[]? Waves = null,
    string[]? SessionsTsv = null,
    string[]? GuardsTsv = null)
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
}
