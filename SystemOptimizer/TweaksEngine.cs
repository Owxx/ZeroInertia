using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;
using SystemOptimizer.Core;
using SystemOptimizer.Core.RegistryOperations;
using SystemOptimizer.Core.Tweaks;

namespace SystemOptimizer
{
    /// <summary>
    /// Low-level system modification engine behind the wrapper tweaks in EngineWrapperTweaks.cs.
    /// These methods do the work directly and THROW on failure. They are always invoked from inside a
    /// SafetyCore scope (TweakExecutionController -> ExecuteWithSafetyResultAsync), which owns confirmation,
    /// backup and audit logging.
    /// </summary>
    public static class TweaksEngine
    {
        // SCHEME_BALANCED and SCHEME_MIN in "powercfg /aliases".
        internal const string BalancedScheme = "381b4222-f694-41f0-9685-ff5bb260df2e";
        internal const string HighPerformanceScheme = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";
        private const string GameConfigStoreKey = @"HKEY_CURRENT_USER\System\GameConfigStore";
        private const string GameDvrPolicyKey = @"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows\GameDVR";
        private const string DeliveryOptimizationPolicyKey = @"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows\DeliveryOptimization";
        private const string TcpInterfacesKey = @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces";

        internal sealed record NagleInterfaceState(string InterfaceGuid, int? TcpNoDelay, int? TcpAckFrequency);

        /// <summary>Original values captured when Game Mode was enabled, so disabling it restores them exactly.</summary>
        /// <param name="PreviousScheme">Only present in files written before the power plan ledger existed.</param>
        internal sealed record GameModeState(
            string? PreviousScheme,
            int? GameDvrEnabled,
            int? AllowGameDvr,
            NagleInterfaceState[]? NagleInterfaces = null,
            bool DvrPolicyKeyExisted = true);

        /// <param name="PolicyChanged">False when the policy was already 0, so another tweak or the user owns it.</param>
        private sealed record BandwidthGuardState(
            int? OriginalDoDownloadMode,
            ServiceStateSnapshot Wuauserv,
            ServiceStateSnapshot DoSvc,
            bool PolicyChanged = true,
            bool PolicyKeyExisted = true);

        private const string GameModePlanOwner = "game-mode";
        private const string TelemetryStateKey = "telemetry-diagtrack";
        private const string BandwidthGuardStateKey = "network-bandwidth-guard";

        internal static string GameModeStatePath => Path.Combine(AppPaths.LocalData, "game-mode-state.json");

        internal static bool HasGameModeRecord => LoadGameModeState() != null || PowerPlanLedger.Default.Has(GameModePlanOwner);
        internal static bool HasTelemetryRecord => TweakStateStore.Load<ServiceStateSnapshot>(TelemetryStateKey) != null;
        internal static bool HasBandwidthGuardRecord => TweakStateStore.Load<BandwidthGuardState>(BandwidthGuardStateKey) != null;

        internal static bool IsGameDvrOff =>
            Registry.GetValue(GameConfigStoreKey, "GameDVR_Enabled", null) is 0 && Registry.GetValue(GameDvrPolicyKey, "AllowGameDVR", null) is 0;

        public static void SetGameMode(bool enable)
        {
            MutationAvailability.RequireMigrated();
            if (!enable)
            {
                RestoreGameMode();
                return;
            }

            var saved = ReadGameModeState();
            var adapters = CaptureNagleInterfaces();
            SaveGameModeState(saved == null
                ? new GameModeState(
                    null,
                    Registry.GetValue(GameConfigStoreKey, "GameDVR_Enabled", null) as int?,
                    Registry.GetValue(GameDvrPolicyKey, "AllowGameDVR", null) as int?,
                    adapters,
                    KeyExists(GameDvrPolicyKey))
                : saved with { NagleInterfaces = AddNewAdapters(saved.NagleInterfaces, adapters) });

            PartialChange.Run(saved == null, () =>
            {
                // Many Modern Standby laptops only expose Balanced; leave the plan alone there instead of failing.
                if (PowerCfg.Default.Exists(HighPerformanceScheme))
                    PowerPlanLedger.Default.Activate(GameModePlanOwner, HighPerformanceScheme, saved?.PreviousScheme);

                DisableNagle();
                SetRegistryDword(GameConfigStoreKey, "GameDVR_Enabled", 0);
                SetRegistryDword(GameDvrPolicyKey, "AllowGameDVR", 0);
            }, RestoreGameMode);
        }

