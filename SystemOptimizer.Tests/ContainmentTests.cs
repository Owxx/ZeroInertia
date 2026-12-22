using SystemOptimizer.Core;
using SystemOptimizer.Core.RegistryOperations;
using SystemOptimizer.Services;

namespace SystemOptimizer.Tests;

[TestClass]
public class ContainmentTests
{
    private sealed class PendingAction : IAsyncTweakAction
    {
        public TaskCompletionSource<TweakOperationResult> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Name => "Pilot";
        public string ActionId => "test.pilot";
        public string Description => "Test pilot";
        public string Preview => "Preview";
        public bool IsSecuritySensitive => false;
        public RiskTier RiskLevel => RiskTier.Safe;
        public bool IsApplied => false;
        public Task<TweakOperationResult> ApplyAsync(CancellationToken cancellationToken = default) => Completion.Task;
        public Task<TweakOperationResult> RevertAsync(CancellationToken cancellationToken = default) => Completion.Task;
        public void Apply() => throw new InvalidOperationException();
        public void Revert() => throw new InvalidOperationException();
        public IEnumerable<string> GetModifiedRegistryKeys() => [];
        public IEnumerable<string> GetModifiedFiles() => [];
        public IEnumerable<string> GetModifiedServices() => [];
        public IEnumerable<string> GetExecutedCommands() => [];
    }

    [DataTestMethod]
    [DataRow(OperationOutcome.Succeeded, 0)]
    [DataRow(OperationOutcome.FailedRestored, 5)]
    [DataRow(OperationOutcome.RecoveryRequired, 6)]
    [DataRow(OperationOutcome.Rejected, 3)]
    [DataRow(OperationOutcome.Cancelled, 4)]
    public async Task CommandLine_WaitsAndReturnsActualExitCode(OperationOutcome outcome, int expected)
    {
        var action = new PendingAction();
        var output = new List<string>();
        var task = PilotCommandLine.RunAsync(["--run-tweak", action.ActionId], [action], output.Add);
        Assert.IsFalse(task.IsCompleted);
        Assert.AreEqual(0, output.Count);
        action.Completion.SetResult(new(Guid.NewGuid(), outcome, "Actual result"));
        Assert.AreEqual(expected, await task);
        Assert.IsTrue(output.Single().Contains(outcome.ToString()));
    }

    [TestMethod]
    public void LegacyTweakImplementations_RespectPolicyGateWhenLocked_AndDefaultUnlockedInRelease()
    {
        Assert.IsTrue(MutationAvailability.IsUnlocked, "Zero Inertia must unlock registered tweaks by default.");
        TweakRegistry.Initialize();
        int coreMigratedCount = SystemOptimizer.Core.Tweaks.CoreRegistryCatalog.AllSpecs.Count;
        int winUtilCount = SystemOptimizer.Core.Tweaks.WinUtilCatalog.AllSpecs.Count;
        Assert.AreEqual(9, coreMigratedCount);
        Assert.AreEqual(43, winUtilCount);
        Assert.AreEqual(16 + 1 + coreMigratedCount + winUtilCount, TweakRegistry.RegisteredTweaks.Count);
        Assert.AreEqual(1 + coreMigratedCount + winUtilCount, TweakRegistry.RegisteredTweaks.OfType<IAsyncTweakAction>().Count());
        var legacyTweaks = TweakRegistry.RegisteredTweaks.Where(t => t is not IAsyncTweakAction).ToList();
        Assert.AreEqual(16, legacyTweaks.Count);

        // Removed stub/duplicate/AV-triggering tweaks must not be registered
        Assert.IsFalse(TweakRegistry.RegisteredTweaks.Any(t => t.Name.Equals("GPU Undervolt (Expert)", StringComparison.OrdinalIgnoreCase)));
        Assert.IsFalse(TweakRegistry.RegisteredTweaks.Any(t => t.Name.Equals("Hosts Telemetry Firewall", StringComparison.OrdinalIgnoreCase)));
        Assert.IsFalse(TweakRegistry.RegisteredTweaks.Any(t => t.Name.Equals("Defender Exclusions", StringComparison.OrdinalIgnoreCase)));

        MutationAvailability.IsUnlocked = false;
        try
        {
            foreach (var tweak in legacyTweaks)
            {
                Assert.ThrowsException<NotSupportedException>(tweak.Apply, tweak.Name);
                Assert.ThrowsException<NotSupportedException>(tweak.Revert, tweak.Name);
            }
        }
        finally
        {
            MutationAvailability.IsUnlocked = true;
        }
    }

