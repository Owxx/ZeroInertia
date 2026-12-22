# Zero Inertia Interfaces

Current pilot contracts are under `Core/RegistryOperations/`:

- `IAsyncTweakAction`: stable action ID, preview, awaited apply/revert with cancellation and a structured result.
- `IRegistryValueStore` and `IRegistryTree`: injectable fixed-target registry capture/apply/restore and underlying registry access.
- `IRegistryJournalStore`: identity-bound load/save and a cross-process writer lease.
- `RegistryTweakExecutor`: preflight, durable preparation, verification, recovery, and audited outcomes without modal UI.
- `TweakOperationResult`: operation/action IDs, request start/completion times, affected resources, outcome, primary/recovery errors, and shell refresh requirement.

The legacy interfaces below remain for the contained catalog and existing test compatibility. Their presence does not enable a legacy mutation or guarantee recovery for its resource type.

- `ISnapshotService`
  - `CreateRestorePoint(string description)`
  - `BackupRegistryKey(string keyPath)`
  - `BackupAppxPackage(string packageFullName)`
  - `RestoreSnapshot(string snapshotId)`
  - `GetAvailableSnapshots()`

- `IAuditLogger`
  - `LogAction(string tweakName, RiskTier tier, string actionDetails, string beforeState, string afterState)`
  - `GetLogs()`

- `IRiskTierProvider`
  - `RiskTier RiskLevel { get; }`

- `IDryRunResolver`
  - `IEnumerable<string> GetModifiedRegistryKeys()`
  - `IEnumerable<string> GetModifiedServices()`
  - `IEnumerable<string> GetModifiedFiles()`
  - `IEnumerable<string> GetExecutedCommands()`
