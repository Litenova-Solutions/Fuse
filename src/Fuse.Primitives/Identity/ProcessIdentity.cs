using System.Diagnostics;
using System.Globalization;
namespace Fuse.Identity;

/// <summary>
///     Identifies a host process by its PID and optional start-time stamp so PID reuse cannot keep a dead worker's
///     session registration or plan claim alive. Formats as <c>pid:&lt;n&gt;</c> or <c>pid:&lt;n&gt;@&lt;startTicks&gt;</c>.
/// </summary>
/// <param name="Pid">Positive OS process id.</param>
/// <param name="StartTimeTicks">
///     Platform-consistent process start stamp (Linux <c>/proc/&lt;pid&gt;/stat</c> field 22 jiffies, or UTC ticks on
///     other operating systems), or null when not recorded.
/// </param>
internal readonly record struct ProcessIdentity(int Pid, long? StartTimeTicks = null)
{
    private const string Prefix = "pid:";

    /// <summary>Returns the identity of the current process.</summary>
    public static ProcessIdentity Current() => new(Environment.ProcessId, TryReadStartTimeTicks(Environment.ProcessId));

    /// <summary>Formats this identity as <c>pid:&lt;n&gt;</c> or <c>pid:&lt;n&gt;@&lt;startTicks&gt;</c>.</summary>
    public string FormatToken() => StartTimeTicks is { } ticks
        ? string.Create(CultureInfo.InvariantCulture, $"{Prefix}{Pid}@{ticks}")
        : string.Create(CultureInfo.InvariantCulture, $"{Prefix}{Pid}");

    /// <summary>Parses a <c>pid:&lt;n&gt;</c> or <c>pid:&lt;n&gt;@&lt;startTicks&gt;</c> token.</summary>
    public static bool TryParseToken(string? token, out ProcessIdentity identity)
    {
        identity = default;
        if (string.IsNullOrWhiteSpace(token) || !token.StartsWith(Prefix, StringComparison.Ordinal))
            return false;
        var rest = token.AsSpan(Prefix.Length);
        var at = rest.IndexOf('@');
        if (at < 0)
        {
            if (!int.TryParse(rest, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid) || pid <= 0)
                return false;
            identity = new ProcessIdentity(pid);
            return true;
        }

        if (!int.TryParse(rest[..at], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPid) || parsedPid <= 0)
            return false;
        if (!long.TryParse(rest[(at + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var startTicks) || startTicks <= 0)
            return false;
        identity = new ProcessIdentity(parsedPid, startTicks);
        return true;
    }

    /// <summary>Reads the start-time stamp for <paramref name="pid"/>, or null when the process does not exist or cannot be queried.</summary>
    public static long? TryReadStartTimeTicks(int pid)
    {
        if (pid <= 0)
            return null;
        if (OperatingSystem.IsLinux())
            return TryReadLinuxStartTicks(pid);
        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.HasExited)
                return null;
            return process.StartTime.ToUniversalTime().Ticks;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>True when <paramref name="identity"/> refers to a live process whose start stamp matches (when recorded).</summary>
    public static bool IsAlive(ProcessIdentity identity)
    {
        if (identity.Pid <= 0)
            return false;
        if (OperatingSystem.IsLinux())
        {
            var current = TryReadLinuxStartTicks(identity.Pid);
            if (current is null)
                return false;
            return identity.StartTimeTicks is null || current.Value == identity.StartTimeTicks.Value;
        }

        try
        {
            using var process = Process.GetProcessById(identity.Pid);
            if (process.HasExited)
                return false;
            if (identity.StartTimeTicks is not { } expected)
                return true;
            try
            {
                var actual = process.StartTime.ToUniversalTime().Ticks;
                return Math.Abs(actual - expected) <= TimeSpan.TicksPerSecond;
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
            {
                // Process exists but start time is restricted; treat as alive rather than reaping falsely.
                return true;
            }
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Parses field 22 (<c>starttime</c>) from Linux <c>/proc/&lt;pid&gt;/stat</c>, safely skipping parenthesized command names.</summary>
    internal static long? ParseLinuxStatStartTicks(string statLine)
    {
        var closeParen = statLine.LastIndexOf(')');
        if (closeParen < 0 || closeParen + 2 >= statLine.Length)
            return null;
        // Fields after ") " start at field 3 (state); field 22 (starttime) is index 19 (0-based).
        var rest = statLine.AsSpan(closeParen + 2);
        var fieldIndex = 0;
        var i = 0;
        while (i < rest.Length)
        {
            while (i < rest.Length && rest[i] == ' ')
                i++;
            if (i >= rest.Length)
                break;
            var start = i;
            while (i < rest.Length && rest[i] != ' ')
                i++;
            if (fieldIndex == 19)
            {
                return long.TryParse(rest[start..i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0
                    ? value
                    : null;
            }

            fieldIndex++;
        }

        return null;
    }

    private static long? TryReadLinuxStartTicks(int pid)
    {
        try
        {
            var path = string.Create(CultureInfo.InvariantCulture, $"/proc/{pid}/stat");
            if (!File.Exists(path))
                return null;
            return ParseLinuxStatStartTicks(File.ReadAllText(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
