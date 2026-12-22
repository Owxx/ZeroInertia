using System.IO;
using Microsoft.Win32;
using SystemOptimizer.Models;
using SystemOptimizer.Services;
using SystemOptimizer.Services.Interfaces;

namespace SystemOptimizer.Core.Tweaks
{
    public class DeepPurgeCleanupAction : ITweakAction
    {
        private readonly InstalledAppInfo _app;
        private readonly LeftoverScanResult _scanResult;
        private readonly Func<bool> _isStillInstalled;

        public string Name => $"DeepPurge: {_app.DisplayName}";
        public string Description => "Permanently deletes the folders and registry keys an uninstalled app left behind.";
        public RiskTier RiskLevel => RiskTier.Expert;
        public bool IsSecuritySensitive => false;
        public bool IsApplied => false;
        public bool IsOneShot => true;

        public DeepPurgeCleanupAction(InstalledAppInfo app, LeftoverScanResult scanResult)
            : this(app, scanResult, () => new DeepPurgeService().IsStillInstalled(app)) { }

        internal DeepPurgeCleanupAction(InstalledAppInfo app, LeftoverScanResult scanResult, Func<bool> isStillInstalled)
        {
            _app = app;
            _scanResult = scanResult;
            _isStillInstalled = isStillInstalled;
        }

        public void Apply()
        {
            MutationAvailability.RequireMigrated();
            if (_isStillInstalled())
                throw new InvalidOperationException($"{_app.DisplayName} is still installed. Nothing was deleted.");

            var failures = new List<string>();
            foreach (var dir in _scanResult.LeftoverDirectories)
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
                catch (Exception ex)
                {
                    failures.Add($"{dir}: {ex.Message}");
                    ErrorRouter.Report("DeepPurgeCleanupAction", $"DeleteDir:{dir}", ex);
                }
            }

            foreach (var keyPath in _scanResult.LeftoverRegistryKeys)
            {
                try
                {
                    if (keyPath.StartsWith("HKEY_LOCAL_MACHINE\\", StringComparison.OrdinalIgnoreCase))
                        DeleteKey(Registry.LocalMachine, keyPath["HKEY_LOCAL_MACHINE\\".Length..]);
                    else if (keyPath.StartsWith("HKEY_CURRENT_USER\\", StringComparison.OrdinalIgnoreCase))
                        DeleteKey(Registry.CurrentUser, keyPath["HKEY_CURRENT_USER\\".Length..]);
                }
                catch (Exception ex)
                {
                    failures.Add($"{keyPath}: {ex.Message}");
                    ErrorRouter.Report("DeepPurgeCleanupAction", $"DeleteKey:{keyPath}", ex);
                }
            }

            // Report partial failure instead of claiming a clean purge.
            if (failures.Count > 0)
                throw new InvalidOperationException(
                    $"{failures.Count} leftover item(s) could not be removed:\n" + string.Join("\n", failures.Take(10)));
        }

        private static void DeleteKey(RegistryKey hive, string subPath)
        {
            subPath = subPath.TrimStart('\\');
            if (!string.IsNullOrWhiteSpace(subPath) && subPath.Contains('\\')) // never a whole hive branch such as SOFTWARE
                hive.DeleteSubKeyTree(subPath, throwOnMissingSubKey: false);
        }

        public void Revert() => OneShotAction.RejectRevert(Name);

        public IEnumerable<string> GetModifiedRegistryKeys() => _scanResult.LeftoverRegistryKeys;
        public IEnumerable<string> GetModifiedServices() => Array.Empty<string>();
        public IEnumerable<string> GetModifiedFiles() => _scanResult.LeftoverDirectories;
        public IEnumerable<string> GetExecutedCommands() => Array.Empty<string>();
    }
}
