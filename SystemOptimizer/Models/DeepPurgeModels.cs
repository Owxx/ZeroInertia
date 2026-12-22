using System.Collections.Generic;

namespace SystemOptimizer.Models
{
    public class InstalledAppInfo
    {
        public required string DisplayName { get; set; } = string.Empty;
        public required string DisplayVersion { get; set; } = string.Empty;
        public required string Publisher { get; set; } = string.Empty;
        public required string UninstallString { get; set; } = string.Empty;
        public required string QuietUninstallString { get; set; } = string.Empty;
        public required string InstallLocation { get; set; } = string.Empty;

        /// <summary>Path of the app's icon, usually its main program.</summary>
        public string DisplayIcon { get; set; } = string.Empty;

        /// <summary>Full path of the app's own uninstall entry, starting with HKEY_LOCAL_MACHINE or HKEY_CURRENT_USER.</summary>
        public string UninstallRegistryKey { get; set; } = string.Empty;

        /// <summary>True for runtime parts that Windows' own app list hides.</summary>
        public bool IsSystemComponent { get; set; }
    }

    public enum UninstallOutcome
    {
        /// <summary>The app's uninstall entry is gone. Only now may leftovers be offered.</summary>
        Removed,
        /// <summary>The uninstaller ended, but the app is still registered.</summary>
        StillInstalled,
        /// <summary>The uninstaller is still open. It was not stopped.</summary>
        StillRunning,
        /// <summary>No usable uninstaller, or it could not be started.</summary>
        NotStarted
    }

    /// <param name="Message">Ready to show to the user.</param>
    public sealed record UninstallResult(UninstallOutcome Outcome, string Message, bool RestartRequired = false);

    public class LeftoverScanResult
    {
        /// <summary>True when the scan was refused because the app is still installed, or that could not be ruled out.</summary>
        public bool AppStillInstalled { get; set; }
        /// <summary>Why no scan was made, or null when one was.</summary>
        public string? SkippedReason { get; set; }
        public List<string> LeftoverDirectories { get; set; } = new();
        public List<string> LeftoverRegistryKeys { get; set; } = new();
    }
}
