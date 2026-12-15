using Fuse.Dotnet.Processes;
using Fuse.Operations.Build;
using Fuse.Paths;
using Fuse.Telemetry;
namespace Fuse.Operations.Test;

/// <summary>
///     Bounds how many test host processes run on the whole machine at once. One slot file per admitted host sits
///     under <c>test-slots</c> in Fuse's local application data, so every repository, worktree and CLI invocation
///     shares one pool. A slot is held with <c>FileShare.None</c>, so the operating system, not a flag in this
///     process, is what makes it exclusive and a killed client releases its slot at once. The cap is
///     <see cref="MachineCap(int)"/>, and it shrinks while OS memory is tight (see <see cref="EffectiveCap"/>), so
///     parallel <c>fuse test</c> and <c>fuse gate --test</c> invocations cannot multiply into hundreds of test
///     hosts the way an unguarded per-process degree of parallelism did. Every slot also carries the soft and
///     hard memory bytes its host runs contained under (<see cref="TestSlot.SoftBytes"/> and
///     <see cref="TestSlot.HardBytes"/>), computed from the same <see cref="BuildProcessBudget"/> a build runs
///     under, so a test host is never admitted unbounded.
/// </summary>
internal static class TestAdmissionGate
{
    /// <summary>The line a waiting client prints, once, the first time no test slot is free.</summary>
    internal const string WaitingLine = "fuse: waiting for a test slot or free memory";

    /// <summary>The line a run answers when it got no test slot because free memory stayed critically low.</summary>
    internal const string MemoryRefusalLine = "fuse: not running the tests: free memory stayed critically low; free memory or close other programs, then run again";

    /// <summary>How long free memory may stay critically low while waiting for a slot before the run is refused.</summary>
    internal static readonly TimeSpan MemoryWaitTimeout = TimeSpan.FromMinutes(2);

    private const int MinPollMs = 250;
    private const int MaxPollMs = 1000;

    /// <summary>
    ///     The folder holding one slot file per admitted test host, directly under Fuse's local application data.
    ///     It is machine-wide rather than per repository: the cap bounds the machine, and a per-repository folder
    ///     would multiply it by the number of repositories with tests running.
    /// </summary>
    public static string SlotsDirectory => Path.Combine(LocalState.BaseDirectory, "test-slots");

    /// <summary>
    ///     The machine-wide cap on concurrent test hosts: half the processor count, at least 2 and at most 16, so a
    ///     small machine still runs two hosts and a large one never admits more than sixteen.
    /// </summary>
    /// <param name="processorCount">The processor count of the machine.</param>
    internal static int MachineCap(int processorCount) => Math.Clamp(processorCount / 2, 2, 16);

    /// <summary>
    ///     The cap to admit against right now: <see cref="MachineCap(int)"/> while memory is roomy, one host while
    ///     memory is tight, pressure is elevated, or free memory is at the reserve, and half the cap while free
    ///     memory is within twice the reserve. Unknown memory counts as roomy, as <c>BuildOperation.MemoryTight()</c>
    ///     counts it.
    /// </summary>
    /// <param name="snapshot">The current OS memory usage.</param>
    /// <param name="pressure">The current kernel memory pressure.</param>
    /// <param name="processorCount">The processor count of the machine.</param>
    /// <param name="memoryTight">True when <c>BuildOperation.MemoryTight()</c> says OS memory is tight.</param>
    internal static int EffectiveCap(OsMemorySnapshot snapshot, OsMemoryPressure pressure, int processorCount, bool memoryTight)
    {
        var cap = MachineCap(processorCount);
        if (memoryTight || pressure.IsElevated)
            return 1;
        if (snapshot.TotalBytes <= 0)
            return cap;
        var reserve = OsMemoryReader.ComputeReserveBytes(snapshot.TotalBytes);
        if (snapshot.AvailableBytes <= reserve)
            return 1;
        if (snapshot.AvailableBytes <= reserve * 2)
            return Math.Max(1, cap / 2);
        return cap;
    }

    /// <summary>True when free memory is below half the reserve: no host starts while it stays there.</summary>
    /// <param name="snapshot">The current OS memory usage.</param>
    internal static bool IsCriticallyLow(OsMemorySnapshot snapshot) =>
        snapshot.TotalBytes > 0 && snapshot.AvailableBytes < OsMemoryReader.ComputeReserveBytes(snapshot.TotalBytes) / 2;

    /// <summary>
    ///     Takes a test slot from the machine-wide pool, waiting while every admitted slot is held or memory is
    ///     tight, and prints <see cref="WaitingLine"/> to standard error once, the first time it waits. Null when
    ///     free memory stayed critically low for <see cref="MemoryWaitTimeout"/>: the caller refuses the run with
    ///     <see cref="MemoryRefusalLine"/> instead of starting a host. A slot that holds nothing, with its
    ///     <see cref="TestSlot.Reason"/> set, when the slot folder cannot be used: the run goes on without a slot
    ///     rather than not at all, and the reason prints to standard error.
    /// </summary>
    /// <param name="cancellationToken">Cancels the wait.</param>
    public static async Task<TestSlot?> AcquireAsync(CancellationToken cancellationToken)
    {
        var slot = await AcquireAsync(
            SlotsDirectory,
            Environment.ProcessorCount,
            OsMemoryReader.Read,
            OsMemoryReader.ReadPressure,
            BuildOperation.MemoryTight,
            () => Console.Error.WriteLine(WaitingLine),
            null,
            null,
            cancellationToken).ConfigureAwait(false);
        if (slot is { IsHeld: false, Reason: { } reason })
            Console.Error.WriteLine($"fuse: running tests without a test slot: {reason}");
        return slot;
    }

