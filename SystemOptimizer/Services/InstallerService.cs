using System.Diagnostics;
using System.IO;
using System.Text;
using SystemOptimizer.Core;

namespace SystemOptimizer.Services;

public enum PackageManagerBackend
{
    Winget,
    Chocolatey
}

public sealed record PackageOperationResult(
    string PackageId,
    string DisplayName,
    bool Success,
    int ExitCode,
    string Message,
    bool RestartRequired = false,
    bool Cancelled = false);

internal enum PackageExit { Succeeded, AlreadyDone, RestartRequired, Failed }

/// <summary>
/// Argument-validated WinGet and Chocolatey package runner ported from WinUtil.
/// Uses ProcessStartInfo.ArgumentList exclusively (no raw shell string interpolation) and audits all mutations.
/// <para>
/// Installs, upgrades and uninstalls have no time limit and do not depend on any view, so they keep running when the
/// user changes page. Pass a token that is cancelled only by an explicit user request: it stops WinGet or Chocolatey,
/// but never an installer that has already started, because killing one can leave a broken app.
/// </para>
/// </summary>
public static class InstallerService
{
    private const int WingetNoApplicableUpdate = unchecked((int)0x8A15002B);
    private const int WingetUpgradeAllHasFailure = unchecked((int)0x8A15002C);
    private const int WingetRestartToFinish = unchecked((int)0x8A150109);
    private const int WingetRestartInitiated = unchecked((int)0x8A15010B);
    private const int MsiUnknownProduct = 1605;
    private const int MsiProductUninstalled = 1614;
    private const int MsiRestartInitiated = 1641;
    private const int MsiRestartRequired = 3010;

