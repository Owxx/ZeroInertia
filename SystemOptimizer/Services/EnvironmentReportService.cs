using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using SystemOptimizer.Core;
using SystemOptimizer.Core.Recovery;
using SystemOptimizer.Core.RegistryOperations;
using SystemOptimizer.Core.Tweaks;
using SystemOptimizer.Services.Interfaces;

namespace SystemOptimizer.Services;

public sealed record EnvironmentReportTweakEntry(
    string ActionId,
    string Name,
    string Category,
    string RiskLevel,
    bool IsSecuritySensitive,
    bool? IsApplied,
    string? ProbeError);

public sealed record EnvironmentReportRecoveryEntry(
    Guid OperationId,
    string ActionId,
    DateTimeOffset StartedAt,
    string Stage,
    string? PrimaryError,
    string? RecoveryError);

public sealed record EnvironmentReportAuditEntry(
    DateTime Timestamp,
    string ActionName,
    string RiskTier,
    string Details,
    string BeforeState,
    string AfterState);

public sealed record EnvironmentReportDocument(
    int SchemaVersion,
    DateTimeOffset GeneratedAtUtc,
    string ApplicationVersion,
    string DotNetVersion,
    string OsDescription,
    string OsVersion,
    string ProcessArchitecture,
    bool IsElevated,
    int ProcessorCount,
    long UptimeSeconds,
    int RegisteredTweakCount,
    int MigratedRecoverableTweakCount,
    EnvironmentReportTweakEntry[] Tweaks,
    string RecoveryStatus,
    string? RecoveryError,
    EnvironmentReportRecoveryEntry[] RecoveryOperations,
    EnvironmentReportAuditEntry[] RecentAuditLogs);

/// <summary>
/// 100% offline, allowlisted read-only diagnostic environment report modeled on WinUtil's
/// Get-WinUtilEnvironmentReport. Collects no credentials, environment secrets, or network data.
/// </summary>
public static class EnvironmentReportService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static EnvironmentReportDocument BuildReport(
        IEnumerable<ITweakAction>? tweaks = null,
        RecoveryInspection? recovery = null,
        IAuditLogger? auditLogger = null,
        Func<bool>? isElevated = null)
    {
        var allTweaks = (tweaks ?? TweakRegistry.RegisteredTweaks).ToArray();
        var asyncTweaks = allTweaks.OfType<IAsyncTweakAction>().ToArray();

        var tweakEntries = new List<EnvironmentReportTweakEntry>(asyncTweaks.Length);
        foreach (var action in asyncTweaks)
        {
            string category = action is WinUtilRegistryTweakAction wu ? wu.Category : "Pilot";
            bool? applied = null;
            string? probeError = null;
            try
            {
                applied = action.IsApplied;
            }
            catch (Exception ex)
            {
                probeError = ex.Message;
            }
            tweakEntries.Add(new(
                action.ActionId,
                action.Name,
                category,
                action.RiskLevel.ToString(),
                action.IsSecuritySensitive,
                applied,
                probeError));
        }

        var inspection = recovery ?? StateSnapshotService.InspectRecovery();
        var recoveryEntries = inspection.Operations
            .Take(50)
            .Select(o => new EnvironmentReportRecoveryEntry(
                o.OperationId,
                o.ActionId,
                o.StartedAt,
                o.Stage.ToString(),
                o.PrimaryError,
                o.RecoveryError))
            .ToArray();

        var logger = auditLogger ?? SafetyCore.AuditLogger;
        var recentLogs = Array.Empty<EnvironmentReportAuditEntry>();
        try
        {
            recentLogs = logger.GetLogs()
                .OrderByDescending(l => l.Timestamp)
                .Take(50)
                .Select(l => new EnvironmentReportAuditEntry(
                    l.Timestamp,
                    l.TweakName,
                    l.Tier.ToString(),
                    l.ActionDetails,
                    l.BeforeState,
                    l.AfterState))
                .ToArray();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"EnvironmentReportService audit read warning: {ex.Message}");
        }

        bool elevated = false;
        try { elevated = (isElevated ?? ElevationManager.IsElevated)(); }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"EnvironmentReportService elevation check failed: {ex.Message}");
            elevated = false;
        }

        return new(
            SchemaVersion: 1,
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            ApplicationVersion: AppVersion.Display,
            DotNetVersion: RuntimeInformation.FrameworkDescription,
            OsDescription: RuntimeInformation.OSDescription,
            OsVersion: Environment.OSVersion.Version.ToString(),
            ProcessArchitecture: RuntimeInformation.ProcessArchitecture.ToString(),
            IsElevated: elevated,
            ProcessorCount: Environment.ProcessorCount,
            UptimeSeconds: Environment.TickCount64 / 1000L,
            RegisteredTweakCount: allTweaks.Length,
            MigratedRecoverableTweakCount: asyncTweaks.Length,
            Tweaks: tweakEntries.ToArray(),
            RecoveryStatus: inspection.Description,
            RecoveryError: inspection.Error,
            RecoveryOperations: recoveryEntries,
            RecentAuditLogs: recentLogs);
    }

    public static string SerializeReport(EnvironmentReportDocument report) =>
        JsonSerializer.Serialize(report, JsonOptions);

    public static void ExportToFile(string filePath, EnvironmentReportDocument? report = null)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("Export path cannot be empty.", nameof(filePath));

        string fullPath = LocalStorage.ValidatePath(filePath);
        if (File.Exists(fullPath) && (File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Refusing to overwrite a symlink/reparse point.");

        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
            LocalStorage.ValidatePath(directory);
        }

        var doc = report ?? BuildReport();
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(doc, JsonOptions);

        string tempPath = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tempPath, fullPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); }
            catch (Exception cleanupEx) { System.Diagnostics.Debug.WriteLine($"EnvironmentReport temp cleanup failed: {cleanupEx.Message}"); }
        }
    }
}