    /// <summary>
    ///     Takes a test slot from <paramref name="slotsDirectory"/>, admitting at most
    ///     <see cref="EffectiveCap"/> hosts at once. Waits with a jittered backoff until a slot frees,
    ///     <paramref name="cancellationToken"/> cancels, free memory stays critically low for
    ///     <paramref name="waitTimeout"/> or <see cref="MemoryWaitTimeout"/>, or <paramref name="waitTimeout"/>
    ///     bounds the whole wait. <paramref name="onWait"/> runs once, the first time the wait begins.
    /// </summary>
    /// <param name="slotsDirectory">The folder holding the slot files.</param>
    /// <param name="processorCount">The processor count the machine-wide cap is computed from.</param>
    /// <param name="readSnapshot">Reads the current OS memory usage.</param>
    /// <param name="readPressure">Reads the current kernel memory pressure.</param>
    /// <param name="memoryTight">True when OS memory is tight.</param>
    /// <param name="onWait">Called once, the first time the wait begins, so a client can tell the user it is waiting.</param>
    /// <param name="waitTimeout">Bounds the whole wait, or null to wait until a slot frees or memory recovers.</param>
    /// <param name="pollDelay">How long each wait between attempts sleeps, or null for a jittered 250 to 1000 milliseconds.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    internal static async Task<TestSlot?> AcquireAsync(
        string slotsDirectory,
        int processorCount,
        Func<OsMemorySnapshot> readSnapshot,
        Func<OsMemoryPressure> readPressure,
        Func<bool> memoryTight,
        Action? onWait = null,
        TimeSpan? waitTimeout = null,
        TimeSpan? pollDelay = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(slotsDirectory);
        ArgumentNullException.ThrowIfNull(readSnapshot);
        ArgumentNullException.ThrowIfNull(readPressure);
        ArgumentNullException.ThrowIfNull(memoryTight);
        try
        {
            Directory.CreateDirectory(slotsDirectory);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            var (fallbackSoft, fallbackHard) = ContainmentBytes(readSnapshot(), readPressure(), processorCount, activeSlots: 0);
            return TestSlot.Unheld($"the test slot directory {slotsDirectory} could not be opened: {e.Message}", fallbackSoft, fallbackHard);
        }

        var started = Environment.TickCount64;
        var criticalLimit = waitTimeout ?? MemoryWaitTimeout;
        long criticalSince = 0;
        var criticallyLow = false;
        long lowSince = 0;
        var belowReserve = false;
        var waited = false;
        var round = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = readSnapshot();
            var pressure = readPressure();
            var cap = EffectiveCap(snapshot, pressure, processorCount, memoryTight());
            var now = Environment.TickCount64;
            // One refusal deadline for both low bands, the same 120 seconds the build gate waits out: free
            // memory that stays under the reserve refuses the run, whether critically low or in the middle
            // band, instead of waiting without bound for a slot in a band where hosts barely start.
            if (snapshot.TotalBytes > 0 && snapshot.AvailableBytes < OsMemoryReader.ComputeReserveBytes(snapshot.TotalBytes))
            {
                if (!belowReserve)
                {
                    belowReserve = true;
                    lowSince = now;
                }
                else if (now - lowSince >= (long)criticalLimit.TotalMilliseconds)
                {
                    return null;
                }
            }
            else
            {
                belowReserve = false;
            }
            if (IsCriticallyLow(snapshot))
            {
                if (!criticallyLow)
                {
                    criticallyLow = true;
                    criticalSince = now;
                }
                else if (now - criticalSince >= (long)criticalLimit.TotalMilliseconds)
                {
                    return null;
                }

                // No host starts while free memory is critically low; the wait below polls until it recovers.
                if (waitTimeout is { } limit && now - started >= (long)limit.TotalMilliseconds)
                    return null;
                if (!waited)
                {
                    waited = true;
                    onWait?.Invoke();
                }

                await Task.Delay(NextPoll(pollDelay), cancellationToken).ConfigureAwait(false);
                continue;
            }

