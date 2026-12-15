using System.Globalization;
using Fuse.Dotnet.Processes;
using Fuse.Paths;
using Fuse.Telemetry;
namespace Fuse.Operations.Build.Admission;

/// <summary>
///     A machine-wide admission slot for one <c>dotnet build</c>, held through an OS file lock under
///     <see cref="SlotsDirectory"/> so a killed client releases its slot at once. Admission recomputes the
///     <see cref="BuildProcessBudget"/> from live OS memory on every attempt, waits with bounded jittered backoff
///     while no slot is free or free memory is under the reserve, and refuses with an unanswered result rather than
///     starting a build while memory stays critically low.
/// </summary>
internal sealed class BuildAdmissionGate : IDisposable
{
    /// <summary>The line printed to standard error once, the first time admission has to wait.</summary>
    internal const string WaitingLine = "fuse: waiting for build slot or free memory";

    /// <summary>How long memory may stay critically low before admission refuses instead of waiting.</summary>
    internal static readonly TimeSpan MemoryRefusalWait = TimeSpan.FromSeconds(120);

    /// <summary>At most this many slot files one admission attempt probes for slots in use.</summary>
    private const int MaxSlotsProbed = 8;

    private static readonly TimeSpan MinBackoff = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromMilliseconds(1000);

    private FileStream? _handle;

    private BuildAdmissionGate(BuildProcessBudget budget, FileStream? handle, int slotIndex, string? refusal, string? reason)
    {
        Budget = budget;
        _handle = handle;
        SlotIndex = slotIndex;
        Refusal = refusal;
        Reason = reason;
    }

    /// <summary>Optional test override for <see cref="SlotsDirectory"/> so parallel tests never lock real machine build slots.</summary>
    internal static string? SlotsDirectoryOverride { get; set; }

    /// <summary>The folder holding every machine-wide build slot lock file.</summary>
    public static string SlotsDirectory => SlotsDirectoryOverride ?? Path.Combine(LocalState.BaseDirectory, "build-slots");

    /// <summary>The budget the build runs under, computed when the slot was taken.</summary>
    public BuildProcessBudget Budget { get; }

    /// <summary>The index of the held slot file, or -1 when this gate holds none.</summary>
    public int SlotIndex { get; }

    /// <summary>Why no build may start, when admission refused one; null when a build may start.</summary>
    public string? Refusal { get; }

    /// <summary>Why this gate holds no slot file, for the log; null when it holds one or refused.</summary>
    public string? Reason { get; }

    /// <summary>Whether this process holds a slot file.</summary>
    public bool IsHeld => _handle is not null;

    /// <summary>Whether admission refused the build outright.</summary>
    public bool IsRefused => Refusal is not null;

    /// <summary>The unanswered result for a refused build, or null when a build may start.</summary>
    public OperationResult? RefusalResult => Refusal is null ? null : new OperationResult(Outcome.Unanswered, Refusal);

    /// <summary>
    ///     Acquires a machine-wide build slot from live OS memory, waiting with jittered backoff while no slot is
    ///     free or free memory is under the reserve. A gate that could not refuse or take a slot because the slots
    ///     folder cannot be used holds no slot file and says so in <see cref="Reason"/>, so the build still runs.
    /// </summary>
    /// <param name="cancellationToken">Cancels the wait for a slot or for free memory.</param>
    public static Task<BuildAdmissionGate> AcquireAsync(CancellationToken cancellationToken) =>
        AcquireAsync(
            SlotsDirectory,
            OsMemoryReader.Read,
            OsMemoryReader.ReadPressure,
            Environment.ProcessorCount,
            MemoryRefusalWait,
            line => Console.Error.WriteLine(line),
            delayAsync: null,
            cancellationToken);

