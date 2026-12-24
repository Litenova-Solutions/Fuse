namespace Fuse.Operations.Swarm.Runner;

/// <summary>
///     How one worker attempt ended: its exit code, whether a timeout or inactivity killed it, whether its log reads as
///     a quota or authentication failure so the next runner is tried, and where its log and completion record are.
/// </summary>
/// <param name="ExitCode">The worker's exit code, or -1 when it could not be started or was killed.</param>
/// <param name="TimedOut">True when the hard wall-clock timeout killed the worker's tree.</param>
/// <param name="Stalled">True when the inactivity timeout killed the worker's tree.</param>
/// <param name="QuotaOrAuthFailure">True when the log reads as a quota or authentication failure, so the next runner is tried.</param>
/// <param name="LogPath">The file the worker's standard output streamed into.</param>
/// <param name="DonePath">The completion record path the worker was given.</param>
/// <param name="ElapsedMs">How long the attempt took, in milliseconds.</param>
internal sealed record SwarmWorkerOutcome(
    int ExitCode,
    bool TimedOut,
    bool Stalled,
    bool QuotaOrAuthFailure,
    string LogPath,
    string DonePath,
    long ElapsedMs);
