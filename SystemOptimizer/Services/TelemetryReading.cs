namespace SystemOptimizer.Services;

public enum ReadingState { Loading, Available, Unavailable, Stale }

public sealed record TelemetryReading(double? Value, string Source, DateTimeOffset? ObservedAt)
{
    public ReadingState StateAt(DateTimeOffset now) => ObservedAt == null ? ReadingState.Loading :
        Value == null ? ReadingState.Unavailable : now - ObservedAt > TimeSpan.FromSeconds(5) ? ReadingState.Stale : ReadingState.Available;

    public string Display(string unit, DateTimeOffset now) => StateAt(now) switch
    {
        ReadingState.Loading => "Loading…",
        ReadingState.Unavailable => "Unavailable",
        ReadingState.Stale => "Stale",
        _ => $"{Value:F1}{unit}"
    };

    public string Describe(DateTimeOffset now) => $"{Source} · {StateAt(now)} · " +
        (ObservedAt is { } time ? $"last attempt {time:HH:mm:ss} UTC" : "waiting for first sample");

    public static TelemetryReading Create(double value, string source, DateTimeOffset time) =>
        new(double.IsFinite(value) && value >= 0 ? value : null, source, time);
}

public sealed record TelemetrySample(double Cpu, double RamUsedGb, double RamTotalGb, double Disk, double Network, double Temperature);

public sealed record TelemetrySnapshot(TelemetryReading Cpu, TelemetryReading Memory, TelemetryReading Disk,
    TelemetryReading Network, TelemetryReading Temperature, double RamUsedGb, double RamTotalGb)
{
    public static TelemetrySnapshot Loading { get; } = new(new(null, "Windows system times", null),
        new(null, "Windows physical memory", null), new(null, "PhysicalDisk / % Disk Time", null),
        new(null, "Active adapter byte counters (send + receive)", null), new(null, "ACPI thermal zone (not CPU package)", null), double.NaN, double.NaN);

    public static TelemetrySnapshot FromSample(TelemetrySample sample, DateTimeOffset time)
    {
        bool memoryValid = double.IsFinite(sample.RamUsedGb) && double.IsFinite(sample.RamTotalGb) &&
                           sample.RamUsedGb >= 0 && sample.RamTotalGb > 0 && sample.RamUsedGb <= sample.RamTotalGb;
        return new(
            TelemetryReading.Create(sample.Cpu is >= 0 and <= 100 ? sample.Cpu : double.NaN, Loading.Cpu.Source, time),
            TelemetryReading.Create(memoryValid ? sample.RamUsedGb / sample.RamTotalGb * 100 : double.NaN, Loading.Memory.Source, time),
            TelemetryReading.Create(sample.Disk is >= 0 and <= 100 ? sample.Disk : double.NaN, Loading.Disk.Source, time),
            TelemetryReading.Create(sample.Network, Loading.Network.Source, time),
            TelemetryReading.Create(sample.Temperature, Loading.Temperature.Source, time),
            memoryValid ? sample.RamUsedGb : double.NaN, memoryValid ? sample.RamTotalGb : double.NaN);
    }

    public string MemoryDisplay(DateTimeOffset now) => Memory.StateAt(now) == ReadingState.Available
        ? $"{RamUsedGb:F1} / {RamTotalGb:F1} GB" : Memory.Display("%", now);
}