    /// <summary>
    ///     Acquires a machine-wide build slot from the memory <paramref name="readMemory"/> and
    ///     <paramref name="readPressure"/> report, on a machine with <paramref name="processorCount"/> logical
    ///     processors. While free memory stays under the reserve for longer than
    ///     <paramref name="memoryRefusalWait"/>, the returned gate refuses the build instead. One wait notice goes
    ///     to <paramref name="onWait"/>; waits sleep through <paramref name="delayAsync"/>, or real time when null.
    /// </summary>
    /// <param name="slotsDirectory">The folder holding the slot lock files.</param>
    /// <param name="readMemory">Reads the current OS memory snapshot.</param>
    /// <param name="readPressure">Reads the current kernel memory pressure.</param>
    /// <param name="processorCount">Logical processors on the machine.</param>
    /// <param name="memoryRefusalWait">How long critically low memory is waited out before refusing.</param>
    /// <param name="onWait">Called once, with <see cref="WaitingLine"/>, the first time admission has to wait.</param>
    /// <param name="delayAsync">Sleeps between attempts, or null for real time.</param>
    /// <param name="cancellationToken">Cancels the wait for a slot or for free memory.</param>
    internal static async Task<BuildAdmissionGate> AcquireAsync(
        string slotsDirectory,
        Func<OsMemorySnapshot> readMemory,
        Func<OsMemoryPressure> readPressure,
        int processorCount,
        TimeSpan memoryRefusalWait,
        Action<string>? onWait,
        Func<TimeSpan, CancellationToken, Task>? delayAsync,
        CancellationToken cancellationToken)
    {
        var delay = delayAsync ?? ((wait, token) => Task.Delay(wait, token));
        try
        {
            Directory.CreateDirectory(slotsDirectory);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            var unavailable = BuildProcessBudget.Compute(readMemory(), readPressure(), processorCount, activeSlots: 0);
            return new BuildAdmissionGate(unavailable, null, -1, null, $"the build slots folder {slotsDirectory} could not be created: {e.Message}");
        }

        var waited = false;
        long? belowReserveSince = null;
        var round = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var mem = readMemory();
            var pressure = readPressure();
            var budget = BuildProcessBudget.Compute(mem, pressure, processorCount, CountActiveSlots(slotsDirectory));
            var now = Environment.TickCount64;

            // One refusal deadline for both low bands, the same 120 seconds the test gate waits out: free memory
            // that stays under the reserve, whether critically low (under half of it) or in the middle band
            // between half of it and all of it, refuses the build rather than waiting without bound.
            if (mem.AvailableBytes < budget.ReserveBytes)
            {
                belowReserveSince ??= now;
                if (now - belowReserveSince.Value >= memoryRefusalWait.TotalMilliseconds)
                {
                    var refusal = $"fuse: not enough free memory to start a build: {mem.AvailableBytes} bytes available and {budget.ReserveBytes} bytes must stay free; wait for other builds to finish and try again";
                    return new BuildAdmissionGate(budget, null, -1, refusal, null);
                }
            }
            else
            {
                belowReserveSince = null;
            }

            // No build starts while free memory is under the reserve or all tasks stall on memory; the budget
            // already holds concurrency at one build under elevated some-pressure.
            if (mem.AvailableBytes >= budget.ReserveBytes && pressure.FullAvg10 < 5.0)
            {
                // The first round probes from slot zero; later rounds start at a randomized slot so waiters do
                // not all contend for the same slot file first. Every round still probes every slot.
                var startSlot = round == 0 ? 0 : Random.Shared.Next(budget.MaxConcurrentBuilds);
                for (var probe = 0; probe < budget.MaxConcurrentBuilds; probe++)
                {
                    var slot = (startSlot + probe) % budget.MaxConcurrentBuilds;
                    var lockPath = SlotPath(slotsDirectory, slot);
                    try
                    {
                        // FileShare.None: the operating system releases the slot the moment its holder exits, killed or not.
                        var handle = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                        return new BuildAdmissionGate(budget, handle, slot, null, null);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        // Held by another build, or refused by the file system: probe the next slot.
                    }
                }
            }

            round++;
            if (!waited)
            {
                waited = true;
                onWait?.Invoke(WaitingLine);
            }

            await delay(Backoff(), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>How many of the first <see cref="MaxSlotsProbed"/> slot files another process currently holds.</summary>
    /// <param name="slotsDirectory">The folder holding the slot lock files.</param>
    internal static int CountActiveSlots(string slotsDirectory)
    {
        var active = 0;
        for (var slot = 0; slot < MaxSlotsProbed; slot++)
        {
            var lockPath = SlotPath(slotsDirectory, slot);
            if (!File.Exists(lockPath))
                continue;
            try
            {
                using var probe = new FileStream(lockPath, FileMode.Open, FileAccess.Read, FileShare.None);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                active++;
            }
        }

        return active;
    }

    /// <summary>
    ///     <paramref name="arguments"/> with this build's share of the processors and no node reuse: one
    ///     the budget's node count as <c>-m:</c> and one <c>-nr:false</c>, each only when the arguments name
    ///     none of their own, so a caller's own limits always stand.
    /// </summary>
    /// <param name="arguments">The arguments for <c>dotnet build</c>, unchanged.</param>
    /// <param name="budget">The admitted build's budget.</param>
    internal static IReadOnlyList<string> ApplyNodeArguments(IReadOnlyList<string> arguments, BuildProcessBudget budget)
    {
        var (hasMaxCpuCount, hasNodeReuse) = NodeArgumentsNamed(arguments);
        var applied = new List<string>(arguments);
        if (!hasMaxCpuCount)
            applied.Add($"-m:{budget.NodesPerBuild}");
        if (!hasNodeReuse)
            applied.Add("-nr:false");
        return applied;
    }

    /// <summary>
    ///     The child process environment of an admitted isolated build: no shared MSBuild server, no node reuse, and
    ///     the budget's heap hard limit, so no build tree outlives its slot holding memory.
    /// </summary>
    /// <param name="budget">The admitted build's budget.</param>
    internal static IReadOnlyDictionary<string, string> EnvironmentOverrides(BuildProcessBudget budget) => new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1",
        ["MSBUILDDISABLENODEREUSE"] = "1",
        ["DOTNET_GCHeapHardLimit"] = budget.ChildHeapHardLimitBytes.ToString(CultureInfo.InvariantCulture),
    };

    /// <summary>The launch options carrying <see cref="EnvironmentOverrides"/> and OS memory containment for an admitted isolated build.</summary>
    /// <param name="budget">The admitted build's budget.</param>
    internal static ProcessLaunchOptions LaunchOptions(BuildProcessBudget budget)
    {
        var hardBytes = budget.HardContainmentBytes;
        var softBytes = (long)(hardBytes * 0.85);
        return BuildContainment.CreateLaunchOptions(softBytes, hardBytes, EnvironmentOverrides(budget));
    }

    /// <summary>
    ///     The launch options of an ordinary (non-isolated) admitted build: the same OS memory containment and
    ///     child heap limit as <see cref="LaunchOptions"/>, but built through <see cref="BuildContainment"/> with
    ///     no environment overrides of its own, so the build keeps the build servers it would otherwise use and
    ///     only its memory bounds change. <see cref="BuildContainment"/> adds the heap hard limit itself.
    /// </summary>
    /// <param name="budget">The admitted build's budget.</param>
    internal static ProcessLaunchOptions ContainedLaunchOptions(BuildProcessBudget budget)
    {
        var hardBytes = budget.HardContainmentBytes;
        var softBytes = (long)(hardBytes * 0.85);
        return BuildContainment.CreateLaunchOptions(softBytes, hardBytes, null);
    }

    /// <summary>True portions of <paramref name="arguments"/>: whether they name a processor count, and whether they name node reuse.</summary>
    /// <param name="arguments">The arguments for <c>dotnet build</c>.</param>
    private static (bool HasMaxCpuCount, bool HasNodeReuse) NodeArgumentsNamed(IReadOnlyList<string> arguments)
    {
        var hasMaxCpuCount = false;
        var hasNodeReuse = false;
        foreach (var argument in arguments)
        {
            if (IsSwitch(argument, "m") || IsSwitch(argument, "maxcpucount"))
                hasMaxCpuCount = true;
            else if (IsSwitch(argument, "nr") || IsSwitch(argument, "nodeReuse"))
                hasNodeReuse = true;
        }

        return (hasMaxCpuCount, hasNodeReuse);
    }

    /// <summary>True when <paramref name="argument"/> is the switch <paramref name="name"/> alone or with a <c>:</c> or <c>=</c> value, in any short or long spelling.</summary>
    /// <param name="argument">One argument for <c>dotnet build</c>.</param>
    /// <param name="name">The switch name without dashes.</param>
    private static bool IsSwitch(string argument, string name)
    {
        var trimmed = argument.TrimStart('-');
        if (trimmed.Equals(name, StringComparison.OrdinalIgnoreCase))
            return true;
        return trimmed.Length > name.Length
            && trimmed.StartsWith(name, StringComparison.OrdinalIgnoreCase)
            && (trimmed[name.Length] == ':' || trimmed[name.Length] == '=');
    }

    /// <summary>The lock file path of build slot <paramref name="slot"/> in <paramref name="slotsDirectory"/>.</summary>
    /// <param name="slotsDirectory">The folder holding the slot lock files.</param>
    /// <param name="slot">The slot index.</param>
    private static string SlotPath(string slotsDirectory, int slot) => Path.Combine(slotsDirectory, $"slot-{slot}.lock");

    /// <summary>One jittered wait between admission attempts, between 250 ms and 1000 ms.</summary>
    private static TimeSpan Backoff() =>
        MinBackoff + TimeSpan.FromMilliseconds(Random.Shared.Next((int)(MaxBackoff - MinBackoff).TotalMilliseconds + 1));

    /// <summary>Releases the held slot, if any.</summary>
    public void Dispose()
    {
        _handle?.Dispose();
        _handle = null;
    }
}
