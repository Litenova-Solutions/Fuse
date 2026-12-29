using System.Globalization;
using Fuse.Dotnet.Processes;
using Fuse.Telemetry;
namespace Fuse.Engine.Build;

/// <summary>
///     Plans one coalesced build's MSBuild process: its node arguments, worker budget, child heap bounds,
///     and launch options under the shared build containment. The planning is pure arithmetic over a memory
///     snapshot.
/// </summary>
internal static class BuildNodePlanner
{
    private const long MinChildHeapBytes = 1L * 1024 * 1024 * 1024;
    private const long MaxChildHeapBytes = 8L * 1024 * 1024 * 1024;
    private const long MaxHardBytes = 16L * 1024 * 1024 * 1024;

    /// <summary>
    ///     The node arguments of one coalesced build: <c>-graph</c> with <c>-mt</c> when the SDK multithreads, else
    ///     <c>-graph</c> with the processor budget as <c>-m:</c>.
    /// </summary>
    /// <param name="supportsMultithreadedBuild">True when the SDK is .NET 11 or later.</param>
    /// <param name="nodeBudget">The MSBuild worker nodes the budget allows; below one counts as one.</param>
    internal static string[] NodeArguments(bool supportsMultithreadedBuild, int nodeBudget) =>
        supportsMultithreadedBuild ? ["-graph", "-mt"] : ["-graph", $"-m:{Math.Max(1, nodeBudget)}"];

    /// <summary>One coalesced build's worker nodes: one while free memory is at or under the reserve, else every processor.</summary>
    /// <param name="mem">The current OS memory snapshot.</param>
    internal static int NodeBudget(OsMemorySnapshot mem) =>
        mem.AvailableBytes <= OsMemoryReader.ComputeReserveBytes(mem.TotalBytes) ? 1 : Math.Max(1, Environment.ProcessorCount);

    /// <summary>One child build tree's heap hard limit from <paramref name="mem"/>, between 1 and 8 GB.</summary>
    /// <param name="mem">The current OS memory snapshot.</param>
    internal static long ChildHeapHardLimitBytes(OsMemorySnapshot mem)
    {
        var reserve = OsMemoryReader.ComputeReserveBytes(mem.TotalBytes);
        var heap = Math.Max(0, mem.TotalBytes - reserve) / 2;
        return Math.Clamp(heap, MinChildHeapBytes, MaxChildHeapBytes);
    }

    /// <summary>
    ///     The launch options of the real coalesced build: no build server or node reuse, with the heap and
    ///     memory bounds of the budget, built through the one shared <see cref="BuildContainment"/> the client
    ///     builds and test hosts use, so on Linux the build tree runs in its systemd scope and on Windows in
    ///     its Job Object instead of relying on the heap limit alone.
    /// </summary>
    /// <param name="mem">The current OS memory snapshot.</param>
    internal static ProcessLaunchOptions LaunchOptions(OsMemorySnapshot mem)
    {
        var heapBytes = ChildHeapHardLimitBytes(mem);
        var hardBytes = Math.Min(MaxHardBytes, heapBytes * 2);
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1",
            ["MSBUILDDISABLENODEREUSE"] = "1",
            ["DOTNET_GCHeapHardLimit"] = heapBytes.ToString(CultureInfo.InvariantCulture),
        };
        return BuildContainment.CreateLaunchOptions(hardBytes * 85 / 100, hardBytes, environment);
    }
}
