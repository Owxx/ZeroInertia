using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Threading;
using SystemOptimizer.Components;
using SystemOptimizer.Core;
using SystemOptimizer.Core.Recovery;
using SystemOptimizer.Core.RegistryOperations;
using SystemOptimizer.Services;

namespace SystemOptimizer.ViewModels;

/// <summary>NoRecord means the setting is active but Zero Inertia has no saved change to undo.</summary>
public enum TweakRunOutcome { Succeeded, Cancelled, NoRecord, Failed }

public enum RevertAllOutcome { Completed, NothingToRevert, Cancelled, Busy }

public sealed record RevertAllResult(RevertAllOutcome Outcome, int Reverted, int Failed, string Summary);

internal sealed class TweakExecutionController
{
    private readonly Dispatcher _dispatcher;
    private readonly Action<string> _updateStatus;
    private readonly Action<string> _appendLog;
    private readonly Action _syncAllViews;
    private readonly Action<bool, string?> _setBusyState;
    private readonly Func<string, string, bool> _confirm;
    private readonly Func<RecoveryInspection> _inspectRecovery;
    private readonly PilotUiCoordinator _pilotCoordinator = new(() => TweakRegistry.RegisteredTweaks);

    public TweakExecutionController(
        Dispatcher dispatcher,
        Action<string> updateStatus,
        Action<string> appendLog,
        Action syncAllViews,
        Action<bool, string?> setBusyState,
        Func<string, string, bool>? confirm = null,
        Func<RecoveryInspection>? inspectRecovery = null)
    {
        _dispatcher = dispatcher;
        _updateStatus = updateStatus;
        _appendLog = appendLog;
        _syncAllViews = syncAllViews;
        _setBusyState = setBusyState;
        _confirm = confirm ?? ConfirmationDialog.Show;
        _inspectRecovery = inspectRecovery ?? StateSnapshotService.InspectRecovery;
    }

    private async Task<bool> ConfirmAsync(string title, string message)
        => await _dispatcher.InvokeAsync(() => _confirm(title, message));

    private static void RecordState(ITweakAction tweak, bool isApplied)
    {
        if (!tweak.IsOneShot) TweakRegistry.TweakStates[tweak.Name] = isApplied;
    }

    public async Task<bool> ExecuteTweakAsync(string tweakName, bool restore)
        => await ExecuteTweakWithOutcomeAsync(tweakName, restore) == TweakRunOutcome.Succeeded;

    public async Task<TweakRunOutcome> ExecuteTweakWithOutcomeAsync(string tweakName, bool restore)
    {
        using var gate = OperationGate.TryEnter(restore ? $"Reverting {tweakName}" : $"Applying {tweakName}");
        if (gate == null)
        {
            _updateStatus(OperationGate.BusyMessage);
            return TweakRunOutcome.Failed;
        }
        return await RunTweakAsync(tweakName, restore, skipConfirmation: false);
    }

