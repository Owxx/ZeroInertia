using SystemOptimizer.Core;
using SystemOptimizer.Services;

namespace SystemOptimizer.Views;

/// <summary>
/// Text for the compact strip. The live HUD and the Overlay Studio preview both use it, so the preview shows
/// exactly what the HUD shows.
/// </summary>
internal static class OverlayStripText
{
    /// <summary>Null when the user has hidden both temperatures and utilization.</summary>
    public static string? Sensor(double? temperatureC, double? loadPct, AppSettings settings)
    {
        if (!settings.OverlayShowTemperatures && !settings.OverlayShowUtilization) return null;

        var parts = new List<string>(2);
        if (settings.OverlayShowTemperatures && temperatureC.HasValue)
        {
            var (value, unit) = OverlayFormatting.FormatTemperature(temperatureC, settings.OverlayUseFahrenheit);
            parts.Add(value + unit);
        }
        if (settings.OverlayShowUtilization && loadPct.HasValue)
            parts.Add(OverlayFormatting.FormatPercent(loadPct).Value + "%");
        return parts.Count == 0 ? "--" : string.Join(" ", parts);
    }

    public static string Memory(TelemetrySnapshot telemetry, AppSettings settings)
    {
        double? usedGb = double.IsFinite(telemetry.RamUsedGb) ? telemetry.RamUsedGb : null;
        var (value, unit) = OverlayFormatting.FormatMemoryFromGb(usedGb, settings.OverlayUseMegabytes);
        return usedGb.HasValue ? $"{value} {unit}" : "--";
    }

    public static string DiskAndNetwork(TelemetrySnapshot telemetry)
    {
        string disk = telemetry.Disk.Value is { } d ? $"{d:0}%" : "--";
        string network = telemetry.Network.Value is { } n ? $"{n:F1} Mbps" : "--";
        return $"DISK {disk}  ·  NET {network}";
    }
}