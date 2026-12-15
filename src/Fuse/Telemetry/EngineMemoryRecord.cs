namespace Fuse.Telemetry;

/// <summary>
///     One engine process's recorded memory snapshot from its repository state directory, combining the managed
///     engine working set with any engine-owned child sidecar RSS.
/// </summary>
/// <param name="ProcessId">OS process ID of the engine.</param>
/// <param name="WorkingSetBytes">Engine process working set in bytes.</param>
/// <param name="IdleMs">How long the engine has been idle, in milliseconds.</param>
/// <param name="TimestampUtcTicks">UTC timestamp ticks when the record was written.</param>
/// <param name="SidecarRssBytes">Aggregate RSS in bytes of engine-owned frontend sidecar child processes.</param>
internal readonly record struct EngineMemoryRecord(
    int ProcessId,
    long WorkingSetBytes,
    long IdleMs,
    long TimestampUtcTicks,
    long SidecarRssBytes = 0)
{
    /// <summary>Total bytes attributable to this engine and its owned sidecars.</summary>
    public long TotalBytes => Math.Max(0, WorkingSetBytes) + Math.Max(0, SidecarRssBytes);
}
