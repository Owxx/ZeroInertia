using Microsoft.Win32;
using System.Text.Json;
using SystemOptimizer.Core;
using SystemOptimizer.Core.RegistryOperations;
using SystemOptimizer.Services.Interfaces;

namespace SystemOptimizer.Tests;

[TestClass]
public class RegistryPilotTests
{
    private sealed class MemoryRegistry : IRegistryValueStore
    {
        public RegistryValueState State = new(false, null, [ClassicMenuTarget.Key]);
        public int Writes;
        public int Restores;
        public Action? AfterApply;
        public bool BadWrite;
        public bool FailCapture;
        public bool FailRestore;
        public RegistryValueState Capture() => FailCapture ? throw new UnauthorizedAccessException("Read denied") : State;
        public void Apply()
        {
            Writes++;
            State = new(true, BadWrite ? new(RegistryValueKind.String, "wrong") : ClassicMenuTarget.Desired, []);
            AfterApply?.Invoke();
        }
        public void Restore(RegistryValueState state)
        {
            Restores++;
            if (FailRestore) throw new IOException("Restore denied");
            State = state;
        }
    }

    private sealed class MemoryJournal : IRegistryJournalStore
    {
        public string Identity => "test-machine:test-user";
        public RegistryJournal? Journal;
        public bool FailAllSaves;
        public RegistryOperationStage? FailStage;
        public int Saves;
        private sealed class Lease : IDisposable { public void Dispose() { } }
        public IDisposable AcquireLock() => new Lease();
        public RegistryJournal? Load() => Journal;
        public void Save(RegistryJournal journal)
        {
            Saves++;
            if (FailAllSaves || journal.Stage == FailStage) throw new IOException("Journal denied");
            Journal = journal;
        }
    }

    private sealed class Audit : IAuditLogger
    {
        public bool Fail;
        public List<string> Events = [];
        public void LogAction(string name, RiskTier tier, string details, string before, string after)
        {
            if (Fail) throw new IOException("Audit denied");
            Events.Add(after);
        }
        public IEnumerable<AuditLogEntry> GetLogs() => [];
    }

    private static RegistryTweakExecutor Executor(MemoryRegistry registry, IRegistryJournalStore journal, Audit? audit = null,
        bool supported = true, bool elevated = true) => new(registry, journal, audit ?? new(), () => supported, () => elevated);

    [TestMethod]
    public async Task BackupFailure_PreventsAnyRegistryWrite()
    {
        var r = new MemoryRegistry();
        var result = await Executor(r, new MemoryJournal { FailAllSaves = true }).ApplyAsync();
        Assert.IsFalse(result.Success);
        Assert.AreEqual(0, r.Writes);
        Assert.AreEqual(0, r.Restores);
    }

    [TestMethod]
    public async Task AuditPreparationFailure_PreventsWrite()
    {
        var r = new MemoryRegistry();
        var result = await Executor(r, new MemoryJournal(), new Audit { Fail = true }).ApplyAsync();
        Assert.IsFalse(result.Success);
        Assert.AreEqual(0, r.Writes);
    }

    [TestMethod]
    public async Task ReadFailure_PreventsBackupAndWrite()
    {
        var r = new MemoryRegistry { FailCapture = true };
        var j = new MemoryJournal();
        var result = await Executor(r, j).ApplyAsync();
        Assert.AreEqual(OperationOutcome.FailedUnchanged, result.Outcome);
        Assert.AreEqual(0, j.Saves);
        Assert.AreEqual(0, r.Writes);
    }

    [TestMethod]
    public async Task RepeatedApply_DoesNotOverwriteOriginalBaseline()
    {
        var r = new MemoryRegistry();
        var j = new MemoryJournal();
        var first = await Executor(r, j).ApplyAsync();
        Assert.AreEqual(ClassicMenuTarget.ActionId, first.ActionId);
        Assert.IsTrue(first.StartedAt <= first.CompletedAt);
        Assert.IsTrue(first.ChangedResources.Contains("HKCU\\" + ClassicMenuTarget.Key + "\\(Default)"));
        var original = j.Journal;
        var second = await Executor(r, j).ApplyAsync();
        Assert.AreEqual(first.OperationId, second.OperationId);
        Assert.AreEqual(OperationOutcome.NoChange, second.Outcome);
        Assert.AreSame(original, j.Journal);
        Assert.AreEqual(1, r.Writes);
    }

