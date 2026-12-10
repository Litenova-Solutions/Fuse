using Fuse.Telemetry;
namespace Fuse.Tests.Unit;

public class OsMemoryReaderTests
{
    [Fact]
    public void Read_returns_positive_total_and_non_negative_load_and_available()
    {
        var snapshot = OsMemoryReader.Read();
        Assert.True(snapshot.TotalBytes > 0);
        Assert.True(snapshot.LoadBytes >= 0);
        Assert.True(snapshot.AvailableBytes >= 0);
        Assert.True(snapshot.LoadRatio is >= 0 and <= 1.0);
    }

    [Fact]
    public void TryParseProcMemInfo_prefers_MemAvailable_over_MemFree()
    {
        string[] lines =
        [
            "MemTotal:       131072000 kB",
            "MemFree:         1000000 kB",
            "MemAvailable:   104857600 kB",
        ];

        Assert.True(OsMemoryReader.TryParseProcMemInfo(lines, out var total, out var available));
        Assert.Equal(131072000L * 1024, total);
        Assert.Equal(104857600L * 1024, available);
    }

    [Fact]
    public void TryParseProcMemInfo_falls_back_to_MemFree_when_MemAvailable_missing()
    {
        string[] lines =
        [
            "MemTotal:       16384000 kB",
            "MemFree:         4096000 kB",
        ];

        Assert.True(OsMemoryReader.TryParseProcMemInfo(lines, out var total, out var available));
        Assert.Equal(16384000L * 1024, total);
        Assert.Equal(4096000L * 1024, available);
    }

    [Fact]
    public void ParsePsiLines_reads_some_and_full_averages_and_elevated_flag()
    {
        string[] lines =
        [
            "some avg10=18.50 avg60=12.25 avg300=4.00 total=12345",
            "full avg10=6.20 avg60=2.10 avg300=0.50 total=456",
        ];

        var pressure = OsMemoryReader.ParsePsiLines(lines);
        Assert.Equal(18.50, pressure.SomeAvg10, 2);
        Assert.Equal(12.25, pressure.SomeAvg60, 2);
        Assert.Equal(6.20, pressure.FullAvg10, 2);
        Assert.Equal(2.10, pressure.FullAvg60, 2);
        Assert.True(pressure.IsElevated);
    }

    [Fact]
    public void ParsePsiLines_low_pressure_is_not_elevated()
    {
        string[] lines =
        [
            "some avg10=0.00 avg60=0.00 avg300=0.00 total=0",
            "full avg10=0.00 avg60=0.00 avg300=0.00 total=0",
        ];

        var pressure = OsMemoryReader.ParsePsiLines(lines);
        Assert.False(pressure.IsElevated);
    }

    [Fact]
    public void TryReadConfiguredHeapHardLimitBytes_parses_hex_decimal_and_percent()
    {
        var hex = OsMemoryReader.TryReadConfiguredHeapHardLimitBytes(
            k => k == "DOTNET_GCHeapHardLimit" ? "0x400000000" : null,
            128L * 1024 * 1024 * 1024);
        Assert.Equal(16L * 1024 * 1024 * 1024, hex);

        var dec = OsMemoryReader.TryReadConfiguredHeapHardLimitBytes(
            k => k == "COMPlus_GCHeapHardLimit" ? "8589934592" : null,
            128L * 1024 * 1024 * 1024);
        Assert.Equal(8L * 1024 * 1024 * 1024, dec);

        var pct = OsMemoryReader.TryReadConfiguredHeapHardLimitBytes(
            k => k == "DOTNET_GCHeapHardLimitPercent" ? "25" : null,
            64L * 1024 * 1024 * 1024);
        Assert.Equal(16L * 1024 * 1024 * 1024, pct);

        var unset = OsMemoryReader.TryReadConfiguredHeapHardLimitBytes(_ => null, 64L * 1024 * 1024 * 1024);
        Assert.Null(unset);
    }

    [Fact]
    public void ComputeReserveBytes_clamps_by_machine_size()
    {
        const long gb = 1024L * 1024 * 1024;
        Assert.Equal(1 * gb, OsMemoryReader.ComputeReserveBytes(4 * gb));
        Assert.Equal(2 * gb, OsMemoryReader.ComputeReserveBytes(16 * gb));
        Assert.Equal(64L * gb / 10, OsMemoryReader.ComputeReserveBytes(64 * gb));
        Assert.Equal(12 * gb, OsMemoryReader.ComputeReserveBytes(128 * gb));
    }
}
