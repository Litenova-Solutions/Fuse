using Fuse.Telemetry;
namespace Fuse.Dotnet.Processes;

/// <summary>
///     The per-build limits one admitted <c>dotnet build</c> runs under, computed from a point-in-time OS memory
///     snapshot, memory pressure, the processor count, and how many machine-wide build slots are already in use.
///     The reserve is the free memory no admitted build may consume, the concurrency cap is how many builds run at
///     once across the machine, and each build tree gets a share of the remaining processors and heap.
/// </summary>
/// <param name="ReserveBytes">Free memory, in bytes, that stays untouched while builds run.</param>
/// <param name="EstimatedBuildBytes">Assumed peak memory, in bytes, of one concurrent MSBuild tree.</param>
/// <param name="MaxConcurrentBuilds">How many builds may run at once across the machine.</param>
/// <param name="NodesPerBuild">MSBuild worker nodes one build may use at a time.</param>
/// <param name="ChildHeapHardLimitBytes">Heap hard limit, in bytes, handed to each child build process.</param>
internal readonly record struct BuildProcessBudget(
    long ReserveBytes,
    long EstimatedBuildBytes,
    int MaxConcurrentBuilds,
    int NodesPerBuild,
    long ChildHeapHardLimitBytes)
{
    /// <summary>Assumed peak memory of one concurrent MSBuild tree, in bytes.</summary>
    internal const long EstimatedBuildBytesDefault = 3L * 1024 * 1024 * 1024;

    private const long MinChildHeapBytes = 1L * 1024 * 1024 * 1024;
    private const long MaxChildHeapBytes = 8L * 1024 * 1024 * 1024;
    private const long MaxHardContainmentBytes = 16L * 1024 * 1024 * 1024;
    private const int MaxConcurrentBuildsCap = 8;

    /// <summary>Hard OS containment ceiling in bytes for one admitted build tree (twice the child GC heap limit, capped at 16 GB).</summary>
    public long HardContainmentBytes => Math.Min(MaxHardContainmentBytes, Math.Max(ChildHeapHardLimitBytes, ChildHeapHardLimitBytes * 2));

    /// <summary>
    ///     Computes the budget for one more build on a machine whose <paramref name="mem"/> and
    ///     <paramref name="pressure"/> were just read, with <paramref name="processorCount"/> logical processors and
    ///     <paramref name="activeSlots"/> build slots already held. Concurrency drops to one build when free memory is
    ///     at or under the reserve, or when memory pressure stalls are already elevated, and never exceeds the count
    ///     whose combined hard ceilings fit inside <c>TotalBytes - ReserveBytes</c>.
    /// </summary>
    /// <param name="mem">The current OS memory usage, total, and available memory.</param>
    /// <param name="pressure">The current kernel memory pressure.</param>
    /// <param name="processorCount">Logical processors on the machine; values under one count as one.</param>
    /// <param name="activeSlots">Build slots other processes already hold; negative values count as none.</param>
    public static BuildProcessBudget Compute(OsMemorySnapshot mem, OsMemoryPressure pressure, int processorCount, int activeSlots)
    {
        var processors = Math.Max(1, processorCount);
        var slots = Math.Max(0, activeSlots);
        var reserveBytes = MachineMemoryBudget.ComputeReserveBytes(mem.TotalBytes);
        var usableBytes = Math.Max(0, mem.TotalBytes - reserveBytes);

        var concurrencyClampedToOne = mem.AvailableBytes <= reserveBytes
            || pressure.SomeAvg10 >= 15.0
            || pressure.FullAvg10 >= 5.0;
        var concurrentCap = Math.Min(MaxConcurrentBuildsCap, Math.Max(1, processors / 4));
        var maxConcurrentBuilds = concurrencyClampedToOne
            ? 1
            : (int)Math.Clamp(Math.Max(0, mem.AvailableBytes - reserveBytes) / EstimatedBuildBytesDefault + slots, 1, concurrentCap);

        // Enforce HardContainmentBytes * MaxConcurrentBuilds <= max(HardContainmentBytes, TotalBytes - ReserveBytes)
        // by reducing concurrency before allowing the 1 GB child heap floor to oversubscribe host RAM.
        var minHardBytes = MinChildHeapBytes * 2;
        var maxByUsable = Math.Max(1, (int)(usableBytes / minHardBytes));
        maxConcurrentBuilds = Math.Min(maxConcurrentBuilds, maxByUsable);

        var nodesPerBuild = Math.Max(1, processors / Math.Max(1, Math.Max(slots, maxConcurrentBuilds)));
        var childHeapHardLimitBytes = Math.Clamp(
            usableBytes / Math.Max(2, maxConcurrentBuilds * 2),
            MinChildHeapBytes,
            MaxChildHeapBytes);

        return new BuildProcessBudget(reserveBytes, EstimatedBuildBytesDefault, maxConcurrentBuilds, nodesPerBuild, childHeapHardLimitBytes);
    }

    /// <summary>
    ///     True when a snapshot leaves no room to admit even one more build tree: available memory is at or under
    ///     the reserve, or memory pressure stalls are elevated.
    /// </summary>
    /// <param name="mem">The current OS memory usage, total, and available memory.</param>
    /// <param name="pressure">The current kernel memory pressure.</param>
    internal static bool IsMemoryExhausted(OsMemorySnapshot mem, OsMemoryPressure pressure) =>
        mem.AvailableBytes <= MachineMemoryBudget.ComputeReserveBytes(mem.TotalBytes)
        || pressure.SomeAvg10 >= 15.0
        || pressure.FullAvg10 >= 5.0;
}
