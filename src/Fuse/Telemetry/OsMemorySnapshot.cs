namespace Fuse.Telemetry;

/// <summary>Point-in-time operating system memory usage snapshot in bytes.</summary>
/// <param name="LoadBytes">Memory currently in use across the machine or active container limit.</param>
/// <param name="TotalBytes">Total physical or container-bounded memory in bytes, or 0 when unknown.</param>
/// <param name="AvailableBytes">Memory immediately available for new allocations without swapping, in bytes.</param>
internal readonly record struct OsMemorySnapshot(long LoadBytes, long TotalBytes, long AvailableBytes)
{
    /// <summary>Fraction of <see cref="TotalBytes"/> currently in use, or 0 when total memory is unknown.</summary>
    public double LoadRatio => TotalBytes > 0 ? (double)LoadBytes / TotalBytes : 0;
}
