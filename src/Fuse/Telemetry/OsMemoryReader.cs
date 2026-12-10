using System.Globalization;
using System.Runtime.InteropServices;
namespace Fuse.Telemetry;

/// <summary>
///     Reads live operating system memory usage, physical RAM, Linux PSI memory pressure, and configured .NET GC
///     heap hard limits. Shared across client operations, launcher, and engine so short-lived CLI processes never
///     rely on an uninitialized <see cref="GC.GetGCMemoryInfo()"/> snapshot whose <c>MemoryLoadBytes</c> is zero
///     before the first GC.
/// </summary>
internal static class OsMemoryReader
{
    private const long MinReserveBytes = 2L * 1024 * 1024 * 1024;
    private const long MaxReserveBytes = 12L * 1024 * 1024 * 1024;
    private const long SmallMachineThresholdBytes = 8L * 1024 * 1024 * 1024;

    /// <summary>Reads the current OS memory load, total memory, and available memory in bytes.</summary>
    public static OsMemorySnapshot Read()
    {
        if (OperatingSystem.IsWindows() && TryReadWindowsMemory(out var winSnapshot))
            return winSnapshot;
        if (OperatingSystem.IsLinux() && TryReadProcMemInfo(out var linuxSnapshot))
            return linuxSnapshot;

        var info = GC.GetGCMemoryInfo();
        var total = info.TotalAvailableMemoryBytes;
        // When DOTNET_GCHeapHardLimit is configured, TotalAvailableMemoryBytes is clamped to the heap cap while
        // HighMemoryLoadThresholdBytes still reflects 90 percent of machine memory.
        if (info.HighMemoryLoadThresholdBytes > total)
            total = (long)(info.HighMemoryLoadThresholdBytes / 0.9);
        total = Math.Max(0, total);
        var load = Math.Max(0, info.MemoryLoadBytes);
        var available = total > 0 ? Math.Max(0, total - Math.Min(total, load)) : 0;
        return new OsMemorySnapshot(load, total, available);
    }

    /// <summary>Reads total physical memory installed on the host in bytes, or 0 when unavailable.</summary>
    public static long ReadPhysicalMemoryBytes()
    {
        if (OperatingSystem.IsWindows() && TryReadWindowsMemory(out var win) && win.TotalBytes > 0)
            return win.TotalBytes;
        if (OperatingSystem.IsLinux() && TryReadLinuxPhysicalMemoryBytes(out var linuxBytes) && linuxBytes > 0)
            return linuxBytes;

        var info = GC.GetGCMemoryInfo();
        if (info.HighMemoryLoadThresholdBytes > info.TotalAvailableMemoryBytes)
            return (long)(info.HighMemoryLoadThresholdBytes / 0.9);
        return Math.Max(0, info.TotalAvailableMemoryBytes);
    }

