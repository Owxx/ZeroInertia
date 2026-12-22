using System.Diagnostics;

namespace SystemOptimizer.Services;

public sealed record LegacyPanelItem(
    string Id,
    string Name,
    string Description,
    string Target,
    string Arguments = "");

/// <summary>
/// Allowlisted launcher for the 14 classic Windows Control Panel and MMC applets from WinUtil.
/// Performs zero system mutations and rejects any non-allowlisted target.
/// </summary>
public static class LegacyPanelService
{
    public static IReadOnlyList<LegacyPanelItem> Panels { get; } =
    [
        new("control", "Control Panel", "Classic Windows Control Panel", "control.exe"),
        new("compmgmt", "Computer Management", "Disk Management, Services, Event Viewer, and Task Scheduler", "compmgmt.msc"),
        new("sysdm", "System Properties", "Computer name, hardware profiles, environment variables, and visual performance", "sysdm.cpl"),
        new("ncpa", "Network Connections", "Classic network adapter list and TCP/IP properties", "ncpa.cpl"),
        new("powercfg", "Power Options", "Classic Windows power plans and advanced power settings", "powercfg.cpl"),
        new("appwiz", "Programs & Features", "Classic Win32 Uninstall or Change a Program list", "appwiz.cpl"),
        new("mmsys", "Sound Settings", "Playback, Recording, Communications, and device properties", "mmsys.cpl"),
        new("main", "Mouse Properties", "Pointer speed, Enhance Pointer Precision, and button configuration", "main.cpl"),
        new("timedate", "Time & Date", "System clock, time zone, and internet time configuration", "timedate.cpl"),
        new("intl", "Region", "Date, time, number formats, and system locale", "intl.cpl"),
        new("printers", "Devices & Printers", "Classic Devices and Printers shell folder", "explorer.exe", "shell:::{A8A91A66-3A7D-4424-8D24-04E180695C7A}"),
        new("wscui", "Security & Maintenance", "Action Center, maintenance status, and reliability history", "wscui.cpl"),
        new("firewall", "Windows Firewall", "Windows Defender Firewall profiles and inbound/outbound status", "firewall.cpl"),
        new("rstrui", "System Restore", "Open Windows System Protection restore wizard", "rstrui.exe")
    ];

    private static readonly Dictionary<string, LegacyPanelItem> PanelsById =
        Panels.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);

    public static LegacyPanelItem? Find(string? id) =>
        !string.IsNullOrWhiteSpace(id) && PanelsById.TryGetValue(id, out var panel) ? panel : null;

    public static (bool Launched, string Message) Launch(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || !PanelsById.TryGetValue(id, out var panel))
            return (false, $"Unknown legacy Windows panel '{id}'. Only allowlisted built-in Windows panels are permitted.");

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = panel.Target,
                Arguments = panel.Arguments,
                UseShellExecute = true
            };
            using var _ = Process.Start(psi);
            return (true, $"Opened {panel.Name} ({panel.Target}).");
        }
        catch (Exception ex)
        {
            return (false, $"Could not open {panel.Name}: {ex.Message}");
        }
    }
}
