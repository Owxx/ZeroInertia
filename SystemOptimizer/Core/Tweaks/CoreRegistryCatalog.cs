using Microsoft.Win32;
using SystemOptimizer.Core.RegistryOperations;

namespace SystemOptimizer.Core.Tweaks;

/// <summary>
/// Core Zero Inertia pure-registry tweaks migrated onto MultiRegistryExecutor and durable RecoveryStore.
/// </summary>
public static class CoreRegistryCatalog
{
    private static RegistryValueTarget DWord(RegistryHive hive, string subKey, string name, int value) =>
        new(hive, subKey, name, new(RegistryValueKind.DWord, Number: value));

    private static RegistryValueTarget Str(RegistryHive hive, string subKey, string name, string value) =>
        new(hive, subKey, name, new(RegistryValueKind.String, Text: value));

    public static RegistryTweakSpec DisableCopilotRecallSpec { get; } = new(
        ActionId: "core.disable-copilot-recall",
        Name: "Kill Copilot & Recall",
        Description: "Turns off Recall snapshots and the older built-in Windows Copilot by policy. The current Copilot is a normal app and is not affected; uninstall it to remove it.",
        Category: "Privacy & Debloat",
        RiskLevel: RiskTier.Safe,
        IsSecuritySensitive: false,
        Targets:
        [
            DWord(RegistryHive.CurrentUser, @"Software\Policies\Microsoft\Windows\WindowsCopilot", "TurnOffWindowsCopilot", 1),
            DWord(RegistryHive.LocalMachine, @"Software\Policies\Microsoft\Windows\WindowsCopilot", "TurnOffWindowsCopilot", 1),
            DWord(RegistryHive.CurrentUser, @"Software\Policies\Microsoft\Windows\WindowsAI", "DisableAIDataAnalysis", 1),
            DWord(RegistryHive.LocalMachine, @"Software\Policies\Microsoft\Windows\WindowsAI", "DisableAIDataAnalysis", 1)
        ],
        Presets: []);

    public static RegistryTweakSpec PauseWindowsUpdatesSpec { get; } = new(
        ActionId: "core.pause-windows-updates",
        Name: "Pause Windows Updates",
        Description: "Delays feature updates by 365 days and quality updates by 30 days. Updates still install after that. Microsoft documents these policies for Pro, Enterprise and Education; Windows Home may ignore them.",
        Category: "Windows Updates",
        RiskLevel: RiskTier.Advanced,
        IsSecuritySensitive: true,
        Targets:
        [
            DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate", "DeferFeatureUpdates", 1),
            DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate", "DeferFeatureUpdatesPeriodInDays", 365),
            DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate", "DeferQualityUpdates", 1),
            DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate", "DeferQualityUpdatesPeriodInDays", 30)
        ],
        Presets: [],
        RequiresRestart: true);

    public static RegistryTweakSpec TaskbarClutterSpec { get; } = new(
        ActionId: "core.disable-taskbar-clutter",
        Name: "Disable Taskbar Clutter",
        Description: "Turns off Widgets and web suggestions in Windows Search by policy. Copilot has its own setting: Kill Copilot & Recall.",
        Category: "Shell",
        RiskLevel: RiskTier.Safe,
        IsSecuritySensitive: false,
        Targets:
        [
            // Windows protects the Explorer\Advanced\TaskbarDa switch from other programs; this is the documented policy.
            DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Dsh", "AllowNewsAndInterests", 0),
            DWord(RegistryHive.CurrentUser, @"Software\Policies\Microsoft\Windows\Explorer", "DisableSearchBoxSuggestions", 1)
        ],
        Presets: [],
        BroadcastShellChange: true,
        RequiresRestart: true);

