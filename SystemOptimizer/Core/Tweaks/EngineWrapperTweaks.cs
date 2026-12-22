using System;
using System.Collections.Generic;
using SystemOptimizer.Services;

namespace SystemOptimizer.Core.Tweaks
{
    /// <summary>
    /// Wraps TweaksEngine.SetGameMode as a proper ITweakAction registered in TweakRegistry.
    /// </summary>
    public class GameModeTweak : ITweakAction
    {
        public string Name => "Game Mode";
        public string Description => "Switch to the High Performance power plan, send small network packets without delay (Nagle off), and turn off Game DVR recording.";
        public bool IsSecuritySensitive => false;
        public RiskTier RiskLevel => RiskTier.Safe;

        public bool IsApplied => ErrorRouter.TryExecute("GameModeTweak", "IsApplied", () => TweaksEngine.IsGameDvrOff, false);
        public bool HasRecordedState => TweaksEngine.HasGameModeRecord;

        public IEnumerable<string> GetModifiedRegistryKeys() => new[]
        {
            @"HKEY_CURRENT_USER\System\GameConfigStore",
            @"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows\GameDVR",
            @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces"
        };
        public IEnumerable<string> GetModifiedServices() => Array.Empty<string>();
        public IEnumerable<string> GetModifiedFiles() => Array.Empty<string>();
        public IEnumerable<string> GetExecutedCommands() => new[] { "powercfg" };

        public void Apply() { SystemOptimizer.Core.MutationAvailability.RequireMigrated(); TweaksEngine.SetGameMode(true); }
        public void Revert() { SystemOptimizer.Core.MutationAvailability.RequireMigrated(); TweaksEngine.SetGameMode(false); }
    }

    /// <summary>
    /// Wraps TweaksEngine.DisableTelemetry as a proper ITweakAction.
    /// </summary>
    public class DisableTelemetryTweak : ITweakAction
    {
        public string Name => "Disable Telemetry Service";
        public string Description => "Stop and disable the DiagTrack telemetry service";
        public bool IsSecuritySensitive => false;
        public RiskTier RiskLevel => RiskTier.Advanced;
        public bool IsApplied => TweakStateStore.IsServiceDisabled("DiagTrack");
        public bool HasRecordedState => TweaksEngine.HasTelemetryRecord;

        public IEnumerable<string> GetModifiedRegistryKeys() => Array.Empty<string>();
        public IEnumerable<string> GetModifiedServices() => new[] { "DiagTrack" };
        public IEnumerable<string> GetModifiedFiles() => Array.Empty<string>();
        public IEnumerable<string> GetExecutedCommands() => new[] { "sc config DiagTrack start= disabled", "sc stop DiagTrack" };

        public void Apply() { SystemOptimizer.Core.MutationAvailability.RequireMigrated(); TweaksEngine.DisableTelemetry(); }
        public void Revert() { SystemOptimizer.Core.MutationAvailability.RequireMigrated(); TweaksEngine.EnableTelemetry(); }
    }

    /// <summary>
    /// Wraps TweaksEngine.FlushNetworkCache as a proper ITweakAction.
    /// </summary>
    public class FlushNetworkCacheTweak : ITweakAction
    {
        public string Name => "Flush Network Cache";
        public string Description => "Flush the DNS resolver cache and ARP table";
        public bool IsSecuritySensitive => false;
        public RiskTier RiskLevel => RiskTier.Safe;
        public bool IsApplied => false;
        public bool IsOneShot => true;

        public IEnumerable<string> GetModifiedRegistryKeys() => Array.Empty<string>();
        public IEnumerable<string> GetModifiedServices() => Array.Empty<string>();
        public IEnumerable<string> GetModifiedFiles() => Array.Empty<string>();
        public IEnumerable<string> GetExecutedCommands() => new[] { "ipconfig /flushdns", "arp -d *" };

        public void Apply() { SystemOptimizer.Core.MutationAvailability.RequireMigrated(); TweaksEngine.FlushNetworkCache(); }
        public void Revert() => OneShotAction.RejectRevert(Name);
    }

    /// <summary>
    /// Wraps TweaksEngine.PurgeCaches as a proper ITweakAction.
    /// </summary>
    public class PurgeCachesTweak : ITweakAction
    {
        public string Name => "Purge Temp Caches";
        public string Description => "Delete temp files older than 24 hours from %TEMP% and Windows\\Temp. Files in use and folders with recent files are kept.";
        public bool IsSecuritySensitive => false;
        public RiskTier RiskLevel => RiskTier.Safe;
        public bool IsApplied => false;
        public bool IsOneShot => true;

        public IEnumerable<string> GetModifiedRegistryKeys() => Array.Empty<string>();
        public IEnumerable<string> GetModifiedServices() => Array.Empty<string>();
        // Temp files are disposable by definition; snapshotting them would only hit the backup size cap.
        public IEnumerable<string> GetModifiedFiles() => Array.Empty<string>();
        public IEnumerable<string> GetExecutedCommands() => Array.Empty<string>();

        public void Apply() { SystemOptimizer.Core.MutationAvailability.RequireMigrated(); TweaksEngine.PurgeCaches(); }
        public void Revert() => OneShotAction.RejectRevert(Name);
    }