        private static void RestoreGameMode()
        {
            var state = ReadGameModeState();
            Exception? planError = null;
            try
            {
                // Without a record, only a High Performance plan is treated as Game Mode's own.
                if (!PowerPlanLedger.Default.Release(GameModePlanOwner) && (state == null || state.PreviousScheme != null))
                    PowerPlanLedger.Default.SwitchBack(HighPerformanceScheme, state?.PreviousScheme ?? BalancedScheme);
            }
            catch (Exception ex) { planError = ex; }

            RestoreNagle(state?.NagleInterfaces);
            // Without a capture, fall back to Windows defaults: DVR on, no policy value.
            RestoreDword(GameConfigStoreKey, "GameDVR_Enabled", state == null ? 1 : state.GameDvrEnabled);
            RestoreDword(GameDvrPolicyKey, "AllowGameDVR", state?.AllowGameDvr, removeEmptyKey: state is { DvrPolicyKeyExisted: false });
            if (planError != null)
                throw new InvalidOperationException($"The game settings were restored, but the power plan was not: {planError.Message}", planError);
            if (File.Exists(GameModeStatePath)) File.Delete(GameModeStatePath);
        }

        public static void DisableTelemetry()
        {
            MutationAvailability.RequireMigrated();
            DisableService("DiagTrack", TelemetryStateKey, EnableTelemetry);
        }

        public static void EnableTelemetry()
        {
            MutationAvailability.RequireMigrated();
            RestoreService("DiagTrack", TelemetryStateKey, "auto");
        }

        internal static void DisableService(string service, string stateKey, Action undo)
        {
            bool captured = TweakStateStore.SaveIfAbsent(stateKey, ServiceControl.Default.Capture(service));
            PartialChange.Run(captured, () => ServiceControl.Default.DisableAndStop(service), undo);
        }

        /// <summary>The saved state is deleted only after the service is really back.</summary>
        internal static void RestoreService(string service, string stateKey, string fallbackStartType)
        {
            ServiceControl.Default.Restore(service, TweakStateStore.Read<ServiceStateSnapshot>(stateKey), fallbackStartType);
            TweakStateStore.Delete(stateKey);
        }

        /// <summary>
        /// Flushes the DNS resolver cache and the ARP cache. It does not use "netsh int ip reset", which rewrites
        /// the TCP/IP stack, wipes static IP configuration and needs a reboot.
        /// </summary>
        public static void FlushNetworkCache()
        {
            MutationAvailability.RequireMigrated();
            RunCommand("ipconfig.exe", "/flushdns");
            try { RunCommand("arp.exe", "-d *"); }
            catch (Exception ex) { Debug.WriteLine($"ARP cache flush skipped: {ex.Message}"); } // empty table returns non-zero
        }

