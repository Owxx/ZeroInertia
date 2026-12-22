using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using SystemOptimizer.Core;
using SystemOptimizer.Services.Interfaces;

namespace SystemOptimizer.Tests
{
    [TestClass]
    public class SafetyCoreTests
    {
        private sealed class EmptyDryRunResolver : IDryRunResolver
        {
            public IEnumerable<string> GetModifiedRegistryKeys() => [];
            public IEnumerable<string> GetModifiedServices() => ["DiagTrack"];
            public IEnumerable<string> GetModifiedFiles() => [];
            public IEnumerable<string> GetExecutedCommands() => [];
        }

        private sealed class TargetedDryRunResolver(string[] keys, string[] files) : IDryRunResolver
        {
            public IEnumerable<string> GetModifiedRegistryKeys() => keys;
            public IEnumerable<string> GetModifiedServices() => [];
            public IEnumerable<string> GetModifiedFiles() => files;
            public IEnumerable<string> GetExecutedCommands() => [];
        }

        private MockSnapshotService _snapshotService = null!;
        private MockAuditLogger _auditLogger = null!;
        private ISnapshotService _previousSnapshotService = null!;
        private IAuditLogger _previousAuditLogger = null!;
        private Func<bool>? _previousElevatedOverride;
        private Func<string, string, bool>? _previousConfirmationOverride;

        [TestInitialize]
        public void Setup()
        {
            _previousSnapshotService = SafetyCore.SnapshotService;
            _previousAuditLogger = SafetyCore.AuditLogger;
            _previousElevatedOverride = SafetyCore.IsElevatedOverride;
            _previousConfirmationOverride = SafetyCore.ConfirmationOverride;

            _snapshotService = new MockSnapshotService();
            _auditLogger = new MockAuditLogger();

            SafetyCore.SnapshotService = _snapshotService;
            SafetyCore.AuditLogger = _auditLogger;
            SafetyCore.IsElevatedOverride = () => true;
            SafetyCore.ConfirmationOverride = null;
        }

        [TestCleanup]
        public void Cleanup()
        {
            SafetyCore.SnapshotService = _previousSnapshotService;
            SafetyCore.AuditLogger = _previousAuditLogger;
            SafetyCore.IsElevatedOverride = _previousElevatedOverride;
            SafetyCore.ConfirmationOverride = _previousConfirmationOverride;
        }

        [TestMethod]
        public async Task ExecuteWithSafetyResultAsync_TakesSnapshotAndLogs()
        {
            var tweak = new MockTweak();

            var result = await SafetyCore.ExecuteWithSafetyResultAsync(tweak.Name, tweak.RiskLevel, "Applying mock tweak",
                () => { tweak.Apply(); return Task.CompletedTask; });
            Assert.IsTrue(result.Success);
            Assert.IsTrue(tweak.Applied);
            Assert.AreEqual(1, _snapshotService.CreatedRestorePoints.Count);
            Assert.AreEqual("Before: Mock Tweak", _snapshotService.CreatedRestorePoints[0]);

            Assert.AreEqual(1, _auditLogger.Logs.Count);
            Assert.IsTrue(_auditLogger.Logs[0].Contains("Mock Tweak"));
            Assert.IsTrue(_auditLogger.Logs[0].Contains("Applying mock tweak"));
        }

        [TestMethod]
        public async Task ExecuteWithSafetyResultAsync_LogsErrorAndReportsItToTheCaller()
        {
            var tweak = new MockTweak();

            var result = await SafetyCore.ExecuteWithSafetyResultAsync(tweak.Name, tweak.RiskLevel, "Applying failing tweak",
                () => throw new InvalidOperationException("Simulated failure"));
            Assert.AreEqual(SafetyExecutionOutcome.Failed, result.Outcome);
            Assert.AreEqual("Simulated failure", result.Error);
            Assert.AreEqual(1, _snapshotService.CreatedRestorePoints.Count);
            Assert.AreEqual(1, _auditLogger.Logs.Count);
            Assert.IsTrue(_auditLogger.Logs[0].Contains("FAILED: Simulated failure"));
            Assert.IsTrue(_auditLogger.Logs[0].Contains("Error"));
        }