    // The caller must hold the operation gate.
    private async Task<TweakRunOutcome> RunTweakAsync(string tweakName, bool restore, bool skipConfirmation)
    {
        var asyncMatch = TweakRegistry.RegisteredTweaks.OfType<IAsyncTweakAction>()
            .FirstOrDefault(t =>
                t.Name.Equals(tweakName, StringComparison.OrdinalIgnoreCase) ||
                t.ActionId.Equals(tweakName, StringComparison.OrdinalIgnoreCase));

        if (asyncMatch != null)
        {
            bool cancelled = false;
            _setBusyState(true, restore ? $"Restoring {asyncMatch.Name}…" : $"Applying {asyncMatch.Name}…");
            try
            {
                var response = await Task.Run(() => _pilotCoordinator.RunAsync(tweakName, restore,
                    skipConfirmation
                        ? (_, _) => Task.FromResult(true)
                        : async (pilot, isRestore) => !(cancelled = !await ConfirmAsync(
                            isRestore ? $"Restore {pilot.Name}" : $"Preview {pilot.Name}",
                            isRestore
                                ? $"Restore the recorded original registry state for '{pilot.Name}'. Explorer will not be terminated. A conflicting external change blocks restoration."
                                : pilot.Preview)),
                    _updateStatus));
                if (response.IsApplied is { } actual)
                    RecordState(asyncMatch, actual);
                _updateStatus(response.Message);
                if (response.Operation is { } result)
                    _appendLog($"{result.OperationId}: {result.Outcome}: {response.Message}");
                _syncAllViews();
                if (response.Success) return TweakRunOutcome.Succeeded;
                if (restore && response.Operation?.Outcome == OperationOutcome.NoChange) return TweakRunOutcome.NoRecord;
                return cancelled || response.Operation?.Outcome == OperationOutcome.Cancelled
                    ? TweakRunOutcome.Cancelled
                    : TweakRunOutcome.Failed;
            }
            finally
            {
                _setBusyState(false, null);
            }
        }

        var legacyMatch = TweakRegistry.RegisteredTweaks.FirstOrDefault(t =>
            t.Name.Equals(tweakName, StringComparison.OrdinalIgnoreCase));
        if (legacyMatch == null)
        {
            _updateStatus($"Tweak '{tweakName}' was not found.");
            return TweakRunOutcome.Failed;
        }

        if (restore && legacyMatch.IsOneShot)
        {
            _updateStatus($"{legacyMatch.Name} runs once and cannot be reverted.");
            return TweakRunOutcome.Failed;
        }

        if (!skipConfirmation)
        {
            bool resetToDefault = restore && !legacyMatch.HasRecordedState;
            string action = !restore ? "applying" : resetToDefault ? "resetting" : "reverting";
            string title = !restore ? $"Apply {legacyMatch.Name}" : resetToDefault ? $"Reset {legacyMatch.Name}" : $"Revert {legacyMatch.Name}";
            string note = resetToDefault
                ? "\n\nZero Inertia has no record of the earlier value, so this writes the Windows default instead."
                : "";
            if (!await ConfirmAsync(title,
                $"[{legacyMatch.RiskLevel} · System Action]\n{legacyMatch.Description}{note}\n\nProceed with {action} '{legacyMatch.Name}'?"))
            {
                _updateStatus($"{legacyMatch.Name}: Cancelled before execution.");
                return TweakRunOutcome.Cancelled;
            }
        }

        string busyText = restore ? $"Reverting {legacyMatch.Name}…" : $"Applying {legacyMatch.Name}…";
        _setBusyState(true, busyText);
        _updateStatus(busyText);
        try
        {
            // Backups run inside SafetyCore before the action, so the whole call stays off the UI thread.
            var safetyResult = await Task.Run(() => SafetyCore.ExecuteWithSafetyResultAsync(
                restore ? $"Revert: {legacyMatch.Name}" : legacyMatch.Name,
                legacyMatch.RiskLevel,
                legacyMatch.Description,
                () =>
                {
                    if (restore) legacyMatch.Revert();
                    else legacyMatch.Apply();
                    return Task.CompletedTask;
                },
                dryRunInfo: legacyMatch,
                requiresElevation: true,
                skipConfirmation: true));

            if (safetyResult.Success)
            {
                RecordState(legacyMatch, !restore);
                string verb = restore ? "reverted" : legacyMatch.IsOneShot ? "finished" : "applied";
                _updateStatus($"{legacyMatch.Name} {verb}.");
                _appendLog($"System Tweak {verb}: {legacyMatch.Name}");
                _syncAllViews();
                return TweakRunOutcome.Succeeded;
            }

            if (safetyResult.Cancelled)
            {
                _updateStatus($"{legacyMatch.Name}: {safetyResult.Error ?? "Cancelled before execution."}");
                _syncAllViews();
                return TweakRunOutcome.Cancelled;
            }

            if (safetyResult.Rejected)
            {
                _updateStatus($"{legacyMatch.Name}: {safetyResult.Error ?? "Administrator privileges are required."}");
                _syncAllViews();
                return TweakRunOutcome.Failed;
            }

            string errDetail = safetyResult.Error ?? "Execution failed.";
            if (safetyResult.Exception != null)
            {
                ErrorRouter.Report("TweakExecutionController", $"{(restore ? "Revert" : "Apply")}:{legacyMatch.Name}", safetyResult.Exception);
            }
            _updateStatus($"{legacyMatch.Name} failed: {errDetail}");
            _appendLog($"System Tweak failed ({legacyMatch.Name}): {errDetail}");
            _syncAllViews();
            return TweakRunOutcome.Failed;
        }
        catch (Exception ex)
        {
            ErrorRouter.Report("TweakExecutionController", $"{(restore ? "Revert" : "Apply")}:{legacyMatch.Name}", ex);
            _updateStatus($"{legacyMatch.Name} failed: {ex.Message}");
            _syncAllViews();
            return TweakRunOutcome.Failed;
        }
        finally
        {
            _setBusyState(false, null);
        }
    }

