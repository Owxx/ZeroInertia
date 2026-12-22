using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace SystemOptimizer.Components;

/// <summary>
/// Central factory and semantic mapper for Zero Inertia's vector Lucide icon system.
/// Keeps all surfaces theme-aware via DynamicResource / SetResourceReference bindings.
/// </summary>
public static class IconHelper
{
    public static IReadOnlyList<string> AllRequiredIconKeys { get; } =
    [
        "Icon.Dashboard", "Icon.Shield", "Icon.Package", "Icon.Network", "Icon.Robot", "Icon.Settings",
        "Icon.Play", "Icon.Pause", "Icon.Refresh", "Icon.Download", "Icon.Trash", "Icon.Search",
        "Icon.Filter", "Icon.Export", "Icon.Import", "Icon.Copy",
        "Icon.CheckCircle", "Icon.AlertTriangle", "Icon.XCircle", "Icon.Clock", "Icon.Zap", "Icon.Info", "Icon.Activity",
        "Icon.Cpu", "Icon.HardDrive", "Icon.Wifi", "Icon.Monitor", "Icon.Thermometer", "Icon.Memory", "Icon.Gauge",
        "Icon.Menu", "Icon.Terminal", "Icon.Power",
        "Icon.Globe", "Icon.MessageSquare", "Icon.Code", "Icon.FileText", "Icon.Gamepad", "Icon.Grid",
        "Icon.Film", "Icon.Wrench", "Icon.Server", "Icon.Lock", "Icon.EyeOff", "Icon.Sliders",
        "Icon.Sparkles", "Icon.Mouse", "Icon.Keyboard", "Icon.Volume", "Icon.Battery", "Icon.Moon",
        "Icon.Layers", "Icon.History", "Icon.Folder", "Icon.BellOff", "Icon.Printer", "Icon.Layout"
    ];

