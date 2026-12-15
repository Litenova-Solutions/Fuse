namespace Fuse.Evals;

/// <summary>The median, P95, P99 and slowest of a set of timings, in milliseconds, and how many there were.</summary>
internal sealed record LatencyStats(double P50, double P95, double Max, int N)
{
    /// <summary>The slowest one in a hundred, in milliseconds, beside <see cref="P95"/>, so a tail past P95 is visible.</summary>
    public double P99 { get; init; }

    /// <summary>
    ///     The statistics of <paramref name="values"/>, each rounded to one decimal. Percentiles use the nearest-rank
    ///     method, so P95 of 10 or 15 samples is the slowest one and P99 is the slowest one below 100 samples. No
    ///     values give all zeros.
    /// </summary>
    public static LatencyStats Of(List<double> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        double At(double q) => sorted.Count == 0 ? 0 : sorted[Math.Min(sorted.Count - 1, (int)Math.Ceiling(q * sorted.Count) - 1)];
        return new LatencyStats(Math.Round(At(0.5), 1), Math.Round(At(0.95), 1), Math.Round(sorted.LastOrDefault(), 1), sorted.Count)
        {
            P99 = Math.Round(At(0.99), 1),
        };
    }

    /// <summary>
    ///     Completed calls per second for <paramref name="calls"/> calls that took <paramref name="wallMs"/>
    ///     milliseconds of wall time together, rounded to two decimals. No calls or no wall time give zero.
    /// </summary>
    public static double CallsPerSecond(int calls, double wallMs) =>
        calls <= 0 || wallMs <= 0 ? 0 : Math.Round(calls / (wallMs / 1000.0), 2);
}
