#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using SystemOptimizer.Services;
using SystemOptimizer.Services.Interfaces;

namespace SystemOptimizer.Core
{
    public enum SafetyExecutionOutcome
    {
        Succeeded,
        Cancelled,
        Rejected,
        Failed
    }

    public sealed record SafetyExecutionResult(
        bool Success,
        SafetyExecutionOutcome Outcome,
        string? Error = null,
        Exception? Exception = null)
    {
        public bool Cancelled => Outcome == SafetyExecutionOutcome.Cancelled;
        public bool Rejected => Outcome == SafetyExecutionOutcome.Rejected;
    }

    public static class SafetyCore
    {
        internal static readonly SemaphoreSlim RecoveryGate = new(1, 1);
        private static readonly AsyncLocal<bool> ActiveSafetyScope = new();

        public static Task<RegistryOperations.TweakOperationResult> ExecutePilotAsync(bool restore, System.Threading.CancellationToken cancellationToken = default)
        {
            if (restore) return RestoreLatestRecoveryAsync(RegistryOperations.ClassicMenuTarget.ActionId, cancellationToken);
            var executor = new RegistryOperations.RegistryTweakExecutor(new RegistryOperations.WindowsClassicMenuStore(),
                StateSnapshotService.CreatePilotJournalStore(), AuditLogger,
                () => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000),
                () => IsElevatedOverride?.Invoke() ?? ElevationManager.IsElevated());
            return executor.ApplyAsync(cancellationToken);
        }

        public static Task<RegistryOperations.TweakOperationResult> ExecuteRegistryTweakAsync(
            RegistryOperations.RegistryTweakSpec spec,
            bool restore,
            System.Threading.CancellationToken cancellationToken = default)
        {
            if (restore) return RestoreLatestRecoveryAsync(spec.ActionId, cancellationToken);
            bool IsSupported() => spec.MinWindowsBuild <= 0 || OperatingSystem.IsWindowsVersionAtLeast(10, 0, spec.MinWindowsBuild);
            var executor = new RegistryOperations.MultiRegistryExecutor(
                spec,
                new RegistryOperations.WindowsMultiRegistryTree(),
                Recovery.RecoveryStore.CreateDefault(),
                AuditLogger,
                IsSupported,
                () => IsElevatedOverride?.Invoke() ?? ElevationManager.IsElevated());
            return executor.ExecuteAsync(false, cancellationToken);
        }

