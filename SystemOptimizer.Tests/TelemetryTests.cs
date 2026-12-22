using SystemOptimizer.Services;
using SystemOptimizer.ViewModels;

namespace SystemOptimizer.Tests;

[TestClass]
public class TelemetryTests
{
    [TestMethod]
    public async Task FailedSample_DoesNotInventZeroOrMemoryCapacity()
    {
        var model = new DashboardViewModel(() => throw new IOException("Sampler unavailable"));
        Assert.AreEqual(ReadingState.Loading, model.Current.Memory.StateAt(DateTimeOffset.UtcNow));
        await model.SampleAsync();
        Assert.IsTrue(double.IsNaN(model.RamTotalGB));
        Assert.IsTrue(double.IsNaN(model.DiskUsagePct));
        Assert.IsTrue(double.IsNaN(model.DiskHistory[0]));
        Assert.AreEqual(ReadingState.Unavailable, model.Current.Disk.StateAt(DateTimeOffset.UtcNow));
        Assert.AreEqual("Unavailable", model.Current.MemoryDisplay(DateTimeOffset.UtcNow));
    }

    [TestMethod]
    public async Task FailureAfterSuccess_IsAGap_AndSamplingCanRecover()
    {
        int attempt = 0;
        var model = new DashboardViewModel(() => Task.FromResult(++attempt == 2
            ? new TelemetrySample(double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN)
            : new TelemetrySample(0, 8, 32, 0, 0, double.NaN)));
        await model.SampleAsync();
        Assert.AreEqual(ReadingState.Available, model.Current.Cpu.StateAt(DateTimeOffset.UtcNow));
        Assert.AreEqual(25.0, model.MemUsagePct);
        await model.SampleAsync();
        Assert.IsTrue(double.IsNaN(model.CpuHistory[1]));
        Assert.AreEqual(ReadingState.Unavailable, model.Current.Memory.StateAt(DateTimeOffset.UtcNow));
        await model.SampleAsync();
        Assert.AreEqual(0.0, model.CpuHistory[2]); // Actual zero is valid.
        Assert.AreEqual(32.0, model.RamTotalGB);
    }

    [TestMethod]
    public void ReadingAge_IsExplicit_AndInvalidInputsAreUnavailable()
    {
        var time = DateTimeOffset.UtcNow;
        var reading = TelemetryReading.Create(0, "Fixture source", time);
        Assert.AreEqual(ReadingState.Available, reading.StateAt(time));
        Assert.AreEqual("Stale", reading.Display("%", time.AddSeconds(6)));
        StringAssert.Contains(reading.Describe(time), "Fixture source");
        var invalid = TelemetrySnapshot.FromSample(new(double.PositiveInfinity, 40, 16, -1, double.NaN, double.NaN), time);
        Assert.IsNull(invalid.Cpu.Value);
        Assert.IsNull(invalid.Memory.Value);
        Assert.IsNull(invalid.Disk.Value);
    }

    [TestMethod]
    public async Task RefreshCheck_ReturnsOnlyObservedValidRate()
    {
        Assert.AreEqual(144, await HardwareService.GetDisplayRefreshRateAsync(() => 144));
        Assert.IsNull(await HardwareService.GetDisplayRefreshRateAsync(() => null));
        Assert.IsNull(await HardwareService.GetDisplayRefreshRateAsync(() => 1));
        Assert.IsNull(await HardwareService.GetDisplayRefreshRateAsync(() => throw new IOException("Unavailable")));
    }
}
