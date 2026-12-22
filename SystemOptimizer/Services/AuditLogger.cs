using System.Diagnostics;
using System.IO;
using System.Text.Json;
using SystemOptimizer.Core;
using SystemOptimizer.Services.Interfaces;

namespace SystemOptimizer.Services;

// Preparation logging must succeed before the pilot can change registry state.
public sealed class AuditLogger : IAuditLogger
{
    private readonly string _directory;
    private readonly string _logFilePath;
    private readonly int _maxEntries;
    private readonly int _maxBytes;

    public AuditLogger(string? directory = null, int maxEntries = 2000, int maxBytes = 4 * 1024 * 1024)
    {
        if (maxEntries < 2 || maxEntries > 10000)
            throw new ArgumentOutOfRangeException(nameof(maxEntries));
        if (maxBytes < 1024 || maxBytes > 16 * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        _directory = Path.GetFullPath(directory ?? DefaultDirectory);
        if (_directory.StartsWith(@"\\", StringComparison.Ordinal)) throw new ArgumentException("Audit storage must be local.", nameof(directory));
        _logFilePath = Path.Combine(_directory, "audit_log.json");
        _maxEntries = maxEntries;
        _maxBytes = maxBytes;
    }

    // Per-user storage next to the recovery store. The old %ProgramData%\SystemOptimizer location was shared
    // between elevated and standard sessions: whichever session created the file owned it, so the other one
    // hit UnauthorizedAccessException, and a standard-user process could pre-create the folder and plant a
    // corrupt history that blocked every mutation. %LOCALAPPDATA% is writable by both sessions of the same user.
    public static string DefaultDirectory => Path.Combine(
        SystemOptimizer.Core.AppPaths.LocalData, "audit");

    private void ValidatePaths()
    {
        for (DirectoryInfo? parent = new(_directory); parent != null; parent = parent.Parent)
            if (parent.Exists && (parent.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Audit storage cannot traverse a reparse point.");
        foreach (string path in new[] { _logFilePath, _logFilePath + ".lock" })
            if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Audit files cannot be reparse points.");
    }

    private FileStream AcquireLease()
    {
        ValidatePaths();
        Directory.CreateDirectory(_directory);
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            ValidatePaths();
            try { return new FileStream(_logFilePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (elapsed.Elapsed < TimeSpan.FromSeconds(5)) { Thread.Sleep(20); }
        }
    }

    private List<AuditLogEntry> ReadValidated()
    {
        ValidatePaths();
        if (!File.Exists(_logFilePath)) return [];
        using var stream = new FileStream(_logFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > _maxBytes) throw new InvalidDataException("Audit history exceeds the size limit; preserve it for review.");
        try
        {
            var entries = JsonSerializer.Deserialize<List<AuditLogEntry>>(stream)
                ?? throw new InvalidDataException("Audit history is empty or incompatible; preserve it for review.");
            if (entries.Count > 10000 || entries.Any(e => e == null || e.TweakName == null || e.ActionDetails == null ||
                e.BeforeState == null || e.AfterState == null || !Enum.IsDefined(e.Tier)))
                throw new InvalidDataException("Audit history contains invalid entries; preserve it for review.");
            return entries;
        }
        catch (JsonException error) { throw new InvalidDataException("Audit history is corrupt; it was not overwritten.", error); }
    }

    public void LogAction(string tweakName, RiskTier tier, string actionDetails, string beforeState, string afterState)
    {
        ArgumentNullException.ThrowIfNull(tweakName);
        ArgumentNullException.ThrowIfNull(actionDetails);
        ArgumentNullException.ThrowIfNull(beforeState);
        ArgumentNullException.ThrowIfNull(afterState);
        if (!Enum.IsDefined(tier)) throw new ArgumentOutOfRangeException(nameof(tier));
        var entry = new AuditLogEntry(DateTime.UtcNow, tweakName, tier, actionDetails, beforeState, afterState);
        if (JsonSerializer.SerializeToUtf8Bytes(entry).Length > _maxBytes / 2)
            throw new InvalidDataException("Audit event exceeds the size limit; no history was replaced.");
        using var lease = AcquireLease();
        var logs = ReadValidated();
        logs.Add(entry);
        int removed = 0;
        if (logs.Count > _maxEntries - 1)
        {
            int trim = logs.Count - (_maxEntries - 1);
            logs.RemoveRange(0, trim);
            removed += trim;
        }
        byte[] bytes;
        while (true)
        {
            var output = logs.ToList();
            if (removed > 0) output.Insert(0, new(DateTime.UtcNow, "Audit retention", RiskTier.Safe,
                $"Removed {removed} oldest audit events to enforce local history limits. Recovery journals were not removed.", "Retained history", "Bounded history"));
            bytes = JsonSerializer.SerializeToUtf8Bytes(output);
            if (output.Count <= _maxEntries && bytes.Length <= _maxBytes) break;
            if (logs.Count <= 1) throw new InvalidDataException("Audit event cannot fit the bounded history.");
            logs.RemoveAt(0);
            removed++;
        }
        string temporary = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".audit.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            ValidatePaths();
            MoveWithRetry(temporary, _logFilePath);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception cleanupEx) { Debug.WriteLine($"Audit temp cleanup failed: {cleanupEx.Message}"); }
        }
    }

    private void MoveWithRetry(string sourcePath, string destinationPath)
    {
        const int maxAttempts = 8;
        for (int attempt = 1; ; attempt++)
        {
            ValidatePaths();
            try
            {
                File.Move(sourcePath, destinationPath, overwrite: true);
                return;
            }
            catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && attempt < maxAttempts)
            {
                Thread.Sleep(Math.Min(100, attempt * 15));
            }
        }
    }

    public IEnumerable<AuditLogEntry> GetLogs()
    {
        try
        {
            using var lease = AcquireLease();
            return ReadValidated().ToArray();
        }
        catch (UnauthorizedAccessException)
        {
            // Non-elevated UI views reading after an elevated session may lack write rights to .lock
            return ReadValidated().ToArray();
        }
    }
}
