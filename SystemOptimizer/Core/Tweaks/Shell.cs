using System;
using SystemOptimizer.Services;

namespace SystemOptimizer.Core.Tweaks
{
    public class ClassicContextMenuTweak : SystemOptimizer.Core.RegistryOperations.IAsyncTweakAction
    {
        public string Name => "Classic Context Menu";
        public string Description => "Recoverable Windows 11 context menu registry setting. Sign out to refresh the shell; Explorer is never terminated.";
        public bool IsSecuritySensitive => false;
        public RiskTier RiskLevel => RiskTier.Safe;
        public string ActionId => RegistryOperations.ClassicMenuTarget.ActionId;
        public string Preview => RegistryOperations.ClassicMenuTarget.Preview;
        public bool IsApplied
        {
            get
            {
                var state = new RegistryOperations.WindowsClassicMenuStore().Capture();
                return state.Exists && RegistryOperations.ClassicMenuTarget.Desired.SameAs(state.Data);
            }
        }
        public bool HasRecordedState => RegistryTweakRecords.Has(ActionId) || HasUnmigratedJournal();

        private static bool HasUnmigratedJournal()
        {
            // Journals from the first pilot version join the recovery store the next time this tweak runs. A restored
            // one says so itself; one that was adopted already has its own record in the store.
            return ErrorRouter.TryExecute("ClassicContextMenuTweak", "ReadJournal", () =>
                RegistryOperations.FileRegistryJournalStore.CreateDefault().Load() is { } journal &&
                journal.Stage != RegistryOperations.RegistryOperationStage.Restored &&
                !Recovery.RecoveryStore.CreateDefault().ReadAll().Any(m => m.OperationId == journal.OperationId), false);
        }

        public System.Collections.Generic.IEnumerable<string> GetModifiedRegistryKeys() =>
            new[] { @"HKEY_CURRENT_USER\Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}\InprocServer32" };
        public System.Collections.Generic.IEnumerable<string> GetModifiedServices() => Array.Empty<string>();
        public System.Collections.Generic.IEnumerable<string> GetModifiedFiles() => Array.Empty<string>();
        public System.Collections.Generic.IEnumerable<string> GetExecutedCommands() => Array.Empty<string>();
        public System.Threading.Tasks.Task<RegistryOperations.TweakOperationResult> ApplyAsync(System.Threading.CancellationToken cancellationToken = default)
            => SafetyCore.ExecutePilotAsync(false, cancellationToken);
        public System.Threading.Tasks.Task<RegistryOperations.TweakOperationResult> RevertAsync(System.Threading.CancellationToken cancellationToken = default)
            => SafetyCore.ExecutePilotAsync(true, cancellationToken);
        public void Apply() => throw new InvalidOperationException("Await ApplyAsync through SafetyCore.");
        public void Revert() => throw new InvalidOperationException("Await RevertAsync through SafetyCore.");
    }

    public class TaskbarClutterTweak : RecoverableRegistryTweakAction
    {
        public TaskbarClutterTweak() : base(CoreRegistryCatalog.TaskbarClutterSpec) { }
    }

    public class DisableStickyKeysTweak : RecoverableRegistryTweakAction
    {
        public DisableStickyKeysTweak() : base(CoreRegistryCatalog.DisableStickyKeysSpec) { }
    }
}