    public static bool IsValidPackageId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 128) return false;
        string raw = id;
        if (raw.StartsWith("msstore:", StringComparison.OrdinalIgnoreCase))
        {
            string storeId = raw["msstore:".Length..];
            if (storeId.Length is < 4 or > 32) return false;
            foreach (char c in storeId)
            {
                if (!char.IsAsciiLetterOrDigit(c)) return false;
            }
            return true;
        }

        if (!char.IsAsciiLetterOrDigit(raw[0])) return false; // Prevent leading '-' CLI flag injection
        foreach (char c in raw)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '+'))
                return false;
        }
        return true;
    }

    public static string[] BuildInstallArgs(PackageManagerBackend backend, string packageId)
    {
        if (!IsValidPackageId(packageId))
            throw new ArgumentException($"Invalid package identifier '{packageId}'.", nameof(packageId));

        if (backend == PackageManagerBackend.Winget)
        {
            if (packageId.StartsWith("msstore:", StringComparison.OrdinalIgnoreCase))
            {
                string storeId = packageId["msstore:".Length..];
                return ["install", "-e", "--id", storeId, "--source", "msstore", "--silent", "--accept-package-agreements", "--accept-source-agreements", "--disable-interactivity"];
            }
            return ["install", "-e", "--id", packageId, "--silent", "--accept-package-agreements", "--accept-source-agreements", "--disable-interactivity"];
        }

        return ["upgrade", packageId, "-y"];
    }

    public static string[] BuildUninstallArgs(PackageManagerBackend backend, string packageId)
    {
        if (!IsValidPackageId(packageId))
            throw new ArgumentException($"Invalid package identifier '{packageId}'.", nameof(packageId));

        if (backend == PackageManagerBackend.Winget)
        {
            if (packageId.StartsWith("msstore:", StringComparison.OrdinalIgnoreCase))
            {
                string storeId = packageId["msstore:".Length..];
                return ["uninstall", "-e", "--id", storeId, "--source", "msstore", "--silent", "--accept-source-agreements", "--disable-interactivity"];
            }
            return ["uninstall", "-e", "--id", packageId, "--silent", "--accept-source-agreements", "--disable-interactivity"];
        }

        return ["uninstall", packageId, "-y"];
    }

    public static string[] BuildUpgradeAllArgs(PackageManagerBackend backend) =>
        backend == PackageManagerBackend.Winget
            ? ["upgrade", "--all", "--silent", "--accept-package-agreements", "--accept-source-agreements", "--disable-interactivity"]
            : ["upgrade", "all", "-y"];

    public static string GetBackendExecutable(PackageManagerBackend backend) =>
        backend == PackageManagerBackend.Winget ? "winget" : "choco";

    // choco.exe on PATH is a launcher that starts the real one, so stopping the launcher would not stop Chocolatey.
    private static string ResolveExecutable(PackageManagerBackend backend)
    {
        if (backend == PackageManagerBackend.Chocolatey &&
            Environment.GetEnvironmentVariable("ChocolateyInstall", EnvironmentVariableTarget.Machine) is { Length: > 0 } root)
        {
            string direct = Path.Combine(root, "choco.exe");
            if (File.Exists(direct)) return direct;
        }
        return GetBackendExecutable(backend);
    }

    internal static PackageExit ClassifyExitCode(PackageManagerBackend backend, bool uninstall, int exitCode) => (backend, exitCode) switch
    {
        (_, 0) => PackageExit.Succeeded,
        (PackageManagerBackend.Winget, WingetNoApplicableUpdate) when !uninstall => PackageExit.AlreadyDone,
        (PackageManagerBackend.Winget, WingetRestartToFinish or WingetRestartInitiated) => PackageExit.RestartRequired,
        (PackageManagerBackend.Chocolatey, MsiRestartRequired or MsiRestartInitiated) => PackageExit.RestartRequired,
        (PackageManagerBackend.Chocolatey, MsiUnknownProduct or MsiProductUninstalled) when uninstall => PackageExit.AlreadyDone,
        _ => PackageExit.Failed
    };

    public static async Task<PackageOperationResult> RunPackageActionAsync(
        PackageManagerBackend backend,
        string packageId,
        string displayName,
        bool uninstall,
        CancellationToken cancellationToken = default)
    {
        if (!IsValidPackageId(packageId))
            return new(packageId ?? "", displayName, false, -1, $"No valid {backend} package ID for {displayName}.");
        if (cancellationToken.IsCancellationRequested)
            return new(packageId, displayName, false, -2, $"{displayName} was not started.", Cancelled: true);

        string[] args = uninstall ? BuildUninstallArgs(backend, packageId) : BuildInstallArgs(backend, packageId);
        var run = await RunProcessAsync(ResolveExecutable(backend), args, timeout: null, cancellationToken).ConfigureAwait(false);
        var exit = run.Cancelled ? PackageExit.Failed : ClassifyExitCode(backend, uninstall, run.ExitCode);
        bool ok = exit != PackageExit.Failed;

        string done = uninstall ? $"Uninstalled {displayName}." : $"Installed or upgraded {displayName}.";
        string summary = exit switch
        {
            PackageExit.Succeeded => done,
            PackageExit.RestartRequired => $"{done} Restart Windows to finish.",
            PackageExit.AlreadyDone => uninstall
                ? $"{displayName} was already uninstalled."
                : $"{displayName} is already installed and up to date.",
            _ when run.Cancelled => $"Stopped {displayName}. If its installer had already started, it may still be running.",
            _ => $"Could not {(uninstall ? "uninstall" : "install or upgrade")} {displayName} (exit {run.ExitCode}): {TrimLine(run.Output)}"
        };

        AuditPackage(
            $"package.{backend.ToString().ToLowerInvariant()}.{(uninstall ? "uninstall" : "install")}",
            $"{displayName} ({packageId}): {summary}",
            ok ? (uninstall ? "Uninstalled" : "Installed") : run.Cancelled ? "Stopped by user" : "Error");

        return new(packageId, displayName, ok, run.ExitCode, summary, exit == PackageExit.RestartRequired, run.Cancelled);
    }

    public static async Task<(bool Success, string Message)> UpgradeAllAsync(
        PackageManagerBackend backend,
        CancellationToken cancellationToken = default)
    {
        var run = await RunProcessAsync(ResolveExecutable(backend), BuildUpgradeAllArgs(backend), timeout: null, cancellationToken).ConfigureAwait(false);
        var exit = run.Cancelled ? PackageExit.Failed : ClassifyExitCode(backend, uninstall: false, run.ExitCode);
        bool ok = exit != PackageExit.Failed;
        string message = exit switch
        {
            PackageExit.Succeeded => $"{backend} finished upgrading apps.",
            PackageExit.RestartRequired => $"{backend} finished upgrading apps. Restart Windows to finish.",
            PackageExit.AlreadyDone => $"{backend} found no upgrades.",
            _ when run.Cancelled => $"Stopped upgrading with {backend}. An installer that had already started may still be running.",
            _ when backend == PackageManagerBackend.Winget && run.ExitCode == WingetUpgradeAllHasFailure =>
                "Winget finished, but some apps could not be upgraded.",
            _ => $"{backend} could not upgrade all apps (exit {run.ExitCode}): {TrimLine(run.Output)}"
        };

        AuditPackage(
            $"package.{backend.ToString().ToLowerInvariant()}.upgrade-all",
            message,
            ok ? "Upgraded" : run.Cancelled ? "Stopped by user" : "Error");

        return (ok, message);
    }

    private static void AuditPackage(string actionId, string details, string afterState)
    {
        try { SafetyCore.AuditLogger.LogAction(actionId, RiskTier.Safe, details, "Not recorded", afterState); }
        catch (Exception ex) { Debug.WriteLine($"Package audit log error: {ex.Message}"); }
    }

    public static async Task<(bool Success, HashSet<string> InstalledIds, string Message)> GetInstalledPackageIdsAsync(
        PackageManagerBackend backend,
        CancellationToken cancellationToken = default)
    {
        string[] args = backend == PackageManagerBackend.Winget
            ? ["list", "--accept-source-agreements"]
            : ["list", "--limit-output"];

        var (exitCode, output, _) = await RunProcessAsync(ResolveExecutable(backend), args, TimeSpan.FromSeconds(60), cancellationToken).ConfigureAwait(false);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (exitCode < 0 || (exitCode != 0 && string.IsNullOrWhiteSpace(output)))
            return (false, ids, $"Could not query installed packages from {backend}: {TrimLine(output)}");

        if (backend == PackageManagerBackend.Winget)
        {
            var matched = MatchInstalledWingetIds(
                output,
                WinUtilAppCatalog.AllApps.Select(a => a.WingetId).Where(id => !string.IsNullOrWhiteSpace(id)));
            foreach (string id in matched) ids.Add(id);
        }
        else
        {
            foreach (string line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                int pipe = line.IndexOf('|');
                if (pipe > 0) ids.Add(line[..pipe].Trim());
            }
        }

        return (true, ids, $"Detected {ids.Count} installed catalog package(s) via {backend}.");
    }

    internal static HashSet<string> MatchInstalledWingetIds(string output, IEnumerable<string> catalogIds)
    {
        var matched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(output)) return matched;

        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lines = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        int idColumnIndex = -1;
        bool tableStarted = false;

        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            if (!tableStarted && line.TrimStart().StartsWith("---", StringComparison.Ordinal))
            {
                if (i > 0)
                {
                    int idx = lines[i - 1].IndexOf(" Id ", StringComparison.OrdinalIgnoreCase);
                    if (idx >= 0) idColumnIndex = idx + 1;
                }
                tableStarted = true;
                continue;
            }

            if (tableStarted && idColumnIndex > 0)
            {
                int start = Math.Min(idColumnIndex, line.Length);
                if (start < line.Length)
                {
                    foreach (string colToken in line[start..].Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
                    {
                        tokens.Add(colToken);
                        break; // Only inspect the Id column token on structured winget list rows
                    }
                }
                continue;
            }

            foreach (string token in line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
                tokens.Add(token);
        }

        foreach (string id in catalogIds)
        {
            if (string.IsNullOrWhiteSpace(id)) continue;
            string lookupId = id.StartsWith("msstore:", StringComparison.OrdinalIgnoreCase)
                ? id["msstore:".Length..]
                : id;
            if (tokens.Contains(lookupId))
                matched.Add(id);
        }
        return matched;
    }

    /// <summary>
    /// With a timeout (read-only queries) the whole process tree is killed on expiry or cancellation. Without one
    /// (package changes) cancellation stops only the started process and leaves its child installers alone.
    /// </summary>
    internal static async Task<(int ExitCode, string Output, bool Cancelled)> RunProcessAsync(
        string fileName,
        string[] arguments,
        TimeSpan? timeout,
        CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string arg in arguments) psi.ArgumentList.Add(arg);

        try
        {
            using var proc = Process.Start(psi);
            if (proc == null) return (-1, $"Failed to start '{fileName}'.", false);
            proc.StandardInput.Close(); // A hidden prompt must fail instead of waiting for input.

            using var stopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (timeout is { } limit) stopCts.CancelAfter(limit);

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(stopCts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(stopCts.Token);

            try
            {
                await proc.WaitForExitAsync(stopCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!proc.HasExited)
            {
                try { proc.Kill(entireProcessTree: timeout != null); }
                catch (Exception ex) { Debug.WriteLine($"Process kill error: {ex.Message}"); }
                await ObserveDrainAsync(stdoutTask, stderrTask).ConfigureAwait(false);
                return cancellationToken.IsCancellationRequested
                    ? (-2, "Stopped by user.", true)
                    : (-2, $"Timed out after {timeout?.TotalSeconds:0}s.", false);
            }
            catch (OperationCanceledException) { /* It finished at the same moment, so report its real result. */ }

            // Bound pipe drain in case an installer spawned a background child inheriting stdout/stderr
            using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            drainCts.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                string stdout = await stdoutTask.WaitAsync(drainCts.Token).ConfigureAwait(false);
                string stderr = await stderrTask.WaitAsync(drainCts.Token).ConfigureAwait(false);
                string combined = string.IsNullOrWhiteSpace(stderr) ? stdout : $"{stdout}\n{stderr}".Trim();
                return (proc.ExitCode, combined, false);
            }
            catch (OperationCanceledException)
            {
                await ObserveDrainAsync(stdoutTask, stderrTask).ConfigureAwait(false);
                return (proc.ExitCode, "", false);
            }
        }
        catch (Exception ex)
        {
            return (-1, $"{fileName} is unavailable or failed to launch: {ex.Message}", false);
        }
    }

    private static async Task ObserveDrainAsync(Task<string> stdoutTask, Task<string> stderrTask)
    {
        try { await Task.WhenAny(Task.WhenAll(stdoutTask, stderrTask), Task.Delay(250)).ConfigureAwait(false); }
        catch (Exception ex) { Debug.WriteLine($"Pipe drain observation notice: {ex.Message}"); }
    }

    private static string TrimLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "No output returned.";
        var line = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? text;
        return line.Length <= 180 ? line : line[..180] + "…";
    }
}