        [TestMethod]
        public async Task ExecuteWithSafetyResultAsync_PropagatesExceptionAsFailedResult()
        {
            var expected = new InvalidOperationException("Disk quota exceeded");
            var result = await SafetyCore.ExecuteWithSafetyResultAsync(
                "Failing Tweak",
                RiskTier.Safe,
                "Running action expected to fail",
                () => Task.FromException(expected));

            Assert.IsFalse(result.Success, "Exceptions must never silently return success.");
            Assert.AreEqual(SafetyExecutionOutcome.Failed, result.Outcome);
            Assert.IsFalse(result.Cancelled);
            Assert.IsFalse(result.Rejected);
            Assert.AreEqual("Disk quota exceeded", result.Error);
            Assert.AreSame(expected, result.Exception);
            Assert.AreEqual(1, _auditLogger.Logs.Count);
            StringAssert.Contains(_auditLogger.Logs[0], "FAILED: Disk quota exceeded");
        }

        [TestMethod]
        public async Task ExecuteWithSafetyResultAsync_ConfirmationFlow_RespectsSinglePromptAndSkipConfirmation()
        {
            int promptCount = 0;
            bool executed = false;

            // User declines confirmation -> Cancelled, zero execution, zero snapshot
            SafetyCore.ConfirmationOverride = (_, _) => { promptCount++; return false; };
            var declined = await SafetyCore.ExecuteWithSafetyResultAsync(
                "Advanced Tweak",
                RiskTier.Advanced,
                "Declined action",
                () => { executed = true; return Task.CompletedTask; },
                skipConfirmation: false);

            Assert.IsFalse(declined.Success);
            Assert.AreEqual(SafetyExecutionOutcome.Cancelled, declined.Outcome);
            Assert.IsTrue(declined.Cancelled);
            Assert.AreEqual(1, promptCount);
            Assert.IsFalse(executed);
            Assert.AreEqual(0, _snapshotService.CreatedRestorePoints.Count);

            // User accepts confirmation -> prompted exactly once and executed
            SafetyCore.ConfirmationOverride = (_, _) => { promptCount++; return true; };
            var accepted = await SafetyCore.ExecuteWithSafetyResultAsync(
                "Advanced Tweak",
                RiskTier.Advanced,
                "Accepted action",
                () => { executed = true; return Task.CompletedTask; },
                skipConfirmation: false);

            Assert.IsTrue(accepted.Success);
            Assert.AreEqual(SafetyExecutionOutcome.Succeeded, accepted.Outcome);
            Assert.AreEqual(2, promptCount);
            Assert.IsTrue(executed);

            // skipConfirmation: true -> never prompts even for Expert tier
            executed = false;
            int countBeforeSkip = promptCount;
            var skipped = await SafetyCore.ExecuteWithSafetyResultAsync(
                "Expert Tweak",
                RiskTier.Expert,
                "UI already confirmed",
                () => { executed = true; return Task.CompletedTask; },
                skipConfirmation: true);

            Assert.IsTrue(skipped.Success);
            Assert.AreEqual(SafetyExecutionOutcome.Succeeded, skipped.Outcome);
            Assert.AreEqual(countBeforeSkip, promptCount, "skipConfirmation=true must prevent duplicate confirmation prompts.");
            Assert.IsTrue(executed);
        }

