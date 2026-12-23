using System.IO;
using System.Text.Json;
using SystemOptimizer.Core.Recovery;
using SystemOptimizer.Services;

namespace SystemOptimizer.Core;

public class AppSettings
{
    public int SchemaVersion { get; set; } = 1;
    public bool HighContrastEnabled { get; set; }
    public bool MiniHudEnabled { get; set; }
    public bool MinimizeToTray { get; set; }
    public bool AllowOnlinePackageIcons { get; set; }

    /// <summary>Null until the user has answered the question about daily update checks.</summary>
    public bool? CheckForUpdates { get; set; }
    public DateTime? LastUpdateCheckUtc { get; set; }

    // Overlay Studio & In-Game Telemetry HUD preferences
    public string OverlayLayoutMode { get; set; } = "Simple"; // Simple | Complex | Strip
    public string OverlayPositionPreset { get; set; } = "TopRight"; // TopLeft | TopRight | BottomLeft | BottomRight
    public bool OverlayClickThrough { get; set; }
    public double OverlayOpacity { get; set; } = 0.88; // 0.0 (fully transparent borderless) .. 1.0
    public string OverlayBackdropStyle { get; set; } = "Glass"; // Glass | Card | Borderless
    public string OverlayAccentPreset { get; set; } = "Emerald"; // Emerald | Cyan | Amber | Crimson | White
    public double OverlayScale { get; set; } = 1.0; // 0.8 .. 1.4
    public bool OverlayUseFahrenheit { get; set; }
    public bool OverlayUseMegabytes { get; set; }
    public bool OverlayColorCodedLabels { get; set; } = true;
    public bool OverlayShowRingGauges { get; set; } = true;

    // Visible rows
    public bool OverlayShowFps { get; set; } = true;
    public bool OverlayShowOnePercentLow { get; set; } = true;
    public bool OverlayShowFrametimeGraph { get; set; } = true;
    public bool OverlayShowGpu { get; set; } = true;
    public bool OverlayShowVram { get; set; } = true;
    public bool OverlayShowCpu { get; set; } = true;
    public bool OverlayShowRam { get; set; } = true;
    public bool OverlayShowDiskNet { get; set; }
    public bool OverlayShowProcessName { get; set; } = true;

    // Complex mode detail columns
    public bool OverlayShowTemperatures { get; set; } = true;
    public bool OverlayShowUtilization { get; set; } = true;
    public bool OverlayShowClocks { get; set; } = true;
    public bool OverlayShowPower { get; set; } = true;

    public static void ResetOverlayDefaults(AppSettings s)
    {
        s.OverlayLayoutMode = "Simple";
        s.OverlayPositionPreset = "TopRight";
        s.OverlayClickThrough = false;
        s.OverlayOpacity = 0.88;
        s.OverlayBackdropStyle = "Glass";
        s.OverlayAccentPreset = "Emerald";
        s.OverlayScale = 1.0;
        s.OverlayUseFahrenheit = false;
        s.OverlayUseMegabytes = false;
        s.OverlayColorCodedLabels = true;
        s.OverlayShowRingGauges = true;
        s.OverlayShowFps = true;
        s.OverlayShowOnePercentLow = true;
        s.OverlayShowFrametimeGraph = true;
        s.OverlayShowGpu = true;
        s.OverlayShowVram = true;
        s.OverlayShowCpu = true;
        s.OverlayShowRam = true;
        s.OverlayShowDiskNet = false;
        s.OverlayShowProcessName = true;
        s.OverlayShowTemperatures = true;
        s.OverlayShowUtilization = true;
        s.OverlayShowClocks = true;
        s.OverlayShowPower = true;
    }
}

public static class UserSettings
{
    private static string SettingsFilePath => Path.Combine(SystemOptimizer.Core.AppPaths.RoamingData, "settings.json");
    private static readonly object SaveGate = new();
    private static readonly JsonSerializerOptions Options = new()
        { WriteIndented = true, MaxDepth = 8 };
    public static AppSettings Current { get; private set; } = new();
    public static string? PersistenceWarning { get; private set; }