    [TestMethod]
    public async Task WriteThrowsAfterMutation_RestoresOriginalAndReportsFailure()
    {
        var r = new MemoryRegistry { AfterApply = () => throw new IOException("Partial write failure") };
        var j = new MemoryJournal();
        var result = await Executor(r, j).ApplyAsync();
        Assert.AreEqual(OperationOutcome.FailedRestored, result.Outcome);
        Assert.IsFalse(result.Success);
        Assert.IsFalse(r.State.Exists);
        Assert.AreEqual(1, r.Restores);
        Assert.AreEqual(RegistryOperationStage.Restored, j.Journal!.Stage);
    }

    [TestMethod]
    public async Task VerificationFailure_RestoresOriginalAndDoesNotLogApplied()
    {
        var r = new MemoryRegistry { BadWrite = true };
        var audit = new Audit();
        var result = await Executor(r, new MemoryJournal(), audit).ApplyAsync();
        Assert.AreEqual(OperationOutcome.FailedRestored, result.Outcome);
        Assert.IsFalse(r.State.Exists);
        CollectionAssert.DoesNotContain(audit.Events, "Applied");
    }

    [TestMethod]
    public async Task RecoveryFailure_PreservesBothErrorsAndBlocksAnotherApply()
    {
        var r = new MemoryRegistry { FailRestore = true, AfterApply = () => throw new IOException("Write failed") };
        var j = new MemoryJournal();
        var result = await Executor(r, j).ApplyAsync();
        Assert.AreEqual(OperationOutcome.RecoveryRequired, result.Outcome);
        Assert.AreEqual("Write failed", result.Error);
        Assert.AreEqual("Restore denied", result.RecoveryError);
        var next = await Executor(r, j).ApplyAsync();
        Assert.AreEqual(OperationOutcome.RecoveryRequired, next.Outcome);
        Assert.AreEqual(1, r.Writes);
    }

    [TestMethod]
    public async Task FinalJournalFailure_RollsBackInsteadOfClaimingSuccess()
    {
        var r = new MemoryRegistry();
        var j = new MemoryJournal { FailStage = RegistryOperationStage.Applied };
        var result = await Executor(r, j).ApplyAsync();
        Assert.AreEqual(OperationOutcome.FailedRestored, result.Outcome);
        Assert.IsFalse(r.State.Exists);
        Assert.AreEqual(RegistryOperationStage.Restored, j.Journal!.Stage);
    }