    [TestMethod]
    public async Task UnmigratedDirectHelpers_RespectPolicyGateWhenLocked()
    {
        MutationAvailability.IsUnlocked = false;
        try
        {
            await Assert.ThrowsExceptionAsync<NotSupportedException>(() => NetworkService.SetQosPolicyAsync("app", 46));
            await Assert.ThrowsExceptionAsync<NotSupportedException>(() => DebloatService.FixRuntimesWithResultAsync());
            await Assert.ThrowsExceptionAsync<NotSupportedException>(() => HardwareService.TrimSsdWithResultAsync());
            await Assert.ThrowsExceptionAsync<NotSupportedException>(() => SystemOptimizer.OptimizerEngine.RunOneClickBoostAsync());
            await Assert.ThrowsExceptionAsync<NotSupportedException>(() => ProfileManager.ImportAndApplyProfileAsync("does-not-exist.json"));
        }
        finally
        {
            MutationAvailability.IsUnlocked = true;
        }
    }

    [TestMethod]
    public async Task CommandLine_RejectsUnknownAndProfileRequestsWithoutExecution()
    {
        var output = new List<string>();
        TweakRegistry.Initialize();
        Assert.AreEqual(2, await PilotCommandLine.RunAsync(["--run-tweak"], TweakRegistry.RegisteredTweaks, output.Add));
        Assert.AreEqual(2, await PilotCommandLine.RunAsync(["--apply-profile", "invalid.json"], TweakRegistry.RegisteredTweaks, output.Add));
        Assert.AreEqual(3, await PilotCommandLine.RunAsync(["--run-tweak", "Game Mode"], TweakRegistry.RegisteredTweaks, output.Add));
        Assert.AreEqual(0, await PilotCommandLine.RunAsync(["--preview-tweak", ClassicMenuTarget.ActionId], TweakRegistry.RegisteredTweaks, output.Add));
        Assert.IsTrue(output.Last().Contains("Explorer will not be restarted"));

        var listOutput = new List<string>();
        Assert.AreEqual(0, await PilotCommandLine.RunAsync(["--list-tweaks"], TweakRegistry.RegisteredTweaks, listOutput.Add));
        Assert.AreEqual(53, listOutput.Count, "Expected all 53 recoverable IAsyncTweakAction items from --list-tweaks.");
        Assert.IsTrue(listOutput.Any(l => l.StartsWith("core.disable-copilot-recall\t", StringComparison.OrdinalIgnoreCase)));
        Assert.IsTrue(listOutput.Any(l => l.StartsWith("core.audio-latency\t", StringComparison.OrdinalIgnoreCase)));
        Assert.IsTrue(listOutput.Any(l => l.StartsWith("core.auto-game-mode\t", StringComparison.OrdinalIgnoreCase)));
        Assert.IsTrue(listOutput.Any(l => l.StartsWith(ClassicMenuTarget.ActionId + "\t", StringComparison.OrdinalIgnoreCase)));
    }

    [TestMethod]
    public async Task UiCoordinator_AwaitsWorkAndRejectsDuplicateRequests()
    {
        var action = new PendingAction();
        var coordinator = new PilotUiCoordinator(() => [action]);
        int confirmations = 0;
        Task<bool> Confirm(IAsyncTweakAction _, bool restore) { confirmations++; return Task.FromResult(true); }
        var first = coordinator.RunAsync(action.ActionId, false, Confirm, _ => { });
        Assert.IsFalse(first.IsCompleted);
        var duplicate = await coordinator.RunAsync(action.ActionId, false, Confirm, _ => { });
        Assert.IsFalse(duplicate.Success);
        Assert.AreEqual(1, confirmations);
        action.Completion.SetResult(new(Guid.NewGuid(), OperationOutcome.RecoveryRequired, "Recovery remains open", "primary failure", "restore failure"));
        var result = await first;
        Assert.AreEqual(OperationOutcome.RecoveryRequired, result.Operation!.Outcome);
        StringAssert.Contains(result.Message, "primary failure");
        StringAssert.Contains(result.Message, "restore failure");
        Assert.IsFalse(result.Success);
    }

    [TestMethod]
    public async Task UiCoordinator_CancelledConfirmationAndUnavailableAction_DoNotExecute()
    {
        var action = new PendingAction();
        var coordinator = new PilotUiCoordinator(() => [action]);
        var cancelled = await coordinator.RunAsync(action.Name, false, (_, _) => Task.FromResult(false), _ => { });
        Assert.IsNull(cancelled.Operation);
        Assert.IsFalse(action.Completion.Task.IsCompleted);
        int confirmations = 0;
        var blocked = await coordinator.RunAsync("Game Mode", false, (_, _) => { confirmations++; return Task.FromResult(true); }, _ => { });
        Assert.IsNull(blocked.Operation);
        Assert.AreEqual(0, confirmations);
    }
}
