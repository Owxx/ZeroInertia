using SystemOptimizer.Core.RegistryOperations;
using SystemOptimizer.Services.Interfaces;

namespace SystemOptimizer.Core.Recovery;

/// <summary>Ends a recovery record without writing to any recorded target.</summary>
internal static class RecoveryClosure
{
    internal static RecoveryManifest AsClosed(RecoveryManifest operation) => operation with
    {
        Stage = RecoveryStage.Restored,
        Resources = operation.Resources.Select(r => r with { Stage = ResourceStage.Restored }).ToArray(),
        UpdatedAt = DateTimeOffset.UtcNow < operation.StartedAt ? operation.StartedAt : DateTimeOffset.UtcNow
    };

    internal static RecoveryManifest Close(RecoveryManifest operation, RecoveryStore store, IAuditLogger audit, string reason)
    {
        audit.LogAction(operation.ActionId, RiskTier.Safe, operation.OperationId + ": " + reason, operation.Stage.ToString(), "Closed");
        var closed = AsClosed(operation) with { RecoveryError = reason };
        store.Save(closed);
        return closed;
    }

    /// <summary>
    /// Closes an open record when there is nothing left to undo. Returns null when it was closed, or a message that tells
    /// the user what to do when the record still matters.
    /// </summary>
    internal static string? CloseIfNothingToUndo(RecoveryManifest operation, RecoveryStore store, IAuditLogger audit, IMultiRegistryTree? tree)
    {
        string name = RecoveryCatalog.DisplayName(operation.ActionId);
        var plan = RecoveryCatalog.ForRestore(operation, store, tree);
        bool changedElsewhere = false;
        bool nothingToUndo = true;
        for (int i = 0; i < plan.Steps.Length; i++)
        {
            var record = operation.Resources[i];
            if (record.Stage == ResourceStage.Captured) continue;
            var current = plan.Steps[i].Resource.Capture(store);
            if (plan.Steps[i].Resource.Matches(current, record.Original)) continue;
            nothingToUndo = false;
            changedElsewhere |= !plan.Steps[i].Resource.Matches(current, record.Expected);
        }
        if (nothingToUndo)
        {
            Close(operation, store, audit, "The original values were already back, so the record was closed.");
            return null;
        }
        return changedElsewhere ? ConflictMessage(name) : UnfinishedMessage(name);
    }

    internal static string ConflictMessage(string name) =>
        $"Windows or another app changed a value that \"{name}\" had set. The current values were kept. " +
        "In Settings, under recovery, keep the current values and close the record, then try again.";

    internal static string UnfinishedMessage(string name) =>
        $"An earlier \"{name}\" change is only partly in place. Restore it in Settings, under recovery, then try again.";
}