    /// <summary>
    /// Durable recoverable registry tweak for Windows visual effects performance mode.
    /// </summary>
    public class OptimizeVisualEffectsTweak : RecoverableRegistryTweakAction
    {
        public OptimizeVisualEffectsTweak() : base(CoreRegistryCatalog.OptimizeVisualEffectsSpec,
            WinUtilCatalog.FindByActionId("winutil.visual-effects-performance")) { }
    }

    /// <summary>
    /// Wraps TweaksEngine.SetHighPrecisionTimer as a proper ITweakAction.
    /// </summary>
    public class HighPrecisionTimerTweak : ITweakAction
    {
        public string Name => "High Precision Timer (0.5ms)";
        public string Description => "Ask Windows for a 0.5 ms timer for Zero Inertia only. Since Windows 10 version 2004 this does not affect games or other apps. Ends when Zero Inertia closes.";
        public bool IsSecuritySensitive => false;
        public RiskTier RiskLevel => RiskTier.Advanced;
        public bool IsApplied => TweaksEngine.IsTimerHeld;
        public bool HasRecordedState => TweaksEngine.IsTimerHeld;

        public IEnumerable<string> GetModifiedRegistryKeys() => Array.Empty<string>();
        public IEnumerable<string> GetModifiedServices() => Array.Empty<string>();
        public IEnumerable<string> GetModifiedFiles() => Array.Empty<string>();
        public IEnumerable<string> GetExecutedCommands() => Array.Empty<string>();

        public void Apply() { SystemOptimizer.Core.MutationAvailability.RequireMigrated(); TweaksEngine.SetHighPrecisionTimer(true); }
        public void Revert() { SystemOptimizer.Core.MutationAvailability.RequireMigrated(); TweaksEngine.SetHighPrecisionTimer(false); }
    }

    /// <summary>
    /// Wraps TweaksEngine.SetNetworkBandwidthGuard as a proper ITweakAction.
    /// </summary>
    public class NetworkBandwidthGuardTweak : ITweakAction
    {
        public string Name => "Network Bandwidth Guard";
        public string Description => "Turn off update sharing with other PCs and stop the Windows Update and Delivery Optimization services. Windows may start them again by itself.";
        public bool IsSecuritySensitive => false;
        public RiskTier RiskLevel => RiskTier.Advanced;

        // The policy value alone can come from another tweak or from Windows, so only this app's own record counts.
        public bool IsApplied => TweaksEngine.HasBandwidthGuardRecord;
        public bool HasRecordedState => TweaksEngine.HasBandwidthGuardRecord;

        public IEnumerable<string> GetModifiedRegistryKeys() => new[]
        {
            @"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows\DeliveryOptimization"
        };
        public IEnumerable<string> GetModifiedServices() => new[] { "wuauserv", "DoSvc" };
        public IEnumerable<string> GetModifiedFiles() => Array.Empty<string>();
        public IEnumerable<string> GetExecutedCommands() => new[] { "sc stop wuauserv", "sc stop DoSvc" };

        public void Apply() { SystemOptimizer.Core.MutationAvailability.RequireMigrated(); TweaksEngine.SetNetworkBandwidthGuard(true); }
        public void Revert() { SystemOptimizer.Core.MutationAvailability.RequireMigrated(); TweaksEngine.SetNetworkBandwidthGuard(false); }
    }

    /// <summary>
    /// Removes the apps in DebloatService.BloatwarePackages for all users.
    /// </summary>
    public class UwpBloatwareTweak : ITweakAction
    {
        public string Name => "Deep UWP Bloatware Stripper";
        public string Description => $"Permanently remove these apps for every account on this PC: {DebloatService.RemovedAppNames}. Zero Inertia cannot undo this. You can get them back from the Microsoft Store.";
        public bool IsSecuritySensitive => false;
        public RiskTier RiskLevel => RiskTier.Expert;
        public bool IsApplied => false;
        public bool IsOneShot => true;

        public IEnumerable<string> GetModifiedRegistryKeys() => Array.Empty<string>();
        public IEnumerable<string> GetModifiedServices() => Array.Empty<string>();
        public IEnumerable<string> GetModifiedFiles() => Array.Empty<string>();
        public IEnumerable<string> GetExecutedCommands() => new[] { "Get-AppxPackage | Remove-AppxPackage" };

        public void Apply() { SystemOptimizer.Core.MutationAvailability.RequireMigrated(); DebloatService.RemoveUwpBloatwareCore(); }
        public void Revert() => OneShotAction.RejectRevert(Name);
    }

    /// <summary>
    /// Durable recoverable registry tweak preventing Microsoft Edge from pre-loading or running in the background at startup.
    /// </summary>
    public class EdgeBackgroundTweak : RecoverableRegistryTweakAction
    {
        public EdgeBackgroundTweak() : base(CoreRegistryCatalog.EdgeBackgroundSpec) { }
    }

    /// <summary>
    /// Durable recoverable registry tweak removing Explorer's delay before it starts startup apps.
    /// </summary>
    public class StartupAppsTweak : RecoverableRegistryTweakAction
    {
        public StartupAppsTweak() : base(CoreRegistryCatalog.StartupAppsSpec) { }
    }
}