            criticallyLow = false;
            if (waitTimeout is { } wholeWait && now - started >= (long)wholeWait.TotalMilliseconds)
                return null;
            // The first round probes from slot zero; later rounds start at a randomized slot so waiters do not
            // all contend for the same slot file first. Every round still probes every slot.
            var startSlot = round == 0 ? 0 : Random.Shared.Next(cap);
            for (var probe = 0; probe < cap; probe++)
            {
                var i = (startSlot + probe) % cap;
                var path = Path.Combine(slotsDirectory, $"slot-{i}.lock");
                try
                {
                    // FileShare.None: the operating system, not a flag in this process, is what makes the slot
                    // exclusive, so a client that is killed holding it releases it at once.
                    var (softBytes, hardBytes) = ContainmentBytes(snapshot, pressure, processorCount, activeSlots: i);
                    return TestSlot.Held(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None), i, softBytes, hardBytes);
                }
                catch (IOException) when (File.Exists(path))
                {
                    // Held by another client: try the next slot.
                }
                catch (IOException e)
                {
                    var (softBytes, hardBytes) = ContainmentBytes(snapshot, pressure, processorCount, activeSlots: i);
                    return TestSlot.Unheld($"the test slot file {path} could not be opened: {e.Message}", softBytes, hardBytes);
                }
                catch (UnauthorizedAccessException)
                {
                    var (softBytes, hardBytes) = ContainmentBytes(snapshot, pressure, processorCount, activeSlots: i);
                    return TestSlot.Unheld($"the test slot directory {slotsDirectory} is not writable", softBytes, hardBytes);
                }
                catch (ArgumentException e)
                {
                    var (softBytes, hardBytes) = ContainmentBytes(snapshot, pressure, processorCount, activeSlots: i);
                    return TestSlot.Unheld($"the test slot file {path} could not be opened: {e.Message}", softBytes, hardBytes);
                }
            }

            round++;
            if (!waited)
            {
                waited = true;
                onWait?.Invoke();
            }

            await Task.Delay(NextPoll(pollDelay), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     The soft and hard memory bytes one admitted test host runs contained under, from the build budget of
    ///     the same snapshot and pressure: the budget hard ceiling, and eighty-five percent of it as the soft
    ///     throttle, clamped so the soft bound never exceeds the hard one.
    /// </summary>
    /// <param name="snapshot">The current OS memory usage.</param>
    /// <param name="pressure">The current kernel memory pressure.</param>
    /// <param name="processorCount">The processor count the budget is computed from.</param>
    /// <param name="activeSlots">Slots already held when the budget is computed.</param>
    internal static (long SoftBytes, long HardBytes) ContainmentBytes(OsMemorySnapshot snapshot, OsMemoryPressure pressure, int processorCount, int activeSlots)
    {
        var budget = BuildProcessBudget.Compute(snapshot, pressure, processorCount, activeSlots);
        var hardBytes = budget.HardContainmentBytes;
        return ((long)(hardBytes * 0.85), hardBytes);
    }

    private static TimeSpan NextPoll(TimeSpan? pollDelay) =>
        pollDelay ?? TimeSpan.FromMilliseconds(Random.Shared.Next(MinPollMs, MaxPollMs + 1));

    /// <summary>
    ///     One admitted test host's place in the pool, held until disposed. Disposing releases the slot file, so
    ///     the next waiter takes it. A slot that holds nothing (<see cref="IsHeld"/> false) names why in
    ///     <see cref="Reason"/> and releases nothing.
    /// </summary>
    internal sealed class TestSlot : IDisposable
    {
        private FileStream? _handle;

        private TestSlot(int index, FileStream? handle, string? reason, long softBytes, long hardBytes)
        {
            Index = index;
            _handle = handle;
            Reason = reason;
            SoftBytes = softBytes;
            HardBytes = hardBytes;
        }

        /// <summary>The slot's number in the pool, or -1 when no slot is held.</summary>
        public int Index { get; }

        /// <summary>Whether this slot holds its slot file, or runs without one because the pool could not be opened.</summary>
        public bool IsHeld => _handle is not null;

        /// <summary>The reason no slot is held, for the caller to print; null when it is.</summary>
        public string? Reason { get; }

        /// <summary>The soft memory throttle, in bytes, the admitted test host runs under.</summary>
        public long SoftBytes { get; }

        /// <summary>The hard memory ceiling, in bytes, the admitted test host runs under.</summary>
        public long HardBytes { get; }

        /// <summary>The launch options containing one test host under this slot's soft and hard bytes.</summary>
        public ProcessLaunchOptions LaunchOptions() => BuildContainment.CreateLaunchOptions(SoftBytes, HardBytes, null);

        /// <summary>A slot holding <paramref name="openHandle"/> as slot <paramref name="index"/> of the pool, carrying its soft and hard containment bytes.</summary>
        internal static TestSlot Held(FileStream openHandle, int index, long softBytes, long hardBytes) => new(index, openHandle, null, softBytes, hardBytes);

        /// <summary>A slot holding nothing, because the pool could not be opened: <paramref name="reason"/> says why. It still carries containment bytes, so an unheld run stays contained.</summary>
        internal static TestSlot Unheld(string reason, long softBytes = 0, long hardBytes = 0) => new(-1, null, reason, softBytes, hardBytes);

        /// <summary>Releases the slot file, so the next waiter can take the slot.</summary>
        public void Dispose()
        {
            _handle?.Dispose();
            _handle = null;
        }
    }
}
