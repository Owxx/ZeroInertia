using System.Diagnostics;
using SystemOptimizer.Core;

namespace SystemOptimizer.Services
{
    public static class DebloatService
    {
        private static readonly TimeSpan RemovalWait = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan ScanTimeout = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan WingetRuntimeTimeout = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(5);

        // Promotional and rarely used UWP packages, with the names people know them by; core user utilities
        // (Camera, Sound Recorder, Alarms/Clock, Phone Link) are intentionally excluded.
        private static readonly (string Package, string AppName)[] Bloatware =
        [
            ("Microsoft.BingNews", "News"),
            ("Microsoft.GetHelp", "Get Help"),
            ("Microsoft.Getstarted", "Tips"),
            ("Microsoft.MicrosoftOfficeHub", "Microsoft 365 (Office)"),
            ("Microsoft.MicrosoftSolitaireCollection", "Solitaire Collection"),
            ("Microsoft.People", "People"),
            ("Microsoft.SkypeApp", "Skype"),
            ("microsoft.windowscommunicationsapps", "Mail and Calendar"),
            ("Microsoft.WindowsFeedbackHub", "Feedback Hub"),
            ("Microsoft.WindowsMaps", "Maps"),
            ("Microsoft.XboxApp", "Xbox Console Companion"),
            ("Microsoft.XboxSpeechToTextOverlay", "Xbox speech-to-text overlay"),
            ("Microsoft.Todos", "Microsoft To Do"),
            ("Clipchamp.Clipchamp", "Clipchamp")
        ];

        internal static readonly string[] BloatwarePackages = [.. Bloatware.Select(b => b.Package)];

        /// <summary>Every app the removal deletes, for confirmations and card text.</summary>
        public static string RemovedAppNames { get; } = string.Join(", ", Bloatware.Select(b => b.AppName));

        /// <summary>Card text on the Debloater page.</summary>
        public static string RemovedAppsDescription => $"Remove these apps for every account on this PC: {RemovedAppNames}";

        // Never removed: Xbox Identity Provider (sign-in for PC games and Game Pass), Xbox Game Bar (overlay and
        // capture), ZuneMusic (the Windows 11 Media Player) and ZuneVideo (the default video player). Removing
        // them breaks features gamers rely on and AppX removal cannot be undone from this app.
        internal static readonly string[] ProtectedPackages =
        [
            "Microsoft.XboxIdentityProvider", "Microsoft.XboxGamingOverlay",
            "Microsoft.ZuneMusic", "Microsoft.ZuneVideo",
            "Microsoft.WindowsCamera", "Microsoft.WindowsSoundRecorder",
            "Microsoft.WindowsAlarms", "Microsoft.YourPhone"
        ];

        // Removes each package individually and fails (exit 1) when any removal fails. Everything is printed at the
        // end, so the script finishes even when Zero Inertia has stopped listening.
        internal static string BuildRemovalScript()
        {
            string joined = string.Join("','", BloatwarePackages.Except(ProtectedPackages, StringComparer.OrdinalIgnoreCase));
            return $"$ErrorActionPreference = 'Stop'; $targets = @('{joined}'); $done = @(); $failed = @(); " +
                "foreach ($p in @(Get-AppxPackage -AllUsers | Where-Object { $targets -contains $_.Name })) { try { Remove-AppxPackage -Package $p.PackageFullName -AllUsers; $done += $p.Name } catch { $failed += $p.Name + ': ' + $_.Exception.Message } }; " +
                "foreach ($p in @(Get-AppxProvisionedPackage -Online | Where-Object { $targets -contains $_.DisplayName })) { try { Remove-AppxProvisionedPackage -Online -PackageName $p.PackageName | Out-Null; $done += $p.DisplayName } catch { $failed += $p.DisplayName + ': ' + $_.Exception.Message } }; " +
                "if ($failed.Count -eq 0) { exit 0 }; " +
                "if ($done.Count -gt 0) { 'Removed: ' + (@($done | Select-Object -Unique) -join ', ') + '.' }; " +
                "'Not removed: ' + ($failed -join ' | '); exit 1";
        }

        public static void RemoveUwpBloatwareCore()
        {
            MutationAvailability.RequireMigrated();
            RemoveBloatwareAsync(CancellationToken.None).GetAwaiter().GetResult();
        }

        private static async Task RemoveBloatwareAsync(CancellationToken cancellationToken)
        {
            var (exitCode, stdout, stderr) = await RunBoundedProcessAsync(
                "powershell.exe",
                ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", BuildRemovalScript()],
                RemovalWait,
                cancellationToken,
                stopOnTimeout: false).ConfigureAwait(false);

            if (exitCode == 0) return;
            string detail = string.Join(" ", new[] { stdout.Trim(), stderr.Trim() }.Where(s => s.Length > 0));
            throw new InvalidOperationException(detail.Length > 0 ? detail : $"App removal failed (exit {exitCode}).");
        }

