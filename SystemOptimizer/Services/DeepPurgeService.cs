using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using SystemOptimizer.Core;
using SystemOptimizer.Models;
using SystemOptimizer.Services.Interfaces;

namespace SystemOptimizer.Services
{
    /// <summary>
    /// Uninstalls an app with its own uninstaller, then finds the folders and registry keys it left behind.
    /// Views should call <see cref="UninstallAsync"/>, stop and show its message unless the outcome is
    /// <see cref="UninstallOutcome.Removed"/>, and only then call <see cref="ScanForLeftoversAsync"/>.
    /// </summary>
    public partial class DeepPurgeService : IDeepPurgeService
    {
        private const int ErrorCancelledByUser = 1223;
        private const int MsiRestartStarted = 1641;
        private const int MsiRestartRequired = 3010;
        private static readonly TimeSpan UninstallTimeout = TimeSpan.FromMinutes(10);

        private static readonly string[] RegistryPaths = {
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
            @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"
        };

        // NSIS and Inno Setup copy themselves to the temp folder under these names and close the first process early.
        private static readonly string[] UninstallerCopyPrefixes = ["Un_", "Au_", "Bu_", "_iu", "_unins"];

        private readonly string[] _folderRoots;
        private readonly Func<IReadOnlyList<InstalledAppInfo>> _readInstalled;
        private readonly Func<string, bool> _entryExists;
        private readonly Func<string, string, CancellationToken, Task<int?>> _runUninstaller;
        private readonly Func<bool> _uninstallerCopyRunning;
        private readonly TimeSpan _settleTime;

        public DeepPurgeService() : this(
            [
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
            ],
            ReadInstalledEntries, UninstallEntryExists, RunUninstallerAsync, IsUninstallerCopyRunning, TimeSpan.FromSeconds(30))
        {
        }

        /// <param name="runUninstaller">Returns the exit code, or null when the uninstaller is still running.</param>
        /// <param name="settleTime">How long the entry may take to disappear after the uninstaller ends.</param>
        internal DeepPurgeService(
            string[] folderRoots,
            Func<IReadOnlyList<InstalledAppInfo>> readInstalled,
            Func<string, bool> entryExists,
            Func<string, string, CancellationToken, Task<int?>> runUninstaller,
            Func<bool> uninstallerCopyRunning,
            TimeSpan settleTime)
        {
            _folderRoots = folderRoots;
            _readInstalled = readInstalled;
            _entryExists = entryExists;
            _runUninstaller = runUninstaller;
            _uninstallerCopyRunning = uninstallerCopyRunning;
            _settleTime = settleTime;
        }

        public Task<IEnumerable<InstalledAppInfo>> GetInstalledAppsAsync() => Task.Run<IEnumerable<InstalledAppInfo>>(() =>
            _readInstalled()
                .Where(a => !a.IsSystemComponent)
                .GroupBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderByDescending(x => !string.IsNullOrWhiteSpace(x.QuietUninstallString) || !string.IsNullOrWhiteSpace(x.UninstallString)).First())
                .OrderBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToArray());

