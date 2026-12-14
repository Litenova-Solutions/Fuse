using System.Globalization;
namespace Fuse.Telemetry;

/// <summary>
///     Single machine-wide memory governance model shared by engines, build admission, test admission, and frontend
///     sidecar pools. Derives all reserves, engine ceilings, and sidecar limits from physical RAM, live OS memory,
///     and <c>DOTNET_GCHeapHardLimit</c> with zero Fuse-specific configuration knobs.
/// </summary>
internal static class MachineMemoryBudget
{
    /// <summary>Minimum ceiling one engine holds to, in bytes: 768 MB.</summary>
    internal const long MinEngineCeilingBytes = 768L * 1024 * 1024;

    /// <summary>Maximum ceiling one engine holds to, in bytes: 16 GB.</summary>
    internal const long MaxEngineCeilingBytes = 16L * 1024 * 1024 * 1024;

    /// <summary>Unified fallback engine ceiling when physical RAM cannot be read: 1 GB.</summary>
    internal const long FallbackEngineCeilingBytes = 1L * 1024 * 1024 * 1024;

    private const long MinSidecarBudgetBytes = 512L * 1024 * 1024;
    private const long MaxSidecarBudgetBytes = 6L * 1024 * 1024 * 1024;

    /// <summary>Returns the machine free-memory reserve kept untouched before admitting heavy work.</summary>
    /// <param name="totalBytes">Total physical or container-bounded memory in bytes.</param>
    public static long ComputeReserveBytes(long totalBytes) => OsMemoryReader.ComputeReserveBytes(totalBytes);

    /// <summary>
    ///     Resolves the engine memory ceiling in bytes: honors <paramref name="configuredHardLimit"/> when set,
    ///     falls back to <see cref="FallbackEngineCeilingBytes"/> when total memory is unknown, otherwise takes
    ///     one quarter of physical RAM clamped between 768 MB and 16 GB, scaling down dynamically when multiple
    ///     repository engines run concurrently on the same machine.
    /// </summary>
    /// <param name="totalPhysicalBytes">Total physical or container memory in bytes, or 0 when unreadable.</param>
    /// <param name="activeEngineCount">Number of live Fuse engines on the machine (at least 1).</param>
    /// <param name="configuredHardLimit">Optional explicit <c>DOTNET_GCHeapHardLimit</c> in bytes.</param>
    public static long ResolveEngineCeilingBytes(long totalPhysicalBytes, int activeEngineCount = 1, long? configuredHardLimit = null)
    {
        if (configuredHardLimit is > 0)
            return configuredHardLimit.Value;
        if (totalPhysicalBytes <= 0)
            return FallbackEngineCeilingBytes;

        var baseCeiling = Math.Clamp(totalPhysicalBytes / 4, MinEngineCeilingBytes, MaxEngineCeilingBytes);
        var engines = Math.Max(1, activeEngineCount);
        if (engines == 1)
            return baseCeiling;

        var reserve = ComputeReserveBytes(totalPhysicalBytes);
        var usableForEngines = Math.Max(MinEngineCeilingBytes, (long)(Math.Max(0, totalPhysicalBytes - reserve) * 0.60));
        var perEngineShare = usableForEngines / engines;
        return Math.Clamp(perEngineShare, MinEngineCeilingBytes, baseCeiling);
    }

    /// <summary>
    ///     Computes the combined memory budget in bytes for all persistent frontend Node sidecar pools owned by one
    ///     repository engine, fitting safely inside both 16 GB CI runners and 125 GB workstations.
    /// </summary>
    /// <param name="engineCeilingBytes">This engine's resolved memory ceiling in bytes.</param>
    /// <param name="availableBytes">Live OS available memory in bytes, or 0 when unknown.</param>
    public static long CombinedSidecarBudgetBytes(long engineCeilingBytes, long availableBytes)
    {
        var fromEngine = engineCeilingBytes > 0 ? engineCeilingBytes / 2 : MinSidecarBudgetBytes;
        var fromAvailable = availableBytes > 0 ? availableBytes / 4 : fromEngine;
        return Math.Clamp(Math.Min(fromEngine, fromAvailable), MinSidecarBudgetBytes, MaxSidecarBudgetBytes);
    }

    /// <summary>
    ///     Writes one engine memory record atomically via a unique temporary file and rename so concurrent readers
    ///     never observe torn lines.
    /// </summary>
    /// <param name="filePath">Target path of the engine memory record file.</param>
    /// <param name="record">The memory record to persist.</param>
    public static void AtomicWriteEngineRecord(string filePath, EngineMemoryRecord record)
    {
        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        var temp = filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var line = string.Format(
            CultureInfo.InvariantCulture,
            "{0}\t{1}\t{2}\t{3}\t{4}",
            record.ProcessId,
            record.WorkingSetBytes,
            record.IdleMs,
            record.TimestampUtcTicks,
            record.SidecarRssBytes);
        try
        {
            File.WriteAllText(temp, line);
            File.Move(temp, filePath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    ///     Parses either a legacy 4-column or v8 5-column engine memory record line.
    /// </summary>
    /// <param name="text">Raw record text.</param>
    /// <param name="record">Parsed record when valid.</param>
    public static bool TryParseEngineRecord(string? text, out EngineMemoryRecord record)
    {
        record = default;
        if (string.IsNullOrWhiteSpace(text))
            return false;
        var parts = text.Trim().Split('\t');
        if (parts.Length is < 4 or > 5)
            return false;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid)
            || !long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var workingSet)
            || !long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var idleMs)
            || !long.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks))
        {
            return false;
        }

        long sidecarRss = 0;
        if (parts.Length == 5
            && (!long.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out sidecarRss) || sidecarRss < 0))
        {
            return false;
        }

        if (workingSet < 0 || idleMs < 0)
            return false;
        record = new EngineMemoryRecord(pid, workingSet, idleMs, ticks, sidecarRss);
        return true;
    }
}