        public static Task<SafetyExecutionResult> FixRuntimesWithResultAsync(CancellationToken cancellationToken = default)
        {
            MutationAvailability.RequireMigrated();
            return SafetyCore.ExecuteWithSafetyResultAsync("Fix Runtimes", RiskTier.Safe, "Install VCRedist and DirectX via winget", async () =>
            {
                await RunWingetRuntimeAsync("Microsoft.VCRedist.2015+.x64", cancellationToken).ConfigureAwait(false);
                await RunWingetRuntimeAsync("Microsoft.DirectX", cancellationToken).ConfigureAwait(false);
            });
        }

        private static async Task RunWingetRuntimeAsync(string packageId, CancellationToken cancellationToken)
        {
            var (exitCode, stdout, stderr) = await RunBoundedProcessAsync(
                "winget",
                ["install", "--id", packageId, "-e", "--silent", "--accept-package-agreements", "--accept-source-agreements"],
                WingetRuntimeTimeout,
                cancellationToken).ConfigureAwait(false);

            // WinGet returns 0x8A15002B (-1978335189) when already installed with no applicable upgrade.
            bool ok = exitCode == 0 || exitCode == unchecked((int)0x8A15002B);
            if (!ok)
            {
                string detail = TrimLine(string.IsNullOrWhiteSpace(stderr) ? stdout : stderr);
                throw new InvalidOperationException($"winget install {packageId} failed (exit {exitCode}): {detail}");
            }
        }

        /// <summary>
        /// Runs a tool and waits up to <paramref name="timeout"/>. With <paramref name="stopOnTimeout"/> false the tool
        /// is left running when the wait ends, because stopping it halfway would do damage.
        /// </summary>
        private static async Task<(int ExitCode, string Stdout, string Stderr)> RunBoundedProcessAsync(
            string fileName,
            string[] args,
            TimeSpan timeout,
            CancellationToken cancellationToken,
            bool stopOnTimeout = true)
        {
            var processInfo = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (string arg in args) processInfo.ArgumentList.Add(arg);

            var process = Process.Start(processInfo) ?? throw new InvalidOperationException($"Failed to start '{fileName}'.");
            bool leftRunning = false;
            try
            {
                var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
                var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                waitCts.CancelAfter(timeout);

                try
                {
                    await process.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    if (!stopOnTimeout)
                    {
                        leftRunning = true;
                        throw new InvalidOperationException(
                            "Windows is still removing the apps. Zero Inertia stopped waiting but let the removal continue. Check again in a few minutes.");
                    }
                    try
                    {
                        if (!process.HasExited) process.Kill(entireProcessTree: true);
                    }
                    catch (Exception killEx)
                    {
                        Debug.WriteLine($"DebloatService kill error ({fileName}): {killEx.Message}");
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                    throw new TimeoutException($"'{fileName}' timed out after {timeout.TotalSeconds:0}s.");
                }

                try
                {
                    await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(DrainTimeout, cancellationToken).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    return (process.ExitCode, string.Empty, "Its output could not be read.");
                }
                return (process.ExitCode, stdoutTask.Result, stderrTask.Result);
            }
            finally
            {
                if (!leftRunning) process.Dispose();
            }
        }

        private static string TrimLine(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "No output returned.";
            var line = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? text;
            return line.Length <= 180 ? line : line[..180] + "…";
        }

        /// <summary>Counts the installed apps from the removal list. Throws when the scan did not work.</summary>
        public static async Task<int> ScanBloatScoreAsync(CancellationToken cancellationToken = default)
        {
            string joined = string.Join("','", BloatwarePackages);
            string script = $"$ErrorActionPreference = 'Stop'; @(Get-AppxPackage | Where-Object {{ $_.Name -in @('{joined}') }}).Count";
            var (exitCode, stdout, stderr) = await RunBoundedProcessAsync(
                "powershell.exe",
                ["-NoProfile", "-NonInteractive", "-Command", script],
                ScanTimeout,
                cancellationToken).ConfigureAwait(false);
            return ParseScanResult(exitCode, stdout, stderr);
        }

        internal static int ParseScanResult(int exitCode, string stdout, string stderr)
        {
            if (exitCode == 0 && int.TryParse(stdout.Trim(), out int count) && count >= 0) return count;
            throw new InvalidOperationException($"The app scan failed: {TrimLine(string.IsNullOrWhiteSpace(stderr) ? stdout : stderr)}");
        }

        public static Task<SafetyExecutionResult> BatchUninstallBloatwareWithResultAsync(CancellationToken cancellationToken = default)
        {
            MutationAvailability.RequireMigrated();
            return SafetyCore.ExecuteWithSafetyResultAsync("Batch Uninstall Bloatware", RiskTier.Expert,
                $"Permanently remove these apps for every account on this PC: {RemovedAppNames}",
                () => RemoveBloatwareAsync(cancellationToken));
        }
    }
}
