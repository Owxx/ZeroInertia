using System.IO;
using SystemOptimizer.Core.RegistryOperations;
using SystemOptimizer.Services.Interfaces;

namespace SystemOptimizer.Core.Recovery;

internal sealed class GroupedRecoveryCoordinator(RecoveryStore store, IAuditLogger audit,
    IMultiRegistryTree? tree = null, Action? broadcastShell = null)
{
    // Called only by SafetyCore. There is no archive/manifest-to-command import interface.
    internal TweakOperationResult RestoreLatest(string? actionId = null, Guid? selectedId = null)
    {
        RecoveryManifest? operation = null;
        var touched = new List<string>();
        try
        {
            var bridge = new DurablePilotJournalStore(store, audit);
            using var lease = bridge.AcquireLock();
            var all = ReadOperations(bridge, out var legacyProblem);
            var open = all.Where(m => m.Stage != RecoveryStage.Restored && (actionId == null || m.ActionId == actionId));
            operation = selectedId == null ? open.LastOrDefault() : open.FirstOrDefault(m => m.OperationId == selectedId);
            if (legacyProblem != null && (operation == null || operation.ActionId == ClassicMenuTarget.ActionId)) throw legacyProblem;
            if (operation == null)
                return selectedId == null
                    ? Result(null, actionId, OperationOutcome.NoChange, "No recorded application change is available to restore.")
                    : Result(null, actionId, OperationOutcome.Rejected, "The selected change is no longer waiting to be restored. Refresh the list and choose again.");
            var plan = RecoveryCatalog.ForRestore(operation, store, tree);
            var newer = all.LastOrDefault(m => m.OperationId != operation.OperationId && m.StartedAt >= operation.StartedAt &&
                m.Stage != RecoveryStage.Restored && m.Resources.Any(r => operation.Resources.Any(o => RecoveryOwnership.Overlaps(r, o))));
            if (newer != null)
                return Result(operation, actionId, OperationOutcome.RecoveryRequired,
                    $"\"{RecoveryCatalog.DisplayName(newer.ActionId)}\" changed the same value later. Restore that tweak first.");

            // Validate every original snapshot and conflict before the first restore write.
            for (int i = 0; i < plan.Steps.Length; i++)
            {
                var record = operation.Resources[i];
                var provider = plan.Steps[i].Resource;
                provider.Validate(record.Original, store);
                var current = provider.Capture(store);
                bool safe = record.Stage is ResourceStage.Captured or ResourceStage.Restored
                    ? provider.Matches(current, record.Original)
                    : provider.CanRestore(current, record.Original, record.Expected);
                if (!safe)
                {
                    operation = Save(operation with { Stage = RecoveryStage.RecoveryRequired,
                        RecoveryError = "External change conflicts with resource " + record.Id + "; no resources were restored." });
                    return Result(operation, actionId, OperationOutcome.RecoveryRequired, RecoveryClosure.ConflictMessage(RecoveryCatalog.DisplayName(operation.ActionId)));
                }
            }
            audit.LogAction(operation.ActionId, RiskTier.Safe, operation.OperationId + ": grouped restore prepared", "Recorded operation", "Restoring");
            operation = Save(operation with { Stage = RecoveryStage.Restoring });
            // Recreate original directory containers in forward dependency order. Final metadata and
            // removal of newly-created containers still happen in the reverse-order pass below.
            for (int i = 0; i < plan.Steps.Length; i++)
            {
                var record = operation.Resources[i];
                if (record.Kind != RecoveryKind.Directory || record.Stage is ResourceStage.Captured or ResourceStage.Restored) continue;
                operation = SaveResource(operation, i, ResourceStage.Restoring);
                if (plan.Steps[i].Resource.PrepareRestore(record.Original, store)) touched.Add(record.Target);
            }
            var failures = new List<string>();
            var blocked = new HashSet<string>(StringComparer.Ordinal);
            for (int i = plan.Steps.Length - 1; i >= 0; i--)
            {
                var record = operation.Resources[i];
                if (blocked.Contains(record.Id))
                {
                    failures.Add(record.Id + ": dependent resource still needs recovery");
                    foreach (string parent in record.DependsOn) blocked.Add(parent);
                    continue;
                }
                if (record.Stage == ResourceStage.Restored) continue;
                if (record.Stage == ResourceStage.Captured)
                {
                    operation = SaveResource(operation, i, ResourceStage.Restored);
                    continue; // Preparation alone confers no ownership of a later external change.
                }
                var provider = plan.Steps[i].Resource;
                operation = SaveResource(operation, i, ResourceStage.Restoring);
                try
                {
                    // Re-check immediately before each write; independent earlier restores do not authorize a changed target.
                    var current = provider.Capture(store);
                    if (!provider.CanRestore(current, record.Original, record.Expected))
                        throw new IOException("Resource changed while recovery was being prepared.");
                    touched.Add(record.Target);
                    provider.Restore(record.Original, store);
                    if (!provider.Matches(provider.Capture(store), record.Original))
                        throw new IOException("Restored resource did not match its original snapshot.");
                    operation = SaveResource(operation, i, ResourceStage.Restored);
                }
                catch (Exception error)
                {
                    failures.Add(record.Id + ": " + error.Message);
                    foreach (string parent in record.DependsOn) blocked.Add(parent);
                    operation = SaveResource(operation, i, ResourceStage.Conflict,
                        string.Join(" | ", failures));
                }
            }
            if (failures.Count > 0)
            {
                operation = Save(operation with { Stage = RecoveryStage.RecoveryRequired, RecoveryError = Limit(string.Join(" | ", failures)) });
                return Result(operation, actionId, OperationOutcome.RecoveryRequired, "Restoration is incomplete; recovery data and failures were retained.", touched);
            }
            operation = Save(operation with { Stage = RecoveryStage.Restored, RecoveryError = null });
            string auditNote = "";
            try { audit.LogAction(operation.ActionId, RiskTier.Safe, operation.OperationId + ": grouped original state verified", "Recorded operation", "Restored"); }
            catch (Exception error)
            {
                System.Diagnostics.Debug.WriteLine(error);
                auditNote = " The change log could not be updated.";
            }

            var spec = Core.Tweaks.CoreRegistryCatalog.FindAnyRegisteredSpec(operation.ActionId);
            bool notifyShell = spec?.BroadcastShellChange ?? false;
            if (notifyShell) (broadcastShell ?? ShellChangeNotifier.BroadcastNonDestructive)();
            bool restart = spec?.RequiresRestart ?? true;
            string effect = operation.ActionId == ClassicMenuTarget.ActionId
                ? " Sign out and back in for the shell effect."
                : restart
                    ? " Restart or sign out for full effect."
                    : notifyShell ? " Shell change notification broadcast (Explorer was not restarted)." : "";

            return Result(operation, actionId, OperationOutcome.Succeeded,
                "Original registry state restored and verified." + effect + auditNote, touched, restart: restart);
        }
        catch (Exception error)
        {
            // If persistence failed, never continue to another resource or claim an audit/restore completed.
            return new(operation?.OperationId, operation == null ? OperationOutcome.FailedUnchanged : OperationOutcome.RecoveryRequired,
                "Recovery could not complete. Existing data was retained; review the recorded operation.",
                operation?.PrimaryError ?? error.Message, operation == null ? null : error.Message)
                { ChangedResources = touched.ToArray(), ActionId = operation?.ActionId ?? actionId ?? ClassicMenuTarget.ActionId };
        }
    }

    /// <summary>Closes one record without touching the registry, for when the current values are the ones to keep.</summary>
    internal TweakOperationResult CloseKeepingCurrentValues(Guid operationId)
    {
        try
        {
            var bridge = new DurablePilotJournalStore(store, audit);
            using var lease = bridge.AcquireLock();
            var operation = ReadOperations(bridge, out var legacyProblem)
                .FirstOrDefault(m => m.OperationId == operationId && m.Stage != RecoveryStage.Restored);
            if (operation == null)
            {
                if (legacyProblem != null) throw legacyProblem;
                return Result(null, null, OperationOutcome.Rejected, "This record is already closed. Refresh the list.") with { OperationId = operationId };
            }
            RecoveryClosure.Close(operation, store, audit, "Closed by the user. The current values were kept.");
            return new(operationId, OperationOutcome.Succeeded,
                $"The record for \"{RecoveryCatalog.DisplayName(operation.ActionId)}\" was closed. The current values were kept and can no longer be restored from it.")
                { ActionId = operation.ActionId };
        }
        catch (Exception error)
        {
            return new(operationId, OperationOutcome.FailedUnchanged, "The record could not be closed. Nothing was changed.", error.Message);
        }
    }

    // A damaged journal from the first release concerns only Classic Context Menu, so it must not stop other restores.
    private RecoveryManifest[] ReadOperations(DurablePilotJournalStore bridge, out Exception? legacyProblem)
    {
        legacyProblem = null;
        var all = store.ReadAll();
        try
        {
            _ = bridge.Load();
            return store.ReadAll();
        }
        catch (Exception error)
        {
            legacyProblem = error;
            return all;
        }
    }

    private static string Limit(string value) => value.Length <= 8192 ? value : value[..8192];
    private RecoveryManifest Save(RecoveryManifest operation)
    {
        operation = operation with { UpdatedAt = DateTimeOffset.UtcNow < operation.StartedAt ? operation.StartedAt : DateTimeOffset.UtcNow };
        store.Save(operation);
        return operation;
    }
    private RecoveryManifest SaveResource(RecoveryManifest operation, int index, ResourceStage stage, string? error = null)
    {
        var resources = operation.Resources.ToArray();
        resources[index] = resources[index] with { Stage = stage };
        return Save(operation with { Resources = resources, RecoveryError = error == null ? operation.RecoveryError : Limit(error) });
    }
    private static TweakOperationResult Result(RecoveryManifest? operation, string? requestedActionId, OperationOutcome outcome, string message,
        List<string>? touched = null, bool restart = false) => new(operation?.OperationId, outcome, message,
            operation?.PrimaryError, operation?.RecoveryError, restart)
            { ChangedResources = touched?.ToArray() ?? [], ActionId = operation?.ActionId ?? requestedActionId ?? ClassicMenuTarget.ActionId };
}