        /// <summary>
        /// Deletes temp files older than 24 hours from %TEMP% and %WINDIR%\Temp. Prefetch is left alone: Windows
        /// rebuilds it and app launches get slower in the meantime.
        /// </summary>
        public static void PurgeCaches()
        {
            MutationAvailability.RequireMigrated();
            string[] tempDirs =
            [
                Path.GetTempPath().TrimEnd('\\'),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp")
            ];
            foreach (var dir in tempDirs.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
                TempCleaner.PurgeOldFiles(dir, DateTime.UtcNow.AddHours(-24));
        }

        private static bool HasAddress(RegistryKey adapter) =>
            adapter.GetValue("DhcpIPAddress") != null || adapter.GetValue("IPAddress") != null;

        private static NagleInterfaceState[] CaptureNagleInterfaces()
        {
            var captured = new List<NagleInterfaceState>();
            using var baseKey = Registry.LocalMachine.OpenSubKey(TcpInterfacesKey, false);
            foreach (string name in baseKey?.GetSubKeyNames() ?? [])
            {
                using var adapter = baseKey!.OpenSubKey(name, false);
                if (adapter != null && HasAddress(adapter))
                    captured.Add(new(name, adapter.GetValue("TCPNoDelay") as int?, adapter.GetValue("TcpAckFrequency") as int?));
            }
            return captured.ToArray();
        }

        /// <summary>
        /// Keeps every recorded original and adds adapters that appeared later. Null means an old record without
        /// adapters: the originals are unknown, so revert uses the Windows default for all of them.
        /// </summary>
        internal static NagleInterfaceState[]? AddNewAdapters(NagleInterfaceState[]? saved, NagleInterfaceState[] current) =>
            saved == null ? null : [.. saved, .. current.Where(c => !saved.Any(s => s.InterfaceGuid.Equals(c.InterfaceGuid, StringComparison.OrdinalIgnoreCase)))];

        private static void DisableNagle()
        {
            using var baseKey = Registry.LocalMachine.OpenSubKey(TcpInterfacesKey, false);
            foreach (string name in baseKey?.GetSubKeyNames() ?? [])
            {
                using var adapter = baseKey!.OpenSubKey(name, true);
                if (adapter == null || !HasAddress(adapter)) continue;
                adapter.SetValue("TCPNoDelay", 1, RegistryValueKind.DWord);
                adapter.SetValue("TcpAckFrequency", 1, RegistryValueKind.DWord);
            }
        }

        private static void RestoreNagle(NagleInterfaceState[]? captured)
        {
            // Without a capture, remove both values: Windows does not create them itself.
            captured ??= CaptureNagleInterfaces().Select(a => new NagleInterfaceState(a.InterfaceGuid, null, null)).ToArray();
            foreach (var entry in captured)
            {
                RestoreDword($@"HKEY_LOCAL_MACHINE\{TcpInterfacesKey}\{entry.InterfaceGuid}", "TCPNoDelay", entry.TcpNoDelay, createKey: false);
                RestoreDword($@"HKEY_LOCAL_MACHINE\{TcpInterfacesKey}\{entry.InterfaceGuid}", "TcpAckFrequency", entry.TcpAckFrequency, createKey: false);
            }
        }

        private static void SetRegistryDword(string keyPath, string valueName, int value)
            => Registry.SetValue(keyPath, valueName, value, RegistryValueKind.DWord);

        private static bool KeyExists(string keyPath)
        {
            var (hive, subKey) = SplitKeyPath(keyPath);
            return new WindowsMultiRegistryTree().KeyExists(hive, subKey);
        }

        private static (RegistryHive Hive, string SubKey) SplitKeyPath(string keyPath) => (
            keyPath.StartsWith("HKEY_LOCAL_MACHINE", StringComparison.OrdinalIgnoreCase) ? RegistryHive.LocalMachine : RegistryHive.CurrentUser,
            keyPath[(keyPath.IndexOf('\\') + 1)..]);

        /// <summary>Writes the original DWORD back, or deletes the value when it did not exist before.</summary>
        /// <param name="removeEmptyKey">Pass true when applying created the key, so an empty one is not left behind.</param>
        internal static void RestoreDword(string keyPath, string valueName, int? original, bool createKey = true, bool removeEmptyKey = false)
        {
            if (original.HasValue && createKey)
            {
                SetRegistryDword(keyPath, valueName, original.Value);
                return;
            }
            var (hive, subKey) = SplitKeyPath(keyPath);
            using (var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64))
            using (var key = root.OpenSubKey(subKey, writable: true))
            {
                if (original.HasValue) key?.SetValue(valueName, original.Value, RegistryValueKind.DWord);
                else key?.DeleteValue(valueName, throwOnMissingValue: false);
            }
            if (removeEmptyKey && !original.HasValue) new WindowsMultiRegistryTree().DeleteKeyIfEmpty(hive, subKey);
        }

