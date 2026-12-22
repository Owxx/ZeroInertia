using SystemOptimizer.Services.Interfaces;
using System.IO;

namespace SystemOptimizer.Core.RegistryOperations;

public enum OperationOutcome { Succeeded, NoChange, Rejected, Cancelled, FailedUnchanged, FailedRestored, RecoveryRequired }

public sealed record TweakOperationResult(Guid? OperationId, OperationOutcome Outcome, string Message,
    string? Error = null, string? RecoveryError = null, bool RestartRequired = false)
{
    public bool Success => Outcome is OperationOutcome.Succeeded or OperationOutcome.NoChange;
    public string ActionId { get; init; } = ClassicMenuTarget.ActionId;
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset CompletedAt { get; init; }
    public IReadOnlyList<string> ChangedResources { get; init; } = [];
}

public interface IAsyncTweakAction : ITweakAction
{
    string ActionId { get; }
    string Preview { get; }
    Task<TweakOperationResult> ApplyAsync(CancellationToken cancellationToken = default);
    Task<TweakOperationResult> RevertAsync(CancellationToken cancellationToken = default);
}

// One operation, one original baseline, one awaited outcome. No modal UI or arbitrary action closures.
public sealed class RegistryTweakExecutor(IRegistryValueStore registry, IRegistryJournalStore journals,
    IAuditLogger audit, Func<bool> isSupported, Func<bool> isElevated)
{
    public async Task<TweakOperationResult> ApplyAsync(CancellationToken cancellationToken = default)
    {
        var startedAt = DateTimeOffset.UtcNow;
        try { await SafetyCore.RecoveryGate.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { return new(null, OperationOutcome.Cancelled, "Cancelled before execution.") { StartedAt = startedAt, CompletedAt = DateTimeOffset.UtcNow }; }
        try
        {
            var result = await Task.Run(() => Execute(cancellationToken)).ConfigureAwait(false);
            return result with { StartedAt = startedAt, CompletedAt = DateTimeOffset.UtcNow };
        }
        finally { SafetyCore.RecoveryGate.Release(); }
    }

    private static bool Matches(RegistryValueState current, RegistryValueState original) =>
        current.Exists == original.Exists && (!original.Exists || original.Data!.SameAs(current.Data));

    private bool IsDesired() => registry.Capture() is { Exists: true, Data: var data } && ClassicMenuTarget.Desired.SameAs(data);

    private static string[] Resources(RegistryJournal journal) =>
        ["HKCU\\" + ClassicMenuTarget.Key + "\\(Default)", .. journal.Original.MissingKeys.Select(key => "HKCU\\" + key)];

    private TweakOperationResult Execute(CancellationToken token)
    {
        RegistryJournal? journal = null;
        bool mayHaveChanged = false;
        bool ownsNewAttempt = false;
        try
        {
            if (!isSupported()) return new(null, OperationOutcome.Rejected, "Classic Context Menu requires a supported Windows 11 configuration.");
            if (!isElevated()) return new(null, OperationOutcome.Rejected, "Administrator privileges are required.");
            token.ThrowIfCancellationRequested();
            using var lease = journals.AcquireLock();
            try
            {
                journal = journals.Load(); // A corrupt/mismatched journal blocks all mutation.
                if (journal != null && journal.Stage != RegistryOperationStage.Restored)
                {
                    var current = registry.Capture();
                    if (journal.Stage == RegistryOperationStage.Applied && IsDesired())
                        return new(journal.OperationId, OperationOutcome.NoChange, "Already applied; the original recovery baseline was preserved.", RestartRequired: true);
                    if (!Matches(current, journal.Original))
                        return new(journal.OperationId, OperationOutcome.RecoveryRequired,
                            current is { Exists: true, Data: var data } && ClassicMenuTarget.Desired.SameAs(data)
                                ? Recovery.RecoveryClosure.UnfinishedMessage("Classic Context Menu")
                                : Recovery.RecoveryClosure.ConflictMessage("Classic Context Menu"));
                    audit.LogAction(ClassicMenuTarget.ActionId, RiskTier.Safe,
                        $"{journal.OperationId}: the original value was already back, so the record was closed", journal.Stage.ToString(), "Closed");
                    journals.Save(journal with { Stage = RegistryOperationStage.Restored, Error = null, RecoveryError = null });
                }

                var original = registry.Capture();
                if (original.Exists && ClassicMenuTarget.Desired.SameAs(original.Data))
                    return new(null, OperationOutcome.NoChange, "This setting already exists outside this operation; no change or recovery ownership was recorded.");
                journal = new(Guid.NewGuid(), ClassicMenuTarget.ActionId, journals.Identity, DateTimeOffset.UtcNow,
                    original, RegistryOperationStage.Prepared);
                ownsNewAttempt = true;
                journals.Save(journal); // Required durable backup before mutation.
                audit.LogAction(ClassicMenuTarget.ActionId, RiskTier.Safe, $"{journal.OperationId}: original state captured", "Original", "Prepared");
                token.ThrowIfCancellationRequested();
                journals.Save(journal with { Stage = RegistryOperationStage.Applying });
                mayHaveChanged = true; // A write that throws may already have changed the value.
                registry.Apply();
                token.ThrowIfCancellationRequested();
                if (!IsDesired()) throw new IOException("Applied registry value could not be verified.");
                journals.Save(journal with { Stage = RegistryOperationStage.Applied });
                string auditNote = "";
                try { audit.LogAction(ClassicMenuTarget.ActionId, RiskTier.Safe, $"{journal.OperationId}: applied value verified", "Original", "Applied"); }
                catch (Exception auditError)
                {
                    System.Diagnostics.Debug.WriteLine(auditError);
                    auditNote = " The change log could not be updated.";
                }
                return new(journal.OperationId, OperationOutcome.Succeeded, "Registry change applied and verified. Sign out and back in for the shell effect." + auditNote, RestartRequired: true)
                    { ChangedResources = Resources(journal) };
            }
            catch (Exception error)
            {
                // Hold the cross-process lease throughout recovery as well as mutation.
                return HandleFailure(journal, mayHaveChanged, ownsNewAttempt, error);
            }
        }
        catch (OperationCanceledException) { return new(null, OperationOutcome.Cancelled, "Cancelled before execution."); }
        catch (Exception error)
        {
            return new(journal?.OperationId, OperationOutcome.FailedUnchanged,
                "Preflight/storage failed; no registry change was started.", error.Message);
        }
    }

    private TweakOperationResult HandleFailure(RegistryJournal? journal, bool mayHaveChanged, bool ownsNewAttempt, Exception error)
    {
        if (journal == null) return new(null, OperationOutcome.FailedUnchanged, "Backup could not be loaded; no registry change was started.", error.Message);
        if (!mayHaveChanged && !ownsNewAttempt)
            return new(journal.OperationId, error is OperationCanceledException ? OperationOutcome.Cancelled : OperationOutcome.FailedUnchanged,
                "Operation stopped before mutation; the existing recovery baseline was preserved.", error.Message);
        try
        {
            if (mayHaveChanged)
            {
                registry.Restore(journal.Original);
                if (!Matches(registry.Capture(), journal.Original)) throw new IOException("Recovery verification failed.");
            }
            journals.Save(journal with { Stage = RegistryOperationStage.Restored, Error = error.Message,
                PrimaryError = error.Message, RecoveryError = null });
        }
        catch (Exception recoveryError)
        {
            try { journals.Save(journal with { Stage = RegistryOperationStage.RecoveryRequired, Error = error.Message + " | " + recoveryError.Message,
                PrimaryError = error.Message, RecoveryError = recoveryError.Message }); }
            catch (Exception persistenceError) { System.Diagnostics.Debug.WriteLine(persistenceError); }
            return new(journal.OperationId, OperationOutcome.RecoveryRequired, "Recovery needs attention; preserve the operation journal.", error.Message, recoveryError.Message)
                { ChangedResources = mayHaveChanged ? Resources(journal) : [] };
        }
        try { audit.LogAction(ClassicMenuTarget.ActionId, RiskTier.Safe, $"{journal.OperationId}: {error.Message}", "Attempted", mayHaveChanged ? "Restored" : "Unchanged"); }
        catch (Exception logError) { System.Diagnostics.Debug.WriteLine(logError); }
        return new(journal.OperationId, error is OperationCanceledException ? OperationOutcome.Cancelled :
            mayHaveChanged ? OperationOutcome.FailedRestored : OperationOutcome.FailedUnchanged,
            mayHaveChanged ? "Operation did not complete; original registry state was restored and verified." : "Operation stopped before changing the registry.", error.Message)
            { ChangedResources = mayHaveChanged ? Resources(journal) : [] };
    }
}