    [TestMethod]
    public async Task CancelBeforeExecution_DoesNotWriteOrSave()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var r = new MemoryRegistry();
        var j = new MemoryJournal();
        var result = await Executor(r, j).ApplyAsync(cts.Token);
        Assert.AreEqual(OperationOutcome.Cancelled, result.Outcome);
        Assert.AreEqual(0, r.Writes);
        Assert.AreEqual(0, j.Saves);
    }

    [TestMethod]
    public async Task CancelAfterMutation_RestoresOriginal()
    {
        using var cts = new CancellationTokenSource();
        var r = new MemoryRegistry { AfterApply = cts.Cancel };
        var j = new MemoryJournal();
        var result = await Executor(r, j).ApplyAsync(cts.Token);
        Assert.AreEqual(OperationOutcome.Cancelled, result.Outcome);
        Assert.IsFalse(result.Success);
        Assert.IsFalse(r.State.Exists);
        Assert.AreEqual(RegistryOperationStage.Restored, j.Journal!.Stage);
    }

    [DataTestMethod]
    [DataRow(false, true)]
    [DataRow(true, false)]
    public async Task UnsupportedOrUnelevatedRequest_DoesNotChangeState(bool supported, bool elevated)
    {
        var r = new MemoryRegistry();
        var j = new MemoryJournal();
        var result = await Executor(r, j, supported: supported, elevated: elevated).ApplyAsync();
        Assert.AreEqual(OperationOutcome.Rejected, result.Outcome);
        Assert.AreEqual(0, r.Writes);
        Assert.AreEqual(0, j.Saves);
    }

    [TestMethod]
    public async Task PreexistingDesiredValue_IsNotClaimed()
    {
        var r = new MemoryRegistry { State = new(true, ClassicMenuTarget.Desired, []) };
        var j = new MemoryJournal();
        Assert.AreEqual(OperationOutcome.NoChange, (await Executor(r, j).ApplyAsync()).Outcome);
        Assert.IsNull(j.Journal);
        Assert.IsTrue(r.State.Exists);
        Assert.AreEqual(0, r.Writes);
        Assert.AreEqual(0, r.Restores);
    }

    [TestMethod]
    public async Task CompletionWaitsForActualWork()
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var r = new MemoryRegistry { AfterApply = () => { entered.SetResult(); if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException(); } };
        var audit = new Audit();
        var task = Executor(r, new MemoryJournal(), audit).ApplyAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsFalse(task.IsCompleted);
            CollectionAssert.DoesNotContain(audit.Events, "Applied");
        }
        finally { release.Set(); }
        Assert.IsTrue((await task).Success);
    }

    private sealed class DirectoryFixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "ZeroInertia-pilot-" + Guid.NewGuid().ToString("N"));
        public DirectoryFixture() => Directory.CreateDirectory(Root);
        public FileRegistryJournalStore Store(string identity = "test-machine:test-user") => new(Root, identity);
        public void Dispose()
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task CorruptRealAudit_PreventsPilotRegistryMutationAndPreservesHistory()
    {
        using var f = new DirectoryFixture();
        var registry = new MemoryRegistry();
        string auditPath = Path.Combine(f.Root, "audit_log.json");
        File.WriteAllText(auditPath, "{corrupt history");
        var executor = new RegistryTweakExecutor(registry, f.Store(),
            new SystemOptimizer.Services.AuditLogger(f.Root), () => true, () => true);
        var result = await executor.ApplyAsync();
        Assert.AreEqual(OperationOutcome.FailedUnchanged, result.Outcome);
        Assert.AreEqual(0, registry.Writes);
        Assert.AreEqual("{corrupt history", File.ReadAllText(auditPath));
    }

    [DataTestMethod]
    [DataRow("malformed")]
    [DataRow("identity")]
    [DataRow("schema")]
    [DataRow("path")]
    [DataRow("oversized")]
    public async Task InvalidJournal_BlocksWrites(string corruption)
    {
        using var f = new DirectoryFixture();
        var r = new MemoryRegistry();
        var j = new RegistryJournal(Guid.NewGuid(), ClassicMenuTarget.ActionId, "test-machine:test-user", DateTimeOffset.UtcNow, r.State, RegistryOperationStage.Prepared);
        string json = corruption switch
        {
            "malformed" => "{broken",
            "identity" => JsonSerializer.Serialize(j with { Identity = "another-user" }),
            "schema" => JsonSerializer.Serialize(j with { SchemaVersion = 99 }),
            "path" => JsonSerializer.Serialize(j with { Original = new(false, null, [@"Software\Unrelated"]) }),
            _ => new string(' ', 65537)
        };
        File.WriteAllText(Path.Combine(f.Root, "classic-context-menu.json"), json);
        Assert.IsFalse((await Executor(r, f.Store()).ApplyAsync()).Success);
        Assert.AreEqual(0, r.Writes);
        Assert.AreEqual(json, File.ReadAllText(Path.Combine(f.Root, "classic-context-menu.json")));
    }

    [TestMethod]
    public void JournalLock_PreventsAnotherWriter()
    {
        using var f = new DirectoryFixture();
        using var first = f.Store().AcquireLock();
        Assert.ThrowsException<IOException>(() => { using var second = f.Store().AcquireLock(); });
    }
}
