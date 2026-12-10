using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Fuse.Dotnet.Processes;
namespace Fuse.Operations.Build.Admission;

/// <summary>
///     Builds the <see cref="ProcessLaunchOptions"/> that bound a child build or test tree to a soft memory
///     throttle and a hard memory ceiling. On Linux the child runs through user <c>systemd-run --scope</c> so the
///     whole cgroup v2 tree inherits <c>MemoryHigh</c> and <c>MemoryMax</c>; on Windows the child is assigned to a
///     Job Object with a job memory limit that kills the tree when the last handle closes. Every failure to probe,
///     wrap, or attach falls back to a direct spawn with <c>DOTNET_GCHeapHardLimit</c> set from the hard ceiling, so
///     containment never fails a build on its own. The caller decides the bounds (zero configuration knobs); this
///     type only turns them into launch options and names an out-of-memory exit when one happens.
/// </summary>
internal static class BuildContainment
{
    /// <summary>Exit code 137 (128 + SIGKILL 9): the kernel or cgroup killed the child for exceeding <c>MemoryMax</c>.</summary>
    internal const int OutOfMemoryExitCode = 137;

    /// <summary>Win32 <c>JOB_OBJECT_LIMIT_JOB_MEMORY</c>: the job memory limit in bytes applies to the whole job.</summary>
    internal const uint JobObjectLimitJobMemory = 0x0000_0200;

    /// <summary>Win32 <c>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE</c>: closing the last job handle terminates the job.</summary>
    internal const uint JobObjectLimitKillOnJobClose = 0x0000_2000;

    private const int JobObjectExtendedLimitInformation = 9;
    private const long ProbeMemoryBytes = 256L * 1024 * 1024;

