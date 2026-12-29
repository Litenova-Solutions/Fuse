namespace Fuse.Telemetry;

/// <summary>
///     Linux kernel Pressure Stall Information (PSI) from <c>/proc/pressure/memory</c>, expressed as percentage of
///     wall time tasks spent stalled waiting on memory over 10-second and 60-second windows.
/// </summary>
/// <param name="SomeAvg10">Percentage of time at least some tasks were stalled on memory over the last 10 seconds.</param>
/// <param name="SomeAvg60">Percentage of time at least some tasks were stalled on memory over the last 60 seconds.</param>
/// <param name="FullAvg10">Percentage of time all non-idle tasks were simultaneously stalled on memory over the last 10 seconds.</param>
/// <param name="FullAvg60">Percentage of time all non-idle tasks were simultaneously stalled on memory over the last 60 seconds.</param>
internal readonly record struct OsMemoryPressure(double SomeAvg10, double SomeAvg60, double FullAvg10, double FullAvg60)
{
    /// <summary>Zero pressure, returned when kernel PSI is unavailable or reports no stalls.</summary>
    public static OsMemoryPressure None => default;

    /// <summary>True when memory stalls are high enough that spawning additional heavy child builds risks thrashing.</summary>
    public bool IsElevated => SomeAvg10 >= 15.0 || FullAvg10 >= 5.0;
}
