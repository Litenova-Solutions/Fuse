using Fuse.Operations.Test;
using Fuse.Paths;
using Fuse.Telemetry;
namespace Fuse.Tests.Unit;

/// <summary>
///     The machine-wide test slot pool: the cap is half the processor count clamped to 2 through 16, it shrinks
///     while OS memory is tight, and a held slot file is exclusive until its holder releases it, across every
///     test invocation on the machine.
/// </summary>
public class TestAdmissionPoolTests
{
    private const long Gb = 1024L * 1024 * 1024;

    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(10);

    private static OsMemorySnapshot Roomy() => new(4 * Gb, 64 * Gb, 60 * Gb);

    private static OsMemorySnapshot CriticallyLow() => new(63 * Gb, 64 * Gb, 1 * Gb);

    private static Task<TestAdmissionGate.TestSlot?> Acquire(
        string directory,
        int processorCount,
        OsMemorySnapshot snapshot,
        OsMemoryPressure pressure,
        bool memoryTight = false,
        TimeSpan? waitTimeout = null,
        Action? onWait = null,
        CancellationToken cancellationToken = default) =>
        TestAdmissionGate.AcquireAsync(directory, processorCount, () => snapshot, () => pressure, () => memoryTight, onWait, waitTimeout, Poll, cancellationToken);

    [Theory]
    [InlineData(-4, 2)]
    [InlineData(0, 2)]
    [InlineData(1, 2)]
    [InlineData(2, 2)]
    [InlineData(3, 2)]
    [InlineData(4, 2)]
    [InlineData(6, 3)]
    [InlineData(8, 4)]
    [InlineData(16, 8)]
    [InlineData(32, 16)]
    [InlineData(64, 16)]
    [InlineData(128, 16)]
    public void Machine_cap_is_half_the_processor_count_clamped_to_two_through_sixteen(int processorCount, int expected)
    {
        Assert.Equal(expected, TestAdmissionGate.MachineCap(processorCount));
    }

    [Fact]
    public void Effective_cap_is_the_machine_cap_while_memory_is_roomy()
    {
        Assert.Equal(16, TestAdmissionGate.EffectiveCap(Roomy(), OsMemoryPressure.None, 32, memoryTight: false));
        Assert.Equal(4, TestAdmissionGate.EffectiveCap(Roomy(), OsMemoryPressure.None, 8, memoryTight: false));
    }

    [Fact]
    public void Effective_cap_is_one_host_while_memory_is_tight()
    {
        Assert.Equal(1, TestAdmissionGate.EffectiveCap(Roomy(), OsMemoryPressure.None, 32, memoryTight: true));
    }

    [Theory]
    [InlineData(15.0, 0.0)]
    [InlineData(0.0, 5.0)]
    [InlineData(40.0, 12.0)]
    public void Effective_cap_is_one_host_while_pressure_is_elevated(double someAvg10, double fullAvg10)
    {
        var pressure = new OsMemoryPressure(someAvg10, 0, fullAvg10, 0);
        Assert.Equal(1, TestAdmissionGate.EffectiveCap(Roomy(), pressure, 32, memoryTight: false));
    }

    [Fact]
    public void Effective_cap_is_one_host_at_the_reserve_and_half_within_twice_the_reserve()
    {
        var reserve = 64 * Gb / 10;
        var atReserve = new OsMemorySnapshot(64 * Gb - reserve, 64 * Gb, reserve);
        var withinTwiceReserve = new OsMemorySnapshot(64 * Gb - reserve - 1, 64 * Gb, reserve + 1);
        var pastTwiceReserve = new OsMemorySnapshot(64 * Gb - reserve * 2 - 1, 64 * Gb, reserve * 2 + 1);

        Assert.Equal(1, TestAdmissionGate.EffectiveCap(atReserve, OsMemoryPressure.None, 32, memoryTight: false));
        Assert.Equal(8, TestAdmissionGate.EffectiveCap(withinTwiceReserve, OsMemoryPressure.None, 32, memoryTight: false));
        Assert.Equal(1, TestAdmissionGate.EffectiveCap(withinTwiceReserve, OsMemoryPressure.None, 4, memoryTight: false));
        Assert.Equal(16, TestAdmissionGate.EffectiveCap(pastTwiceReserve, OsMemoryPressure.None, 32, memoryTight: false));
    }

