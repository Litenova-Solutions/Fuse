using Fuse.Dotnet.Processes;
using Fuse.Paths;
using Fuse.Telemetry;
namespace Fuse.Engine.Build;

/// <summary>
///     Takes the locks one coalesced build runs under: one machine-wide build admission slot from the same
///     pool the client build gate admits from, then the per-repository build lock, so the coalesced build
///     never runs beside a client build over the same outputs.
/// </summary>
internal sealed class BuildSlotManager
{
    private static readonly TimeSpan LockRetryDelay = TimeSpan.FromMilliseconds(100);

    /// <summary>How long free memory may stay under the reserve before a coalesced build refuses, the same 120 seconds both client gates wait out.</summary>
    private static readonly TimeSpan BuildSlotMemoryWait = TimeSpan.FromSeconds(120);

    /// <summary>At most this many slot files one admission attempt probes for slots in use.</summary>
    private const int MaxSlotsProbed = 8;

    private static readonly TimeSpan MinSlotBackoff = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan MaxSlotBackoff = TimeSpan.FromMilliseconds(1000);

    private readonly Action<string>? _log;

    /// <summary>Creates the manager over the coordinator log sink.</summary>
    /// <param name="log">Says why a build runs without its lock or slot, or null.</param>
    public BuildSlotManager(Action<string>? log)
    {
        _log = log;
    }

    /// <summary>
    ///     Takes the repository build lock file exclusively until the build ends, waiting while another build holds
    ///     it, so the coalesced build never runs beside a client build over the same outputs. A state directory that
    ///     cannot be used answers null and the build runs without the lock, saying so.
    /// </summary>
    /// <param name="cancellationToken">Cancels the wait.</param>
    internal async Task<FileStream?> AcquireBuildLockAsync(RepoRoot root, CancellationToken cancellationToken)
    {
        var lockPath = Path.Combine(root.StateDirectory, "build.lock");
        try
        {
            Directory.CreateDirectory(root.StateDirectory);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log?.Invoke($"fuse: running the coalesced build without the per-repository build lock: the state directory {root.StateDirectory} could not be created: {e.Message}");
            return null;
        }

        if (Directory.Exists(lockPath))
        {
            _log?.Invoke($"fuse: running the coalesced build without the per-repository build lock: the lock file {lockPath} is a directory");
            return null;
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // FileShare.None: the operating system releases the lock when its holder exits, killed or not.
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (File.Exists(lockPath))
            {
                await Task.Delay(LockRetryDelay, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _log?.Invoke($"fuse: running the coalesced build without the per-repository build lock: {e.Message}");
                return null;
            }
        }
    }

    /// <summary>
    ///     Takes one machine-wide build slot from the same <c>FileShare.None</c> pool the client build gate
    ///     admits from, waiting with jittered backoff while every slot is held or free memory is under the
    ///     reserve. The budget is recomputed from live OS memory on every attempt, so the slot count follows
    ///     the same <see cref="BuildProcessBudget"/> rule as client builds. Free memory that stays under the
    ///     reserve for <see cref="BuildSlotMemoryWait"/> throws, which the batch answers as ineligible so the
    ///     caller falls back to its own gated build. A slots folder that cannot be used logs and answers null:
    ///     the build still runs, contained, without a slot.
    /// </summary>
    /// <param name="cancellationToken">Cancels the wait for a slot or for free memory.</param>
    internal async Task<FileStream?> AcquireBuildSlotAsync(CancellationToken cancellationToken)
    {
        var slotsDirectory = CoalescedBuildCoordinator.BuildSlotsDirectoryOverride ?? Path.Combine(LocalState.BaseDirectory, "build-slots");
        try
        {
            Directory.CreateDirectory(slotsDirectory);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _log?.Invoke($"fuse: running the coalesced build without a machine-wide build admission slot: the build slots folder {slotsDirectory} could not be created: {e.Message}");
            return null;
        }

        long? belowReserveSince = null;
        var round = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var mem = OsMemoryReader.Read();
            var pressure = OsMemoryReader.ReadPressure();
            var budget = BuildProcessBudget.Compute(mem, pressure, Environment.ProcessorCount, CountActiveBuildSlots(slotsDirectory));
            var now = Environment.TickCount64;
            if (mem.AvailableBytes < budget.ReserveBytes)
            {
                belowReserveSince ??= now;
                if (now - belowReserveSince.Value >= (long)BuildSlotMemoryWait.TotalMilliseconds)
                    throw new InvalidOperationException($"fuse: not enough free memory to start a build: {mem.AvailableBytes} bytes available and {budget.ReserveBytes} bytes must stay free; wait for other builds to finish and try again");
            }
            else
            {
                belowReserveSince = null;
            }

            if (mem.AvailableBytes >= budget.ReserveBytes && pressure.FullAvg10 < 5.0)
            {
                var startSlot = round == 0 ? 0 : Random.Shared.Next(budget.MaxConcurrentBuilds);
                for (var probe = 0; probe < budget.MaxConcurrentBuilds; probe++)
                {
                    var slot = (startSlot + probe) % budget.MaxConcurrentBuilds;
                    try
                    {
                        // FileShare.None: the operating system releases the slot the moment its holder exits, killed or not.
                        return new FileStream(BuildSlotPath(slotsDirectory, slot), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        // Held by another build, or refused by the file system: probe the next slot.
                    }
                }
            }

            round++;
            await Task.Delay(SlotBackoff(), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>How many of the first <see cref="MaxSlotsProbed"/> slot files another process currently holds.</summary>
    /// <param name="slotsDirectory">The folder holding the slot lock files.</param>
    private static int CountActiveBuildSlots(string slotsDirectory)
    {
        var active = 0;
        for (var slot = 0; slot < MaxSlotsProbed; slot++)
        {
            var lockPath = BuildSlotPath(slotsDirectory, slot);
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

    /// <summary>The lock file path of build slot <paramref name="slot"/> in <paramref name="slotsDirectory"/>.</summary>
    /// <param name="slotsDirectory">The folder holding the slot lock files.</param>
    /// <param name="slot">The slot index.</param>
    private static string BuildSlotPath(string slotsDirectory, int slot) => Path.Combine(slotsDirectory, $"slot-{slot}.lock");

    /// <summary>One jittered wait between slot attempts, between 250 ms and 1000 ms.</summary>
    private static TimeSpan SlotBackoff() =>
        MinSlotBackoff + TimeSpan.FromMilliseconds(Random.Shared.Next((int)(MaxSlotBackoff - MinSlotBackoff).TotalMilliseconds + 1));
}
