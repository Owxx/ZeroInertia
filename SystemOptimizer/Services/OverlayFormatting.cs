using System;
using System.Windows;
using System.Windows.Media;
using SystemOptimizer.Core;

namespace SystemOptimizer.Services;

internal static class OverlayFormatting
{
    public static Color ResolveAccentColor(string? preset, bool highContrast)
    {
        if (highContrast && string.Equals(preset, "White", StringComparison.OrdinalIgnoreCase))
            return Colors.White;

        return preset switch
        {
            "Cyan" => Color.FromRgb(0x22, 0xD3, 0xEE),
            "Amber" => Color.FromRgb(0xF5, 0x9E, 0x0B),
            "Crimson" => Color.FromRgb(0xEF, 0x44, 0x44),
            "White" => Color.FromRgb(0xF3, 0xF4, 0xF6),
            _ => highContrast ? Color.FromRgb(0x00, 0xFF, 0x88) : Color.FromRgb(0x00, 0xE6, 0x76)
        };
    }

    public static SolidColorBrush CreateFrozenBrush(Color color, double alpha = 1.0)
    {
        byte a = (byte)Math.Clamp(Math.Round(color.A * Math.Clamp(alpha, 0.0, 1.0)), 0, 255);
        var brush = new SolidColorBrush(Color.FromArgb(a, color.R, color.G, color.B));
        brush.Freeze();
        return brush;
    }

    public static void ApplyBackdropVisuals(
        System.Windows.Controls.Border rootBorder,
        AppSettings settings,
        bool highContrast)
    {
        double opacity = Math.Clamp(settings.OverlayOpacity, 0.0, 1.0);
        Color accent = ResolveAccentColor(settings.OverlayAccentPreset, highContrast);
        Color surfaceBase = highContrast ? Color.FromRgb(0x05, 0x05, 0x05) : Color.FromRgb(0x0E, 0x10, 0x14);
        Color neutralBorder = highContrast ? Color.FromRgb(0x88, 0x88, 0x88) : Color.FromRgb(0x32, 0x36, 0x3F);

        switch (settings.OverlayBackdropStyle)
        {
            case "Borderless":
                rootBorder.Background = CreateFrozenBrush(Color.FromRgb(0x06, 0x07, 0x09), opacity * 0.72);
                rootBorder.BorderBrush = Brushes.Transparent;
                rootBorder.BorderThickness = new Thickness(0);
                rootBorder.Effect = new System.Windows.Media.Effects.DropShadowEffect
                {
                    Color = Colors.Black,
                    BlurRadius = 5,
                    ShadowDepth = 1,
                    Opacity = 0.85
                };
                break;

            case "Card":
                rootBorder.Background = CreateFrozenBrush(surfaceBase, Math.Max(0.15, opacity));
                rootBorder.BorderBrush = CreateFrozenBrush(neutralBorder, Math.Clamp(opacity + 0.15, 0.25, 1.0));
                rootBorder.BorderThickness = new Thickness(1);
                rootBorder.Effect = null;
                break;

            default: // "Glass"
                rootBorder.Background = CreateFrozenBrush(surfaceBase, Math.Clamp(opacity * 0.88, 0.12, 0.94));
                rootBorder.BorderBrush = CreateFrozenBrush(accent, highContrast ? 0.9 : 0.65);
                rootBorder.BorderThickness = new Thickness(1.5);
                rootBorder.Effect = null;
                break;
        }
    }

    public static (string Value, string Unit) FormatTemperature(double? tempC, bool useFahrenheit)
    {
        if (!tempC.HasValue || !double.IsFinite(tempC.Value))
            return ("--", useFahrenheit ? "°F" : "°C");

        double val = useFahrenheit ? (tempC.Value * 9.0 / 5.0) + 32.0 : tempC.Value;
        return ($"{val:0}", useFahrenheit ? "°F" : "°C");
    }

    public static (string Value, string Unit) FormatMemoryFromGb(double? usedGb, bool useMegabytes)
    {
        if (!usedGb.HasValue || !double.IsFinite(usedGb.Value) || usedGb.Value < 0)
            return ("--", useMegabytes ? "MB" : "GB");

        return useMegabytes
            ? ($"{usedGb.Value * 1024.0:0}", "MB")
            : ($"{usedGb.Value:F1}", "GB");
    }

    public static (string Value, string Unit) FormatMemoryFromMb(double? usedMb, bool useMegabytes)
    {
        if (!usedMb.HasValue || !double.IsFinite(usedMb.Value) || usedMb.Value < 0)
            return ("--", useMegabytes ? "MB" : "GB");

        return useMegabytes
            ? ($"{usedMb.Value:0}", "MB")
            : ($"{usedMb.Value / 1024.0:F1}", "GB");
    }

    public static (string Value, string Unit) FormatPercent(double? pct)
    {
        if (!pct.HasValue || !double.IsFinite(pct.Value))
            return ("--", "%");
        return ($"{Math.Clamp(pct.Value, 0.0, 100.0):0}", "%");
    }

    public static (string Value, string Unit) FormatClockMhz(double? mhz)
    {
        if (!mhz.HasValue || !double.IsFinite(mhz.Value) || mhz.Value <= 0)
            return ("--", "MHz");
        return ($"{mhz.Value:0}", "MHz");
    }

    public static (string Value, string Unit) FormatPowerWatts(double? watts)
    {
        if (!watts.HasValue || !double.IsFinite(watts.Value) || watts.Value <= 0)
            return ("--", "W");
        return ($"{watts.Value:F1}", "W");
    }

    public static PointCollection BuildFrametimePoints(double[]? frametimesMs, double width, double height, double maxMs = 33.3)
    {
        var pts = new PointCollection();
        if (frametimesMs == null || frametimesMs.Length < 2)
            return pts;

        double step = width / Math.Max(1, frametimesMs.Length - 1);
        for (int i = 0; i < frametimesMs.Length; i++)
        {
            double ft = double.IsFinite(frametimesMs[i]) ? Math.Clamp(frametimesMs[i], 0.0, maxMs) : 0.0;
            double x = i * step;
            double y = height - ((ft / maxMs) * (height - 2.0)) - 1.0;
            pts.Add(new Point(x, y));
        }
        return pts;
    }
}