    [Fact]
    public void Effective_cap_is_the_machine_cap_when_memory_is_unknown()
    {
        Assert.Equal(16, TestAdmissionGate.EffectiveCap(default, OsMemoryPressure.None, 32, memoryTight: false));
    }

    [Fact]
    public void Critically_low_is_below_half_the_reserve()
    {
        var reserve = 64 * Gb / 10;
        Assert.True(TestAdmissionGate.IsCriticallyLow(new OsMemorySnapshot(64 * Gb - (reserve / 2 - 1), 64 * Gb, reserve / 2 - 1)));
        Assert.False(TestAdmissionGate.IsCriticallyLow(new OsMemorySnapshot(64 * Gb - reserve / 2, 64 * Gb, reserve / 2)));
        Assert.False(TestAdmissionGate.IsCriticallyLow(default));
    }

    [Fact]
    public void Slots_directory_is_test_slots_under_the_local_state_base()
    {
        Assert.Equal(Path.Combine(LocalState.BaseDirectory, "test-slots"), TestAdmissionGate.SlotsDirectory);
    }

    [Fact]
    public async Task Acquire_takes_the_first_free_slot_and_releasing_it_frees_the_slot()
    {
        await InTempDirectoryAsync(async directory =>
        {
            var slot = await Acquire(directory, 8, Roomy(), OsMemoryPressure.None);
            Assert.NotNull(slot);
            Assert.True(slot.IsHeld);
            Assert.Equal(0, slot.Index);
            Assert.Null(slot.Reason);
            Assert.True(File.Exists(Path.Combine(directory, "slot-0.lock")));

            slot.Dispose();
            Assert.False(slot.IsHeld);

            using var again = await Acquire(directory, 8, Roomy(), OsMemoryPressure.None);
            Assert.NotNull(again);
            Assert.True(again.IsHeld);
            Assert.Equal(0, again.Index);
        });
    }

    [Fact]
    public async Task Acquire_never_exceeds_the_cap_and_says_once_that_it_is_waiting()
    {
        await InTempDirectoryAsync(async directory =>
        {
            var waits = 0;
            using var first = await Acquire(directory, 4, Roomy(), OsMemoryPressure.None);
            using var second = await Acquire(directory, 4, Roomy(), OsMemoryPressure.None);
            Assert.NotNull(first);
            Assert.NotNull(second);
            Assert.Equal(0, first.Index);
            Assert.Equal(1, second.Index);

            var refused = await Acquire(directory, 4, Roomy(), OsMemoryPressure.None, waitTimeout: TimeSpan.FromMilliseconds(200), onWait: () => waits++);
            Assert.Null(refused);
            Assert.Equal(1, waits);

            first.Dispose();
            var freed = await Acquire(directory, 4, Roomy(), OsMemoryPressure.None, waitTimeout: TimeSpan.FromSeconds(5));
            Assert.NotNull(freed);
            Assert.True(freed.IsHeld);
            Assert.Equal(0, freed.Index);
            freed.Dispose();
        });
    }