    /// <summary>Reads Linux kernel memory pressure from <c>/proc/pressure/memory</c>, or <see cref="OsMemoryPressure.None"/> when unavailable.</summary>
    public static OsMemoryPressure ReadPressure()
    {
        if (!OperatingSystem.IsLinux())
            return OsMemoryPressure.None;
        try
        {
            if (!File.Exists("/proc/pressure/memory"))
                return OsMemoryPressure.None;
            return ParsePsiLines(File.ReadLines("/proc/pressure/memory"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return OsMemoryPressure.None;
        }
    }

    /// <summary>Parses <c>/proc/pressure/memory</c> lines into an <see cref="OsMemoryPressure"/> value.</summary>
    internal static OsMemoryPressure ParsePsiLines(IEnumerable<string> lines)
    {
        double some10 = 0;
        double some60 = 0;
        double full10 = 0;
        double full60 = 0;
        foreach (var line in lines)
        {
            if (line.StartsWith("some ", StringComparison.Ordinal))
            {
                some10 = ParsePsiField(line, "avg10=");
                some60 = ParsePsiField(line, "avg60=");
            }
            else if (line.StartsWith("full ", StringComparison.Ordinal))
            {
                full10 = ParsePsiField(line, "avg10=");
                full60 = ParsePsiField(line, "avg60=");
            }
        }

        return new OsMemoryPressure(some10, some60, full10, full60);
    }

    /// <summary>
    ///     Reads an explicit .NET GC heap hard limit from <c>DOTNET_GCHeapHardLimit</c>,
    ///     <c>COMPlus_GCHeapHardLimit</c>, <c>DOTNET_GCHeapHardLimitPercent</c>, or
    ///     <c>COMPlus_GCHeapHardLimitPercent</c>, returning bytes or null when unset or invalid.
    /// </summary>
    public static long? TryReadConfiguredHeapHardLimitBytes(
        Func<string, string?>? getVariable = null,
        long? totalPhysicalBytes = null)
    {
        var readVar = getVariable ?? Environment.GetEnvironmentVariable;
        var rawLimit = FirstNonEmpty(readVar("DOTNET_GCHeapHardLimit"), readVar("COMPlus_GCHeapHardLimit"));
        if (rawLimit is not null && TryParseHexOrDecimal(rawLimit, out var bytes) && bytes > 0)
            return bytes;

        var rawPercent = FirstNonEmpty(readVar("DOTNET_GCHeapHardLimitPercent"), readVar("COMPlus_GCHeapHardLimitPercent"));
        if (rawPercent is not null && TryParseHexOrDecimal(rawPercent, out var percent) && percent is > 0 and <= 100)
        {
            var physical = totalPhysicalBytes ?? ReadPhysicalMemoryBytes();
            if (physical > 0)
                return Math.Max(1, (long)(physical * (percent / 100.0)));
        }

        return null;
    }

    /// <summary>
    ///     Computes the OS free-memory reserve to keep untouched before admitting additional heavy builds:
    ///     10 percent of total RAM clamped between 2 GB and 12 GB (or 25 percent on hosts under 8 GB).
    /// </summary>
    public static long ComputeReserveBytes(long totalBytes)
    {
        if (totalBytes <= 0)
            return MinReserveBytes;
        if (totalBytes < SmallMachineThresholdBytes)
            return Math.Max(512L * 1024 * 1024, totalBytes / 4);
        return Math.Clamp(totalBytes / 10, MinReserveBytes, MaxReserveBytes);
    }

    /// <summary>Parses a <c>/proc/meminfo</c> line set into an <see cref="OsMemorySnapshot"/>.</summary>
    internal static bool TryParseProcMemInfo(IEnumerable<string> lines, out long totalBytes, out long availableBytes)
    {
        totalBytes = 0;
        availableBytes = 0;
        long totalKb = -1;
        long availableKb = -1;
        long freeKb = -1;
        foreach (var line in lines)
        {
            if (line.StartsWith("MemTotal:", StringComparison.Ordinal))
                totalKb = ParseMemInfoKb(line);
            else if (line.StartsWith("MemAvailable:", StringComparison.Ordinal))
                availableKb = ParseMemInfoKb(line);
            else if (line.StartsWith("MemFree:", StringComparison.Ordinal))
                freeKb = ParseMemInfoKb(line);
            if (totalKb >= 0 && availableKb >= 0)
                break;
        }

        if (totalKb <= 0)
            return false;
        var availKb = availableKb >= 0 ? availableKb : Math.Max(0, freeKb);
        totalBytes = totalKb * 1024;
        availableBytes = Math.Min(totalBytes, Math.Max(0, availKb * 1024));
        return true;
    }

    /// <summary>Parses a .NET runtime integer configuration value, accepting optional <c>0x</c> hex or decimal (or bare hex when containing hex letters).</summary>
    internal static bool TryParseHexOrDecimal(string value, out long parsed)
    {
        parsed = 0;
        var trimmed = value.Trim();
        if (trimmed.Length == 0)
            return false;
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return long.TryParse(trimmed.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out parsed);
        if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
            return true;
        return long.TryParse(trimmed, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out parsed);
    }

    private static bool TryReadWindowsMemory(out OsMemorySnapshot snapshot)
    {
        snapshot = default;
        try
        {
            var status = new Native.MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<Native.MemoryStatusEx>() };
            if (!Native.GlobalMemoryStatusEx(ref status) || status.ullTotalPhys == 0)
                return false;
            var total = (long)Math.Min(status.ullTotalPhys, (ulong)long.MaxValue);
            var avail = (long)Math.Min(status.ullAvailPhys, (ulong)total);
            var load = Math.Max(0, total - avail);
            snapshot = new OsMemorySnapshot(load, total, avail);
            return true;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    private static bool TryReadLinuxPhysicalMemoryBytes(out long totalBytes)
    {
        totalBytes = 0;
        try
        {
            if (!File.Exists("/proc/meminfo"))
                return false;
            return TryParseProcMemInfo(File.ReadLines("/proc/meminfo"), out totalBytes, out _);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool TryReadProcMemInfo(out OsMemorySnapshot snapshot)
    {
        snapshot = default;
        try
        {
            if (!File.Exists("/proc/meminfo"))
                return false;
            if (!TryParseProcMemInfo(File.ReadLines("/proc/meminfo"), out var totalBytes, out var availableBytes))
                return false;

            var info = GC.GetGCMemoryInfo();
            var hasExplicitCap = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DOTNET_GCHeapHardLimit"))
                || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("COMPlus_GCHeapHardLimit"));
            // Honor smaller container cgroup limits when no GCHeapHardLimit clamps TotalAvailableMemoryBytes.
            if (!hasExplicitCap && info.TotalAvailableMemoryBytes > 0 && info.TotalAvailableMemoryBytes < totalBytes)
            {
                totalBytes = info.TotalAvailableMemoryBytes;
                if (info.MemoryLoadBytes > 0)
                {
                    var cgLoad = Math.Min(totalBytes, info.MemoryLoadBytes);
                    snapshot = new OsMemorySnapshot(cgLoad, totalBytes, Math.Max(0, totalBytes - cgLoad));
                    return true;
                }

                availableBytes = Math.Min(availableBytes, totalBytes);
            }

            var loadBytes = Math.Max(0, totalBytes - availableBytes);
            snapshot = new OsMemorySnapshot(loadBytes, totalBytes, availableBytes);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static long ParseMemInfoKb(string line)
    {
        var colon = line.IndexOf(':');
        if (colon < 0)
            return -1;
        var rest = line.AsSpan(colon + 1).Trim();
        var space = rest.IndexOf(' ');
        var number = space >= 0 ? rest[..space] : rest;
        return long.TryParse(number, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : -1;
    }

    private static double ParsePsiField(string line, string prefix)
    {
        var idx = line.IndexOf(prefix, StringComparison.Ordinal);
        if (idx < 0)
            return 0;
        var rest = line.AsSpan(idx + prefix.Length);
        var space = rest.IndexOf(' ');
        var token = space >= 0 ? rest[..space] : rest;
        return double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value >= 0 ? value : 0;
    }

    private static string? FirstNonEmpty(string? primary, string? secondary) =>
        !string.IsNullOrWhiteSpace(primary) ? primary : !string.IsNullOrWhiteSpace(secondary) ? secondary : null;

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct MemoryStatusEx
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);
    }
}