        private static List<InstalledAppInfo> ReadInstalledEntries()
        {
            var apps = new List<InstalledAppInfo>();
            foreach (var hive in new[] { Registry.LocalMachine, Registry.CurrentUser })
            {
                foreach (var path in RegistryPaths)
                {
                    using var key = hive.OpenSubKey(path);
                    if (key == null) continue;

                    foreach (var subKeyName in key.GetSubKeyNames())
                    {
                        try
                        {
                            using var subKey = key.OpenSubKey(subKeyName);
                            if (subKey?.GetValue("DisplayName") is not string displayName || string.IsNullOrWhiteSpace(displayName)) continue;

                            apps.Add(new InstalledAppInfo
                            {
                                DisplayName = displayName.Trim(),
                                DisplayVersion = subKey.GetValue("DisplayVersion") as string ?? "",
                                Publisher = (subKey.GetValue("Publisher") as string ?? "").Trim(),
                                UninstallString = subKey.GetValue("UninstallString") as string ?? "",
                                QuietUninstallString = subKey.GetValue("QuietUninstallString") as string ?? "",
                                InstallLocation = subKey.GetValue("InstallLocation") as string ?? "",
                                DisplayIcon = subKey.GetValue("DisplayIcon") as string ?? "",
                                UninstallRegistryKey = subKey.Name,
                                IsSystemComponent = subKey.GetValue("SystemComponent") is 1
                            });
                        }
                        catch (Exception ex) when (ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
                        {
                            Debug.WriteLine(ex);
                        }
                    }
                }
            }
            return apps;
        }

        /// <summary>Checks one exact uninstall entry. An entry that cannot be read counts as present.</summary>
        internal static bool UninstallEntryExists(string registryKey)
        {
            int slash = registryKey.IndexOf('\\');
            RegistryKey? hive = slash < 0 ? null : registryKey[..slash].ToUpperInvariant() switch
            {
                "HKEY_LOCAL_MACHINE" => Registry.LocalMachine,
                "HKEY_CURRENT_USER" => Registry.CurrentUser,
                _ => null
            };
            if (hive == null) return true;
            try
            {
                using var key = hive.OpenSubKey(registryKey[(slash + 1)..], writable: false);
                return key?.GetValue("DisplayName") is string name && !string.IsNullOrWhiteSpace(name);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException || ex is System.Security.SecurityException || ex is IOException)
            {
                Debug.WriteLine(ex);
                return true;
            }
        }

        /// <summary>True while the app's own uninstall entry exists, and when the app has no known entry to check.</summary>
        public bool IsStillInstalled(InstalledAppInfo app) =>
            string.IsNullOrWhiteSpace(app.UninstallRegistryKey) || _entryExists(app.UninstallRegistryKey);

        /// <summary>
        /// Runs the app's uninstaller and then checks that its uninstall entry is really gone. The uninstaller is never
        /// stopped: when it takes too long or the caller cancels, only the waiting ends.
        /// </summary>
        public async Task<UninstallResult> UninstallAsync(InstalledAppInfo app, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(app);
            MutationAvailability.RequireMigrated();

            string command = !string.IsNullOrWhiteSpace(app.QuietUninstallString) ? app.QuietUninstallString : app.UninstallString;
            if (!TryParseUninstallCommand(command, out var exe, out var args))
                return new(UninstallOutcome.NotStarted, $"{app.DisplayName} has no working uninstaller. Nothing was removed.");

            int? exitCode;
            try
            {
                var running = _runUninstaller(exe, ToUninstallArguments(exe, args), cancellationToken);
                // Some apps are removed by a program that then stays open, such as Steam.
                var sinceRemoved = new Stopwatch();
                while (!running.IsCompleted && sinceRemoved.Elapsed <= _settleTime)
                {
                    await Task.WhenAny(running, Task.Delay(500, CancellationToken.None)).ConfigureAwait(false);
                    if (!IsStillInstalled(app)) sinceRemoved.Start();
                }
                exitCode = running.IsCompleted ? await running.ConfigureAwait(false) : null;
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
            {
                ErrorRouter.Report("DeepPurgeService", "UninstallAsync", ex);
                return new(UninstallOutcome.NotStarted, ex is Win32Exception { NativeErrorCode: ErrorCancelledByUser }
                    ? $"You declined the Windows prompt, so {app.DisplayName} was not uninstalled."
                    : $"The uninstaller for {app.DisplayName} could not start: {ex.Message}");
            }

            bool removed = exitCode == null ? !IsStillInstalled(app) : await WaitUntilRemovedAsync(app, exitCode.Value, cancellationToken).ConfigureAwait(false);
            if (!removed)
            {
                return exitCode == null || _uninstallerCopyRunning()
                    ? new(UninstallOutcome.StillRunning, $"The uninstaller for {app.DisplayName} is still open. Finish it, then try again. Nothing else was removed.")
                    : new(UninstallOutcome.StillInstalled, $"{app.DisplayName} is still installed, so nothing else was removed.");
            }

            bool restart = exitCode is MsiRestartRequired or MsiRestartStarted;
            return new(UninstallOutcome.Removed, $"{app.DisplayName} was uninstalled.{(restart ? " Restart Windows to finish." : "")}", restart);
        }

        private async Task<bool> WaitUntilRemovedAsync(InstalledAppInfo app, int exitCode, CancellationToken cancellationToken)
        {
            // A failed or cancelled uninstaller will not remove the entry later.
            bool mayFinishLater = exitCode is 0 or MsiRestartRequired or MsiRestartStarted;
            var watch = Stopwatch.StartNew();
            while (IsStillInstalled(app))
            {
                bool copyRunning = _uninstallerCopyRunning();
                if (cancellationToken.IsCancellationRequested || watch.Elapsed >= UninstallTimeout ||
                    (!copyRunning && (!mayFinishLater || watch.Elapsed >= _settleTime)))
                    return false;
                await Task.Delay(TimeSpan.FromMilliseconds(500), CancellationToken.None).ConfigureAwait(false);
            }

            // Many uninstallers delete their entry first and their files last.
            watch.Restart();
            while (_uninstallerCopyRunning() && watch.Elapsed < _settleTime && !cancellationToken.IsCancellationRequested)
                await Task.Delay(TimeSpan.FromMilliseconds(500), CancellationToken.None).ConfigureAwait(false);
            return true;
        }

        private static bool IsUninstallerCopyRunning()
        {
            var processes = Process.GetProcesses();
            try { return processes.Any(p => UninstallerCopyPrefixes.Any(prefix => p.ProcessName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))); }
            catch (InvalidOperationException) { return false; } // one closed while its name was read
            finally { foreach (var process in processes) process.Dispose(); }
        }

        private static async Task<int?> RunUninstallerAsync(string exe, string args, CancellationToken cancellationToken)
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = args,
                UseShellExecute = true,
                Verb = "runas"
            }) ?? throw new InvalidOperationException($"Windows did not start '{exe}'.");

            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            waitCts.CancelAfter(UninstallTimeout);
            try
            {
                await process.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
                return process.ExitCode;
            }
            catch (OperationCanceledException) { return null; }
        }

        [GeneratedRegex(@"(?<=^|\s)/I(?=\s*""?\{[0-9A-F-]{36}\})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex MsiInstallSwitch();

        /// <summary>Many MSI apps register "MsiExec /I{code}", which opens repair or change. /X uninstalls.</summary>
        internal static string ToUninstallArguments(string exe, string args) =>
            Path.GetFileNameWithoutExtension(exe).Equals("msiexec", StringComparison.OrdinalIgnoreCase)
                ? MsiInstallSwitch().Replace(args, "/X")
                : args;

        /// <summary>Returns nothing while the app is installed, and never a folder or key that another installed app uses.</summary>
        public Task<LeftoverScanResult> ScanForLeftoversAsync(InstalledAppInfo app)
        {
            ArgumentNullException.ThrowIfNull(app);
            return Task.Run(() =>
            {
                // Safety boundary: Do not scan if app name is dangerously generic, empty, or traversal-like
                string appName = ToFolderName(app.DisplayName);
                if (appName.Length < 3 || appName.All(c => c == '.') || IsBlacklistedGenericName(appName))
                    return new LeftoverScanResult { SkippedReason = "Its name is too general to search for safely." };
                if (IsStillInstalled(app))
                    return new LeftoverScanResult { AppStillInstalled = true };

                string publisher = ToFolderName(app.Publisher);
                if (publisher.All(c => c == '.')) publisher = string.Empty;

                var others = _readInstalled()
                    .Where(o => !o.UninstallRegistryKey.Equals(app.UninstallRegistryKey, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                var result = new LeftoverScanResult();
                if (others.FirstOrDefault(o => SharesName(o, appName)) is { } sharing)
                {
                    result.SkippedReason = $"'{sharing.DisplayName}' is installed and may use the same folders.";
                    return result;
                }

                result.LeftoverDirectories.AddRange(FindFolders(appName, publisher)
                    .Where(folder => !others.Any(o => UsesFolder(o, folder))));
                result.LeftoverRegistryKeys.AddRange(FindRegistryKeys(appName, publisher));
                return result;
            });
        }

        // Windows drops dots and spaces at the end of a folder name, so "Vendor Inc." is the folder "Vendor Inc".
        private static string ToFolderName(string? name) =>
            string.Join("_", (name ?? string.Empty).Trim().Split(Path.GetInvalidFileNameChars())).Trim().TrimEnd('.', ' ');

        /// <summary>
        /// Folders and keys are matched by name, so they may belong to an app or vendor with the same name, or to
        /// another version of the same app ("Foo 2" when "Foo" is removed).
        /// </summary>
        private static bool SharesName(InstalledAppInfo other, string appName)
        {
            string name = ToFolderName(other.DisplayName);
            string publisher = ToFolderName(other.Publisher);
            return name.Equals(appName, StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith(appName + " ", StringComparison.OrdinalIgnoreCase) ||
                publisher.Equals(appName, StringComparison.OrdinalIgnoreCase) ||
                publisher.StartsWith(appName + " ", StringComparison.OrdinalIgnoreCase) ||
                publisher.StartsWith(appName + ",", StringComparison.OrdinalIgnoreCase);
        }

        private bool UsesFolder(InstalledAppInfo other, string folder)
        {
            string icon = other.DisplayIcon.Trim();
            int iconIndex = icon.LastIndexOf(',');
            if (iconIndex > 0) icon = icon[..iconIndex];
            _ = TryParseUninstallCommand(other.UninstallString, out string uninstaller, out _);

            string? location = Normalize(other.InstallLocation);
            bool insideOther = location != null && !_folderRoots.Any(r => IsSameOrInside(r, location)) && IsSameOrInside(folder, location);
            return insideOther || new[] { location, Normalize(icon), Normalize(uninstaller) }.Any(path => path != null && IsSameOrInside(path, folder));
        }

        private static string? Normalize(string path)
        {
            path = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
            return Path.IsPathFullyQualified(path) ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) : null;
        }

        private static bool IsSameOrInside(string path, string folder)
        {
            folder = Path.TrimEndingDirectorySeparator(folder);
            return path.Equals(folder, StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        }

        private List<string> FindFolders(string appName, string publisher)
        {
            var candidates = _folderRoots.Where(root => !string.IsNullOrWhiteSpace(root)).SelectMany(root => publisher.Length == 0
                ? new[] { Path.Combine(root, appName) }
                : [Path.Combine(root, appName), Path.Combine(root, publisher, appName)]);
            return candidates.Where(Directory.Exists).ToList();
        }

        private static List<string> FindRegistryKeys(string appName, string publisher)
        {
            var found = new List<string>();
            foreach (var hive in new[] { Registry.LocalMachine, Registry.CurrentUser })
            {
                foreach (string software in new[] { "SOFTWARE", @"SOFTWARE\WOW6432Node" })
                {
                    foreach (string candidate in publisher.Length == 0
                        ? new[] { $@"{software}\{appName}" }
                        : [$@"{software}\{appName}", $@"{software}\{publisher}\{appName}"])
                    {
                        try
                        {
                            using var key = hive.OpenSubKey(candidate, writable: false);
                            if (key != null) found.Add($@"{hive.Name}\{candidate}");
                        }
                        catch (Exception ex) when (ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
                        {
                            Debug.WriteLine(ex);
                        }
                    }
                }
            }
            return found;
        }

        internal static bool TryParseUninstallCommand(string? command, out string executable, out string arguments)
        {
            executable = string.Empty;
            arguments = string.Empty;

            if (string.IsNullOrWhiteSpace(command))
                return false;

            string trimmed = command.Trim();
            if (trimmed.StartsWith('"'))
            {
                int closingQuote = trimmed.IndexOf('"', 1);
                if (closingQuote <= 1)
                    return false;

                executable = trimmed.Substring(1, closingQuote - 1).Trim();
                arguments = trimmed.Substring(closingQuote + 1).Trim();
                return !string.IsNullOrWhiteSpace(executable);
            }

            // Unquoted command: prefer splitting after a known executable extension (handles spaces in Program Files paths)
            string[] knownExtensions = { ".exe", ".msi", ".bat", ".cmd", ".com" };
            int extSplitIndex = -1;
            foreach (var ext in knownExtensions)
            {
                int idx = 0;
                while ((idx = trimmed.IndexOf(ext, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
                {
                    int end = idx + ext.Length;
                    if (end == trimmed.Length || char.IsWhiteSpace(trimmed[end]))
                    {
                        extSplitIndex = end;
                        break;
                    }
                    idx = end;
                }
                if (extSplitIndex > 0)
                    break;
            }

            if (extSplitIndex > 0)
            {
                executable = trimmed.Substring(0, extSplitIndex).Trim();
                arguments = trimmed.Substring(extSplitIndex).Trim();
                return !string.IsNullOrWhiteSpace(executable);
            }

            int firstSpace = trimmed.IndexOf(' ');
            if (firstSpace < 0)
            {
                executable = trimmed;
                arguments = string.Empty;
            }
            else
            {
                executable = trimmed.Substring(0, firstSpace).Trim();
                arguments = trimmed.Substring(firstSpace + 1).Trim();
            }

            return !string.IsNullOrWhiteSpace(executable);
        }

        private static readonly HashSet<string> GenericNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "Microsoft", "Microsoft Corporation", "Windows", "Windows NT", "Windows Defender", "Windows Mail",
            "Internet Explorer", "Intel", "AMD", "NVIDIA", "NVIDIA Corporation", "Realtek", "Google", "Mozilla",
            "Adobe", "Apple", "Oracle", "JavaSoft", "Update", "Updater", "Common Files", "Package Cache", "Packages",
            "Programs", "Temp", "Default", "Public", "Users", "Desktop", "Documents", "Templates", "Start Menu",
            "Application Data", "Setup", "Installer", "Uninstall", "Drivers", "Driver", "Runtime", "OEM", "ODBC",
            "Classes", "Clients", "Policies", "RegisteredApplications", "WOW6432Node", "SoftwareDistribution",
            "USOShared", "USOPrivate", "ZeroInertia", "Zero Inertia"
        };

        internal static bool IsBlacklistedGenericName(string name) => GenericNames.Contains(name);
    }
}
