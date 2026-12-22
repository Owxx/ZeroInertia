using System.IO;
using System.Text.Json;
using SystemOptimizer.Core.Recovery;
using SystemOptimizer.Services.Interfaces;

namespace SystemOptimizer.Core;

public sealed class StateSnapshotService : ISnapshotService
{
    public static RegistryOperations.IRegistryJournalStore CreatePilotJournalStore()
        => new DurablePilotJournalStore(RecoveryStore.CreateDefault(), SafetyCore.AuditLogger);

    public static RecoveryInspection InspectRecovery()
    {
        try
        {
            var store = RecoveryStore.CreateDefault();
            var operations = store.ReadAll();
            var summaries = operations.Select(m => new RecoverySummary(m.OperationId, m.ActionId, m.StartedAt,
                m.Stage, m.PrimaryError, FindRestoreProblem(m, store) ?? m.RecoveryError)).ToList();
            string? legacyProblem = null;
            try { AddLegacyJournal(operations, summaries); }
            catch (Exception error)
            {
                string problem = "The Classic Context Menu record from an earlier version cannot be restored: " + error.Message;
                int migrated = Array.FindIndex(operations, m => m.LegacyJournalSha256 != null);
                if (migrated >= 0) summaries[migrated] = summaries[migrated] with { RecoveryError = problem };
                else legacyProblem = problem;
            }
            return new(summaries.OrderByDescending(m => m.StartedAt).ToArray(), legacyProblem);
        }
        catch (Exception error) { return new([], error.Message); }
    }

    // One record that cannot be restored must stay visible without hiding the others.
    private static string? FindRestoreProblem(RecoveryManifest operation, RecoveryStore store)
    {
        if (operation.Stage == RecoveryStage.Restored) return null;
        try { RecoveryCatalog.ForRestore(operation, store); return null; }
        catch (Exception error) { return "This record cannot be restored: " + error.Message; }
    }