        /// <summary>Runs a tool and throws when it fails or times out.</summary>
        private static void RunCommand(string fileName, params string[] args) =>
            ToolRunner.RunChecked(fileName, fileName, 30_000, args);

        /// <summary>Null only when nothing was saved, for the same reason as <see cref="TweakStateStore.Read"/>.</summary>
        private static GameModeState? ReadGameModeState()
        {
            if (!File.Exists(GameModeStatePath)) return null;
            try { return JsonSerializer.Deserialize<GameModeState>(File.ReadAllText(GameModeStatePath)) ?? throw new JsonException("The file is empty."); }
            catch (Exception ex) when (ex is IOException || ex is JsonException || ex is UnauthorizedAccessException)
            {
                throw new InvalidOperationException($"The saved Game Mode settings could not be read, so nothing was changed. File: {GameModeStatePath}. {ex.Message}", ex);
            }
        }

        private static GameModeState? LoadGameModeState()
        {
            try { return ReadGameModeState(); }
            catch (InvalidOperationException ex)
            {
                Debug.WriteLine(ex.Message);
                return null;
            }
        }

        private static void SaveGameModeState(GameModeState state)
        {
            string path = GameModeStatePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(state));
            File.Move(temp, path, overwrite: true);
        }

        [System.Runtime.InteropServices.DllImport("ntdll.dll")]
        private static extern int NtSetTimerResolution(uint DesiredResolution,
            [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.U1)] bool SetResolution,
            out uint CurrentResolution);

        /// <summary>True while this process holds a 0.5 ms timer request. Windows drops it when the app closes.</summary>
        internal static bool IsTimerHeld { get; private set; }

        public static void SetHighPrecisionTimer(bool enable)
        {
            MutationAvailability.RequireMigrated();
            int status = NtSetTimerResolution(enable ? 5000u : 0u, enable, out _);
            if (!IsTimerCallAccepted(enable, status))
                throw new InvalidOperationException($"Windows refused the timer request (0x{status:X8}).");
            IsTimerHeld = enable;
        }

        /// <summary>STATUS_TIMER_RESOLUTION_NOT_SET on release means there was nothing to release.</summary>
        internal static bool IsTimerCallAccepted(bool enable, int status) =>
            status == 0 || (!enable && status == unchecked((int)0xC0000245));

        public static void SetNetworkBandwidthGuard(bool enable)
        {
            MutationAvailability.RequireMigrated();
            if (!enable)
            {
                RestoreBandwidthGuard();
                return;
            }

            int? policy = Registry.GetValue(DeliveryOptimizationPolicyKey, "DODownloadMode", null) as int?;
            bool captured = TweakStateStore.SaveIfAbsent(BandwidthGuardStateKey, new BandwidthGuardState(
                policy,
                ServiceControl.Default.Capture("wuauserv"),
                ServiceControl.Default.Capture("DoSvc"),
                PolicyChanged: policy != 0,
                PolicyKeyExisted: KeyExists(DeliveryOptimizationPolicyKey)));

            PartialChange.Run(captured, () =>
            {
                ServiceControl.Default.Stop("wuauserv");
                ServiceControl.Default.Stop("DoSvc");
                if (policy != 0) SetRegistryDword(DeliveryOptimizationPolicyKey, "DODownloadMode", 0);
            }, RestoreBandwidthGuard);
        }

        private static void RestoreBandwidthGuard()
        {
            var saved = TweakStateStore.Read<BandwidthGuardState>(BandwidthGuardStateKey);
            if (saved == null) return;
            if (saved.PolicyChanged && Registry.GetValue(DeliveryOptimizationPolicyKey, "DODownloadMode", null) is 0)
                RestoreDword(DeliveryOptimizationPolicyKey, "DODownloadMode", saved.OriginalDoDownloadMode, removeEmptyKey: !saved.PolicyKeyExisted);
            if (saved.Wuauserv.WasRunning) ServiceControl.Default.Start("wuauserv");
            if (saved.DoSvc.WasRunning) ServiceControl.Default.Start("DoSvc");
            TweakStateStore.Delete(BandwidthGuardStateKey);
        }
    }
}