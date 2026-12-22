using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Win32;
using SystemOptimizer.Core;
using SystemOptimizer.Core.Recovery;
using SystemOptimizer.Core.RegistryOperations;
using SystemOptimizer.Core.Tweaks;
using SystemOptimizer.Views;

namespace SystemOptimizer.Tests;

[TestClass]
public class ReleaseReadinessTests
{
    private static readonly Regex PreReleaseUiRegex = new(
        @"\b0\.9\.5\b|\bbeta\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private sealed class InMemoryMultiRegistryTree : IMultiRegistryTree
    {
        public Dictionary<(RegistryHive Hive, string Key), Dictionary<string, RegistryValueData>> Keys { get; } =
            new(new HiveKeyComparer());

        private sealed class HiveKeyComparer : IEqualityComparer<(RegistryHive Hive, string Key)>
        {
            public bool Equals((RegistryHive Hive, string Key) x, (RegistryHive Hive, string Key) y) =>
                x.Hive == y.Hive && string.Equals(x.Key, y.Key, StringComparison.OrdinalIgnoreCase);

            public int GetHashCode((RegistryHive Hive, string Key) obj) =>
                HashCode.Combine(obj.Hive, StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Key));
        }

        public void EnsureKey(RegistryHive hive, string subKey)
        {
            string current = "";
            foreach (var part in subKey.Split('\\'))
            {
                current = current.Length == 0 ? part : current + "\\" + part;
                Keys.TryAdd((hive, current), new(StringComparer.OrdinalIgnoreCase));
            }
        }

        public bool KeyExists(RegistryHive hive, string subKey) => Keys.ContainsKey((hive, subKey));

        public RegistryValueData? ReadValue(RegistryHive hive, string subKey, string valueName) =>
            Keys.TryGetValue((hive, subKey), out var vals) && vals.TryGetValue(valueName, out var data) ? data : null;

        public void WriteValue(RegistryHive hive, string subKey, string valueName, RegistryValueData data)
        {
            EnsureKey(hive, subKey);
            Keys[(hive, subKey)][valueName] = data;
        }

        public void DeleteValue(RegistryHive hive, string subKey, string valueName)
        {
            if (Keys.TryGetValue((hive, subKey), out var vals))
                vals.Remove(valueName);
        }

        public void DeleteKeyIfEmpty(RegistryHive hive, string subKey)
        {
            if (Keys.TryGetValue((hive, subKey), out var vals) && vals.Count == 0 &&
                !Keys.Keys.Any(k => k.Hive == hive && k.Key.StartsWith(subKey + "\\", StringComparison.OrdinalIgnoreCase)))
            {
                Keys.Remove((hive, subKey));
            }
        }
    }

