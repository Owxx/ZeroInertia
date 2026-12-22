using System.IO;
using Microsoft.Win32;
using SystemOptimizer.Services;

namespace SystemOptimizer.Core.Tweaks
{
    public class NvmeTrimTweak : ITweakAction
    {
        private const int TrimTimeoutMs = 10 * 60_000;
        private static char WindowsDrive => Path.GetPathRoot(Environment.SystemDirectory)![0];
        private static string TrimCommand => $"Optimize-Volume -DriveLetter {WindowsDrive} -ReTrim -ErrorAction Stop";

        public string Name => "NVMe / SSD Force-TRIM";
        public string Description => "Tell the Windows drive which blocks are no longer used. Windows also does this on a schedule. Large drives can take a few minutes.";
        public bool IsSecuritySensitive => false;
        public RiskTier RiskLevel => RiskTier.Safe;
        public bool IsApplied => false;
        public bool IsOneShot => true;

        public IEnumerable<string> GetModifiedRegistryKeys() => Array.Empty<string>();
        public IEnumerable<string> GetModifiedServices() => Array.Empty<string>();
        public IEnumerable<string> GetModifiedFiles() => Array.Empty<string>();
        public IEnumerable<string> GetExecutedCommands() => new[] { TrimCommand };

        public void Apply()
        {
            MutationAvailability.RequireMigrated();
            ToolRunner.RunChecked("TRIM", "powershell.exe", TrimTimeoutMs, "-NoProfile", "-NonInteractive", "-Command", TrimCommand);
        }

        public void Revert() => OneShotAction.RejectRevert(Name);
    }

    public class PrefetchTweak : ITweakAction
    {
        private const string StateKey = "prefetch-sysmain";
        private const string PrefetchKey = @"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters";

        private sealed record PrefetchState(ServiceStateSnapshot SysMain, int? OriginalEnablePrefetcher);

        public string Name => "Disable Prefetch/Superfetch";
        public string Description => "Disable the SysMain service and prefetching to reduce background disk reads. Apps may start more slowly. Revert restores the exact prior state.";
        public bool IsSecuritySensitive => false;
        public RiskTier RiskLevel => RiskTier.Advanced;
        public bool HasRecordedState => TweakStateStore.Load<PrefetchState>(StateKey) != null;

        public bool IsApplied => ErrorRouter.TryExecute("PrefetchTweak", "IsApplied",
            () => ReadPrefetcher() == 0 || TweakStateStore.IsServiceDisabled("SysMain"), false);

        public IEnumerable<string> GetModifiedRegistryKeys() => new[] { @"HKEY_LOCAL_MACHINE\" + PrefetchKey };
        public IEnumerable<string> GetModifiedServices() => new[] { "SysMain" };
        public IEnumerable<string> GetModifiedFiles() => Array.Empty<string>();
        public IEnumerable<string> GetExecutedCommands() => new[] { "sc.exe config SysMain start= disabled", "sc.exe stop SysMain" };

        public void Apply()
        {
            MutationAvailability.RequireMigrated();
            bool captured = TweakStateStore.SaveIfAbsent(StateKey, new PrefetchState(ServiceControl.Default.Capture("SysMain"), ReadPrefetcher()));
            PartialChange.Run(captured, () =>
            {
                ServiceControl.Default.DisableAndStop("SysMain");
                WritePrefetcher(0);
            }, Revert);
        }

        public void Revert()
        {
            MutationAvailability.RequireMigrated();
            var saved = TweakStateStore.Read<PrefetchState>(StateKey);
            WritePrefetcher(saved == null ? 3 : saved.OriginalEnablePrefetcher); // 3 is the Windows default
            ServiceControl.Default.Restore("SysMain", saved?.SysMain, "auto");
            TweakStateStore.Delete(StateKey);
        }

        private static int? ReadPrefetcher()
        {
            using var key = Registry.LocalMachine.OpenSubKey(PrefetchKey, writable: false);
            return key?.GetValue("EnablePrefetcher") as int?;
        }

        private static void WritePrefetcher(int? value)
        {
            using var key = Registry.LocalMachine.CreateSubKey(PrefetchKey, writable: true);
            if (value == null) key.DeleteValue("EnablePrefetcher", throwOnMissingValue: false);
            else key.SetValue("EnablePrefetcher", value.Value, RegistryValueKind.DWord);
        }
    }

    public class DisableIndexingTweak : ITweakAction
    {
        private const string StateKey = "search-indexing-wsearch";

        public string Name => "Disable Search Indexing";
        public string Description => "Disable the Windows Search service to reduce background disk use. File and email searches become slower. Revert restores the exact prior service state.";
        public bool IsSecuritySensitive => false;
        public RiskTier RiskLevel => RiskTier.Advanced;
        public bool IsApplied => TweakStateStore.IsServiceDisabled("WSearch");
        public bool HasRecordedState => TweakStateStore.Load<ServiceStateSnapshot>(StateKey) != null;

        public IEnumerable<string> GetModifiedRegistryKeys() => Array.Empty<string>();
        public IEnumerable<string> GetModifiedServices() => new[] { "WSearch" };
        public IEnumerable<string> GetModifiedFiles() => Array.Empty<string>();
        public IEnumerable<string> GetExecutedCommands() => new[] { "sc.exe config WSearch start= disabled", "sc.exe stop WSearch" };

        public void Apply()
        {
            MutationAvailability.RequireMigrated();
            TweaksEngine.DisableService("WSearch", StateKey, Revert);
        }

        public void Revert()
        {
            MutationAvailability.RequireMigrated();
            TweaksEngine.RestoreService("WSearch", StateKey, "delayed-auto");
        }
    }
}