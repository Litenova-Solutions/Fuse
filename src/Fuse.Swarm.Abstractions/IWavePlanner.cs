using Fuse.Paths;
namespace Fuse.Swarm.Abstractions;

/// <summary>Partitions a set of repository paths into conflict-free dependency waves for parallel workers.</summary>
public interface IWavePlanner
{
    /// <summary>Groups <paramref name="paths"/> into ordered dependency waves.</summary>
    Task<IReadOnlyList<IReadOnlyList<RepoPath>>> PartitionAsync(IReadOnlyList<RepoPath> paths, int maxWorkers, CancellationToken cancellationToken);
}