        [TestMethod]
        public async Task ExecuteWithSafetyResultAsync_NestedSafetyCall_SkipsDuplicatePromptAndBackupAndPropagatesFailure()
        {
            int promptCount = 0;
            SafetyCore.ConfirmationOverride = (_, _) => { promptCount++; return true; };

            var okResult = await SafetyCore.ExecuteWithSafetyResultAsync(
                "Outer Tweak",
                RiskTier.Advanced,
                "Outer scope",
                async () =>
                {
                    var inner = await SafetyCore.ExecuteWithSafetyResultAsync(
                        "Inner Tweak",
                        RiskTier.Advanced,
                        "Nested call inside active safety scope",
                        () => Task.CompletedTask);
                    Assert.IsTrue(inner.Success);
                },
                skipConfirmation: true);

            Assert.IsTrue(okResult.Success);
            Assert.AreEqual(0, promptCount, "Nested SafetyCore call inside skipConfirmation scope must not prompt.");
            Assert.AreEqual(1, _snapshotService.CreatedRestorePoints.Count, "Nested SafetyCore call must not create a duplicate restore point.");

            // Nested failure must propagate to outer SafetyExecutionResult
            var failedResult = await SafetyCore.ExecuteWithSafetyResultAsync(
                "Outer Tweak",
                RiskTier.Advanced,
                "Outer scope with inner failure",
                async () =>
                {
                    var inner = await SafetyCore.ExecuteWithSafetyResultAsync(
                        "Inner Failing Tweak",
                        RiskTier.Advanced,
                        "Inner failure",
                        () => throw new InvalidOperationException("Nested boom"));
                    Assert.AreEqual(SafetyExecutionOutcome.Failed, inner.Outcome);
                    throw inner.Exception!;
                },
                skipConfirmation: true);

            Assert.IsFalse(failedResult.Success, "Nested exception must fail the outer safety result.");
            Assert.AreEqual(SafetyExecutionOutcome.Failed, failedResult.Outcome);
            StringAssert.Contains(failedResult.Error ?? "", "Nested boom");
        }

        [TestMethod]
        public async Task ExecuteWithSafetyResultAsync_UnelevatedSession_ReturnsRejectedWithoutExecution()
        {
            SafetyCore.IsElevatedOverride = () => false;
            bool executed = false;

            var result = await SafetyCore.ExecuteWithSafetyResultAsync(
                "Elevated Tweak",
                RiskTier.Safe,
                "Needs admin",
                () => { executed = true; return Task.CompletedTask; },
                requiresElevation: true,
                skipConfirmation: true);

            Assert.IsFalse(result.Success);
            Assert.AreEqual(SafetyExecutionOutcome.Rejected, result.Outcome);
            Assert.IsTrue(result.Rejected);
            Assert.IsFalse(executed);
            Assert.AreEqual(0, _snapshotService.CreatedRestorePoints.Count);
        }

        [TestMethod]
        public async Task ExecuteWithSafetyResultAsync_EmptyDryRunTargets_FallsBackToCreateRestorePoint()
        {
            var result = await SafetyCore.ExecuteWithSafetyResultAsync(
                "Service-Only Tweak",
                RiskTier.Safe,
                "DryRunResolver with no registry keys or files",
                () => Task.CompletedTask,
                dryRunInfo: new EmptyDryRunResolver());

            Assert.IsTrue(result.Success);
            Assert.AreEqual(1, _snapshotService.CreatedRestorePoints.Count,
                "Passing a dryRunInfo with empty ModifiedRegistryKeys and ModifiedFiles must still create a restore point.");
            Assert.AreEqual(0, _snapshotService.BackedUpRegistryKeys.Count);
            Assert.AreEqual(0, _snapshotService.BackedUpDirectories.Count);
        }

        [TestMethod]
        public async Task ExecuteWithSafetyResultAsync_PopulatedDryRunTargets_BacksUpKeysAndDirectories()
        {
            var dryRun = new TargetedDryRunResolver(
                keys: [@"HKCU\Software\ZeroInertiaTest", "  "],
                files: [@"C:\Temp\ZeroInertiaTest"]);

            var result = await SafetyCore.ExecuteWithSafetyResultAsync(
                "Targeted Tweak",
                RiskTier.Safe,
                "Has explicit backup targets",
                () => Task.CompletedTask,
                dryRunInfo: dryRun);

            Assert.IsTrue(result.Success);
            Assert.AreEqual(0, _snapshotService.CreatedRestorePoints.Count);
            CollectionAssert.AreEqual(new[] { @"HKCU\Software\ZeroInertiaTest" }, _snapshotService.BackedUpRegistryKeys);
            CollectionAssert.AreEqual(new[] { @"C:\Temp\ZeroInertiaTest" }, _snapshotService.BackedUpDirectories);
        }

