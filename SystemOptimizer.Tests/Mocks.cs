using System.Collections.Generic;
using System.Threading.Tasks;
using SystemOptimizer.Core;
using SystemOptimizer.Services.Interfaces;

namespace SystemOptimizer.Tests
{
    public class MockSnapshotService : ISnapshotService
    {
        public List<string> CreatedRestorePoints { get; } = new List<string>();
        public List<string> BackedUpRegistryKeys { get; } = new List<string>();
        public List<string> BackedUpDirectories { get; } = new List<string>();

        public bool RestorePointSucceeds { get; set; } = true;
        public bool BackupsSucceed { get; set; } = true;

        public Task<bool> CreateRestorePoint(string description)
        {
            CreatedRestorePoints.Add(description);
            return Task.FromResult(RestorePointSucceeds);
        }

        public bool BackupRegistryKey(string keyPath) { BackedUpRegistryKeys.Add(keyPath); return BackupsSucceed; }
        public bool BackupDirectory(string sourceFolderPath) { BackedUpDirectories.Add(sourceFolderPath); return BackupsSucceed; }
    }

    public class MockAuditLogger : IAuditLogger
    {
        public List<string> Logs { get; } = new List<string>();
        public List<AuditLogEntry> LogEntries { get; } = new List<AuditLogEntry>();

        public void LogAction(string tweakName, RiskTier tier, string actionDetails, string beforeState, string afterState)
        {
            Logs.Add($"{tweakName} | {tier} | {actionDetails} | {beforeState} | {afterState}");
            LogEntries.Add(new AuditLogEntry(System.DateTime.Now, tweakName, tier, actionDetails, beforeState, afterState));
        }

        public IEnumerable<AuditLogEntry> GetLogs() => LogEntries;
    }

    public class MockTweak : ITweakAction
    {
        public string Name => "Mock Tweak";
        public string Description => "A mock tweak for testing.";
        public RiskTier RiskLevel => RiskTier.Safe;
        public bool IsSecuritySensitive => false;

        public bool Applied { get; private set; }
        public bool Reverted { get; private set; }
        public bool IsApplied => Applied;

        public void Apply() => Applied = true;
        public void Revert() => Reverted = true;

        public IEnumerable<string> GetModifiedRegistryKeys() => new[] { @"HKCU\Software\Mock" };
        public IEnumerable<string> GetModifiedServices() => new string[0];
        public IEnumerable<string> GetModifiedFiles() => new string[0];
        public IEnumerable<string> GetExecutedCommands() => new string[0];
    }
}
