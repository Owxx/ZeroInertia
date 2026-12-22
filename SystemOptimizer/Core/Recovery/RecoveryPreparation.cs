using System.IO;
using SystemOptimizer.Services.Interfaces;

namespace SystemOptimizer.Core.Recovery;

internal static class RecoveryPreparation
{
    // Future executor plans use this to capture the entire group before the first system write.
    // The caller holds the operation lease and has reconciled legacy ownership. No action is enabled here.
    internal static RecoveryManifest Capture(RecoveryPlan plan, RecoveryStore store, IAuditLogger audit, CancellationToken token)
    {
        store.RequireLease();
        var registered = RecoveryCatalog.Get(plan.ActionId);
        if (plan.Version != registered.Version || plan.Steps.Length != registered.Steps.Length)
            throw new InvalidDataException("The requested recovery plan is not a registered action version.");
        var records = new List<RecoveryResourceRecord>();
        foreach (var step in plan.Steps)
        {
            token.ThrowIfCancellationRequested();
            step.Resource.Validate(step.Expected, store);
            var original = step.Resource.Capture(store);
            step.Resource.Validate(original, store);
            records.Add(new(step.Resource.Id, step.Resource.Kind, step.Resource.Target,
                step.Resource.DependsOn.ToArray(), original, step.Expected, ResourceStage.Captured));
        }
        var now = DateTimeOffset.UtcNow;
        var manifest = new RecoveryManifest(1, Guid.NewGuid(), plan.ActionId, plan.Version, store.Identity,
            now, now, RecoveryStage.Prepared, records.ToArray());
        RecoveryCatalog.Validate(manifest, store); // Binding comes from compiled descriptors, not the serialized plan.
        store.MakeRoom(audit);
        store.Save(manifest);
        try
        {
            audit.LogAction(plan.ActionId, RiskTier.Safe, manifest.OperationId + ": all typed resource snapshots prepared",
                "Original state", "Prepared");
        }
        catch (Exception error)
        {
            // Nothing was written yet, so an open record would only block the next attempt.
            store.Save(RecoveryClosure.AsClosed(manifest) with { PrimaryError = error.Message.Length <= 8192 ? error.Message : error.Message[..8192] });
            throw;
        }
        return manifest;
    }
}

internal sealed class RecoveryOwnedException(string message) : InvalidOperationException(message);

internal static class RecoveryOwnership
{
    internal static void RequireUnowned(IEnumerable<RecoveryManifest> existing, RecoveryManifest next)
    {
        foreach (var owner in existing.Where(m => m.Stage != RecoveryStage.Restored))
        {
            var shared = owner.Resources.FirstOrDefault(r => next.Resources.Any(n => Overlaps(r, n)));
            if (shared != null)
                throw new RecoveryOwnedException(
                    $"\"{RecoveryCatalog.DisplayName(owner.ActionId)}\" already changed {shared.Target.Replace("Registry64:", "")}. " +
                    "Restore that tweak first, then try again. Nothing was changed.");
        }
    }

    internal static bool Overlaps(RecoveryResourceRecord a, RecoveryResourceRecord b) =>
        a.Target.Equals(b.Target, StringComparison.OrdinalIgnoreCase) ||
        (a.Kind == RecoveryKind.Directory && b.Target.StartsWith(a.Target.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) ||
        (b.Kind == RecoveryKind.Directory && a.Target.StartsWith(b.Target.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
}