    public static Border CreateBadge(
        string iconKey,
        string strokeResourceKey = "AccentPrimary",
        double boxSize = 32,
        double iconSize = 15,
        Thickness? margin = null)
    {
        var path = new Path
        {
            Width = iconSize,
            Height = iconSize,
            Stretch = Stretch.Uniform,
            StrokeThickness = 1.5,
            Fill = Brushes.Transparent,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        path.SetResourceReference(Path.DataProperty, iconKey);
        path.SetResourceReference(Shape.StrokeProperty, strokeResourceKey);

        var badge = new Border
        {
            Width = boxSize,
            Height = boxSize,
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = margin ?? new Thickness(0, 0, 12, 0),
            Child = path
        };
        badge.SetResourceReference(Border.BackgroundProperty, "BgSecondary");
        badge.SetResourceReference(Border.BorderBrushProperty, "BorderSubtle");
        badge.SetResourceReference(Border.CornerRadiusProperty, "RadiusSmall");
        return badge;
    }

    public static Path CreateInlineIcon(
        string iconKey,
        string strokeResourceKey = "TextSecondary",
        double size = 14,
        Thickness? margin = null)
    {
        var path = new Path
        {
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            StrokeThickness = 1.5,
            Fill = Brushes.Transparent,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = margin ?? new Thickness(0)
        };
        path.SetResourceReference(Path.DataProperty, iconKey);
        path.SetResourceReference(Shape.StrokeProperty, strokeResourceKey);
        return path;
    }

    public static Geometry? ResolveGeometry(string iconKey)
    {
        if (string.IsNullOrWhiteSpace(iconKey)) return null;
        return Application.Current?.TryFindResource(iconKey) as Geometry;
    }

    public static string ResolveTweakIconKey(string actionIdOrName, string? category)
    {
        string key = (actionIdOrName ?? "").Trim().ToLowerInvariant();
        string cat = (category ?? "").Trim().ToLowerInvariant();

        if (key.Contains("activity-history") || key.Contains("activity history")) return "Icon.History";
        if (key.Contains("consumer-features") || key.Contains("consumer features")) return "Icon.Package";
        if (key.Contains("delivery-optimization") || key.Contains("delivery optimization") || key.Contains("bandwidth")) return "Icon.Network";
        if (key.Contains("end-task") || key.Contains("end task")) return "Icon.Layout";
        if (key.Contains("wpbt") || key.Contains("rdp") || key.Contains("lockscreen") || key.Contains("lock screen") || key.Contains("logon-blur")) return "Icon.Lock";
        if (key.Contains("device-metadata") || key.Contains("companion")) return "Icon.Cpu";
        if (key.Contains("start-menu") || key.Contains("start-recommendations") || key.Contains("window-snapping")) return "Icon.Grid";
        if (key.Contains("edge-debloat") || key.Contains("edge background")) return "Icon.Globe";
        if (key.Contains("brave-debloat")) return "Icon.Globe";
        if (key.Contains("prefer-ipv4") || key.Contains("ipv4") || key.Contains("hosts")) return "Icon.Globe";
        if (key.Contains("explorer-home") || key.Contains("show-hidden")) return "Icon.Folder";
        if (key.Contains("file-extensions") || key.Contains("long-paths")) return "Icon.FileText";
        if (key.Contains("storage-sense") || key.Contains("hibernation")) return "Icon.HardDrive";
        if (key.Contains("notifications")) return "Icon.BellOff";
        if (key.Contains("background-apps") || key.Contains("throttler")) return "Icon.Layers";
        if (key.Contains("utc-time") || key.Contains("timer")) return "Icon.Clock";
        if (key.Contains("visual-effects") || key.Contains("mpo") || key.Contains("cortana") || key.Contains("copilot")) return "Icon.Sparkles";
        if (key.Contains("bsod")) return "Icon.AlertTriangle";
        if (key.Contains("battery")) return "Icon.Battery";
        if (key.Contains("dark-mode") || key.Contains("dark theme")) return "Icon.Moon";
        if (key.Contains("verbose-logon")) return "Icon.Terminal";
        if (key.Contains("outlook")) return "Icon.MessageSquare";
        if (key.Contains("scrollbars") || key.Contains("taskbar") || key.Contains("task-view")) return "Icon.Layout";
        if (key.Contains("mouse")) return "Icon.Mouse";
        if (key.Contains("numlock") || key.Contains("sticky-keys") || key.Contains("sticky keys")) return "Icon.Keyboard";
        if (key.Contains("sleep") || key.Contains("standby") || key.Contains("fast startup")) return "Icon.Power";
        if (key.Contains("bing") || key.Contains("search") || key.Contains("settings-home")) return "Icon.Search";
        if (key.Contains("telemetry") || key.Contains("diagnostics")) return "Icon.EyeOff";
        if (key.Contains("bloatware") || key.Contains("defender") || key.Contains("onedrive")) return "Icon.Trash";
        if (key.Contains("startup") || key.Contains("performance") || key.Contains("game")) return "Icon.Zap";
        if (key.Contains("context menu")) return "Icon.Menu";
        if (key.Contains("updates")) return "Icon.Shield";

        return cat switch
        {
            "bloatware" => "Icon.Trash",
            "telemetry" => "Icon.EyeOff",
            "visual" => "Icon.Sparkles",
            "ux" => "Icon.Layout",
            "startup" => "Icon.Zap",
            "security" => "Icon.Shield",
            "preferences" => "Icon.Sliders",
            "winutil advanced" => "Icon.Wrench",
            _ => "Icon.Shield"
        };
    }

    public static string ResolveAppCategoryIconKey(string? category) => (category ?? "").Trim() switch
    {
        "All" => "Icon.Grid",
        "Browsers" => "Icon.Globe",
        "Communications" => "Icon.MessageSquare",
        "Development" => "Icon.Code",
        "Document" => "Icon.FileText",
        "Games" => "Icon.Gamepad",
        "Microsoft Tools" => "Icon.Grid",
        "Multimedia Tools" => "Icon.Film",
        "Pro Tools" => "Icon.Wrench",
        "Selfhosted Tools" => "Icon.Server",
        "Utilities" => "Icon.Sliders",
        _ => "Icon.Package"
    };

    public static string ResolveLegacyPanelIconKey(string? panelId) => (panelId ?? "").Trim().ToLowerInvariant() switch
    {
        "control" => "Icon.Sliders",
        "compmgmt" => "Icon.Server",
        "sysdm" => "Icon.Cpu",
        "ncpa" => "Icon.Network",
        "powercfg" => "Icon.Battery",
        "appwiz" => "Icon.Package",
        "mmsys" => "Icon.Volume",
        "main" => "Icon.Mouse",
        "timedate" => "Icon.Clock",
        "intl" => "Icon.Globe",
        "printers" => "Icon.Printer",
        "wscui" => "Icon.Shield",
        "firewall" => "Icon.Lock",
        "rstrui" => "Icon.History",
        _ => "Icon.Wrench"
    };

    public static string ResolveDnsIconKey(string? profileId) => (profileId ?? "").Trim().ToLowerInvariant() switch
    {
        "cloudflare" => "Icon.Zap",
        "google" => "Icon.Globe",
        "opendns" => "Icon.Lock",
        "quad9" or "cloudflare_malware" or "cloudflare_family" or "adguard" or "adguard_family" => "Icon.Shield",
        _ => "Icon.Wifi"
    };

    public static string ResolveCommandIconKey(string? commandName)
    {
        string name = (commandName ?? "").Trim();
        if (name.StartsWith("Navigate:", StringComparison.OrdinalIgnoreCase))
        {
            if (name.Contains("Dashboard")) return "Icon.Dashboard";
            if (name.Contains("Debloat")) return "Icon.Shield";
            if (name.Contains("Packages")) return "Icon.Package";
            if (name.Contains("Network")) return "Icon.Network";
            if (name.Contains("Agents")) return "Icon.Robot";
            if (name.Contains("DeepPurge")) return "Icon.Trash";
            if (name.Contains("Overlay")) return "Icon.Monitor";
            if (name.Contains("Settings")) return "Icon.Settings";
            return "Icon.ChevronRight";
        }
        if (name.StartsWith("Panel:", StringComparison.OrdinalIgnoreCase))
        {
            if (name.Contains("Firewall") || name.Contains("Security")) return "Icon.Shield";
            if (name.Contains("Network")) return "Icon.Network";
            if (name.Contains("Power")) return "Icon.Battery";
            if (name.Contains("Sound")) return "Icon.Volume";
            if (name.Contains("Mouse")) return "Icon.Mouse";
            if (name.Contains("Time")) return "Icon.Clock";
            if (name.Contains("Printer")) return "Icon.Printer";
            if (name.Contains("Restore")) return "Icon.History";
            return "Icon.Wrench";
        }
        if (name.StartsWith("Tweak:", StringComparison.OrdinalIgnoreCase))
        {
            return ResolveTweakIconKey(name, null);
        }
        return "Icon.Terminal";
    }
}
