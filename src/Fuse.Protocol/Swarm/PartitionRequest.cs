namespace Fuse.Protocol.Swarm;

/// <summary>Input for <c>fuse partition</c>: computes conflict-free parallel worker slices and topological waves.</summary>
/// <param name="Paths">Optional files, directories, or globs to partition; empty partitions the full repository.</param>
/// <param name="Workers">Maximum number of parallel worker slices per wave (1 to 64; default 8).</param>
internal sealed record PartitionRequest(
    string[]? Paths = null,
    int Workers = 8)
{
    /// <summary>Optional path specifications.</summary>
    public string[] Paths { get; init; } = Paths ?? [];
}
