using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using SystemOptimizer.Core;
using SystemOptimizer.Core.RegistryOperations;
using SystemOptimizer.Services;
using SystemOptimizer.Views;

namespace SystemOptimizer.Tests;

[TestClass]
public class ButtonWiringRegressionTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "ZeroInertia.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate ZeroInertia.sln above test output.");
    }

    [TestMethod]
    public void DebloaterView_AllStaticTweakButtonTags_ResolveInTweakRegistry()
    {
        TweakRegistry.Initialize();
        string xamlPath = Path.Combine(FindRepoRoot(), "SystemOptimizer", "Views", "DebloaterView.xaml");
        var doc = XDocument.Load(xamlPath);
        XNamespace wpfx = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

        var tweakButtons = doc.Descendants(wpfx + "Button")
            .Where(b => string.Equals((string?)b.Attribute("Click"), "ApplyTweak_Click", StringComparison.Ordinal))
            .ToList();

        Assert.IsTrue(tweakButtons.Count >= 10, "Expected static tweak cards in DebloaterView.xaml.");
        foreach (var btn in tweakButtons)
        {
            string tag = (string?)btn.Attribute("Tag") ?? "";
            Assert.IsFalse(string.IsNullOrWhiteSpace(tag), "ApplyTweak_Click button missing Tag.");
            bool exists = TweakRegistry.RegisteredTweaks.Any(t =>
                t.Name.Equals(tag, StringComparison.OrdinalIgnoreCase) ||
                (t is IAsyncTweakAction a && a.ActionId.Equals(tag, StringComparison.OrdinalIgnoreCase)));
            Assert.IsTrue(exists, $"DebloaterView button Tag '{tag}' does not match any tweak in TweakRegistry.");
        }
    }

    [TestMethod]
    public async Task ProfileManager_ImportAndApplyProfileAsync_ReportsMissingAndCorruptFilesExplicitly()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "ZeroInertia_ProfileTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var missing = await ProfileManager.ImportAndApplyProfileAsync(Path.Combine(tempDir, "missing.json"));
            Assert.IsFalse(missing.Success);
            Assert.AreEqual(1, missing.Failed);
            StringAssert.Contains(missing.Summary, "not found");

            string corruptPath = Path.Combine(tempDir, "corrupt.json");
            await File.WriteAllTextAsync(corruptPath, "{ invalid json");
            var corrupt = await ProfileManager.ImportAndApplyProfileAsync(corruptPath);
            Assert.IsFalse(corrupt.Success);
            Assert.AreEqual(1, corrupt.Failed);
            StringAssert.Contains(corrupt.Summary, "Invalid profile JSON");

            string emptyTweaksPath = Path.Combine(tempDir, "empty.json");
            await File.WriteAllTextAsync(emptyTweaksPath, "{\"Name\":\"Empty\",\"EnabledTweaks\":[]}");
            var empty = await ProfileManager.ImportAndApplyProfileAsync(emptyTweaksPath);
            Assert.IsTrue(empty.Success);
            Assert.AreEqual(0, empty.Applied);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public void PackageManager_AppItem_BlocksSelectingBackendUnavailablePackage()
    {
        var wingetOnlyApp = new AppItem
        {
            Key = "testapp",
            Name = "Test WinGet Only",
            WingetId = "Vendor.TestApp",
            ChocoId = "",
            Category = "Utilities"
        };

        Assert.IsTrue(wingetOnlyApp.IsAvailableOnBackend);
        wingetOnlyApp.IsSelected = true;
        Assert.IsTrue(wingetOnlyApp.IsSelected);

        wingetOnlyApp.ActiveBackend = PackageManagerBackend.Chocolatey;
        Assert.IsFalse(wingetOnlyApp.IsAvailableOnBackend);
        Assert.AreEqual("Unavailable on Chocolatey", wingetOnlyApp.StatusText);

        wingetOnlyApp.IsSelected = false;
        wingetOnlyApp.IsSelected = true;
        Assert.IsFalse(wingetOnlyApp.IsSelected, "App without Chocolatey ID must not be selectable under Chocolatey backend.");
    }

    [TestMethod]
    public void FullscreenPriorityAgent_DefaultsInactiveAndDisposesCleanly()
    {
        using var agent = new FullscreenPriorityAgent();
        Assert.IsFalse(agent.IsActive);
        Assert.IsNull(agent.LastStartFailureReason);
        agent.Dispose();
        Assert.IsFalse(agent.IsActive);
    }

    [TestMethod]
    public async Task HardwareAndDebloatWithResultAsync_ReturnCancelledWhenUserDeclinesConfirmation()
    {
        var prevElevate = SafetyCore.IsElevatedOverride;
        var prevConfirm = SafetyCore.ConfirmationOverride;
        var prevAudit = SafetyCore.AuditLogger;
        var prevSnap = SafetyCore.SnapshotService;

        SafetyCore.IsElevatedOverride = () => true;
        SafetyCore.ConfirmationOverride = (_, _) => false;
        SafetyCore.AuditLogger = new MockAuditLogger();
        SafetyCore.SnapshotService = new MockSnapshotService();
        try
        {
            var shaderRes = (await HardwareService.PurgeShaderCachesAsync()).Execution;
            Assert.IsFalse(shaderRes.Success);
            Assert.AreEqual(SafetyExecutionOutcome.Cancelled, shaderRes.Outcome);

            var bloatRes = await DebloatService.BatchUninstallBloatwareWithResultAsync();
            Assert.IsFalse(bloatRes.Success);
            Assert.AreEqual(SafetyExecutionOutcome.Cancelled, bloatRes.Outcome);
        }
        finally
        {
            SafetyCore.IsElevatedOverride = prevElevate;
            SafetyCore.ConfirmationOverride = prevConfirm;
            SafetyCore.AuditLogger = prevAudit;
            SafetyCore.SnapshotService = prevSnap;
        }
    }
}