    private sealed class TempDirectoryFixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "ZeroInertia-v1-test-" + Guid.NewGuid().ToString("N"));
        public TempDirectoryFixture() => Directory.CreateDirectory(Root);
        public void Dispose()
        {
            if (Directory.Exists(Root))
                Directory.Delete(Root, recursive: true);
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "ZeroInertia.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        Assert.Fail("Could not locate ZeroInertia.sln above test output directory.");
        return string.Empty;
    }

    [TestMethod]
    public void AppVersion_AndProjectMetadata_ReflectCleanV1ReleaseWithZeroNuGetPackages()
    {
        Assert.AreEqual("1.0.0", AppVersion.Display);
        Assert.AreEqual("v1.0.0", AppVersion.Tag);
        Assert.AreEqual("Zero Inertia", AppVersion.ProductName);
        Assert.AreEqual("ZeroInertia/1.0.0", AppVersion.UserAgent);

        Assert.AreEqual("1.0.0", AppVersion.NormalizeVersion("1.0.0+abcdef1234"));
        Assert.AreEqual("1.0.0", AppVersion.NormalizeVersion(null));
        Assert.AreEqual("1.0.0", AppVersion.NormalizeVersion("   "));
        Assert.AreEqual("2.3.4", AppVersion.NormalizeVersion(" 2.3.4+meta "));

        string repoRoot = FindRepoRoot();
        string csprojPath = Path.Combine(repoRoot, "SystemOptimizer", "SystemOptimizer.csproj");
        var csproj = XDocument.Load(csprojPath);

        Assert.AreEqual("1.0.0", csproj.Descendants("Version").FirstOrDefault()?.Value);
        Assert.AreEqual("1.0.0.0", csproj.Descendants("AssemblyVersion").FirstOrDefault()?.Value);
        Assert.AreEqual("1.0.0.0", csproj.Descendants("FileVersion").FirstOrDefault()?.Value);
        Assert.AreEqual("1.0.0", csproj.Descendants("InformationalVersion").FirstOrDefault()?.Value);
        Assert.AreEqual("Zero Inertia", csproj.Descendants("Product").FirstOrDefault()?.Value);
        Assert.AreEqual("net8.0-windows", csproj.Descendants("TargetFramework").FirstOrDefault()?.Value);
        Assert.AreEqual("true", csproj.Descendants("PublishSingleFile").FirstOrDefault()?.Value);
        Assert.AreEqual("true", csproj.Descendants("SelfContained").FirstOrDefault()?.Value);
        Assert.AreEqual(0, csproj.Descendants("PackageReference").Count(),
            "SystemOptimizer.csproj must have zero external NuGet PackageReferences.");

        string manifestPath = Path.Combine(repoRoot, "SystemOptimizer", "app.manifest");
        var manifest = XDocument.Load(manifestPath);
        var identity = manifest.Descendants().FirstOrDefault(e => e.Name.LocalName == "assemblyIdentity");
        Assert.IsNotNull(identity);
        Assert.AreEqual("1.0.0.0", identity.Attribute("version")?.Value);
        Assert.AreEqual("ZeroInertia", identity.Attribute("name")?.Value);
    }

    [TestMethod]
    public void UserFacingUiXaml_ContainsZeroPreReleaseBetaOr095Strings()
    {
        string appRoot = Path.Combine(FindRepoRoot(), "SystemOptimizer");
        var xamlFiles = new List<string>
        {
            Path.Combine(appRoot, "MainWindow.xaml")
        };
        xamlFiles.AddRange(Directory.GetFiles(Path.Combine(appRoot, "Views"), "*.xaml", SearchOption.AllDirectories));
        xamlFiles.AddRange(Directory.GetFiles(Path.Combine(appRoot, "Components"), "*.xaml", SearchOption.AllDirectories));

        Assert.IsTrue(xamlFiles.Count >= 10);

        var violations = new List<string>();
        foreach (string file in xamlFiles)
        {
            var doc = XDocument.Load(file, LoadOptions.SetLineInfo);
            foreach (var element in doc.Descendants())
            {
                foreach (var attr in element.Attributes())
                {
                    if (PreReleaseUiRegex.IsMatch(attr.Value))
                    {
                        var lineInfo = (System.Xml.IXmlLineInfo)attr;
                        violations.Add($"{Path.GetRelativePath(appRoot, file)}:{lineInfo.LineNumber} {element.Name.LocalName}.{attr.Name.LocalName}=\"{attr.Value}\"");
                    }
                }

                if (!element.HasElements && !string.IsNullOrWhiteSpace(element.Value) && PreReleaseUiRegex.IsMatch(element.Value))
                {
                    var lineInfo = (System.Xml.IXmlLineInfo)element;
                    violations.Add($"{Path.GetRelativePath(appRoot, file)}:{lineInfo.LineNumber} <{element.Name.LocalName}>{element.Value.Trim()}</{element.Name.LocalName}>");
                }
            }
        }

        Assert.AreEqual(0, violations.Count,
            "Found leftover pre-release '0.9.5' or 'BETA' strings in UI XAML:\n" + string.Join("\n", violations));
    }

    [TestMethod]
    public async Task PilotCommandLine_SupportsVersionHelpAndListFlags()
    {
        TweakRegistry.Initialize();

        var versionOut = new List<string>();
        int versionCode = await PilotCommandLine.RunAsync(["--version"], TweakRegistry.RegisteredTweaks, versionOut.Add);
        Assert.AreEqual(0, versionCode);
        Assert.AreEqual(1, versionOut.Count);
        StringAssert.Contains(versionOut[0], "Zero Inertia");
        StringAssert.Contains(versionOut[0], "1.0.0");

        foreach (string helpFlag in new[] { "--help", "-h", "--HELP" })
        {
            var helpOut = new List<string>();
            int helpCode = await PilotCommandLine.RunAsync([helpFlag], TweakRegistry.RegisteredTweaks, helpOut.Add);
            Assert.AreEqual(0, helpCode, $"Flag '{helpFlag}' should exit 0.");
            string combined = string.Join("\n", helpOut);
            StringAssert.Contains(combined, "--version");
            StringAssert.Contains(combined, "--list-tweaks");
            StringAssert.Contains(combined, "--preview-tweak");
            StringAssert.Contains(combined, "--run-tweak");
            StringAssert.Contains(combined, "--revert-tweak");
            StringAssert.Contains(combined, "Exit codes:");
        }
    }

    [DataTestMethod]
    [DataRow("core.audio-latency", RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Audio", "DisableProtectedAudioDG")]
    [DataRow("core.auto-game-mode", RegistryHive.CurrentUser, @"Software\Microsoft\GameBar", "AllowAutoGameMode")]
    public async Task NewlyMigratedCoreRegistrySpecs_ApplyRestoreAndConflictProtectEndToEnd(
        string actionId, RegistryHive hive, string subKey, string valueName)
    {
        var spec = CoreRegistryCatalog.FindByActionId(actionId);
        Assert.IsNotNull(spec, $"Expected '{actionId}' in CoreRegistryCatalog.");
        Assert.AreSame(spec, CoreRegistryCatalog.FindAnyRegisteredSpec(actionId));

        using var fixture = new TempDirectoryFixture();
        var tree = new InMemoryMultiRegistryTree();
        var audit = new MockAuditLogger();
        var store = new RecoveryStore(fixture.Root, "test-machine:test-user");

        // Pre-populate an original value (0) and an unrelated sibling value
        tree.WriteValue(hive, subKey, valueName, new(RegistryValueKind.DWord, Number: 0));
        tree.WriteValue(hive, subKey, "UnrelatedSibling", new(RegistryValueKind.String, Text: "preserve-me"));

        var executor = new MultiRegistryExecutor(spec, tree, store, audit, () => true, () => true, () => { });

        // 1. Apply + verify recorded recovery manifest validates cleanly through RecoveryCatalog
        var applied = await executor.ExecuteAsync(restore: false);
        Assert.AreEqual(OperationOutcome.Succeeded, applied.Outcome, applied.Message + " " + applied.Error);
        Assert.IsTrue(MultiRegistryExecutor.IsSpecApplied(spec, tree));
        Assert.AreEqual(1L, tree.ReadValue(hive, subKey, valueName)?.Number);
        Assert.AreEqual("preserve-me", tree.ReadValue(hive, subKey, "UnrelatedSibling")?.Text);

        var manifests = store.ReadAll();
        Assert.AreEqual(1, manifests.Length);
        Assert.AreEqual(actionId, manifests[0].ActionId);
        RecoveryCatalog.Validate(manifests[0], store);

        // 2. Restore brings back exact original DWORD 0 and keeps sibling untouched
        var restored = await executor.ExecuteAsync(restore: true);
        Assert.AreEqual(OperationOutcome.Succeeded, restored.Outcome, restored.Message + " " + restored.RecoveryError);
        Assert.IsFalse(MultiRegistryExecutor.IsSpecApplied(spec, tree));
        Assert.AreEqual(0L, tree.ReadValue(hive, subKey, valueName)?.Number);
        Assert.AreEqual("preserve-me", tree.ReadValue(hive, subKey, "UnrelatedSibling")?.Text);

        // 3. Re-apply then simulate external conflicting modification -> restore must refuse to overwrite
        Assert.AreEqual(OperationOutcome.Succeeded, (await executor.ExecuteAsync(restore: false)).Outcome);
        tree.WriteValue(hive, subKey, valueName, new(RegistryValueKind.DWord, Number: 99));

        var conflict = await executor.ExecuteAsync(restore: true);
        Assert.AreEqual(OperationOutcome.RecoveryRequired, conflict.Outcome);
        Assert.AreEqual(99L, tree.ReadValue(hive, subKey, valueName)?.Number,
            "Externally modified registry value must not be overwritten during restore.");

        // 4. GroupedRecoveryCoordinator recognizes the ActionId cleanly on a fresh store (returns NoChange when empty)
        using var emptyFixture = new TempDirectoryFixture();
        var emptyCoordinator = new GroupedRecoveryCoordinator(new RecoveryStore(emptyFixture.Root, "test-machine:test-user"), audit);
        var noOp = emptyCoordinator.RestoreLatest(actionId);
        Assert.AreEqual(OperationOutcome.NoChange, noOp.Outcome);
        Assert.AreEqual(actionId, noOp.ActionId);
    }

    [TestMethod]
    public void App_AppendBoundedLog_RotatesToPreviousOnceMaxBytesExceeded()
    {
        using var fixture = new TempDirectoryFixture();
        string logPath = Path.Combine(fixture.Root, "startup.log");
        string previousPath = logPath + ".previous";

        App.AppendBoundedLog(logPath, "line-1-initial-entry\n", maxBytes: 40);
        Assert.IsTrue(File.Exists(logPath));
        Assert.IsFalse(File.Exists(previousPath));

        // Exceed 40 bytes -> primary log rotates to .previous and new entry starts fresh primary log
        App.AppendBoundedLog(logPath, "line-2-exceeds-forty-byte-cap-and-rotates\n", maxBytes: 40);
        Assert.IsTrue(File.Exists(previousPath), "Log file must rotate to .previous when exceeding maxBytes.");
        StringAssert.Contains(File.ReadAllText(previousPath), "line-1-initial-entry");
        Assert.IsFalse(File.ReadAllText(logPath).Contains("line-1-initial-entry", StringComparison.Ordinal));
        StringAssert.Contains(File.ReadAllText(logPath), "line-2-exceeds-forty-byte-cap-and-rotates");

        // Second rotation overwrites .previous cleanly without error
        App.AppendBoundedLog(logPath, "line-3-third-entry\n", maxBytes: 40);
        StringAssert.Contains(File.ReadAllText(previousPath), "line-2-exceeds-forty-byte-cap-and-rotates");
        StringAssert.Contains(File.ReadAllText(logPath), "line-3-third-entry");
    }

    [TestMethod]
    public void SettingsView_AboutCard_ExposesV1VersionAndAccessibleSupportButtons()
    {
        WpfTestRunner.Run(() =>
        {
            var settings = new SettingsView();
            var aboutVersion = (System.Windows.Controls.TextBlock)settings.FindName("AboutVersionText");
            var openLogsBtn = (System.Windows.Controls.Button)settings.FindName("OpenLogsFolderBtn");
            var copyInfoBtn = (System.Windows.Controls.Button)settings.FindName("CopySystemInfoBtn");

            Assert.IsNotNull(aboutVersion);
            Assert.AreEqual("v1.0.0", aboutVersion.Text);
            Assert.IsNotNull(openLogsBtn);
            Assert.IsNotNull(copyInfoBtn);
            Assert.IsFalse(string.IsNullOrWhiteSpace(System.Windows.Automation.AutomationProperties.GetName(openLogsBtn)));
            Assert.IsFalse(string.IsNullOrWhiteSpace(System.Windows.Automation.AutomationProperties.GetName(copyInfoBtn)));
        });
    }
}
