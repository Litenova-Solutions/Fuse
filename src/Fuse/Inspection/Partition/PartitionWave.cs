namespace Fuse.Inspection.Partition;

/// <summary>One topological wave of a partition: slices that may run in parallel in that wave.</summary>
/// <param name="Wave">Zero-based wave number (0 holds shared contracts when the plan has any).</param>
/// <param name="Role">Wave role: <c>contracts</c> or <c>parallel</c>.</param>
/// <param name="Partitions">Disjoint worker slices inside this wave.</param>
internal sealed record PartitionWave(int Wave, string Role, WorkerPartition[]? Partitions = null)
{
    /// <summary>The role of the wave that holds only shared contracts and foundations frozen by guards.</summary>
    internal const string ContractsRole = "contracts";

    /// <summary>The role of a wave whose slices are ordinary parallel worker slices.</summary>
    internal const string ParallelRole = "parallel";

    /// <summary>Wave role label.</summary>
    public string Role { get; init; } = Role ?? "";

    /// <summary>Worker slices in this wave.</summary>
    public WorkerPartition[] Partitions { get; init; } = Partitions ?? [];
}