    internal static void NormalizeOverlaySettings(AppSettings settings)
    {
        if (!double.IsFinite(settings.OverlayOpacity)) settings.OverlayOpacity = 0.88;
        else settings.OverlayOpacity = Math.Clamp(settings.OverlayOpacity, 0.0, 1.0);

        if (!double.IsFinite(settings.OverlayScale)) settings.OverlayScale = 1.0;
        else settings.OverlayScale = Math.Clamp(settings.OverlayScale, 0.8, 1.4);

        settings.OverlayLayoutMode = settings.OverlayLayoutMode?.Trim() switch
        {
            var m when string.Equals(m, "Simple", StringComparison.OrdinalIgnoreCase) => "Simple",
            var m when string.Equals(m, "Complex", StringComparison.OrdinalIgnoreCase) => "Complex",
            var m when string.Equals(m, "Strip", StringComparison.OrdinalIgnoreCase) => "Strip",
            var m when string.Equals(m, "TelemetryCard", StringComparison.OrdinalIgnoreCase) => "Complex",
            var m when string.Equals(m, "CompactBar", StringComparison.OrdinalIgnoreCase) => "Strip",
            var m when string.Equals(m, "EsportsMinimal", StringComparison.OrdinalIgnoreCase) => "Simple",
            _ => "Simple"
        };

        settings.OverlayPositionPreset = settings.OverlayPositionPreset?.Trim() switch
        {
            var p when string.Equals(p, "TopLeft", StringComparison.OrdinalIgnoreCase) => "TopLeft",
            var p when string.Equals(p, "BottomLeft", StringComparison.OrdinalIgnoreCase) => "BottomLeft",
            var p when string.Equals(p, "BottomRight", StringComparison.OrdinalIgnoreCase) => "BottomRight",
            _ => "TopRight"
        };

        settings.OverlayBackdropStyle = settings.OverlayBackdropStyle?.Trim() switch
        {
            var b when string.Equals(b, "Card", StringComparison.OrdinalIgnoreCase) => "Card",
            var b when string.Equals(b, "Borderless", StringComparison.OrdinalIgnoreCase) => "Borderless",
            _ => "Glass"
        };

        settings.OverlayAccentPreset = settings.OverlayAccentPreset?.Trim() switch
        {
            var a when string.Equals(a, "Cyan", StringComparison.OrdinalIgnoreCase) => "Cyan",
            var a when string.Equals(a, "Amber", StringComparison.OrdinalIgnoreCase) => "Amber",
            var a when string.Equals(a, "Crimson", StringComparison.OrdinalIgnoreCase) => "Crimson",
            var a when string.Equals(a, "White", StringComparison.OrdinalIgnoreCase) => "White",
            _ => "Emerald"
        };
    }

    internal static AppSettings Read(string path)
    {
        var settings = JsonSerializer.Deserialize<AppSettings>(LocalStorage.ReadBounded(path, 16384), Options)
            ?? throw new InvalidDataException("Empty preferences file.");
        if (settings.SchemaVersion != 1) throw new InvalidDataException("Unsupported preferences version.");
        NormalizeOverlaySettings(settings);
        return settings;
    }

    public static void Load()
    {
        PersistenceWarning = null;
        try
        {
            LocalStorage.ValidatePath(SettingsFilePath);
            Current = File.Exists(SettingsFilePath) ? Read(SettingsFilePath)
                : File.Exists(SettingsFilePath + ".previous") ? Read(SettingsFilePath + ".previous") : new();
        }
        catch (Exception error)
        {
            ErrorRouter.Report("UserSettings", "Load", error);
            Current = new();
            try
            {
                string previousPath = LocalStorage.ValidatePath(SettingsFilePath + ".previous");
                if (File.Exists(previousPath)) Current = Read(previousPath);
            }
            catch (Exception priorError) { ErrorRouter.Report("UserSettings", "Read previous", priorError); }
            PersistenceWarning = "Your saved preferences could not be read, so changes will not be saved. Reset app preferences to start a new file; the damaged one is kept. " + error.Message;
        }
    }

    private static FileStream AcquireSaveLease()
    {
        string lockPath = LocalStorage.ValidatePath(SettingsFilePath + ".lock");
        for (int attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (attempt < 9)
            {
                Thread.Sleep(25);
            }
        }
        return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    public static void ResetAllToDefaults()
    {
        Current.HighContrastEnabled = false;
        Current.MiniHudEnabled = false;
        Current.MinimizeToTray = false;
        Current.AllowOnlinePackageIcons = false;
        Current.CheckForUpdates = null;
        Current.LastUpdateCheckUtc = null;
        AppSettings.ResetOverlayDefaults(Current);
        Save(replaceUnreadable: true);
    }

    public static void Save() => Save(replaceUnreadable: false);

    private static void Save(bool replaceUnreadable)
    {
        lock (SaveGate)
        {
            try
            {
                LocalStorage.ValidatePath(SettingsFilePath);
                string directory = Path.GetDirectoryName(SettingsFilePath)!;
                Directory.CreateDirectory(directory);
                LocalStorage.ValidatePath(directory);
                using var lease = AcquireSaveLease();
                if (File.Exists(SettingsFilePath))
                {
                    try { _ = Read(SettingsFilePath); } // No silent overwrite of corrupt/future-version data.
                    catch (Exception) when (replaceUnreadable)
                    {
                        File.Move(SettingsFilePath, Path.Combine(directory, $"settings.corrupt-{DateTime.Now:yyyyMMdd_HHmmssfff}.json"));
                    }
                }
                if (Current.SchemaVersion != 1) throw new InvalidDataException("Unsupported preferences version.");
                LocalStorage.WriteAtomic(SettingsFilePath, JsonSerializer.SerializeToUtf8Bytes(Current, Options));
                PersistenceWarning = null;
            }
            catch (Exception error)
            {
                PersistenceWarning = "Preferences are changed in memory but were not saved: " + error.Message;
                ErrorRouter.Report("UserSettings", "Save", error);
            }
        }
    }
}