    /// <summary>
    /// OptimizeVisualEffectsTweak applies "winutil.visual-effects-performance", which owns these values. The
    /// targets here stay as they are so records made by older versions can still be restored.
    /// </summary>
    public static RegistryTweakSpec OptimizeVisualEffectsSpec { get; } = new(
        ActionId: "core.optimize-visual-effects",
        Name: "Optimize Visual Effects",
        Description: "Turns off window animations, menu fades, shadows and other effects. Transparency is not changed. Same setting as Visual Effects: Best Performance.",
        Category: "Performance",
        RiskLevel: RiskTier.Safe,
        IsSecuritySensitive: false,
        Targets:
        [
            DWord(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\VisualEffects", "VisualFXSetting", 2),
            Str(RegistryHive.CurrentUser, @"Control Panel\Desktop\WindowMetrics", "MinAnimate", "0")
        ],
        Presets: [],
        BroadcastShellChange: true);

    public static RegistryTweakSpec DisableStickyKeysSpec { get; } = new(
        ActionId: "core.disable-sticky-keys",
        Name: "Disable Sticky Keys",
        Description: "Stops the Sticky Keys prompt when Shift is pressed five times. Takes effect after you sign in again.",
        Category: "Shell",
        RiskLevel: RiskTier.Safe,
        IsSecuritySensitive: false,
        Targets:
        [
            Str(RegistryHive.CurrentUser, @"Control Panel\Accessibility\StickyKeys", "Flags", "506")
        ],
        Presets: [],
        RequiresRestart: true);

    public static RegistryTweakSpec EdgeBackgroundSpec { get; } = new(
        ActionId: "core.edge-background-killer",
        Name: "Edge Background Killer",
        Description: "Stops Edge from preloading at sign-in and from running in the background after its windows are closed.",
        Category: "Privacy & Debloat",
        RiskLevel: RiskTier.Safe,
        IsSecuritySensitive: false,
        Targets:
        [
            DWord(RegistryHive.CurrentUser, @"SOFTWARE\Policies\Microsoft\Edge", "BackgroundModeEnabled", 0),
            DWord(RegistryHive.CurrentUser, @"SOFTWARE\Policies\Microsoft\Edge", "StartupBoostEnabled", 0),
            DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "BackgroundModeEnabled", 0),
            DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "StartupBoostEnabled", 0)
        ],
        Presets: []);

    public static RegistryTweakSpec StartupAppsSpec { get; } = new(
        ActionId: "core.startup-apps-delay",
        Name: "Startup Apps Manager",
        Description: "Removes the short delay Windows adds before it starts your startup apps. It does not choose which apps start; use Task Manager for that.",
        Category: "Performance",
        RiskLevel: RiskTier.Safe,
        IsSecuritySensitive: false,
        Targets:
        [
            DWord(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Serialize", "StartupDelayInMSec", 0)
        ],
        Presets: []);

    public static RegistryTweakSpec AudioLatencySpec { get; } = new(
        ActionId: "core.audio-latency",
        Name: "Audio Latency Stripper",
        Description: "Turns off Windows' protected audio process, which lets unsigned audio drivers and effects load. It does not lower latency by itself and can stop DRM-protected audio from playing.",
        Category: "Audio",
        RiskLevel: RiskTier.Advanced,
        IsSecuritySensitive: true,
        Targets:
        [
            DWord(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Audio", "DisableProtectedAudioDG", 1)
        ],
        Presets: [],
        RequiresRestart: true);

    public static RegistryTweakSpec AutoGameSpec { get; } = new(
        ActionId: "core.auto-game-mode",
        Name: "Auto-Game Detector",
        Description: "Turns on Windows' own Game Mode, which is already on by default. Useful only if it was turned off in Settings.",
        Category: "Power & Gaming",
        RiskLevel: RiskTier.Safe,
        IsSecuritySensitive: false,
        Targets:
        [
            DWord(RegistryHive.CurrentUser, @"Software\Microsoft\GameBar", "AllowAutoGameMode", 1),
            DWord(RegistryHive.CurrentUser, @"Software\Microsoft\GameBar", "AutoGameModeEnabled", 1) // the switch in Settings
        ],
        Presets: []);

    public static IReadOnlyList<RegistryTweakSpec> AllSpecs { get; } =
    [
        DisableCopilotRecallSpec,
        PauseWindowsUpdatesSpec,
        TaskbarClutterSpec,
        OptimizeVisualEffectsSpec,
        DisableStickyKeysSpec,
        EdgeBackgroundSpec,
        StartupAppsSpec,
        AudioLatencySpec,
        AutoGameSpec
    ];

    private static readonly Dictionary<string, RegistryTweakSpec> SpecsById =
        AllSpecs.ToDictionary(s => s.ActionId, StringComparer.OrdinalIgnoreCase);

    public static RegistryTweakSpec? FindByActionId(string actionId) =>
        SpecsById.TryGetValue(actionId, out var spec) ? spec : null;

    public static RegistryTweakSpec? FindAnyRegisteredSpec(string actionId) =>
        FindByActionId(actionId) ?? WinUtilCatalog.FindByActionId(actionId);
}
