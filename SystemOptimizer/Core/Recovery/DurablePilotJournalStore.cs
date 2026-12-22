using System.IO;
using System.Security.Cryptography;
using SystemOptimizer.Core.RegistryOperations;
using SystemOptimizer.Services.Interfaces;

namespace SystemOptimizer.Core.Recovery;

// Keeps the existing awaited pilot executor; only its persistence representation changes.
internal sealed class DurablePilotJournalStore(RecoveryStore store, IAuditLogger audit, Guid? expectedOperationId = null) : IRegistryJournalStore
{
    private readonly IRegistryJournalStore _legacy = FileRegistryJournalStore.CreateDefault();
    private readonly string _legacyPath = Path.Combine(SystemOptimizer.Core.AppPaths.LocalData, "operations", "classic-context-menu.json");
    private bool _leased;
    public string Identity => store.Identity;

    public IDisposable AcquireLock()
    {
        var global = store.AcquireLease();
        try
        {
            var legacy = _legacy.AcquireLock(); // Also excludes older builds that still use this journal.
            _leased = true;
            return new Lease(() => { _leased = false; legacy.Dispose(); global.Dispose(); });
        }
        catch { global.Dispose(); throw; }
    }

    private sealed class Lease(Action dispose) : IDisposable
    {
        private Action? _dispose = dispose;
        public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
    }

    private void RequireLease()
    {
        if (!_leased) throw new InvalidOperationException("Recovery persistence requires the operation lease.");
    }

    private RecoveryManifest[] ReadAndMigrate()
    {
        RequireLease();
        var manifests = store.ReadAll();
        if (File.Exists(_legacyPath))
        {
            string hash = Convert.ToHexString(SHA256.HashData(LocalStorage.ReadBounded(_legacyPath, 65536)));
            var migrated = manifests.Where(m => m.LegacyJournalSha256 != null).ToArray();
            if (migrated.Length > 0 && !migrated.Any(m => m.LegacyJournalSha256 == hash))
                throw new InvalidDataException("Legacy journal changed after migration. Both recovery histories require review.");
            if (migrated.Length == 0)
            {
                var legacy = _legacy.Load() ?? throw new InvalidDataException("Legacy journal disappeared during migration.");
                if (manifests.Any(m => m.OperationId == legacy.OperationId || (m.Stage != RecoveryStage.Restored && m.ActionId == ClassicMenuTarget.ActionId)))
                    throw new InvalidDataException("Legacy recovery conflicts with existing operation ownership.");
                var converted = FromJournal(legacy) with { LegacyJournalSha256 = hash };
                audit.LogAction("recovery.migration", RiskTier.Safe, "Adopting legacy pilot journal " + legacy.OperationId + "; original file is retained",
                    hash, "Typed recovery preparation");
                store.Save(converted);
                manifests = store.ReadAll();
            }
        }
        else if (manifests.Any(m => m.LegacyJournalSha256 != null))
            throw new InvalidDataException("A migrated legacy journal is missing; recovery ownership needs review.");
        return manifests;
    }

    public RegistryJournal? Load()
    {
        var latest = ReadAndMigrate().LastOrDefault(m => m.ActionId == ClassicMenuTarget.ActionId);
        if (expectedOperationId != null && latest?.OperationId != expectedOperationId)
            throw new InvalidOperationException("The selected recovery operation changed; review the current operation before restoring.");
        if (latest == null) return null;
        RecoveryCatalog.Validate(latest, store);
        return new(latest.OperationId, latest.ActionId, latest.Identity, latest.StartedAt,
            RecoveryJson.Read<RegistryValueState>(latest.Resources[0].Original), ToLegacyStage(latest.Stage),
            latest.PrimaryError, PrimaryError: latest.PrimaryError, RecoveryError: latest.RecoveryError);
    }

    public void Save(RegistryJournal journal)
    {
        RequireLease();
        if (journal.Identity != Identity || journal.ActionId != ClassicMenuTarget.ActionId || journal.SchemaVersion != 1 ||
            !Enum.IsDefined(journal.Stage)) throw new InvalidDataException("Pilot journal identity or schema is invalid.");
        var manifests = ReadAndMigrate();
        var prior = manifests.SingleOrDefault(m => m.OperationId == journal.OperationId);
        if (prior == null && manifests.Any(m => m.Stage != RecoveryStage.Restored && m.ActionId == ClassicMenuTarget.ActionId))
            throw new InvalidOperationException("A recorded Classic Context Menu operation must be restored before another baseline can be prepared.");
        var manifest = FromJournal(journal) with { LegacyJournalSha256 = prior?.LegacyJournalSha256 };
        if (prior != null) manifest = manifest with { Resources = [manifest.Resources[0] with { Original = prior.Resources[0].Original }] };
        // Verify the executor did not change the original baseline before reusing serialized prior bytes.
        if (prior != null && !RecoveryJson.Equal(prior.Resources[0].Original, RecoveryJson.State(journal.Original)))
            throw new InvalidDataException("Original recovery baseline cannot be replaced.");
        RecoveryCatalog.Validate(manifest, store);
        if (prior == null) store.MakeRoom(audit);
        store.Save(manifest);
    }

    private RecoveryManifest FromJournal(RegistryJournal journal)
    {
        var resource = new RegistryRecoveryResource();
        var original = RecoveryJson.State(journal.Original);
        resource.Validate(original, store);
        var stage = journal.Stage switch
        {
            RegistryOperationStage.Prepared => RecoveryStage.Prepared,
            RegistryOperationStage.Applying => RecoveryStage.Executing,
            RegistryOperationStage.Applied => RecoveryStage.Applied,
            RegistryOperationStage.Restoring => RecoveryStage.Restoring,
            RegistryOperationStage.Restored => RecoveryStage.Restored,
            _ => RecoveryStage.RecoveryRequired
        };
        var progress = stage switch
        {
            RecoveryStage.Prepared => ResourceStage.Captured,
            RecoveryStage.Executing or RecoveryStage.RecoveryRequired => ResourceStage.MayHaveChanged,
            RecoveryStage.Applied => ResourceStage.Applied,
            RecoveryStage.Restoring => ResourceStage.Restoring,
            _ => ResourceStage.Restored
        };
        return new(1, journal.OperationId, journal.ActionId, 1, journal.Identity, journal.StartedAt,
            DateTimeOffset.UtcNow < journal.StartedAt ? journal.StartedAt : DateTimeOffset.UtcNow, stage,
            [new(resource.Id, resource.Kind, resource.Target, [], original, RegistryRecoveryResource.Desired, progress)],
            journal.PrimaryError ?? journal.Error, journal.RecoveryError);
    }

    private static RegistryOperationStage ToLegacyStage(RecoveryStage stage) => stage switch
    {
        RecoveryStage.Prepared => RegistryOperationStage.Prepared,
        RecoveryStage.Executing => RegistryOperationStage.Applying,
        RecoveryStage.Applied => RegistryOperationStage.Applied,
        RecoveryStage.Restoring => RegistryOperationStage.Restoring,
        RecoveryStage.Restored => RegistryOperationStage.Restored,
        _ => RegistryOperationStage.RecoveryRequired
    };
}