    [Fact]
    public async Task A_waiting_acquire_takes_the_slot_a_holder_releases()
    {
        await InTempDirectoryAsync(async directory =>
        {
            var first = await Acquire(directory, 4, Roomy(), OsMemoryPressure.None);
            var second = await Acquire(directory, 4, Roomy(), OsMemoryPressure.None);
            Assert.NotNull(first);
            Assert.NotNull(second);

            var waiting = Acquire(directory, 4, Roomy(), OsMemoryPressure.None);
            await Task.Delay(TimeSpan.FromMilliseconds(100));
            first.Dispose();
            var finished = await Task.WhenAny(waiting, Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.Same(waiting, finished);

            var slot = await waiting;
            Assert.NotNull(slot);
            Assert.True(slot.IsHeld);
            Assert.Equal(0, slot.Index);
            slot.Dispose();
            second.Dispose();
        });
    }

    [Fact]
    public async Task A_cancelled_wait_throws_instead_of_taking_a_slot()
    {
        await InTempDirectoryAsync(async directory =>
        {
            using var first = await Acquire(directory, 4, Roomy(), OsMemoryPressure.None);
            using var second = await Acquire(directory, 4, Roomy(), OsMemoryPressure.None);
            Assert.NotNull(first);
            Assert.NotNull(second);

            using var cancelled = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => Acquire(directory, 4, Roomy(), OsMemoryPressure.None, cancellationToken: cancelled.Token));
        });
    }

    [Fact]
    public async Task Elevated_pressure_admits_one_host_at_a_time()
    {
        await InTempDirectoryAsync(async directory =>
        {
            var pressure = new OsMemoryPressure(20, 0, 0, 0);
            using var held = await Acquire(directory, 32, Roomy(), pressure);
            Assert.NotNull(held);
            Assert.True(held.IsHeld);

            var refused = await Acquire(directory, 32, Roomy(), pressure, waitTimeout: TimeSpan.FromMilliseconds(200));
            Assert.Null(refused);
        });
    }

    [Fact]
    public async Task Tight_memory_admits_one_host_at_a_time()
    {
        await InTempDirectoryAsync(async directory =>
        {
            using var held = await Acquire(directory, 32, Roomy(), OsMemoryPressure.None, memoryTight: true);
            Assert.NotNull(held);
            Assert.True(held.IsHeld);

            var refused = await Acquire(directory, 32, Roomy(), OsMemoryPressure.None, memoryTight: true, waitTimeout: TimeSpan.FromMilliseconds(200));
            Assert.Null(refused);
        });
    }

    [Fact]
    public async Task Critically_low_memory_refuses_without_starting_a_host()
    {
        await InTempDirectoryAsync(async directory =>
        {
            var refused = await Acquire(directory, 32, CriticallyLow(), OsMemoryPressure.None, waitTimeout: TimeSpan.FromMilliseconds(200));

            Assert.Null(refused);
            Assert.False(File.Exists(Path.Combine(directory, "slot-0.lock")));
        });
    }

    [Fact]
    public async Task Memory_recovering_from_critically_low_admits_a_host()
    {
        await InTempDirectoryAsync(async directory =>
        {
            var reads = 0;
            var slot = await TestAdmissionGate.AcquireAsync(
                directory,
                8,
                () => Interlocked.Increment(ref reads) <= 3 ? CriticallyLow() : Roomy(),
                () => OsMemoryPressure.None,
                () => false,
                onWait: null,
                waitTimeout: TimeSpan.FromSeconds(5),
                pollDelay: Poll,
                cancellationToken: CancellationToken.None);
            Assert.NotNull(slot);
            Assert.True(slot.IsHeld);
            Assert.Equal(0, slot.Index);
            slot.Dispose();
        });
    }

    [Fact]
    public async Task An_unusable_slot_directory_runs_without_a_slot()
    {
        await InTempDirectoryAsync(async directory =>
        {
            var fileInTheWay = Path.Combine(directory, "not-a-directory");
            File.WriteAllText(fileInTheWay, "");

            var slot = await Acquire(fileInTheWay, 8, Roomy(), OsMemoryPressure.None);
            Assert.NotNull(slot);
            Assert.False(slot.IsHeld);
            Assert.Equal(-1, slot.Index);
            Assert.NotNull(slot.Reason);
            Assert.Contains("could not be opened", slot.Reason);
            slot.Dispose();
        });
    }

    private static async Task InTempDirectoryAsync(Func<string, Task> body)
    {
        var directory = Path.Combine(Path.GetTempPath(), "fuse-test-admission-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            await body(directory);
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