    public async Task<(int Applied, int Skipped, int Failed, string Summary)> ApplyTweakBatchAsync(string batchTitle, IReadOnlyList<string> actionIds)
    {
        var actions = actionIds
            .Select(id => TweakRegistry.RegisteredTweaks.OfType<IAsyncTweakAction>()
                .FirstOrDefault(t => t.ActionId.Equals(id, StringComparison.OrdinalIgnoreCase) || t.Name.Equals(id, StringComparison.OrdinalIgnoreCase)))
            .Where(a => a != null)
            .Cast<IAsyncTweakAction>()
            .DistinctBy(a => a.ActionId)
            .ToList();

        if (actions.Count == 0)
            return (0, 0, 0, "No eligible recoverable tweaks were found for this preset.");

        using var gate = OperationGate.TryEnter($"Applying {batchTitle}");
        if (gate == null)
        {
            _updateStatus(OperationGate.BusyMessage);
            return (0, actions.Count, 0, OperationGate.BusyMessage);
        }

        string previewList = string.Join("\n", actions.Select(a => $"• {a.Name} ({a.GetModifiedRegistryKeys().Count()} registry target(s))"));
        bool confirmed = await ConfirmAsync(
            $"Apply {batchTitle}",
            $"The following {actions.Count} recoverable registry tweak(s) will be backed up durably and applied sequentially:\n\n{previewList}\n\nExplorer will not be terminated. Every change can be restored individually from Debloater or Settings.");
        if (!confirmed)
            return (0, actions.Count, 0, $"{batchTitle} cancelled before execution.");

        int applied = 0, skipped = 0, failed = 0;
        var details = new List<string>();
        _setBusyState(true, $"Applying {batchTitle}…");
        try
        {
            foreach (var action in actions)
            {
                var response = await Task.Run(() => _pilotCoordinator.RunAsync(action.ActionId, false,
                    (_, _) => Task.FromResult(true), _updateStatus));
                if (response.IsApplied is { } actual)
                    RecordState(action, actual);

                if (response.Operation?.Outcome == OperationOutcome.Succeeded)
                {
                    applied++;
                    details.Add($"[APPLIED] {action.Name}");
                }
                else if (response.Operation?.Outcome == OperationOutcome.NoChange)
                {
                    skipped++;
                    details.Add($"[UNCHANGED] {action.Name}");
                }
                else
                {
                    failed++;
                    details.Add($"[FAILED] {action.Name}: {response.Message}");
                }
                if (response.Operation is { } op)
                    _appendLog($"{op.OperationId}: {op.Outcome}: {action.Name}");
            }
        }
        finally
        {
            _setBusyState(false, null);
        }

        string summary = $"{batchTitle}: {applied} applied, {skipped} already active/unchanged, {failed} failed.\n\n" + string.Join("\n", details);
        _updateStatus($"{batchTitle}: {applied} applied, {skipped} unchanged, {failed} failed.");
        _syncAllViews();
        return (applied, skipped, failed, summary);
    }

    public async Task ToggleNamedTweakAsync(string tweakName, string enabledMessage, string disabledMessage, string errorLabel)
    {
        try
        {
            bool isCurrentlyOn = TweakRegistry.TweakStates.TryGetValue(tweakName, out bool s) && s;
            bool ok = !isCurrentlyOn
                ? await ExecuteTweakAsync(tweakName, restore: false)
                : await ExecuteTweakAsync(tweakName, restore: true);
            if (ok)
                _updateStatus(TweakRegistry.TweakStates.GetValueOrDefault(tweakName) ? enabledMessage : disabledMessage);
        }
        catch (Exception ex)
        {
            ErrorRouter.Report("TweakExecutionController", errorLabel, ex);
            _updateStatus($"{errorLabel} failed: {ex.Message}");
        }
    }

