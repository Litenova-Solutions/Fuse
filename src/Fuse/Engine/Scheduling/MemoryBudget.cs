using Fuse.Paths;
using Fuse.Telemetry;
namespace Fuse.Engine.Scheduling;

/// <summary>
///     The memory one engine may hold. At each request boundary the engine reads its working set and the OS's
///     memory load and sheds in a fixed order, and past the ceiling it answers
///     <see cref="Fuse.Protocol.Analysis.EngineResponse.Busy"/> instead of growing: an explicit refusal, never a narrowed
///     check. Engines on one machine record their working set in their state directory, and the engine that has
///     been idle the longest among them exits first when the machine runs short, whether from Fuse engines or
///     other processes on the machine.
/// </summary>
internal sealed class MemoryBudget
{
    /// <summary>Minimum ceiling one engine holds to, in bytes: 768 MB.</summary>
    private const long MinCeilingBytes = 768L * 1024 * 1024;

    /// <summary>Maximum ceiling one engine holds to, in bytes: 16 GB.</summary>
    private const long MaxCeilingBytes = 16L * 1024 * 1024 * 1024;

    /// <summary>Ceiling one engine holds to when physical RAM cannot be read, in bytes: 2 GB.</summary>
    private const long FallbackCeilingBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>Minimum total memory (64 MB) considered a real machine rather than a synthetic unit-test fixture.</summary>
    private const long RealMachineFloorBytes = 64L * 1024 * 1024;

    private readonly Func<long> _workingSet;
    private readonly Func<long> _memoryLoad;
    private readonly Func<long> _totalAvailable;
    private readonly Func<OsMemorySnapshot> _osSnapshot;
    private readonly Func<OsMemoryPressure> _osPressure;
    private readonly TimeProvider _timeProvider;

    /// <summary>True when the load and the total come from the OS/GC together, so one snapshot reads both.</summary>
    private readonly bool _sharedMemoryInfo;