        [TestMethod]
        public void StateSnapshotService_BackupDirectory_CopiesFilesAndWritesManifest()
        {
            string uniqueToken = "zi_backup_test_" + Guid.NewGuid().ToString("N")[..10];
            string sourceDir = Path.Combine(Path.GetTempPath(), uniqueToken);
            string nestedDir = Path.Combine(sourceDir, "sub");
            string backupRoot = Path.Combine(
                AppPaths.LocalData, "beta-backups", "files");

            Directory.CreateDirectory(nestedDir);
            File.WriteAllText(Path.Combine(sourceDir, "root.txt"), "alpha-data");
            File.WriteAllText(Path.Combine(nestedDir, "child.cfg"), "beta-data");

            string[] existingBefore = Directory.Exists(backupRoot) ? Directory.GetDirectories(backupRoot) : [];
            List<string> createdSnapshots = [];
            try
            {
                var snapshotService = new StateSnapshotService();
                snapshotService.BackupDirectory(sourceDir);

                Assert.IsTrue(Directory.Exists(backupRoot), "Backup root directory should be created.");
                createdSnapshots = Directory.GetDirectories(backupRoot)
                    .Except(existingBefore, StringComparer.OrdinalIgnoreCase)
                    .Where(d => Path.GetFileName(d).Contains(uniqueToken, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                Assert.AreEqual(1, createdSnapshots.Count, "Expected one newly created directory backup snapshot.");
                string snapshotDir = createdSnapshots[0];

                Assert.AreEqual("alpha-data", File.ReadAllText(Path.Combine(snapshotDir, "root.txt")));
                Assert.AreEqual("beta-data", File.ReadAllText(Path.Combine(snapshotDir, "sub", "child.cfg")));

                string manifestPath = Path.Combine(snapshotDir, "snapshot-manifest.json");
                Assert.IsTrue(File.Exists(manifestPath), "BackupDirectory must write snapshot-manifest.json.");
                using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
                Assert.AreEqual(2, doc.RootElement.GetProperty("CopiedFiles").GetInt32());
                Assert.IsFalse(doc.RootElement.GetProperty("Truncated").GetBoolean());
                Assert.IsTrue(_auditLogger.Logs.Any(l => l.Contains("BackupDirectory") && l.Contains("BackedUp")));
            }
            finally
            {
                if (Directory.Exists(sourceDir)) Directory.Delete(sourceDir, recursive: true);
                foreach (var dir in createdSnapshots)
                {
                    if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
                }
            }
        }

        private sealed class ThrowingAuditLogger : IAuditLogger
        {
            public void LogAction(string tweakName, RiskTier tier, string actionDetails, string beforeState, string afterState)
                => throw new UnauthorizedAccessException("audit file owned by another session");
            public IEnumerable<AuditLogEntry> GetLogs() => [];
        }

        [TestMethod]
        public async Task ExecuteWithSafetyResultAsync_AuditWriteFails_DoesNotThrowForRejectedOrCompletedActions()
        {
            SafetyCore.AuditLogger = new ThrowingAuditLogger();

            SafetyCore.IsElevatedOverride = () => false;
            var rejected = await SafetyCore.ExecuteWithSafetyResultAsync("Elevated Tweak", RiskTier.Safe, "Needs admin",
                () => Task.CompletedTask, requiresElevation: true, skipConfirmation: true);
            Assert.AreEqual(SafetyExecutionOutcome.Rejected, rejected.Outcome);

            SafetyCore.IsElevatedOverride = () => true;
            bool executed = false;
            var completed = await SafetyCore.ExecuteWithSafetyResultAsync("Tweak", RiskTier.Safe, "Runs",
                () => { executed = true; return Task.CompletedTask; }, skipConfirmation: true);
            Assert.IsTrue(executed);
            Assert.IsTrue(completed.Success, "A failed informational audit write must not turn a completed action into a crash or failure.");
        }

        [TestMethod]
        public async Task ExecuteWithSafetyResultAsync_AdvancedTierWithoutAnyBackup_AsksAndCancelsWhenDeclined()
        {
            _snapshotService.RestorePointSucceeds = false;
            var prompts = new List<string>();
            SafetyCore.ConfirmationOverride = (_, message) => { prompts.Add(message); return false; };
            bool executed = false;

            var result = await SafetyCore.ExecuteWithSafetyResultAsync("Risky Tweak", RiskTier.Advanced, "Changes services",
                () => { executed = true; return Task.CompletedTask; }, dryRunInfo: new EmptyDryRunResolver(), skipConfirmation: true);

            Assert.IsFalse(executed, "An Advanced action must not run without a backup unless the user agrees.");
            Assert.AreEqual(SafetyExecutionOutcome.Cancelled, result.Outcome);
            Assert.AreEqual(1, prompts.Count);
            StringAssert.Contains(prompts[0], "System Restore point");
        }

        [TestMethod]
        public async Task ExecuteWithSafetyResultAsync_FailedTargetBackup_FallsBackToRestorePoint()
        {
            _snapshotService.BackupsSucceed = false;
            var result = await SafetyCore.ExecuteWithSafetyResultAsync("Targeted Tweak", RiskTier.Advanced, "Has targets",
                () => Task.CompletedTask, dryRunInfo: new TargetedDryRunResolver([@"HKCU\Software\ZeroInertiaTest"], []), skipConfirmation: true);

            Assert.IsTrue(result.Success);
            Assert.AreEqual(1, _snapshotService.CreatedRestorePoints.Count,
                "A failed or truncated target backup must not count as a backup; a restore point is required instead.");
        }

        [TestMethod]
        public async Task ExecuteWithSafetyResultAsync_SafeTierWithoutBackup_ProceedsAndRecordsNoBackup()
        {
            _snapshotService.RestorePointSucceeds = false;
            var result = await SafetyCore.ExecuteWithSafetyResultAsync("Flush DNS", RiskTier.Safe, "One-shot",
                () => Task.CompletedTask, dryRunInfo: new EmptyDryRunResolver());

            Assert.IsTrue(result.Success);
            Assert.IsTrue(_auditLogger.Logs.Any(l => l.Contains("NoBackup")));
        }

        [TestMethod]
        public async Task ExecuteWithSafetyResultAsync_CreateBackupFalse_SkipsRestorePoint()
        {
            var result = await SafetyCore.ExecuteWithSafetyResultAsync("Game Boost", RiskTier.Safe, "Power plan only",
                () => Task.CompletedTask, dryRunInfo: new EmptyDryRunResolver(), requiresElevation: false, createBackup: false);

            Assert.IsTrue(result.Success);
            Assert.AreEqual(0, _snapshotService.CreatedRestorePoints.Count);
        }

        [TestMethod]
        public void GameMode_UsesTheRealBalancedPowerSchemeGuid()
        {
            // Windows' Balanced plan; "powercfg /aliases" lists it as SCHEME_BALANCED.
            Assert.AreEqual("381b4222-f694-41f0-9685-ff5bb260df2e", TweaksEngine.BalancedScheme);
            Assert.AreEqual("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c", TweaksEngine.HighPerformanceScheme);
        }

        [TestMethod]
        public void AuditLogger_DefaultsToPerUserStorage()
        {
            string expected = Path.Combine(AppPaths.LocalData, "audit");
            Assert.AreEqual(expected, SystemOptimizer.Services.AuditLogger.DefaultDirectory);
        }
    }
}