    public async Task RunNamedActionAsync(string tweakName, string? successMessage, string errorLabel)
    {
        try
        {
            bool ok = await ExecuteTweakAsync(tweakName, restore: false);
            if (ok && !string.IsNullOrEmpty(successMessage))
                _updateStatus(successMessage);
        }
        catch (Exception ex)
        {
            ErrorRouter.Report("TweakExecutionController", errorLabel, ex);
            _updateStatus($"{errorLabel} failed: {ex.Message}");
        }
    }

    public async Task RunProfileSafeAsync(string errorActionName, string profileLabel, string successMessage, params (string TweakName, bool Restore)[] steps)
    {
        try
        {
            await RunProfileSequenceAsync(profileLabel, successMessage, steps);
        }
        catch (Exception ex)
        {
            ErrorRouter.Report("TweakExecutionController", errorActionName, ex);
            _updateStatus($"{profileLabel} unavailable: {ex.Message}");
        }
    }

    private static bool WritesDefault(string tweakName) =>
        TweakRegistry.TweakStates.GetValueOrDefault(tweakName) &&
        TweakRegistry.RegisteredTweaks.FirstOrDefault(t => t.Name.Equals(tweakName, StringComparison.OrdinalIgnoreCase)) is { HasRecordedState: false };

    public async Task<bool> RunProfileSequenceAsync(string profileLabel, string successMessage, params (string TweakName, bool Restore)[] steps)
    {
        MutationAvailability.RequireMigrated();

        using var gate = OperationGate.TryEnter($"Applying {profileLabel}");
        if (gate == null)
        {
            _updateStatus(OperationGate.BusyMessage);
            return false;
        }

        string stepPreview = string.Join("\n", steps.Select(s => $"• {(s.Restore ? "Revert" : "Apply")} {s.TweakName}{(s.Restore && WritesDefault(s.TweakName) ? " (no saved value, so this writes the Windows default)" : "")}"));
        bool confirmed = await ConfirmAsync(
            $"Apply {profileLabel}",
            $"Run {steps.Length} step(s) for '{profileLabel}'?\n\n{stepPreview}");
        if (!confirmed)
        {
            _updateStatus($"{profileLabel}: Cancelled before execution.");
            return false;
        }

        _setBusyState(true, $"Applying {profileLabel}…");
        _updateStatus($"Applying {profileLabel}…");
        int succeeded = 0;
        try
        {
            foreach (var (tweakName, restore) in steps)
            {
                if (await RunTweakAsync(tweakName, restore, skipConfirmation: true) == TweakRunOutcome.Succeeded)
                    succeeded++;
            }
        }
        finally
        {
            _setBusyState(false, null);
        }

        if (succeeded == steps.Length)
        {
            _updateStatus(successMessage);
            return true;
        }

        if (succeeded == 0)
        {
            _updateStatus($"{profileLabel}: No changes applied (failed or rejected).");
            return false;
        }

        _updateStatus($"{profileLabel}: {succeeded} of {steps.Length} step(s) applied.");
        return false;
    }