    /// <summary>How long one <c>systemd-run</c> probe waits before the probe counts as unavailable.</summary>
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);

    /// <summary>The one <c>systemd-run</c> probe per process, shared by every containment request.</summary>
    private static readonly Lazy<bool> SystemdRunProbe = new(ProbeSystemdRunDefault);

    /// <summary>
    ///     Creates launch options for a child build or test tree bounded by <paramref name="memoryHighBytes"/>
    ///     (soft throttle) and <paramref name="memoryMaxBytes"/> (hard ceiling). A non-positive bound counts as
    ///     unset, and a soft bound above the hard bound is clamped to the hard bound. When no bound is set the
    ///     result carries only <paramref name="environmentOverrides"/>. When a hard bound is set and the caller did
    ///     not pin <c>DOTNET_GCHeapHardLimit</c> or <c>COMPlus_GCHeapHardLimit</c>, the hard bound is also passed as
    ///     <c>DOTNET_GCHeapHardLimit</c> so the direct-spawn fallback keeps a ceiling.
    /// </summary>
    /// <param name="memoryHighBytes">Soft memory throttle in bytes, or null for none.</param>
    /// <param name="memoryMaxBytes">Hard memory ceiling in bytes, or null for none.</param>
    /// <param name="environmentOverrides">Extra environment variables for the child process, kept unless containment adds the GC heap hard limit.</param>
    public static ProcessLaunchOptions CreateLaunchOptions(
        long? memoryHighBytes,
        long? memoryMaxBytes,
        IReadOnlyDictionary<string, string>? environmentOverrides = null)
    {
        var isLinux = OperatingSystem.IsLinux();
        return CreateLaunchOptions(
            memoryHighBytes,
            memoryMaxBytes,
            environmentOverrides,
            systemdRunAvailable: isLinux && IsSystemdRunAvailable(),
            isLinux: isLinux,
            isWindows: OperatingSystem.IsWindows());
    }

    /// <summary>
    ///     Creates launch options with the host facts supplied by the caller, so tests exercise every fallback
    ///     without depending on the host they run on. The public overload passes the real operating system facts.
    /// </summary>
    /// <param name="memoryHighBytes">Soft memory throttle in bytes, or null for none.</param>
    /// <param name="memoryMaxBytes">Hard memory ceiling in bytes, or null for none.</param>
    /// <param name="environmentOverrides">Extra environment variables for the child process.</param>
    /// <param name="systemdRunAvailable">True when the cached <c>systemd-run --user --scope</c> probe succeeded.</param>
    /// <param name="isLinux">True when the host is Linux, where <c>systemd-run</c> wrapping applies.</param>
    /// <param name="isWindows">True when the host is Windows, where Job Object attachment applies.</param>
    internal static ProcessLaunchOptions CreateLaunchOptions(
        long? memoryHighBytes,
        long? memoryMaxBytes,
        IReadOnlyDictionary<string, string>? environmentOverrides,
        bool systemdRunAvailable,
        bool isLinux,
        bool isWindows)
    {
        var (softBytes, hardBytes) = NormalizeMemoryBounds(memoryHighBytes, memoryMaxBytes);
        Func<string, IReadOnlyList<string>, (string FileName, IReadOnlyList<string> Arguments)>? wrapCommand = null;
        if (isLinux && systemdRunAvailable && (softBytes is not null || hardBytes is not null))
            wrapCommand = (fileName, arguments) => WrapWithSystemdRun(fileName, arguments, softBytes, hardBytes);

        Func<Process, IDisposable?>? attachContainment = null;
        if (isWindows && hardBytes is not null)
            attachContainment = CreateAttachContainment(hardBytes);

        return new ProcessLaunchOptions(
            WithGcHeapHardLimit(environmentOverrides, hardBytes),
            softBytes,
            hardBytes,
            wrapCommand,
            attachContainment);
    }

    /// <summary>
    ///     Normalizes a soft and hard memory bound pair: a non-positive bound counts as unset, and a soft bound
    ///     above the hard bound is clamped down to the hard bound so <c>MemoryHigh</c> never exceeds <c>MemoryMax</c>.
    /// </summary>
    /// <param name="memoryHighBytes">Soft memory throttle in bytes, or null for none.</param>
    /// <param name="memoryMaxBytes">Hard memory ceiling in bytes, or null for none.</param>
    internal static (long? SoftBytes, long? HardBytes) NormalizeMemoryBounds(long? memoryHighBytes, long? memoryMaxBytes)
    {
        var hardBytes = memoryMaxBytes is > 0 ? memoryMaxBytes : null;
        var softBytes = memoryHighBytes is > 0 ? memoryHighBytes : null;
        if (softBytes is not null && hardBytes is not null && softBytes > hardBytes)
            softBytes = hardBytes;
        return (softBytes, hardBytes);
    }

    /// <summary>
    ///     Wraps a command for <c>systemd-run --user --scope</c>: the child and every compiler process it spawns
    ///     inherit the scope cgroup, with swap disabled inside it. Only the bounds that are set become
    ///     <c>MemoryHigh</c> and <c>MemoryMax</c> properties; <c>MemorySwapMax=0</c> is always set so the tree
    ///     cannot spill its working set into swap instead of reporting memory pressure.
    /// </summary>
    /// <param name="fileName">The program to run inside the scope.</param>
    /// <param name="arguments">Arguments for the program, passed after the <c>--</c> separator without shell interpretation.</param>
    /// <param name="memoryHighBytes">Soft memory throttle in bytes, or null to leave <c>MemoryHigh</c> unset.</param>
    /// <param name="memoryMaxBytes">Hard memory ceiling in bytes, or null to leave <c>MemoryMax</c> unset.</param>
    internal static (string FileName, IReadOnlyList<string> Arguments) WrapWithSystemdRun(
        string fileName,
        IReadOnlyList<string> arguments,
        long? memoryHighBytes,
        long? memoryMaxBytes)
    {
        var (softBytes, hardBytes) = NormalizeMemoryBounds(memoryHighBytes, memoryMaxBytes);
        var wrapped = new List<string> { "--user", "--scope", "--quiet", "--collect" };
        if (softBytes is not null)
            wrapped.AddRange(["-p", MemoryProperty("MemoryHigh", softBytes.Value)]);
        if (hardBytes is not null)
            wrapped.AddRange(["-p", MemoryProperty("MemoryMax", hardBytes.Value)]);
        wrapped.AddRange(["-p", "MemorySwapMax=0", "--", fileName]);
        wrapped.AddRange(arguments);
        return ("systemd-run", wrapped);
    }

    /// <summary>
    ///     True when <c>systemd-run --user --scope</c> ran a probe command inside a scope with
    ///     <c>MemoryHigh</c> and <c>MemoryMax</c> set. The probe runs once per process and the answer is cached;
    ///     on a host that is not Linux it is false without probing. A false answer means direct spawn with
    ///     <c>DOTNET_GCHeapHardLimit</c>, never a failed build.
    /// </summary>
    public static bool IsSystemdRunAvailable() => OperatingSystem.IsLinux() && SystemdRunProbe.Value;

    /// <summary>The arguments of the one cached probe: a <c>MemoryHigh</c> and <c>MemoryMax</c> scoped run of <c>/bin/true</c>.</summary>
    internal static string[] CreateProbeArguments() =>
    [
        "--user", "--scope", "--quiet", "--collect",
        "-p", MemoryProperty("MemoryHigh", ProbeMemoryBytes),
        "-p", MemoryProperty("MemoryMax", ProbeMemoryBytes),
        "-p", "MemorySwapMax=0", "--", "/bin/true",
    ];

    /// <summary>
    ///     Probes <c>systemd-run --user --scope</c> through <paramref name="run"/> and answers whether it works.
    ///     Any failure to run the probe (missing binary, no user D-Bus session in a container or headless CI, or
    ///     properties the host systemd rejects) counts as unavailable. Never throws.
    /// </summary>
    /// <param name="run">Runs a binary with arguments and answers its exit code, or throws when it cannot run.</param>
    internal static bool ProbeSystemdRun(Func<string, string[], int> run)
    {
        try
        {
            return run("systemd-run", CreateProbeArguments()) == 0;
        }
        catch (Exception)
        {
            // A missing binary, a timeout, or a daemon that answers nothing: direct spawn is the fallback.
            return false;
        }
    }

    /// <summary>
    ///     Creates the post-start attachment hook for Windows: assign the started child process to a Job Object
    ///     whose job memory limit is <paramref name="memoryMaxBytes"/> and which kills the tree when the last
    ///     handle closes. The returned hook never throws; see <see cref="TryAttachWindowsJobObject"/>.
    /// </summary>
    /// <param name="memoryMaxBytes">Hard memory ceiling in bytes applied as the Job Object job memory limit.</param>
    internal static Func<Process, IDisposable?> CreateAttachContainment(long? memoryMaxBytes) =>
        process => TryAttachWindowsJobObject(process, memoryMaxBytes);

    /// <summary>
    ///     Attaches a Windows Job Object with <c>JOB_OBJECT_LIMIT_JOB_MEMORY</c> and
    ///     <c>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE</c> to <paramref name="process"/> and returns the job handle to
    ///     dispose when the process exits. Returns null, without throwing, off Windows, without a hard bound, or
    ///     when the host refuses the job: a process that already exited, or a host already inside a non-nested job
    ///     that refuses assignment. A null result means the child runs unbounded by the Job Object and keeps its
    ///     <c>DOTNET_GCHeapHardLimit</c> instead.
    /// </summary>
    /// <param name="process">The child process that just started.</param>
    /// <param name="memoryMaxBytes">Hard memory ceiling in bytes applied as the Job Object job memory limit.</param>
    internal static IDisposable? TryAttachWindowsJobObject(Process? process, long? memoryMaxBytes)
    {
        if (process is null || memoryMaxBytes is not > 0 || !OperatingSystem.IsWindows())
            return null;
        JobObjectHandle? job = null;
        try
        {
            job = Native.CreateJobObject(nint.Zero, null);
            if (job.IsInvalid)
            {
                job.Dispose();
                return null;
            }

            var limits = new Native.JobObjectExtendedLimitInformation
            {
                BasicLimitInformation = new Native.JobObjectBasicLimitInformation
                {
                    LimitFlags = JobObjectLimitJobMemory | JobObjectLimitKillOnJobClose,
                },
                JobMemoryLimit = (nuint)memoryMaxBytes.Value,
            };
            var size = (uint)Marshal.SizeOf<Native.JobObjectExtendedLimitInformation>();
            if (!Native.SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref limits, size)
                || !Native.AssignProcessToJobObject(job, process.Handle))
            {
                job.Dispose();
                return null;
            }

            return job;
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or DllNotFoundException or EntryPointNotFoundException or NotSupportedException)
        {
            job?.Dispose();
            return null;
        }
    }

    /// <summary>True when <paramref name="exitCode"/> is 137, the kernel kill that ends a cgroup tree at <c>MemoryMax</c>.</summary>
    /// <param name="exitCode">The child process exit code.</param>
    public static bool IsOutOfMemoryExit(int exitCode) => exitCode == OutOfMemoryExitCode;

    /// <summary>
    ///     True when captured child output names an out-of-memory kill: the runtime <c>OutOfMemoryException</c>,
    ///     the kernel kill line for a process in the cgroup, or a <c>MemoryMax</c> scope failure.
    /// </summary>
    /// <param name="output">Captured standard output and standard error of the child process.</param>
    internal static bool LooksLikeOutOfMemory(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return false;
        return output.Contains("OutOfMemoryException", StringComparison.OrdinalIgnoreCase)
            || output.Contains("out of memory", StringComparison.OrdinalIgnoreCase)
            || output.Contains("Killed process", StringComparison.OrdinalIgnoreCase)
            || output.Contains("MemoryMax", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     Names a memory-limit termination of a child build or test tree, or null when the exit is not one.
    ///     Exit code 137 always counts; any other exit counts only when the captured output names an
    ///     out-of-memory kill (<see cref="LooksLikeOutOfMemory"/>). The caller shows the returned message next
    ///     to the build output; only the contained tree was terminated, the host machine was not.
    /// </summary>
    /// <param name="exitCode">The child process exit code.</param>
    /// <param name="output">Captured standard output and standard error of the child process.</param>
    /// <param name="memoryMaxBytes">The hard memory ceiling the tree ran under, when known.</param>
    public static string? DescribeMemoryLimitExit(int exitCode, string? output, long? memoryMaxBytes = null)
    {
        if (!IsOutOfMemoryExit(exitCode) && !LooksLikeOutOfMemory(output))
            return null;
        var ceiling = memoryMaxBytes is > 0
            ? " (" + memoryMaxBytes.Value.ToString(CultureInfo.InvariantCulture) + " bytes)"
            : "";
        return "child process was terminated for exceeding its memory limit" + ceiling
            + " (exit code " + OutOfMemoryExitCode.ToString(CultureInfo.InvariantCulture) + ");"
            + " only that build tree was stopped, the host machine was not affected";
    }

    /// <summary>Names a memory-limit termination from a finished <see cref="ProcessResult"/>, or null when the exit is not one.</summary>
    /// <param name="result">The finished child process.</param>
    /// <param name="memoryMaxBytes">The hard memory ceiling the tree ran under, when known.</param>
    public static string? DescribeMemoryLimitExit(ProcessResult result, long? memoryMaxBytes = null) =>
        DescribeMemoryLimitExit(result.ExitCode, result.Output, memoryMaxBytes);

    /// <summary>
    ///     Adds <c>DOTNET_GCHeapHardLimit</c> from the hard ceiling unless the caller already pinned a GC heap
    ///     hard limit under either variable name. The caller's dictionary is copied, never mutated.
    /// </summary>
    /// <param name="environmentOverrides">Extra environment variables for the child process.</param>
    /// <param name="hardBytes">Hard memory ceiling in bytes, or null when no ceiling applies.</param>
    private static IReadOnlyDictionary<string, string>? WithGcHeapHardLimit(
        IReadOnlyDictionary<string, string>? environmentOverrides,
        long? hardBytes)
    {
        if (hardBytes is not > 0)
            return environmentOverrides;
        if (environmentOverrides is not null)
        {
            foreach (var key in environmentOverrides.Keys)
            {
                if (key.Equals("DOTNET_GCHeapHardLimit", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("COMPlus_GCHeapHardLimit", StringComparison.OrdinalIgnoreCase))
                    return environmentOverrides;
            }
        }

        var copy = environmentOverrides is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(environmentOverrides, StringComparer.Ordinal);
        copy["DOTNET_GCHeapHardLimit"] = hardBytes.Value.ToString(CultureInfo.InvariantCulture);
        return copy;
    }

    /// <summary>Formats one cgroup memory property, for example <c>MemoryMax=8589934592</c>.</summary>
    /// <param name="name">The cgroup property name.</param>
    /// <param name="bytes">The property value in bytes.</param>
    private static string MemoryProperty(string name, long bytes) =>
        name + "=" + bytes.ToString(CultureInfo.InvariantCulture);

    /// <summary>Runs the real <c>systemd-run</c> probe, bounded by <see cref="ProbeTimeout"/>; false when it cannot run or hangs.</summary>
    private static bool ProbeSystemdRunDefault()
    {
        if (!OperatingSystem.IsLinux())
            return false;
        return ProbeSystemdRun(RunProbeCommand);
    }

    /// <summary>Runs one probe command, bounded by <see cref="ProbeTimeout"/>; -1 when it cannot run or hangs.</summary>
    /// <param name="fileName">The probe program.</param>
    /// <param name="arguments">Arguments for the probe program.</param>
    private static int RunProbeCommand(string fileName, string[] arguments)
    {
        using var waiting = new CancellationTokenSource(ProbeTimeout);
        try
        {
            return ProcessRunner.RunAsync(fileName, arguments, Environment.CurrentDirectory, waiting.Token).GetAwaiter().GetResult().ExitCode;
        }
        catch (Exception e) when (e is OperationCanceledException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return -1;
        }
    }

    /// <summary>A Win32 Job Object handle; disposing it closes the job, which kills the tree when <c>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE</c> is set.</summary>
    private sealed class JobObjectHandle : SafeHandle
    {
        /// <summary>Creates an empty handle for the marshaler to fill from <c>CreateJobObject</c>.</summary>
        public JobObjectHandle()
            : base(nint.Zero, true)
        {
        }

        /// <inheritdoc/>
        public override bool IsInvalid => handle == nint.Zero || handle == new nint(-1);

        /// <inheritdoc/>
        protected override bool ReleaseHandle() => Native.CloseHandle(handle);
    }

    /// <summary>Win32 Job Object calls and layouts for <c>JOB_OBJECT_LIMIT_JOB_MEMORY</c> containment.</summary>
    private static class Native
    {
        /// <summary><c>JOBOBJECT_BASIC_LIMIT_INFORMATION</c>: the limit flags select the active limits.</summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct JobObjectBasicLimitInformation
        {
            public nint PerProcessUserTimeLimit;
            public nint PerJobUserTimeLimit;
            public uint LimitFlags;
            public nuint MinimumWorkingSetSize;
            public nuint MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public nuint Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        /// <summary><c>IO_COUNTERS</c>: unused by Fuse, present so the extended layout matches the Win32 struct.</summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct IoCounters
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        /// <summary><c>JOBOBJECT_EXTENDED_LIMIT_INFORMATION</c>: carries the job memory limit applied to the tree.</summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct JobObjectExtendedLimitInformation
        {
            public JobObjectBasicLimitInformation BasicLimitInformation;
            public IoCounters IoCounters;
            public nuint ProcessMemoryLimit;
            public nuint JobMemoryLimit;
            public nuint PeakProcessMemoryUsed;
            public nuint PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern JobObjectHandle CreateJobObject(nint lpJobAttributes, string? lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetInformationJobObject(
            SafeHandle hJob,
            int infoClass,
            ref JobObjectExtendedLimitInformation lpJobObjectInfo,
            uint cbJobObjectInfo);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool AssignProcessToJobObject(SafeHandle hJob, nint hProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CloseHandle(nint hObject);
    }
}
