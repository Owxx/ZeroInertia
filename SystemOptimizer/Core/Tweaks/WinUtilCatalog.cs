using Microsoft.Win32;
using SystemOptimizer.Core.RegistryOperations;

namespace SystemOptimizer.Core.Tweaks;

public sealed class WinUtilRegistryTweakAction(RegistryTweakSpec spec, RegistryTweakSpec? owner = null)
    : RecoverableRegistryTweakAction(spec, owner);

/// <summary>
/// Offline-safe, pure-registry tweaks, preference toggles, Windows Update policies, and presets
/// ported from Chris Titus Tech WinUtil (v26.11.13) onto ZeroInertia's durable recovery architecture.
/// </summary>
public static class WinUtilCatalog
{
    public const string CategoryEssential = "WinUtil Essential";
    public const string CategoryAdvanced = "WinUtil Advanced";
    public const string CategoryPreferences = "Preferences";
    public const string CategoryUpdates = "Windows Updates";

    private static RegistryValueTarget DWord(RegistryHive hive, string subKey, string name, int value) =>
        new(hive, subKey, name, new(RegistryValueKind.DWord, Number: value));

    private static RegistryValueTarget QWord(RegistryHive hive, string subKey, string name, long value) =>
        new(hive, subKey, name, new(RegistryValueKind.QWord, Number: value));

    private static RegistryValueTarget Str(RegistryHive hive, string subKey, string name, string value) =>
        new(hive, subKey, name, new(RegistryValueKind.String, Text: value));

    private static RegistryValueTarget Bin(RegistryHive hive, string subKey, string name, byte[] bytes) =>
        new(hive, subKey, name, new(RegistryValueKind.Binary, Bytes: bytes));

    private static RegistryValueTarget DeleteVal(RegistryHive hive, string subKey, string name) =>
        new(hive, subKey, name, null);

    public static IReadOnlyList<RegistryTweakSpec> AllSpecs { get; } =
    [
        // ═══════════════════════════════════════════════════════════════
        // ESSENTIAL TWEAKS (7 pure-registry items from WinUtil v26.11.13)
        // ═══════════════════════════════════════════════════════════════
        new(
            ActionId: "winutil.activity-history",
            Name: "Disable Activity History",
            Description: "Stops Windows from publishing or uploading user activities while preserving clipboard history.",
            Category: CategoryEssential,
            RiskLevel: RiskTier.Safe,
            IsSecuritySensitive: false,
            Targets:
            [
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\System", "EnableActivityFeed", 1),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\System", "PublishUserActivities", 0),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\System", "UploadUserActivities", 0)
            ],
            Presets: ["Standard", "Advanced"]),

        new(
            ActionId: "winutil.consumer-features",
            Name: "Disable Consumer Features",
            Description: "Stops promoted app installs and reduces app suggestions. Microsoft documents this policy for Enterprise and Education; other editions may ignore it.",
            Category: CategoryEssential,
            RiskLevel: RiskTier.Safe,
            IsSecuritySensitive: false,
            Targets:
            [
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\CloudContent", "DisableWindowsConsumerFeatures", 1)
            ],
            Presets: ["Minimal", "Standard", "Advanced"]),

        new(
            ActionId: "winutil.delivery-optimization",
            Name: "Disable Delivery Optimization P2P",
            Description: "Stops Windows from using your bandwidth to upload updates to other PCs on the internet or local network.",
            Category: CategoryEssential,
            RiskLevel: RiskTier.Safe,
            IsSecuritySensitive: false,
            Targets:
            [
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\DeliveryOptimization", "DODownloadMode", 0)
            ],
            Presets: ["Standard", "Advanced"]),