        public static async Task<RegistryOperations.TweakOperationResult> RestoreLatestRecoveryAsync(string? actionId = null,
            System.Threading.CancellationToken cancellationToken = default, Guid? selectedOperationId = null)
        {
            var started = DateTimeOffset.UtcNow;
            string effectiveActionId = actionId ?? RegistryOperations.ClassicMenuTarget.ActionId;
            bool requiresWin11 = actionId == RegistryOperations.ClassicMenuTarget.ActionId;
            bool osOk = requiresWin11
                ? OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)
                : OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041);
            if (!osOk || !(IsElevatedOverride?.Invoke() ?? ElevationManager.IsElevated()))
                return new(null, RegistryOperations.OperationOutcome.Rejected, "Recovery requires a supported elevated Windows session.")
                { ActionId = effectiveActionId, StartedAt = started, CompletedAt = DateTimeOffset.UtcNow };
            if (cancellationToken.IsCancellationRequested)
                return new(null, RegistryOperations.OperationOutcome.Cancelled, "Cancelled before recovery.")
                { ActionId = effectiveActionId, StartedAt = started, CompletedAt = DateTimeOffset.UtcNow };

            try { await RecoveryGate.WaitAsync(cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                return new(null, RegistryOperations.OperationOutcome.Cancelled, "Cancelled before recovery.")
                { ActionId = effectiveActionId, StartedAt = started, CompletedAt = DateTimeOffset.UtcNow };
            }
            try
            {
                // Once restoration starts, finish/reconcile each resource; do not abandon a partially restored group on UI cancellation.
                var result = await Task.Run(() => new Recovery.GroupedRecoveryCoordinator(Recovery.RecoveryStore.CreateDefault(), AuditLogger)
                    .RestoreLatest(actionId, selectedOperationId)).ConfigureAwait(false);
                return result with { StartedAt = started, CompletedAt = DateTimeOffset.UtcNow };
            }
            finally { RecoveryGate.Release(); }
        }

        /// <summary>
        /// Closes one recovery record and keeps the values that are in the registry now. Use it when a restore reports a
        /// conflict and the current values are the ones to keep. Nothing outside the record is written.
        /// </summary>
        public static async Task<RegistryOperations.TweakOperationResult> CloseRecoveryKeepingCurrentValuesAsync(Guid operationId)
        {
            var started = DateTimeOffset.UtcNow;
            if (!(IsElevatedOverride?.Invoke() ?? ElevationManager.IsElevated()))
                return new(operationId, RegistryOperations.OperationOutcome.Rejected, "Administrator privileges are required.")
                { StartedAt = started, CompletedAt = DateTimeOffset.UtcNow };
            await RecoveryGate.WaitAsync().ConfigureAwait(false);
            try
            {
                var result = await Task.Run(() => new Recovery.GroupedRecoveryCoordinator(Recovery.RecoveryStore.CreateDefault(), AuditLogger)
                    .CloseKeepingCurrentValues(operationId)).ConfigureAwait(false);
                return result with { StartedAt = started, CompletedAt = DateTimeOffset.UtcNow };
            }
            finally { RecoveryGate.Release(); }
        }

        public static Task<int> RetainCompletedRecoveryAsync() => Task.Run(() => StateSnapshotService.RetainCompletedRecovery());

        public static ISnapshotService SnapshotService { get; set; } = new StateSnapshotService();
        public static IAuditLogger AuditLogger { get; set; } = new AuditLogger();
        public static Func<bool>? IsElevatedOverride { get; set; }
        public static Func<string, string, bool>? ConfirmationOverride { get; set; }

        /// <summary>
        /// Audit writes outside the recovery pipeline are informational. A full disk, a locked file, or a history
        /// file written by another session must never turn a rejected/cancelled/completed action into a crash.
        /// (Recovery preparation keeps its strict audit requirement in RecoveryPreparation/MultiRegistryExecutor.)
        /// </summary>
        private static void TryAudit(string tweakName, RiskTier tier, string details, string beforeState, string afterState)
        {
            try { AuditLogger.LogAction(tweakName, tier, details, beforeState, afterState); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Audit write failed for '{tweakName}': {ex.Message}"); }
        }

        public static async Task<SafetyExecutionResult> ExecuteWithSafetyResultAsync(
            string tweakName,
            RiskTier tier,
            string details,
            Func<Task> actionAsync,
            IDryRunResolver? dryRunInfo = null,
            bool requiresElevation = true,
            bool skipConfirmation = false,
            bool createBackup = true)
        {
            ArgumentNullException.ThrowIfNull(actionAsync);

            bool isNestedScope = ActiveSafetyScope.Value;
            if (isNestedScope)
            {
                try
                {
                    await actionAsync();
                }
                catch (Exception ex)
                {
                    TryAudit(tweakName, tier, $"FAILED: {ex.Message}", "Before", "Error");
                    return new SafetyExecutionResult(false, SafetyExecutionOutcome.Failed, ex.Message, ex);
                }
                TryAudit(tweakName, tier, details, "Before", "After");
                return new SafetyExecutionResult(true, SafetyExecutionOutcome.Succeeded);
            }

            if (requiresElevation && !(IsElevatedOverride?.Invoke() ?? ElevationManager.IsElevated()))
            {
                if (IsElevatedOverride == null && !App.SuppressStartupForTests)
                {
                    var app = System.Windows.Application.Current;
                    bool shouldRestart = false;
                    app?.Dispatcher.Invoke(() =>
                    {
                        var confirmDialog = new SystemOptimizer.Components.ConfirmationDialog(
                            "ELEVATION REQUIRED",
                            "This action requires Administrator privileges.\n\nRestart Zero Inertia as Administrator now?");
                        if (app.MainWindow != null && app.MainWindow.IsVisible)
                            confirmDialog.Owner = app.MainWindow;
                        shouldRestart = confirmDialog.ShowDialog() == true;
                    });
                    if (shouldRestart)
                    {
                        string message = ElevationManager.RestartElevated()
                            ? "Zero Inertia is restarting as Administrator. Run the action again there."
                            : "The Administrator prompt was declined or could not open. Nothing was changed.";
                        TryAudit(tweakName, tier, message, "Before", "Rejected");
                        return new SafetyExecutionResult(false, SafetyExecutionOutcome.Rejected, message);
                    }
                }
                TryAudit(tweakName, tier, "Elevation required.", "Before", "Rejected");
                return new SafetyExecutionResult(false, SafetyExecutionOutcome.Rejected, "Administrator privileges are required.");
            }

            if (!skipConfirmation && tier > RiskTier.Safe)
            {
                bool confirmed = Confirm(tweakName, "CONFIRM ACTION", $"Are you sure you want to execute this action?\n\n{details}", out bool interactive);
                if (!confirmed)
                {
                    string reason = interactive ? "Action cancelled by user." : "Action requires interactive confirmation.";
                    TryAudit(tweakName, tier, reason, "Before", "Cancelled");
                    return new SafetyExecutionResult(false, SafetyExecutionOutcome.Cancelled, reason);
                }
            }

            ActiveSafetyScope.Value = true;
            try
            {
                if (createBackup)
                {
                    string? backupProblem = await PrepareBackupAsync(tweakName, dryRunInfo);
                    if (backupProblem != null)
                    {
                        if (tier > RiskTier.Safe)
                        {
                            string question = $"{tweakName}\n\n{backupProblem}\n\nWithout a backup this change may not be undoable. Continue anyway?";
                            if (!Confirm(tweakName, "NO BACKUP AVAILABLE", question, out _))
                            {
                                TryAudit(tweakName, tier, "Cancelled because no backup could be created: " + backupProblem, "Before", "Cancelled");
                                return new SafetyExecutionResult(false, SafetyExecutionOutcome.Cancelled, "No backup could be created. " + backupProblem);
                            }
                        }
                        TryAudit(tweakName, tier, "Proceeding without a backup: " + backupProblem, "Before", "NoBackup");
                    }
                }

                await actionAsync();
            }
            catch (Exception ex)
            {
                TryAudit(tweakName, tier, $"FAILED: {ex.Message}", "Before", "Error");
                return new SafetyExecutionResult(false, SafetyExecutionOutcome.Failed, ex.Message, ex);
            }
            finally
            {
                ActiveSafetyScope.Value = false;
            }

            TryAudit(tweakName, tier, details, "Before", "After");
            return new SafetyExecutionResult(true, SafetyExecutionOutcome.Succeeded);
        }

        /// <summary>
        /// Backs up every declared target, falling back to a System Restore point. Returns null when a usable
        /// backup exists, or a user-facing explanation when none could be made. Results are checked: a failed
        /// export, a truncated directory snapshot or a refused restore point no longer counts as a backup.
        /// </summary>
        private static async Task<string?> PrepareBackupAsync(string tweakName, IDryRunResolver? dryRunInfo)
        {
            bool hadTargets = false;
            var failed = new System.Collections.Generic.List<string>();
            if (dryRunInfo != null)
            {
                foreach (var key in dryRunInfo.GetModifiedRegistryKeys() ?? Array.Empty<string>())
                {
                    if (string.IsNullOrWhiteSpace(key)) continue;
                    hadTargets = true;
                    if (!SnapshotService.BackupRegistryKey(key)) failed.Add(key);
                }
                foreach (var file in dryRunInfo.GetModifiedFiles() ?? Array.Empty<string>())
                {
                    if (string.IsNullOrWhiteSpace(file)) continue;
                    hadTargets = true;
                    if (!SnapshotService.BackupDirectory(file)) failed.Add(file);
                }
            }

            if (hadTargets && failed.Count == 0) return null;
            if (await SnapshotService.CreateRestorePoint($"Before: {tweakName}")) return null;

            return failed.Count > 0
                ? $"Could not back up {string.Join(", ", failed)}, and Windows did not create a System Restore point."
                : "Windows did not create a System Restore point. System Protection may be off for drive C:, or Windows allows only one restore point every 24 hours.";
        }

        private static bool Confirm(string tweakName, string title, string message, out bool interactive)
        {
            interactive = true;
            if (ConfirmationOverride != null)
                return ConfirmationOverride(tweakName, message);

            var app = System.Windows.Application.Current;
            if (app == null || App.SuppressStartupForTests)
            {
                interactive = false;
                return false;
            }

            bool? dialogResult = false;
            app.Dispatcher.Invoke(() =>
            {
                var confirmDialog = new SystemOptimizer.Components.ConfirmationDialog(title, message);
                if (app.MainWindow != null && app.MainWindow.IsVisible)
                    confirmDialog.Owner = app.MainWindow;
                dialogResult = confirmDialog.ShowDialog();
            });
            return dialogResult == true;
        }
    }
}