    /// <summary>
    ///     Creates a budget with <paramref name="ceilingBytes"/>, or the resolved default ceiling when it is not
    ///     positive. The memory readers default to the operating system; tests pass synthetic ones.
    /// </summary>
    /// <param name="ceilingBytes">The ceiling in bytes, or 0 for <see cref="ResolveDefaultCeilingBytes"/>.</param>
    /// <param name="workingSet">Reads the working set in bytes, or the process working set when null.</param>
    /// <param name="memoryLoad">Reads the machine memory load in bytes, or the OS snapshot when null.</param>
    /// <param name="totalAvailable">Reads the machine total in bytes, or the OS snapshot when null.</param>
    /// <param name="timeProvider">The clock for recorded timestamps, or the system clock when null.</param>
    /// <param name="osSnapshot">Reads one OS memory snapshot, taken when neither <paramref name="memoryLoad"/> nor <paramref name="totalAvailable"/> is given.</param>
    /// <param name="memoryPressure">Reads the OS memory pressure, or live kernel pressure on the shared-snapshot path and none pressure for synthetic loads when null.</param>
    public MemoryBudget(long ceilingBytes = 0, Func<long>? workingSet = null, Func<long>? memoryLoad = null, Func<long>? totalAvailable = null, TimeProvider? timeProvider = null, Func<OsMemorySnapshot>? osSnapshot = null, Func<OsMemoryPressure>? memoryPressure = null)
    {
        CeilingBytes = ceilingBytes > 0 ? ceilingBytes : ResolveDefaultCeilingBytes();
        _workingSet = workingSet ?? (() => Environment.WorkingSet);
        _sharedMemoryInfo = memoryLoad is null && totalAvailable is null;
        _osSnapshot = osSnapshot ?? OsMemoryReader.Read;
        _osPressure = memoryPressure ?? (_sharedMemoryInfo ? OsMemoryReader.ReadPressure : static () => OsMemoryPressure.None);
        _memoryLoad = memoryLoad ?? (() => _osSnapshot().LoadBytes);
        _totalAvailable = totalAvailable ?? (() => _osSnapshot().TotalBytes);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    ///     The default ceiling in bytes: the explicitly configured GC heap hard limit when the process environment
    ///     sets one, otherwise 25 percent of physical RAM clamped between 768 MB and 16 GB, falling back to 2 GB
    ///     when physical RAM cannot be read.
    /// </summary>
    /// <param name="getVariable">Reads an environment variable by name, or the process environment when null.</param>
    /// <param name="totalPhysicalBytes">Total physical memory in bytes, or the live reading when null.</param>
    public static long ResolveDefaultCeilingBytes(Func<string, string?>? getVariable = null, long? totalPhysicalBytes = null)
    {
        if (OsMemoryReader.TryReadConfiguredHeapHardLimitBytes(getVariable, totalPhysicalBytes) is { } configured)
            return configured;
        var total = totalPhysicalBytes ?? OsMemoryReader.ReadPhysicalMemoryBytes();
        if (total <= 0)
            return FallbackCeilingBytes;
        return Math.Clamp(total / 4, MinCeilingBytes, MaxCeilingBytes);
    }

    /// <summary>The ceiling in bytes, past which a request is answered Busy.</summary>
    public long CeilingBytes { get; }

    /// <summary>What the engine holds now, against the ceiling and the machine.</summary>
    public Assessment Assess()
    {
        var workingSet = _workingSet();
        long load;
        long total;
        if (_sharedMemoryInfo)
        {
            var snapshot = _osSnapshot();
            load = snapshot.LoadBytes;
            total = snapshot.TotalBytes;
        }
        else
        {
            load = _memoryLoad();
            total = _totalAvailable();
        }

        var pressure = _osPressure();
        var byCeiling = CeilingBytes == 0 ? 0 : (double)workingSet / CeilingBytes;
        var byMachine = total > 0 ? (double)load / total : 0;
        // High machine-wide memory load (including non-Fuse processes) and kernel memory pressure trigger
        // progressive shedding of background work, caches, views and idle cone projects, while IsPastCeiling
        // remains gated on this engine's own ceiling so other programs never force one engine to refuse its
        // callers with Busy.
        var shed = new List<ShedStep>();
        if (byCeiling >= 0.70 || byMachine >= 0.85 || pressure.SomeAvg10 >= 15.0)
            shed.Add(ShedStep.Background);
        if (byCeiling >= 0.80 || byMachine >= 0.88 || pressure.SomeAvg10 >= 25.0)
            shed.Add(ShedStep.KeptAnswersAndCaches);
        if (byCeiling >= 0.85 || byMachine >= 0.88 || pressure.SomeAvg10 >= 25.0)
            shed.Add(ShedStep.SessionViews);
        if (byCeiling >= 0.90 || byMachine >= 0.92)
            shed.Add(ShedStep.HeadCompilations);
        if (byCeiling >= 0.95 || byMachine >= 0.95)
            shed.Add(ShedStep.IdleConeProjects);
        return new Assessment(workingSet, CeilingBytes, load, total, byCeiling >= 1.0, shed);
    }

    /// <summary>
    ///     Records this engine's working set and idle time in <paramref name="stateDirectory"/>, as
    ///     <c>engine-memory.txt</c>, for the machine budget. A record that cannot be written is skipped.
    /// </summary>
    public void Record(string stateDirectory, TimeSpan idle)
    {
        try
        {
            Directory.CreateDirectory(stateDirectory);
            var snapshot = Assess();
            File.WriteAllText(
                Path.Combine(stateDirectory, LocalState.EngineMemoryFile),
                $"{Environment.ProcessId}\t{snapshot.WorkingSetBytes}\t{(long)idle.TotalMilliseconds}\t{_timeProvider.GetUtcNow().UtcTicks}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The record is for other engines; one that cannot write it still answers its own requests.
        }
    }

    /// <summary>
    ///     The records of every engine under <paramref name="repositories"/>, read within the last minute. A record
    ///     that does not read is left out.
    /// </summary>
    public static IReadOnlyList<EngineRecord> ReadMachine(string repositories, TimeProvider? timeProvider = null)
    {
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        var records = new List<EngineRecord>();
        if (!Directory.Exists(repositories))
            return records;
        foreach (var directory in Directory.EnumerateDirectories(repositories))
        {
            var file = Path.Combine(directory, LocalState.EngineMemoryFile);
            try
            {
                if (!File.Exists(file))
                    continue;
                var parts = File.ReadAllText(file).Split('\t');
                if (parts.Length != 4
                    || !int.TryParse(parts[0], out var pid)
                    || !long.TryParse(parts[1], out var workingSet)
                    || !long.TryParse(parts[2], out var idleMs)
                    || !long.TryParse(parts[3], out var ticks))
                    continue;
                if (now.UtcTicks - ticks > TimeSpan.FromMinutes(1).Ticks)
                    continue;
                if (pid <= 0 || workingSet < 0 || idleMs < 0)
                    continue;
                records.Add(new EngineRecord(pid, workingSet, TimeSpan.FromMilliseconds(idleMs)));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // An engine writing its record holds it only briefly; the next read sees it.
            }
        }

        return records;
    }

    /// <summary>
    ///     True when the machine holds more than 90 percent of available memory (from Fuse engines or OS memory load)
    ///     and this engine has been idle at least as long as every other, so it exits first and a busier engine stays.
    /// </summary>
    public static bool ShouldExitIdlest(IReadOnlyList<EngineRecord> engines, int pid, long totalAvailable)
    {
        if (totalAvailable <= 0 || engines.Count == 0)
            return false;
        if (!IsMachineShort(engines, totalAvailable))
            return false;
        // The idlest engine yields; a busier engine stays.
        return IsIdlest(engines, pid);
    }

    /// <summary>
    ///     True when the machine holds more than 90 percent of <paramref name="totalAvailable"/> (comparing both Fuse
    ///     engines and <paramref name="memoryLoadBytes"/>) and this engine has been idle at least as long as every other.
    /// </summary>
    public static bool ShouldExitIdlest(IReadOnlyList<EngineRecord> engines, int pid, long totalAvailable, long memoryLoadBytes)
    {
        if (totalAvailable <= 0 || engines.Count == 0)
            return false;
        if (!IsMachineShort(engines, totalAvailable, memoryLoadBytes))
            return false;
        return IsIdlest(engines, pid);
    }

    /// <summary>
    ///     True when the machine holds more than 90 percent of available memory, incorporating actual OS memory load
    ///     when <paramref name="totalAvailable"/> reflects real machine memory.
    /// </summary>
    public static bool IsMachineShort(IReadOnlyList<EngineRecord> engines, long totalAvailable)
    {
        if (totalAvailable <= 0)
            return false;
        if (totalAvailable >= RealMachineFloorBytes)
        {
            var snapshot = OsMemoryReader.Read();
            var effectiveTotal = snapshot.TotalBytes > 0 ? Math.Max(totalAvailable, snapshot.TotalBytes) : totalAvailable;
            return IsMachineShort(engines, effectiveTotal, snapshot.LoadBytes);
        }

        return IsMachineShort(engines, totalAvailable, memoryLoadBytes: 0);
    }

    /// <summary>True when either the Fuse engines or the OS <paramref name="memoryLoadBytes"/> exceeds 90 percent of <paramref name="totalAvailable"/>.</summary>
    public static bool IsMachineShort(IReadOnlyList<EngineRecord> engines, long totalAvailable, long memoryLoadBytes) =>
        totalAvailable > 0 && EffectiveMachineLoad(engines, memoryLoadBytes) > totalAvailable * 0.9;

    /// <summary>
    ///     True when the machine holds more than 70 percent of available memory, incorporating actual OS memory load
    ///     when <paramref name="totalAvailable"/> reflects real machine memory.
    /// </summary>
    public static bool MachineNeedsMemory(IReadOnlyList<EngineRecord> engines, long totalAvailable)
    {
        if (totalAvailable <= 0)
            return false;
        if (totalAvailable >= RealMachineFloorBytes)
        {
            var snapshot = OsMemoryReader.Read();
            var effectiveTotal = snapshot.TotalBytes > 0 ? Math.Max(totalAvailable, snapshot.TotalBytes) : totalAvailable;
            return MachineNeedsMemory(engines, effectiveTotal, snapshot.LoadBytes);
        }

        return MachineNeedsMemory(engines, totalAvailable, memoryLoadBytes: 0);
    }

    /// <summary>True when either the Fuse engines or the OS <paramref name="memoryLoadBytes"/> exceeds 70 percent of <paramref name="totalAvailable"/>.</summary>
    public static bool MachineNeedsMemory(IReadOnlyList<EngineRecord> engines, long totalAvailable, long memoryLoadBytes) =>
        totalAvailable > 0 && EffectiveMachineLoad(engines, memoryLoadBytes) > totalAvailable * 0.7;

    private static long EffectiveMachineLoad(IReadOnlyList<EngineRecord> engines, long memoryLoadBytes) =>
        Math.Max(engines.Sum(e => e.WorkingSetBytes), Math.Max(0, memoryLoadBytes));

    /// <summary>
    ///     True when <paramref name="pid"/> yields first: it has been idle at least as long as every other engine,
    ///     and among engines idle as long it holds the most, with the highest process id last, so only one engine
    ///     yields at a time and a busier engine stays.
    /// </summary>
    public static bool IsIdlest(IReadOnlyList<EngineRecord> engines, int pid)
    {
        var self = engines.FirstOrDefault(e => e.Pid == pid);
        if (self is null)
            return false;
        foreach (var other in engines)
        {
            if (other.Pid == pid)
                continue;
            if (other.Idle > self.Idle)
                return false;
            if (other.Idle == self.Idle && (other.WorkingSetBytes > self.WorkingSetBytes || (other.WorkingSetBytes == self.WorkingSetBytes && other.Pid > pid)))
                return false;
        }

        return true;
    }

    /// <summary>One step the engine sheds, in the order it sheds them.</summary>
    internal enum ShedStep
    {
        /// <summary>Background checking and warming stop first.</summary>
        Background,

        /// <summary>Kept answers and caches go next.</summary>
        KeptAnswersAndCaches,

        /// <summary>Session views go after them.</summary>
        SessionViews,

        /// <summary>HEAD compilations go after session views.</summary>
        HeadCompilations,

        /// <summary>Idle cone projects go last, before the ceiling refuses a request.</summary>
        IdleConeProjects,
    }

    /// <summary>What the engine holds at one request boundary, and what it sheds at that pressure.</summary>
    /// <param name="WorkingSetBytes">The process working set in bytes.</param>
    /// <param name="CeilingBytes">The per-engine ceiling in bytes.</param>
    /// <param name="MemoryLoadBytes">The GC memory load in bytes.</param>
    /// <param name="TotalAvailableBytes">The memory available to the GC in bytes, or 0 when it reports none.</param>
    /// <param name="IsPastCeiling">True when the engine is at or past its ceiling and answers Busy.</param>
    /// <param name="Shed">The shed steps for this pressure, in the order they are taken.</param>
    internal sealed record Assessment(long WorkingSetBytes, long CeilingBytes, long MemoryLoadBytes, long TotalAvailableBytes, bool IsPastCeiling, IReadOnlyList<ShedStep> Shed);

    /// <summary>One engine's record on the machine: its process, its working set and how long it has been idle.</summary>
    /// <param name="Pid">The engine process's id.</param>
    /// <param name="WorkingSetBytes">Its working set in bytes.</param>
    /// <param name="Idle">How long it has served no request.</param>
    internal sealed record EngineRecord(int Pid, long WorkingSetBytes, TimeSpan Idle);
}