    public async Task<RevertAllResult> RevertAllAppliedTweaksAsync()
    {
        MutationAvailability.RequireMigrated();

        using var gate = OperationGate.TryEnter("Reverting all tweaks");
        if (gate == null)
        {
            _updateStatus(OperationGate.BusyMessage);
            return new(RevertAllOutcome.Busy, 0, 0, OperationGate.BusyMessage);
        }

        var inspection = await Task.Run(_inspectRecovery);
        string? storeError = inspection.Error == null
            ? null
            : $"Some recovery data could not be read, so changes recorded there were not reverted: {inspection.Error}";
        var recoveryOps = inspection.Operations
            .Where(o => o.Stage != RecoveryStage.Restored)
            .OrderByDescending(o => o.StartedAt)
            .ToList();

        var (recorded, notOurs) = await Task.Run(FindActiveSystemTweaks);
        string untouchedNote = notOurs.Count == 0
            ? ""
            : "\n\nActive, but not changed by Zero Inertia, so left alone:\n" + string.Join("\n", notOurs.Select(n => $"• {n}"));

        int totalCount = recoveryOps.Count + recorded.Count;
        if (totalCount == 0)
        {
            string headlineNone = storeError ?? "Nothing to revert. Zero Inertia has no recorded changes on this PC.";
            _updateStatus(headlineNone);
            return new(RevertAllOutcome.NothingToRevert, 0, storeError == null ? 0 : 1, headlineNone + untouchedNote);
        }

        var previewLines = new List<string>();
        foreach (var op in recoveryOps.Take(12))
            previewLines.Add($"• [Durable Recovery] {op.ActionId} ({op.Stage})");
        foreach (var t in recorded.Take(12))
            previewLines.Add($"• [Reversible Action] {t.Name}");
        if (totalCount > previewLines.Count)
            previewLines.Add($"• … and {totalCount - previewLines.Count} more item(s).");

        bool confirmed = await ConfirmAsync(
            "Revert All Applied Tweaks",
            (storeError == null ? "" : storeError + "\n\n") +
            $"Revert {totalCount} change(s) made by Zero Inertia back to their recorded prior state?\n\n" +
            string.Join("\n", previewLines) + untouchedNote +
            "\n\nOne-shot maintenance actions (cache/temp purges, SSD TRIM, removed UWP apps) are not affected.");
        if (!confirmed)
        {
            const string cancelled = "Revert all cancelled. Nothing was changed.";
            _updateStatus(cancelled);
            return new(RevertAllOutcome.Cancelled, 0, 0, cancelled);
        }

        int reverted = 0, failed = 0;
        var details = new List<string>();
        if (storeError != null)
        {
            failed++;
            details.Add($"[FAILED] {storeError}");
        }
        _setBusyState(true, $"Reverting {totalCount} change(s)…");
        _updateStatus($"Reverting {totalCount} change(s)…");
        try
        {
            foreach (var op in recoveryOps)
            {
                var result = await Task.Run(() => SafetyCore.RestoreLatestRecoveryAsync(op.ActionId, selectedOperationId: op.OperationId));
                if (result.Outcome == OperationOutcome.Succeeded || result.Outcome == OperationOutcome.NoChange)
                {
                    reverted++;
                    details.Add($"[REVERTED] {op.ActionId}");
                }
                else
                {
                    failed++;
                    details.Add($"[FAILED] {op.ActionId}: {result.Message}");
                }
                _appendLog($"RevertAll {op.ActionId}: {result.Outcome}: {result.Message}");
            }

            foreach (var tweak in recorded)
            {
                if (await RunTweakAsync(tweak.Name, restore: true, skipConfirmation: true) == TweakRunOutcome.Succeeded)
                {
                    reverted++;
                    details.Add($"[REVERTED] {tweak.Name}");
                }
                else
                {
                    failed++;
                    details.Add($"[FAILED] {tweak.Name}");
                }
            }

            // Re-probe all recoverable tweaks so UI toggles reflect post-restore state accurately
            await Task.Run(() =>
            {
                foreach (var action in TweakRegistry.RegisteredTweaks.OfType<IAsyncTweakAction>())
                {
                    try { RecordState(action, action.IsApplied); }
                    catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Post-revert probe ({action.ActionId}): {ex.Message}"); }
                }
            });
        }
        finally
        {
            _setBusyState(false, null);
        }

        _syncAllViews();
        string headline = $"Revert all finished: {reverted} reverted, {failed} failed.";
        _updateStatus(headline);
        return new(RevertAllOutcome.Completed, reverted, failed, headline + "\n\n" + string.Join("\n", details) + untouchedNote);
    }

    private static (List<ITweakAction> Recorded, List<string> NotOurs) FindActiveSystemTweaks()
    {
        var recorded = new List<ITweakAction>();
        var notOurs = new List<string>();
        foreach (var tweak in TweakRegistry.RegisteredTweaks)
        {
            if (tweak is IAsyncTweakAction || tweak.IsOneShot) continue;
            try
            {
                bool isApplied = tweak.IsApplied;
                RecordState(tweak, isApplied);
                if (tweak.HasRecordedState) recorded.Add(tweak);
                else if (isApplied) notOurs.Add(tweak.Name);
            }
            catch (Exception ex)
            {
                ErrorRouter.Report("TweakExecutionController", $"Probe:{tweak.Name}", ex);
            }
        }
        return (recorded, notOurs);
    }
}
