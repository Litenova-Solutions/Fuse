using Fuse.Protocol.Swarm;
namespace Fuse.Engine.Build;

/// <summary>One caller waiting for its batch: its projects, its warnings choice, its cancellation token, and where its answer goes.</summary>
internal sealed class PendingBuildRequest
{
    /// <summary>Creates a waiting caller.</summary>
    /// <param name="projects">The caller's absolute normalized targets, at most one batch.</param>
    /// <param name="includeWarnings">Whether the caller asked for warnings alongside errors.</param>
    /// <param name="cancellationToken">The caller's token, cancelled when its wait ends.</param>
    public PendingBuildRequest(IReadOnlyList<string> projects, bool includeWarnings, CancellationToken cancellationToken)
    {
        Projects = projects;
        IncludeWarnings = includeWarnings;
        CancellationToken = cancellationToken;
    }

    /// <summary>The caller's targets.</summary>
    public IReadOnlyList<string> Projects { get; }

    /// <summary>Whether the caller asked for warnings.</summary>
    public bool IncludeWarnings { get; }

    /// <summary>The caller's cancellation token.</summary>
    public CancellationToken CancellationToken { get; }

    /// <summary>Where the caller's report is delivered.</summary>
    public TaskCompletionSource<BuildVerifyReport> Completion { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>When the caller queued, in <see cref="Environment.TickCount64"/> milliseconds.</summary>
    public long EnqueuedTick { get; } = Environment.TickCount64;
}