    private static void AddLegacyJournal(RecoveryManifest[] operations, List<RecoverySummary> summaries)
    {
        string legacyPath = Path.Combine(SystemOptimizer.Core.AppPaths.LocalData, "operations", "classic-context-menu.json");
        if (File.Exists(legacyPath))
        {
            var legacy = RegistryOperations.FileRegistryJournalStore.CreateDefault().Load();
            if (legacy != null && !operations.Any(m => m.LegacyJournalSha256 != null))
                summaries.Add(new(legacy.OperationId, legacy.ActionId, legacy.StartedAt, legacy.Stage switch
                {
                    RegistryOperations.RegistryOperationStage.Prepared => RecoveryStage.Prepared,
                    RegistryOperations.RegistryOperationStage.Applying => RecoveryStage.Executing,
                    RegistryOperations.RegistryOperationStage.Applied => RecoveryStage.Applied,
                    RegistryOperations.RegistryOperationStage.Restoring => RecoveryStage.Restoring,
                    RegistryOperations.RegistryOperationStage.Restored => RecoveryStage.Restored,
                    _ => RecoveryStage.RecoveryRequired
                }, legacy.PrimaryError ?? legacy.Error, legacy.RecoveryError));
            else if (operations.Any(m => m.LegacyJournalSha256 != null))
            {
                string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(LocalStorage.ReadBounded(legacyPath, 65536)));
                if (!operations.Any(m => m.LegacyJournalSha256 == hash)) throw new InvalidDataException("Legacy journal changed after migration.");
            }
        }
        else if (operations.Any(m => m.LegacyJournalSha256 != null)) throw new InvalidDataException("Migrated legacy journal is missing.");
    }

    internal static int RetainCompletedRecovery()
    {
        var store = RecoveryStore.CreateDefault();
        using var lease = store.AcquireLease();
        return store.Retain(SafetyCore.AuditLogger);
    }

    public static string InspectLegacyStorage()
    {
        var roots = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SystemOptimizer"),
            SystemOptimizer.Core.AppPaths.RoamingData
        };
        var descriptions = new List<string>();
        foreach (string root in roots)
        {
            try
            {
                LocalStorage.ValidatePath(root);
                if (!Directory.Exists(root)) continue;
                var files = Directory.EnumerateFiles(root).Where(p => Path.GetExtension(p) is ".zip" or ".reg" ||
                    Path.GetFileName(p).Equals("snapshots.json", StringComparison.OrdinalIgnoreCase)).Take(129).ToArray();
                if (files.Length > 0) descriptions.Add($"{root}: {Math.Min(files.Length, 128)}{(files.Length > 128 ? "+" : "")} legacy backup/index files retained; no automatic import or deletion.");
            }
            catch (Exception error) { descriptions.Add(root + ": inventory unavailable: " + error.Message); }
        }
        return descriptions.Count == 0 ? "No legacy archive/index files were found in the inspected storage roots." : string.Join("\n", descriptions);
    }

    public async Task<bool> CreateRestorePoint(string description)
    {
        MutationAvailability.RequireMigrated();
        var (success, _) = await CreateSystemRestorePointDetailedAsync(description).ConfigureAwait(false);
        return success;
    }

    public static Task<(bool Success, string Message)> CreateSystemRestorePointDetailedAsync(string description)
    {
        MutationAvailability.RequireMigrated();
        return Task.Run(() =>
        {
            string safeDesc = new string((description ?? "ZeroInertia").Where(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or ':').ToArray()).Trim();
            if (string.IsNullOrEmpty(safeDesc)) safeDesc = "ZeroInertia Manual Backup";
            if (safeDesc.Length > 60) safeDesc = safeDesc[..60];

            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                psi.ArgumentList.Add("-NoProfile");
                psi.ArgumentList.Add("-NonInteractive");
                psi.ArgumentList.Add("-Command");
                psi.ArgumentList.Add($"Checkpoint-Computer -Description '{safeDesc}' -RestorePointType MODIFY_SETTINGS -ErrorAction Stop -WarningAction Stop");

                using var proc = System.Diagnostics.Process.Start(psi);
                if (proc == null)
                {
                    const string startFail = "Could not launch PowerShell to run Checkpoint-Computer.";
                    SafetyCore.AuditLogger.LogAction("SystemRestorePoint", RiskTier.Safe, startFail, "None", "Error");
                    return (false, startFail);
                }

                var stdoutTask = proc.StandardOutput.ReadToEndAsync();
                var stderrTask = proc.StandardError.ReadToEndAsync();

                if (!proc.WaitForExit(120_000))
                {
                    try { proc.Kill(entireProcessTree: true); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
                    const string timeoutMsg = "Timed out after 120s waiting for Windows System Restore (Checkpoint-Computer).";
                    SafetyCore.AuditLogger.LogAction("SystemRestorePoint", RiskTier.Safe, timeoutMsg, "None", "Timeout");
                    return (false, timeoutMsg);
                }

                string stderr = stderrTask.GetAwaiter().GetResult().Trim();
                if (proc.ExitCode == 0)
                {
                    string okMsg = $"Windows System Restore point created: '{safeDesc}'.";
                    SafetyCore.AuditLogger.LogAction("SystemRestorePoint", RiskTier.Safe, okMsg, "None", "Created");
                    return (true, okMsg);
                }

                string detail = string.IsNullOrWhiteSpace(stderr)
                    ? $"Checkpoint-Computer exited with code {proc.ExitCode}."
                    : stderr;
                string errMsg = $"Could not create Windows System Restore point.\n\nDetails: {detail}\n\nNote: Windows requires Administrator privileges, System Protection enabled on the OS drive (C:), and limits restore points to once per 24 hours by default.";
                SafetyCore.AuditLogger.LogAction("SystemRestorePoint", RiskTier.Safe, detail, "None", "Error");
                return (false, errMsg);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"CreateRestorePoint error: {ex.Message}");
                try { SafetyCore.AuditLogger.LogAction("SystemRestorePoint", RiskTier.Safe, ex.Message, "None", "Error"); }
                catch (Exception logEx) { System.Diagnostics.Debug.WriteLine(logEx.Message); }
                return (false, $"System Restore checkpoint failed: {ex.Message}");
            }
        });
    }

    public const string SystemRestoreGuidance = "Windows System Restore creates best-effort restore points when System Protection is enabled on the OS drive.";

    private const long MaxDirectoryBackupBytes = 64L * 1024 * 1024;
    private const int MaxDirectoryBackupFiles = 500;
    private const int MaxDirectoryBackupDepth = 8;

    public bool BackupRegistryKey(string keyPath)
    {
        MutationAvailability.RequireMigrated();
        if (string.IsNullOrWhiteSpace(keyPath)) return true;
        if (TryRegistryKeyExists(keyPath, out bool exists) && !exists)
        {
            // An absent key has no content to lose; its "original state" is simply missing.
            try { SafetyCore.AuditLogger.LogAction("BackupRegistryKey", RiskTier.Safe, $"'{keyPath}' does not exist yet; nothing to export.", "Absent", "Absent"); }
            catch (Exception logEx) { System.Diagnostics.Debug.WriteLine(logEx.Message); }
            return true;
        }
        string? outFile = null;
        try
        {
            string dir = Path.Combine(SystemOptimizer.Core.AppPaths.LocalData, "beta-backups", "registry");
            Directory.CreateDirectory(dir);
            string safeName = SanitizeFileToken(keyPath, 64);
            outFile = Path.Combine(dir, $"{DateTime.UtcNow:yyyyMMdd_HHmmssfff}_{safeName}.reg");

            var psi = new System.Diagnostics.ProcessStartInfo("reg.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("export");
            psi.ArgumentList.Add(keyPath);
            psi.ArgumentList.Add(outFile);
            psi.ArgumentList.Add("/y");
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc == null)
            {
                string msg = $"BackupRegistryKey failed to start reg.exe for '{keyPath}'.";
                System.Diagnostics.Debug.WriteLine(msg);
                SafetyCore.AuditLogger.LogAction("BackupRegistryKey", RiskTier.Safe, msg, "Before", "Error");
                return false;
            }

            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();

            if (!proc.WaitForExit(10_000))
            {
                try { proc.Kill(entireProcessTree: true); }
                catch (Exception killEx) { System.Diagnostics.Debug.WriteLine(killEx.Message); }
                TryDeleteFile(outFile);
                string timeoutMsg = $"BackupRegistryKey timed out after 10s exporting '{keyPath}'.";
                System.Diagnostics.Debug.WriteLine(timeoutMsg);
                SafetyCore.AuditLogger.LogAction("BackupRegistryKey", RiskTier.Safe, timeoutMsg, "Before", "Timeout");
                return false;
            }

            string stdout = stdoutTask.GetAwaiter().GetResult().Trim();
            string stderr = stderrTask.GetAwaiter().GetResult().Trim();

            if (proc.ExitCode != 0)
            {
                TryDeleteFile(outFile);
                string detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
                string errMsg = $"BackupRegistryKey failed (exit {proc.ExitCode}) for '{keyPath}': {detail}";
                System.Diagnostics.Debug.WriteLine(errMsg);
                SafetyCore.AuditLogger.LogAction("BackupRegistryKey", RiskTier.Safe, errMsg, "Before", "Error");
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            TryDeleteFile(outFile);
            System.Diagnostics.Debug.WriteLine($"BackupRegistryKey error ({keyPath}): {ex.Message}");
            SystemOptimizer.Services.ErrorRouter.Report("StateSnapshotService", $"BackupRegistryKey:{keyPath}", ex);
            return false;
        }
    }

    internal static bool TryRegistryKeyExists(string keyPath, out bool exists)
    {
        exists = false;
        int slash = keyPath.IndexOf('\\');
        string hiveName = (slash < 0 ? keyPath : keyPath[..slash]).Trim().ToUpperInvariant();
        string subKey = slash < 0 ? string.Empty : keyPath[(slash + 1)..].Trim('\\');
        Microsoft.Win32.RegistryKey? hive = hiveName switch
        {
            "HKEY_LOCAL_MACHINE" or "HKLM" => Microsoft.Win32.Registry.LocalMachine,
            "HKEY_CURRENT_USER" or "HKCU" => Microsoft.Win32.Registry.CurrentUser,
            "HKEY_CLASSES_ROOT" or "HKCR" => Microsoft.Win32.Registry.ClassesRoot,
            "HKEY_USERS" or "HKU" => Microsoft.Win32.Registry.Users,
            _ => null
        };
        if (hive == null) return false;
        try
        {
            using var key = subKey.Length == 0 ? null : hive.OpenSubKey(subKey, writable: false);
            exists = subKey.Length == 0 || key != null;
            return true;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException || ex is UnauthorizedAccessException || ex is IOException)
        {
            return false;
        }
    }

    public bool BackupDirectory(string sourceFolderPath)
    {
        MutationAvailability.RequireMigrated();
        if (string.IsNullOrWhiteSpace(sourceFolderPath))
        {
            System.Diagnostics.Debug.WriteLine("[StateSnapshotService] BackupDirectory skipped: empty path.");
            return true;
        }

        try
        {
            string validatedSource = LocalStorage.ValidatePath(sourceFolderPath);
            bool isFile = File.Exists(validatedSource);
            bool isDir = Directory.Exists(validatedSource);
            if (!isFile && !isDir)
            {
                string missingMsg = $"BackupDirectory skipped: path does not exist ('{validatedSource}').";
                System.Diagnostics.Debug.WriteLine(missingMsg);
                SafetyCore.AuditLogger.LogAction("BackupDirectory", RiskTier.Safe, missingMsg, "Before", "Skipped");
                return true;
            }

            string backupRoot = Path.Combine(
                SystemOptimizer.Core.AppPaths.LocalData, "beta-backups", "files");
            Directory.CreateDirectory(backupRoot);
            LocalStorage.ValidatePath(backupRoot);

            string safeName = SanitizeFileToken(Path.GetFileName(validatedSource.TrimEnd('\\')) is { Length: > 0 } leaf ? leaf : validatedSource, 48);
            string snapshotDir = Path.Combine(backupRoot, $"{DateTime.UtcNow:yyyyMMdd_HHmmssfff}_{safeName}");
            Directory.CreateDirectory(snapshotDir);

            int copiedFiles = 0;
            long totalBytes = 0;
            var skippedPaths = new List<string>();
            bool truncated = false;

            if (isFile)
            {
                var fi = new FileInfo(validatedSource);
                if ((fi.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    skippedPaths.Add(validatedSource);
                }
                else if (fi.Length <= MaxDirectoryBackupBytes)
                {
                    LocalStorage.RequireFreeSpace(snapshotDir, fi.Length);
                    File.Copy(validatedSource, Path.Combine(snapshotDir, fi.Name), overwrite: true);
                    copiedFiles = 1;
                    totalBytes = fi.Length;
                }
                else
                {
                    truncated = true;
                }
            }
            else
            {
                LocalStorage.RequireFreeSpace(snapshotDir, 1024 * 1024);
                CopyDirectoryBounded(validatedSource, snapshotDir, 0, ref copiedFiles, ref totalBytes, skippedPaths, ref truncated);
            }

            var manifest = new
            {
                SourcePath = validatedSource,
                CapturedAtUtc = DateTimeOffset.UtcNow,
                CopiedFiles = copiedFiles,
                TotalBytes = totalBytes,
                SkippedEntries = skippedPaths.Count,
                SkippedPaths = skippedPaths,
                Truncated = truncated
            };
            File.WriteAllText(
                Path.Combine(snapshotDir, "snapshot-manifest.json"),
                JsonSerializer.Serialize(manifest, RecoveryJson.Options));

            bool complete = !truncated && skippedPaths.Count == 0;
            SafetyCore.AuditLogger.LogAction(
                "BackupDirectory",
                RiskTier.Safe,
                $"Snapshot saved for '{validatedSource}' ({copiedFiles} file(s), {totalBytes} bytes, skipped {skippedPaths.Count}, truncated={truncated}).",
                "Before",
                complete ? "BackedUp" : truncated ? "Truncated" : "Incomplete");
            // A partial snapshot is not a usable backup: callers must not treat it as one.
            return complete;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"BackupDirectory failed ({sourceFolderPath}): {ex.Message}");
            SystemOptimizer.Services.ErrorRouter.Report("StateSnapshotService", $"BackupDirectory:{sourceFolderPath}", ex);
            return false;
        }
    }

    private static void CopyDirectoryBounded(
        string sourceDir,
        string destDir,
        int depth,
        ref int copiedFiles,
        ref long totalBytes,
        List<string> skippedPaths,
        ref bool truncated)
    {
        if (depth > MaxDirectoryBackupDepth)
        {
            truncated = true;
            return;
        }

        Directory.CreateDirectory(destDir);

        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(sourceDir); }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"BackupDirectory enumerate files skipped '{sourceDir}': {ex.Message}");
            skippedPaths.Add(sourceDir);
            return;
        }

        foreach (string file in files)
        {
            if (copiedFiles >= MaxDirectoryBackupFiles || totalBytes >= MaxDirectoryBackupBytes)
            {
                truncated = true;
                return;
            }

            try
            {
                var fi = new FileInfo(file);
                if ((fi.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    skippedPaths.Add(file);
                    continue;
                }
                if (totalBytes + fi.Length > MaxDirectoryBackupBytes)
                {
                    truncated = true;
                    continue;
                }
                File.Copy(file, Path.Combine(destDir, fi.Name), overwrite: true);
                copiedFiles++;
                totalBytes += fi.Length;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"BackupDirectory skipped file '{file}': {ex.Message}");
                skippedPaths.Add(file);
            }
        }

        IEnumerable<string> subDirs;
        try { subDirs = Directory.EnumerateDirectories(sourceDir); }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"BackupDirectory enumerate dirs skipped '{sourceDir}': {ex.Message}");
            skippedPaths.Add(sourceDir);
            return;
        }

        foreach (string subDir in subDirs)
        {
            if (copiedFiles >= MaxDirectoryBackupFiles || totalBytes >= MaxDirectoryBackupBytes)
            {
                truncated = true;
                return;
            }

            try
            {
                var di = new DirectoryInfo(subDir);
                if ((di.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    skippedPaths.Add(subDir);
                    continue;
                }
                CopyDirectoryBounded(subDir, Path.Combine(destDir, di.Name), depth + 1, ref copiedFiles, ref totalBytes, skippedPaths, ref truncated);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"BackupDirectory skipped subdir '{subDir}': {ex.Message}");
                skippedPaths.Add(subDir);
            }
        }
    }

    private static string SanitizeFileToken(string raw, int maxLen)
    {
        string safe = new string(raw.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray()).Trim('_');
        if (string.IsNullOrEmpty(safe)) safe = "snapshot";
        return safe.Length <= maxLen ? safe : safe[..maxLen];
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Cleanup notice ({path}): {ex.Message}"); }
    }
}