        new(
            ActionId: "winutil.end-task-taskbar",
            Name: "Enable End Task on Taskbar",
            Description: "Enables the 'End task' option when right-clicking an application icon on the Windows 11 taskbar.",
            Category: CategoryEssential,
            RiskLevel: RiskTier.Safe,
            IsSecuritySensitive: false,
            Targets:
            [
                DWord(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced\TaskbarDeveloperSettings", "TaskbarEndTask", 1)
            ],
            Presets: ["Standard", "Advanced"],
            MinWindowsBuild: 22000),

        new(
            ActionId: "winutil.wpbt-disable",
            Name: "Disable Windows Platform Binary Table (WPBT)",
            Description: "Prevents OEM firmware from executing boot-time binaries or force-installing vendor software without user consent.",
            Category: CategoryEssential,
            RiskLevel: RiskTier.Advanced,
            IsSecuritySensitive: true,
            Targets:
            [
                DWord(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Session Manager", "DisableWpbtExecution", 1)
            ],
            Presets: ["Minimal", "Standard", "Advanced"],
            RequiresRestart: true),

        new(
            ActionId: "winutil.device-metadata",
            Name: "Prevent Device Companion Apps",
            Description: "Prevents Windows from automatically downloading companion apps and ads when plugging in hardware devices.",
            Category: CategoryEssential,
            RiskLevel: RiskTier.Safe,
            IsSecuritySensitive: false,
            Targets:
            [
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\Device Metadata", "PreventDeviceMetadataFromNetwork", 1)
            ],
            Presets: ["Standard", "Advanced"]),

        new(
            ActionId: "winutil.revert-start-menu",
            Name: "Restore Previous Start Menu Layout",
            Description: "Restores the previous Start Menu layout override on eligible Windows 11 builds.",
            Category: CategoryEssential,
            RiskLevel: RiskTier.Safe,
            IsSecuritySensitive: false,
            Targets:
            [
                DWord(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\FeatureManagement\Overrides\8\3036241548", "EnabledState", 1)
            ],
            Presets: ["Advanced"],
            RequiresRestart: true,
            MinWindowsBuild: 22000),

        // ═══════════════════════════════════════════════════════════════
        // ADVANCED REGISTRY TWEAKS (10 pure-registry items from WinUtil)
        // ═══════════════════════════════════════════════════════════════
        new(
            ActionId: "winutil.edge-debloat",
            Name: "Microsoft Edge Policy Debloat",
            Description: "Applies 17 enterprise Edge policies disabling telemetry, shopping assistant, rewards, recommendations, and first-run prompts.",
            Category: CategoryAdvanced,
            RiskLevel: RiskTier.Advanced,
            IsSecuritySensitive: false,
            Targets:
            [
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\EdgeUpdate", "CreateDesktopShortcutDefault", 0),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "PersonalizationReportingEnabled", 0),
                Str(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge\ExtensionInstallBlocklist", "1", "ofefcgjbeghpigppfmkologfjadafddi"),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "ShowRecommendationsEnabled", 0),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "HideFirstRunExperience", 1),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "UserFeedbackAllowed", 0),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "ConfigureDoNotTrack", 1),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "AlternateErrorPagesEnabled", 0),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "EdgeCollectionsEnabled", 0),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "EdgeShoppingAssistantEnabled", 0),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "MicrosoftEdgeInsiderPromotionEnabled", 0),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "ShowMicrosoftRewards", 0),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "WebWidgetAllowed", 0),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "DiagnosticData", 0),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "EdgeAssetDeliveryServiceEnabled", 0),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "WalletDonationEnabled", 0),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "DefaultBrowserSettingsCampaignEnabled", 0)
            ],
            Presets: ["Advanced"]),

        new(
            ActionId: "winutil.brave-debloat",
            Name: "Brave Browser Policy Debloat",
            Description: "Applies 12 enterprise Brave policies disabling Rewards, Leo AI, Crypto Wallet, VPN, Talk, News, Tor, and telemetry.",
            Category: CategoryAdvanced,
            RiskLevel: RiskTier.Safe,
            IsSecuritySensitive: false,
            Targets:
            [
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\BraveSoftware\Brave", "BraveRewardsDisabled", 1),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\BraveSoftware\Brave", "BraveWalletDisabled", 1),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\BraveSoftware\Brave", "BraveVPNDisabled", 1),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\BraveSoftware\Brave", "BraveAIChatEnabled", 0),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\BraveSoftware\Brave", "BraveStatsPingEnabled", 0),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\BraveSoftware\Brave", "BraveNewsDisabled", 1),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\BraveSoftware\Brave", "BraveTalkDisabled", 1),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\BraveSoftware\Brave", "TorDisabled", 1),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\BraveSoftware\Brave", "BraveP3AEnabled", 0),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\BraveSoftware\Brave", "UrlKeyedAnonymizedDataCollectionEnabled", 0),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\BraveSoftware\Brave", "SafeBrowsingExtendedReportingEnabled", 0),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\BraveSoftware\Brave", "MetricsReportingEnabled", 0)
            ],
            Presets: []),

        new(
            ActionId: "winutil.explorer-home-gallery",
            Name: "Disable Explorer Home & Gallery",
            Description: "Hides Home and Gallery from File Explorer navigation pane and sets 'This PC' as default launch location.",
            Category: CategoryAdvanced,
            RiskLevel: RiskTier.Safe,
            IsSecuritySensitive: false,
            Targets:
            [
                DWord(RegistryHive.CurrentUser, @"Software\Classes\CLSID\{f874310e-b6b7-47dc-bc84-b9e6b38f5903}", "System.IsPinnedToNameSpaceTree", 0),
                DWord(RegistryHive.CurrentUser, @"Software\Classes\CLSID\{e88865ea-0e1c-4e20-9aa6-edcd0212c87c}", "System.IsPinnedToNameSpaceTree", 0),
                DWord(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "LaunchTo", 1)
            ],
            Presets: ["Advanced"],
            BroadcastShellChange: true),

        new(
            ActionId: "winutil.storage-sense-disable",
            Name: "Disable Storage Sense",
            Description: "Disables automatic background temporary file deletion by Windows Storage Sense.",
            Category: CategoryAdvanced,
            RiskLevel: RiskTier.Safe,
            IsSecuritySensitive: false,
            Targets:
            [
                DWord(RegistryHive.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\StorageSense\Parameters\StoragePolicy", "01", 0)
            ],
            Presets: []),

        new(
            ActionId: "winutil.notifications-disable",
            Name: "Disable Notifications & Calendar Tray",
            Description: "Disables Windows Notification Center and toast notifications (including tray calendar flyout).",
            Category: CategoryAdvanced,
            RiskLevel: RiskTier.Advanced,
            IsSecuritySensitive: false,
            Targets:
            [
                DWord(RegistryHive.CurrentUser, @"Software\Policies\Microsoft\Windows\Explorer", "DisableNotificationCenter", 1),
                DWord(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\PushNotifications", "ToastEnabled", 0)
            ],
            Presets: [],
            RequiresRestart: true),

        new(
            ActionId: "winutil.prefer-ipv4",
            Name: "Prefer IPv4 Over IPv6",
            Description: "Sets Tcpip6 DisabledComponents=32 to prefer IPv4 over IPv6 on networks where IPv6 is unconfigured.",
            Category: CategoryAdvanced,
            RiskLevel: RiskTier.Advanced,
            IsSecuritySensitive: false,
            Targets:
            [
                DWord(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters", "DisabledComponents", 32)
            ],
            Presets: [],
            RequiresRestart: true),

        new(
            ActionId: "winutil.background-apps-disable",
            Name: "Disable UWP Background Apps",
            Description: "Asks Windows to stop Microsoft Store apps from running in the background. Works on Windows 10; Windows 11 manages this for each app in Settings and may ignore it.",
            Category: CategoryAdvanced,
            RiskLevel: RiskTier.Safe,
            IsSecuritySensitive: false,
            Targets:
            [
                DWord(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications", "GlobalUserDisabled", 1)
            ],
            Presets: ["Advanced"]),

        new(
            ActionId: "winutil.utc-time",
            Name: "Set Hardware Clock to UTC",
            Description: "Sets RealTimeIsUniversal=1 for dual-boot systems with Linux so BIOS clock stays in UTC.",
            Category: CategoryAdvanced,
            RiskLevel: RiskTier.Advanced,
            IsSecuritySensitive: false,
            Targets:
            [
                QWord(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\TimeZoneInformation", "RealTimeIsUniversal", 1)
            ],
            Presets: [],
            RequiresRestart: true),

        new(
            ActionId: "winutil.unsigned-rdp-warnings",
            Name: "Disable Unsigned RDP File Warnings",
            Description: "Disables security prompts when launching unsigned .rdp connection files.",
            Category: CategoryAdvanced,
            RiskLevel: RiskTier.Advanced,
            IsSecuritySensitive: true,
            Targets:
            [
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services\Client", "RedirectionWarningDialogVersion", 1),
                DWord(RegistryHive.CurrentUser, @"SOFTWARE\Microsoft\Terminal Server Client", "RdpLaunchConsentAccepted", 1)
            ],
            Presets: []),

        new(
            ActionId: "winutil.visual-effects-performance",
            Name: "Visual Effects: Best Performance",
            Description: "Turns off window animations, menu fades, shadows, Peek and content while dragging, and hides the taskbar Chat button. Transparency is not changed.",
            Category: CategoryAdvanced,
            RiskLevel: RiskTier.Safe,
            IsSecuritySensitive: false,
            Targets:
            [
                Str(RegistryHive.CurrentUser, @"Control Panel\Desktop", "DragFullWindows", "0"),
                Str(RegistryHive.CurrentUser, @"Control Panel\Desktop", "MenuShowDelay", "200"),
                Str(RegistryHive.CurrentUser, @"Control Panel\Desktop\WindowMetrics", "MinAnimate", "0"),
                Str(RegistryHive.CurrentUser, @"Control Panel\Keyboard", "KeyboardDelay", "0"),
                DWord(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "ListviewAlphaSelect", 0),
                DWord(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "ListviewShadow", 0),
                DWord(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarAnimations", 0),
                DWord(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\VisualEffects", "VisualFXSetting", 3),
                DWord(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\DWM", "EnableAeroPeek", 0),
                DWord(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarMn", 0),
                Bin(RegistryHive.CurrentUser, @"Control Panel\Desktop", "UserPreferencesMask", [144, 18, 3, 128, 16, 0, 0, 0])
            ],
            Presets: [],
            BroadcastShellChange: true,
            RequiresRestart: true),

        // ═══════════════════════════════════════════════════════════════
        // CUSTOMIZE PREFERENCES (24 live-state registry preferences)
        // ═══════════════════════════════════════════════════════════════
        new(
            ActionId: "winutil.pref.bsod-verbose",
            Name: "BSoD Verbose Mode",
            Description: "Displays detailed stop code parameters on Blue Screen errors and hides the emoticon.",
            Category: CategoryPreferences,
            RiskLevel: RiskTier.Safe,
            IsSecuritySensitive: false,
            Targets:
            [
                DWord(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\CrashControl", "DisplayParameters", 1),
                DWord(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\CrashControl", "DisableEmoticon", 1)
            ],
            Presets: []),

        new(
            ActionId: "winutil.pref.battery-percentage",
            Name: "System Tray Battery Percentage",
            Description: "Shows numeric battery percentage next to the taskbar battery icon on supported Windows 11 builds.",
            Category: CategoryPreferences,
            RiskLevel: RiskTier.Safe,
            IsSecuritySensitive: false,
            Targets:
            [
                DWord(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "IsBatteryPercentageEnabled", 1)
            ],
            Presets: [],
            BroadcastShellChange: true),

        new(
            ActionId: "winutil.pref.dark-mode",
            Name: "Dark Theme for Windows",
            Description: "Enables Windows Dark Mode across both system shell and applications.",
            Category: CategoryPreferences,
            RiskLevel: RiskTier.Safe,
            IsSecuritySensitive: false,
            Targets:
            [
                DWord(RegistryHive.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 0),
                DWord(RegistryHive.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", 0)
            ],
            Presets: [],
            BroadcastShellChange: true),

        new(
            ActionId: "winutil.pref.show-file-extensions",
            Name: "Show File Explorer Extensions",
            Description: "Displays full file extensions (.exe, .dll, .json) in File Explorer.",
            Category: CategoryPreferences,
            RiskLevel: RiskTier.Safe,
            IsSecuritySensitive: false,
            Targets:
            [
                DWord(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "HideFileExt", 0)
            ],
            Presets: [],
            BroadcastShellChange: true),

        new(
            ActionId: "winutil.pref.show-hidden-files",
            Name: "Show Hidden Files in Explorer",
            Description: "Reveals hidden files and folders inside File Explorer.",
            Category: CategoryPreferences,
            RiskLevel: RiskTier.Safe,
            IsSecuritySensitive: false,
            Targets:
            [
                DWord(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "Hidden", 1)
            ],
            Presets: [],
            BroadcastShellChange: true),

        new(
            ActionId: "winutil.pref.verbose-logon",
            Name: "Verbose Logon Status Messages",
            Description: "Shows detailed service and policy status messages during Windows startup and shutdown.",
            Category: CategoryPreferences,
            RiskLevel: RiskTier.Safe,
            IsSecuritySensitive: false,
            Targets:
            [
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "VerboseStatus", 1)
            ],
            Presets: []),

        new(
            ActionId: "winutil.pref.new-outlook-block",
            Name: "Block New Outlook Auto-Migration",
            Description: "Disables automatic migration to New Outlook and hides the New Outlook toggle in classic Outlook.",
            Category: CategoryPreferences,
            RiskLevel: RiskTier.Safe,
            IsSecuritySensitive: false,
            Targets:
            [
                DWord(RegistryHive.CurrentUser, @"SOFTWARE\Microsoft\Office\16.0\Outlook\Preferences", "UseNewOutlook", 0),
                DWord(RegistryHive.CurrentUser, @"Software\Microsoft\Office\16.0\Outlook\Options\General", "HideNewOutlookToggle", 1),
                DWord(RegistryHive.CurrentUser, @"Software\Policies\Microsoft\Office\16.0\Outlook\Options\General", "DoNewOutlookAutoMigration", 0),
                DWord(RegistryHive.CurrentUser, @"Software\Policies\Microsoft\Office\16.0\Outlook\Preferences", "NewOutlookMigrationUserSetting", 0)
            ],
            Presets: []),

        new(
            ActionId: "winutil.pref.always-show-scrollbars",
            Name: "Scrollbars Always Visible",
            Description: "Disables dynamic auto-hiding scrollbars in modern Windows apps and Settings.",
            Category: CategoryPreferences,
            RiskLevel: RiskTier.Safe,
            IsSecuritySensitive: false,
            Targets:
            [
                DWord(RegistryHive.CurrentUser, @"Control Panel\Accessibility", "DynamicScrollbars", 0)
            ],
            Presets: []),

        new(
            ActionId: "winutil.pref.disable-mpo",
            Name: "Disable Multiplane Overlay (MPO)",
            Description: "Sets DWM OverlayTestMode=5 to work around MPO stuttering, flicker, or black-screen GPU driver issues.",
            Category: CategoryPreferences,
            RiskLevel: RiskTier.Advanced,
            IsSecuritySensitive: false,
            Targets:
            [
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\Dwm", "OverlayTestMode", 5)
            ],
            Presets: [],
            RequiresRestart: true),

        new(
            ActionId: "winutil.pref.disable-mouse-accel",
            Name: "Disable Mouse Acceleration",
            Description: "Disables Enhanced Pointer Precision (MouseSpeed=0, thresholds=0) for 1:1 linear cursor movement.",
            Category: CategoryPreferences,
            RiskLevel: RiskTier.Safe,
            IsSecuritySensitive: false,
            Targets:
            [
                Str(RegistryHive.CurrentUser, @"Control Panel\Mouse", "MouseSpeed", "0"),
                Str(RegistryHive.CurrentUser, @"Control Panel\Mouse", "MouseThreshold1", "0"),
                Str(RegistryHive.CurrentUser, @"Control Panel\Mouse", "MouseThreshold2", "0")
            ],
            Presets: [],
            RequiresRestart: true),

        new(
            ActionId: "winutil.pref.numlock-startup",
            Name: "Enable Num Lock on Startup",
            Description: "Turns Num Lock ON automatically on the Windows sign-in screen and user profile.",
            Category: CategoryPreferences,
            RiskLevel: RiskTier.Safe,
            IsSecuritySensitive: false,
            Targets:
            [
                Str(RegistryHive.Users, @".Default\Control Panel\Keyboard", "InitialKeyboardIndicators", "2"),
                Str(RegistryHive.CurrentUser, @"Control Panel\Keyboard", "InitialKeyboardIndicators", "2")
            ],
            Presets: []),

        new(
            ActionId: "winutil.pref.disable-window-snapping",
            Name: "Disable Window Snapping",
            Description: "Disables Aero Snap automatic window arrangement when dragging windows to screen edges.",
            Category: CategoryPreferences,
            RiskLevel: RiskTier.Safe,
            IsSecuritySensitive: false,
            Targets:
            [
                Str(RegistryHive.CurrentUser, @"Control Panel\Desktop", "WindowArrangementActive", "0")
            ],
            Presets: [],
            RequiresRestart: true),

        new(
            ActionId: "winutil.pref.s0-standby-disconnect",
            Name: "Disable S0 Sleep Network Connectivity",
            Description: "Stops network activity during S0 Modern Standby low-power idle on AC power.",
            Category: CategoryPreferences,
            RiskLevel: RiskTier.Safe,
            IsSecuritySensitive: false,
            Targets:
            [
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Power\PowerSettings\f15576e8-98b7-4186-b944-eafa664402d9", "ACSettingIndex", 0)
            ],
            Presets: []),

        new(
            ActionId: "winutil.pref.s3-sleep",
            Name: "Enable S3 Sleep (Disable Modern Standby)",
            Description: "Sets PlatformAoAcOverride=0 to prefer traditional S3 sleep where firmware supports it.",
            Category: CategoryPreferences,
            RiskLevel: RiskTier.Advanced,
            IsSecuritySensitive: false,
            Targets:
            [
                DWord(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Power", "PlatformAoAcOverride", 0)
            ],
            Presets: [],
            RequiresRestart: true),

        new(
            ActionId: "winutil.pref.hide-settings-home",
            Name: "Hide Windows Settings Home Page",
            Description: "Hides the promotional Home tab in the Windows Settings app.",
            Category: CategoryPreferences,
            RiskLevel: RiskTier.Safe,
            IsSecuritySensitive: false,
            Targets:
            [
                Str(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer", "SettingsPageVisibility", "hide:home")
            ],
            Presets: []),

        new(
            ActionId: "winutil.pref.disable-bing-search",
            Name: "Disable Start Menu Bing Search",
            Description: "Turns off Bing results in Start menu search on Windows 10 and early Windows 11. Newer Windows 11 versions need the search policy in Disable Taskbar Clutter.",
            Category: CategoryPreferences,
            RiskLevel: RiskTier.Safe,
            IsSecuritySensitive: false,
            Targets:
            [
                DWord(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Search", "BingSearchEnabled", 0)
            ],
            Presets: ["Standard", "Advanced"]),

        new(
            ActionId: "winutil.pref.disable-logon-blur",
            Name: "Disable Logon Screen Acrylic Blur",
            Description: "Keeps the Windows sign-in background sharp instead of applying acrylic blur.",
            Category: CategoryPreferences,
            RiskLevel: RiskTier.Safe,
            IsSecuritySensitive: false,
            Targets:
            [
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\System", "DisableAcrylicBackgroundOnLogon", 1)
            ],
            Presets: []),

        new(
            ActionId: "winutil.pref.disable-lockscreen",
            Name: "Disable Lock Screen",
            Description: "Skips the Lock Screen curtain and goes directly to the sign-in screen on boot and wake.",
            Category: CategoryPreferences,
            RiskLevel: RiskTier.Safe,
            IsSecuritySensitive: false,
            Targets:
            [
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\Personalization", "NoLockScreen", 1)
            ],
            Presets: []),

        new(
            ActionId: "winutil.pref.hide-start-recommendations",
            Name: "Hide Start Menu Recommendations",
            Description: "Hides the Recommended section in the Windows 11 Start Menu (note: may also affect Lock Screen Spotlight).",
            Category: CategoryPreferences,
            RiskLevel: RiskTier.Safe,
            IsSecuritySensitive: false,
            Targets:
            [
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\PolicyManager\current\device\Start", "HideRecommendedSection", 1),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\PolicyManager\current\device\Education", "IsEducationEnvironment", 1),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\Explorer", "HideRecommendedSection", 1)
            ],
            Presets: [],
            BroadcastShellChange: true),

        new(
            ActionId: "winutil.pref.disable-sticky-keys",
            Name: "Disable Sticky Keys Shortcut",
            Description: "Stops the Sticky Keys prompt when Shift is pressed five times. Same setting as Disable Sticky Keys. Takes effect after you sign in again.",
            Category: CategoryPreferences,
            RiskLevel: RiskTier.Safe,
            IsSecuritySensitive: false,
            Targets:
            [
                Str(RegistryHive.CurrentUser, @"Control Panel\Accessibility\StickyKeys", "Flags", "506")
            ],
            Presets: [],
            RequiresRestart: true),

        new(
            ActionId: "winutil.pref.taskbar-align-left",
            Name: "Taskbar Left Alignment",
            Description: "Aligns Windows 11 taskbar icons to the left edge instead of center.",
            Category: CategoryPreferences,
            RiskLevel: RiskTier.Safe,
            IsSecuritySensitive: false,
            Targets:
            [
                DWord(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarAl", 0)
            ],
            Presets: [],
            BroadcastShellChange: true,
            MinWindowsBuild: 22000),

        new(
            ActionId: "winutil.pref.hide-taskbar-search",
            Name: "Hide Taskbar Search Icon",
            Description: "Hides the Search box/icon from the Windows taskbar.",
            Category: CategoryPreferences,
            RiskLevel: RiskTier.Safe,
            IsSecuritySensitive: false,
            Targets:
            [
                DWord(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Search", "SearchboxTaskbarMode", 0)
            ],
            Presets: []),

        new(
            ActionId: "winutil.pref.hide-task-view",
            Name: "Hide Taskbar Task View Icon",
            Description: "Hides the Task View button from the Windows taskbar.",
            Category: CategoryPreferences,
            RiskLevel: RiskTier.Safe,
            IsSecuritySensitive: false,
            Targets:
            [
                DWord(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "ShowTaskViewButton", 0)
            ],
            Presets: []),

        new(
            ActionId: "winutil.pref.enable-long-paths",
            Name: "Enable NTFS Long Paths (>260 chars)",
            Description: "Removes the legacy MAX_PATH (260 character) file path limit for Win32 applications.",
            Category: CategoryPreferences,
            RiskLevel: RiskTier.Safe,
            IsSecuritySensitive: false,
            Targets:
            [
                DWord(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\FileSystem", "LongPathsEnabled", 1)
            ],
            Presets: []),

        // ═══════════════════════════════════════════════════════════════
        // WINDOWS UPDATE POLICIES (WinUtil Security Mode & Disable Policy)
        // ═══════════════════════════════════════════════════════════════
        new(
            ActionId: "winutil.updates.security",
            Name: "Windows Updates: Security Mode (Recommended)",
            Description: "Defers feature updates by 365 days and quality updates by 4 days, excludes driver updates, and asks before installing. Microsoft documents deferral for Pro, Enterprise and Education; Windows Home may ignore it.",
            Category: CategoryUpdates,
            RiskLevel: RiskTier.Advanced,
            IsSecuritySensitive: true,
            Targets:
            [
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\DriverSearching", "DontPromptForWindowsUpdate", 1),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\DriverSearching", "DontSearchWindowsUpdate", 1),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\DriverSearching", "DriverUpdateWizardWuSearchEnabled", 0),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate", "ExcludeWUDriversInQualityUpdate", 1),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate", "DeferFeatureUpdates", 1),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate", "DeferFeatureUpdatesPeriodInDays", 365),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate", "DeferQualityUpdates", 1),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate", "DeferQualityUpdatesPeriodInDays", 4),
                DeleteVal(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU", "NoAutoUpdate"),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU", "AUOptions", 3),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU", "AUPowerManagement", 0)
            ],
            Presets: [],
            RequiresRestart: true),

        new(
            ActionId: "winutil.updates.disable-policy",
            Name: "Windows Updates: Disable Auto-Update Policy",
            Description: "Turns off automatic updates by policy, so security fixes no longer install by themselves. Not recommended for daily use. Windows Home may ignore it.",
            Category: CategoryUpdates,
            RiskLevel: RiskTier.Expert,
            IsSecuritySensitive: true,
            Targets:
            [
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU", "NoAutoUpdate", 1),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU", "AUOptions", 1),
                DWord(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\DeliveryOptimization\Config", "DODownloadMode", 0)
            ],
            Presets: [],
            RequiresRestart: true)
    ];

    private static readonly Dictionary<string, RegistryTweakSpec> SpecsById =
        AllSpecs.ToDictionary(s => s.ActionId, StringComparer.OrdinalIgnoreCase);

    public static RegistryTweakSpec? FindByActionId(string actionId) =>
        SpecsById.TryGetValue(actionId, out var spec) ? spec : null;

    public static IReadOnlyList<RegistryTweakSpec> GetPreset(string presetName) =>
        AllSpecs.Where(s => s.Presets.Contains(presetName, StringComparer.OrdinalIgnoreCase)).ToArray();

    public static IEnumerable<WinUtilRegistryTweakAction> CreateActions() =>
        AllSpecs.Select(s => new WinUtilRegistryTweakAction(s,
            s.ActionId == "winutil.pref.disable-sticky-keys" ? CoreRegistryCatalog.DisableStickyKeysSpec : null));
}
