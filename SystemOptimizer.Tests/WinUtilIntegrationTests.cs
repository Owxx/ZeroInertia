using Microsoft.Win32;
using System.Text.Json;
using SystemOptimizer.Core;
using SystemOptimizer.Core.RegistryOperations;
using SystemOptimizer.Core.Tweaks;
using SystemOptimizer.Services;

namespace SystemOptimizer.Tests;

[TestClass]
public class WinUtilIntegrationTests
{
    private sealed class InMemoryMultiRegistryTree : IMultiRegistryTree
    {
        public Dictionary<(RegistryHive Hive, string Key), Dictionary<string, RegistryValueData>> Keys { get; } =
            new(new HiveKeyComparer());
        public int Writes { get; private set; }
        public int Deletes { get; private set; }
        public int FailOnWriteNumber { get; set; } = -1;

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
            Writes++;
            if (FailOnWriteNumber > 0 && Writes == FailOnWriteNumber)
                throw new IOException("Simulated mid-apply registry write failure.");
            EnsureKey(hive, subKey);
            Keys[(hive, subKey)][valueName] = data;
        }

        public void DeleteValue(RegistryHive hive, string subKey, string valueName)
        {
            Deletes++;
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

    private sealed class TempRecoveryFixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "ZeroInertia-winutil-test-" + Guid.NewGuid().ToString("N"));
        public TempRecoveryFixture() => Directory.CreateDirectory(Root);
        public void Dispose() { if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true); }
    }

    [TestMethod]
    public void WinUtilCatalog_AllSpecsAreUniqueValidAndCoverPresets()
    {
        Assert.AreEqual(43, WinUtilCatalog.AllSpecs.Count);
        Assert.AreEqual(WinUtilCatalog.AllSpecs.Count, WinUtilCatalog.AllSpecs.Select(s => s.ActionId).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.AreEqual(WinUtilCatalog.AllSpecs.Count, WinUtilCatalog.AllSpecs.Select(s => s.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        foreach (var spec in WinUtilCatalog.AllSpecs)
        {
            Assert.IsFalse(string.IsNullOrWhiteSpace(spec.ActionId));
            Assert.IsFalse(string.IsNullOrWhiteSpace(spec.Name));
            Assert.IsFalse(string.IsNullOrWhiteSpace(spec.Description));
            Assert.IsTrue(spec.Targets.Length > 0, $"{spec.ActionId} has no registry targets.");
            Assert.IsNotNull(WinUtilCatalog.FindByActionId(spec.ActionId));
            Assert.IsTrue(spec.BuildPreview().Contains(spec.Name));
        }

        Assert.IsTrue(WinUtilCatalog.GetPreset("Minimal").Count >= 2);
        Assert.IsTrue(WinUtilCatalog.GetPreset("Standard").Count > WinUtilCatalog.GetPreset("Minimal").Count);
        Assert.IsTrue(WinUtilCatalog.GetPreset("Advanced").Count > WinUtilCatalog.GetPreset("Standard").Count);
    }

    [TestMethod]
    public async Task MultiRegistryExecutor_ApplyAndRestore_PreservesExactOriginalValuesAndSiblings()
    {
        using var fixture = new TempRecoveryFixture();
        var tree = new InMemoryMultiRegistryTree();
        var audit = new MockAuditLogger();
        var spec = WinUtilCatalog.FindByActionId("winutil.visual-effects-performance")!;

        // Pre-populate one existing value + one unrelated sibling value
        tree.WriteValue(RegistryHive.CurrentUser, @"Control Panel\Desktop", "DragFullWindows", new(RegistryValueKind.String, Text: "1"));
        tree.WriteValue(RegistryHive.CurrentUser, @"Control Panel\Desktop", "UnrelatedSibling", new(RegistryValueKind.String, Text: "keep-me"));

        int broadcasts = 0;
        var executor = MultiRegistryExecutor.Create(spec, tree, fixture.Root, "test-machine:test-user", audit, () => true, () => true, () => broadcasts++);

        var applied = await executor.ExecuteAsync(restore: false);
        Assert.AreEqual(OperationOutcome.Succeeded, applied.Outcome, applied.Message + " " + applied.Error);
        Assert.IsTrue(MultiRegistryExecutor.IsSpecApplied(spec, tree));
        Assert.AreEqual(1, broadcasts);
        Assert.AreEqual("0", tree.ReadValue(RegistryHive.CurrentUser, @"Control Panel\Desktop", "DragFullWindows")?.Text);
        Assert.AreEqual("keep-me", tree.ReadValue(RegistryHive.CurrentUser, @"Control Panel\Desktop", "UnrelatedSibling")?.Text);

        // Repeat apply must be NoChange and preserve baseline
        var repeated = await executor.ExecuteAsync(restore: false);
        Assert.AreEqual(OperationOutcome.NoChange, repeated.Outcome);

        // Restore must bring back exact original string "1", preserve sibling, and remove newly created values/keys
        var restored = await executor.ExecuteAsync(restore: true);
        Assert.AreEqual(OperationOutcome.Succeeded, restored.Outcome, restored.Message + " " + restored.RecoveryError);
        Assert.IsFalse(MultiRegistryExecutor.IsSpecApplied(spec, tree));
        Assert.AreEqual("1", tree.ReadValue(RegistryHive.CurrentUser, @"Control Panel\Desktop", "DragFullWindows")?.Text);
        Assert.AreEqual("keep-me", tree.ReadValue(RegistryHive.CurrentUser, @"Control Panel\Desktop", "UnrelatedSibling")?.Text);
        Assert.IsNull(tree.ReadValue(RegistryHive.CurrentUser, @"Control Panel\Desktop", "UserPreferencesMask"));
        Assert.IsFalse(tree.KeyExists(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\DWM"));
    }

    [TestMethod]
    public async Task MultiRegistryExecutor_MidApplyFailure_RollsBackAllPriorWrites()
    {
        using var fixture = new TempRecoveryFixture();
        var tree = new InMemoryMultiRegistryTree { FailOnWriteNumber = 2 };
        var audit = new MockAuditLogger();
        var spec = WinUtilCatalog.FindByActionId("winutil.activity-history")!;

        var executor = MultiRegistryExecutor.Create(spec, tree, fixture.Root, "test-machine:test-user", audit, () => true, () => true, () => { });
        var result = await executor.ExecuteAsync(restore: false);

        Assert.AreEqual(OperationOutcome.FailedRestored, result.Outcome);
        Assert.IsFalse(result.Success);
        Assert.IsNull(tree.ReadValue(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\System", "EnableActivityFeed"));
        Assert.IsFalse(tree.KeyExists(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\System"));
    }

    [TestMethod]
    public async Task MultiRegistryExecutor_ExternalChangeAfterApply_BlocksRestore()
    {
        using var fixture = new TempRecoveryFixture();
        var tree = new InMemoryMultiRegistryTree();
        var audit = new MockAuditLogger();
        var spec = WinUtilCatalog.FindByActionId("winutil.updates.security")!;

        var executor = MultiRegistryExecutor.Create(spec, tree, fixture.Root, "test-machine:test-user", audit, () => true, () => true, () => { });
        Assert.AreEqual(OperationOutcome.Succeeded, (await executor.ExecuteAsync(restore: false)).Outcome);

        // Simulate external modification after apply
        tree.WriteValue(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate", "DeferFeatureUpdatesPeriodInDays",
            new(RegistryValueKind.DWord, Number: 180));

        var restore = await executor.ExecuteAsync(restore: true);
        Assert.AreEqual(OperationOutcome.RecoveryRequired, restore.Outcome);
        Assert.AreEqual(180L, tree.ReadValue(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate", "DeferFeatureUpdatesPeriodInDays")?.Number);
    }

    [TestMethod]
    public async Task MultiRegistryExecutor_UnelevatedOrUnsupported_RejectsBeforeWrite()
    {
        using var fixture = new TempRecoveryFixture();
        var tree = new InMemoryMultiRegistryTree();
        var audit = new MockAuditLogger();
        var spec = WinUtilCatalog.FindByActionId("winutil.consumer-features")!;

        var unelevated = MultiRegistryExecutor.Create(spec, tree, fixture.Root, "test-machine:test-user", audit, () => true, () => false, () => { });
        Assert.AreEqual(OperationOutcome.Rejected, (await unelevated.ExecuteAsync(false)).Outcome);
        Assert.AreEqual(0, tree.Writes);

        var unsupported = MultiRegistryExecutor.Create(spec, tree, fixture.Root, "test-machine:test-user", audit, () => false, () => true, () => { });
        Assert.AreEqual(OperationOutcome.Rejected, (await unsupported.ExecuteAsync(false)).Outcome);
        Assert.AreEqual(0, tree.Writes);
    }

    [TestMethod]
    public void LegacyPanelService_ExposesAll14AllowlistedPanelsAndRejectsUnknownIds()
    {
        Assert.AreEqual(14, LegacyPanelService.Panels.Count);
        Assert.AreEqual(14, LegacyPanelService.Panels.Select(p => p.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.IsNotNull(LegacyPanelService.Find("control"));
        Assert.IsNotNull(LegacyPanelService.Find("ncpa"));
        Assert.IsNotNull(LegacyPanelService.Find("rstrui"));

        var (launched, message) = LegacyPanelService.Launch("cmd.exe /c whoami");
        Assert.IsFalse(launched);
        StringAssert.Contains(message, "Unknown legacy Windows panel");
    }

    [TestMethod]
    public void EnvironmentReportService_BuildsAndExportsValidOfflineJson()
    {
        TweakRegistry.Initialize();
        var audit = new MockAuditLogger();
        audit.LogAction("winutil.consumer-features", RiskTier.Safe, "Test entry", "Original", "Applied");
        var report = EnvironmentReportService.BuildReport(
            TweakRegistry.RegisteredTweaks,
            new Core.Recovery.RecoveryInspection([], null),
            audit,
            () => true);

        Assert.AreEqual(1, report.SchemaVersion);
        Assert.AreEqual(TweakRegistry.RegisteredTweaks.Count, report.RegisteredTweakCount);
        Assert.AreEqual(1 + CoreRegistryCatalog.AllSpecs.Count + WinUtilCatalog.AllSpecs.Count, report.MigratedRecoverableTweakCount);
        Assert.AreEqual(report.MigratedRecoverableTweakCount, report.Tweaks.Length);
        Assert.AreEqual(1, report.RecentAuditLogs.Length);

        string tempFile = Path.Combine(Path.GetTempPath(), $"zi_env_report_{Guid.NewGuid():N}.json");
        try
        {
            EnvironmentReportService.ExportToFile(tempFile, report);
            Assert.IsTrue(File.Exists(tempFile));
            var parsed = JsonSerializer.Deserialize<EnvironmentReportDocument>(File.ReadAllText(tempFile));
            Assert.IsNotNull(parsed);
            Assert.AreEqual(report.MigratedRecoverableTweakCount, parsed.MigratedRecoverableTweakCount);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [TestMethod]
    public void WinUtilAppCatalog_LoadsAll239AppsAcross10Categories()
    {
        Assert.AreEqual(239, WinUtilAppCatalog.AllApps.Count);
        Assert.AreEqual(11, WinUtilAppCatalog.Categories.Count); // "All" + 10 WinUtil categories
        Assert.AreEqual(10, WinUtilAppCatalog.AllApps.Select(a => a.Category).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.IsTrue(WinUtilAppCatalog.AllApps.Any(a => a.IsFoss), "Expected FOSS-tagged packages in WinUtil catalog.");

        foreach (var app in WinUtilAppCatalog.AllApps)
        {
            Assert.IsFalse(string.IsNullOrWhiteSpace(app.Name), $"Catalog entry {app.Key} missing name.");
            Assert.IsFalse(string.IsNullOrWhiteSpace(app.Category), $"Catalog entry {app.Key} missing category.");
            Assert.IsTrue(!string.IsNullOrWhiteSpace(app.WingetId) || !string.IsNullOrWhiteSpace(app.ChocoId),
                $"Catalog entry {app.Key} has neither WinGet nor Chocolatey ID.");
        }
    }

    [TestMethod]
    public void InstallerService_ValidatesPackageIdsAndBuildsSafeArguments()
    {
        Assert.IsTrue(InstallerService.IsValidPackageId("Microsoft.VisualStudioCode"));
        Assert.IsTrue(InstallerService.IsValidPackageId("7zip.7zip"));
        Assert.IsFalse(InstallerService.IsValidPackageId(""));
        Assert.IsFalse(InstallerService.IsValidPackageId("app && calc.exe"));
        Assert.IsFalse(InstallerService.IsValidPackageId("app; rm -rf /"));

        var wingetInstall = InstallerService.BuildInstallArgs(PackageManagerBackend.Winget, "Git.Git");
        CollectionAssert.Contains(wingetInstall, "Git.Git");
        CollectionAssert.Contains(wingetInstall, "--silent");

        var chocoUninstall = InstallerService.BuildUninstallArgs(PackageManagerBackend.Chocolatey, "git");
        CollectionAssert.AreEqual(new[] { "uninstall", "git", "-y" }, chocoUninstall);

        Assert.ThrowsException<ArgumentException>(() => InstallerService.BuildInstallArgs(PackageManagerBackend.Winget, "bad id; whoami"));
    }

    [TestMethod]
    public void WinUtilUiSurfaces_RenderAllTweaksPanelsPackagesNetworkAndThemeSwitchCleanly()
    {
        WpfTestRunner.Run(() =>
        {
            TweakRegistry.Initialize();
            var tokens = new System.Windows.ResourceDictionary { Source = new Uri("pack://application:,,,/ZeroInertia;component/Theme/Tokens.xaml", UriKind.Absolute) };
            var icons = new System.Windows.ResourceDictionary { Source = new Uri("pack://application:,,,/ZeroInertia;component/Theme/Icons.xaml", UriKind.Absolute) };
            var typography = new System.Windows.ResourceDictionary { Source = new Uri("pack://application:,,,/ZeroInertia;component/Theme/Typography.xaml", UriKind.Absolute) };
            var highContrast = new System.Windows.ResourceDictionary { Source = new Uri("pack://application:,,,/ZeroInertia;component/Theme/HighContrast.xaml", UriKind.Absolute) };

                var host = new System.Windows.Controls.ContentControl();
                host.Resources.MergedDictionaries.Add(tokens);
                host.Resources.MergedDictionaries.Add(icons);
                host.Resources.MergedDictionaries.Add(typography);

                var debloater = new SystemOptimizer.Views.DebloaterView();
                host.Content = debloater;
                debloater.SyncButtonStates();
                var essentialPanel = (System.Windows.Controls.StackPanel)debloater.FindName("SectionWinUtilEssential");
                var prefPanel = (System.Windows.Controls.StackPanel)debloater.FindName("SectionWinUtilPreferences");
                var advPanel = (System.Windows.Controls.StackPanel)debloater.FindName("SectionWinUtilAdvanced");
                Assert.AreEqual(8, essentialPanel.Children.Count, "Expected header + 7 WinUtil Essential cards.");
                Assert.AreEqual(25, prefPanel.Children.Count, "Expected header + 24 WinUtil Preference cards.");
                Assert.AreEqual(11, advPanel.Children.Count, "Expected header + 10 WinUtil Advanced cards.");

                var settings = new SystemOptimizer.Views.SettingsView();
                host.Content = settings;
                settings.SyncSettingsState();
                var panelsWrap = (System.Windows.Controls.WrapPanel)settings.FindName("LegacyPanelsWrap");
                Assert.AreEqual(14, panelsWrap.Children.Count, "Expected all 14 Legacy Windows Panels in SettingsView.");
                Assert.IsTrue(((System.Windows.Controls.Button)settings.FindName("UpdatesSecurityBtn")).IsEnabled);
                Assert.IsTrue(((System.Windows.Controls.Button)settings.FindName("UpdatesDisableBtn")).IsEnabled);
                Assert.IsTrue(((System.Windows.Controls.Button)settings.FindName("UpdatesDefaultBtn")).IsEnabled);
                Assert.IsTrue(((System.Windows.Controls.Button)settings.FindName("ExportEnvReportBtn")).IsEnabled);

                var packages = new SystemOptimizer.Views.PackageManagerView();
                host.Content = packages;
                var appList = (System.Windows.Controls.ItemsControl)packages.FindName("AppList");
                var chipsPanel = (System.Windows.Controls.WrapPanel)packages.FindName("CategoryChipsPanel");
                Assert.AreEqual(239, appList.Items.Count, "Expected all 239 WinUtil apps in PackageManagerView.");
                Assert.AreEqual(11, chipsPanel.Children.Count, "Expected All + 10 category chips.");
                Assert.IsTrue(((System.Windows.Controls.Button)packages.FindName("InstallBtn")).IsEnabled);
                Assert.IsTrue(((System.Windows.Controls.Button)packages.FindName("UninstallBtn")).IsEnabled);
                Assert.IsTrue(((System.Windows.Controls.Button)packages.FindName("UpgradeAllBtn")).IsEnabled);
                Assert.IsTrue(((System.Windows.Controls.Button)packages.FindName("ShowInstalledBtn")).IsEnabled);

                var network = new SystemOptimizer.Views.NetworkView();
                host.Content = network;
                var dnsPanel = (System.Windows.Controls.StackPanel)network.FindName("DnsProvidersPanel");
                Assert.AreEqual(8, dnsPanel.Children.Count, "Expected all 8 WinUtil DNS providers in NetworkView.");
                Assert.IsTrue(((System.Windows.Controls.Button)network.FindName("BenchmarkBtn")).IsEnabled);
                Assert.IsTrue(((System.Windows.Controls.Button)network.FindName("FlushDnsBtn")).IsEnabled);
                Assert.IsTrue(((System.Windows.Controls.Button)network.FindName("ClearArpBtn")).IsEnabled);
                Assert.IsTrue(((System.Windows.Controls.Button)network.FindName("ResetWinsockBtn")).IsEnabled);

                // Measure/arrange all 4 updated views at minimum and desktop window sizes
                foreach (var view in new System.Windows.Controls.UserControl[] { debloater, settings, packages, network })
                {
                    host.Content = view;
                    foreach (var size in new[] { new System.Windows.Size(760, 560), new System.Windows.Size(1280, 800) })
                    {
                        view.Measure(size);
                        view.Arrange(new System.Windows.Rect(size));
                        view.UpdateLayout();
                    }
                }

                // Verify live High-Contrast theme swap updates DynamicResources in place without error
                host.Resources.MergedDictionaries.Add(highContrast);
                debloater.SyncButtonStates();
                settings.SyncSettingsState();
                packages.RefreshThemeBrushes();
                host.Resources.MergedDictionaries.Remove(highContrast);

                // Verify UI bug fixes across Dashboard, Agents, DeepPurge, CommandPalette, MiniHud, and Dialogs
                var dashboard = new SystemOptimizer.Views.DashboardView();
                host.Content = dashboard;
                var steadySnap = TelemetrySnapshot.FromSample(new(50, 8, 32, 10, 2, double.NaN), DateTimeOffset.UtcNow);
                dashboard.UpdateTelemetrySnapshot(steadySnap, [50, 50, 50], [25, 25, 25], [10, 10, 10], [2, 2, 2], 3);
                // Plotted Y-axis uses minRange=25 centered at 50 -> 37.5% to 62.5% (must match actual scale, not raw 50..50)
                Assert.AreEqual("62.5%", ((System.Windows.Controls.TextBlock)dashboard.FindName("GraphMaxLabel")).Text);
                Assert.AreEqual("37.5%", ((System.Windows.Controls.TextBlock)dashboard.FindName("GraphMinLabel")).Text);

                var agents = new SystemOptimizer.Views.AgentControlView();
                host.Content = agents;
                Assert.AreEqual("Stopped", ((System.Windows.Controls.TextBlock)agents.FindName("AgentFsaStatus")).Text);
                Assert.IsFalse(((SystemOptimizer.Components.ToggleSwitch)agents.FindName("FsaToggle")).IsChecked);
                agents.RefreshThemeBrushes();

                var deepPurge = new SystemOptimizer.Views.DeepPurgeView();
                host.Content = deepPurge;
                Assert.IsNotNull(deepPurge.FindName("EmptyAppsCard"));

                var palette = new SystemOptimizer.Views.CommandPaletteView();
                host.Content = palette;
                palette.FocusSearchBox();
                var cmdList = (System.Windows.Controls.ListBox)palette.FindName("CommandList");
                Assert.IsTrue(cmdList.Items.Count >= 14 + 44 * 2, "CommandPalette should expose all migrated tweaks and 14 Legacy Windows Panels.");
                Assert.IsNotNull(palette.FindName("EmptyCommandsCard"));

                var hud = new SystemOptimizer.Views.MiniHudWindow();
                hud.Resources.MergedDictionaries.Add(tokens);
                hud.Resources.MergedDictionaries.Add(typography);
                hud.UpdateSnapshot(steadySnap, [double.NaN, 40, 60], [double.NaN, 20, 30], 3);
                Assert.AreEqual("50", ((System.Windows.Controls.TextBlock)hud.FindName("SimpleCpuVal")).Text);
                Assert.AreEqual("50", ((System.Windows.Controls.TextBlock)hud.FindName("CplxCpuUtilVal")).Text);
                Assert.AreEqual("25", ((System.Windows.Controls.TextBlock)hud.FindName("CplxRamUtilVal")).Text);
                Assert.AreEqual("8.0", ((System.Windows.Controls.TextBlock)hud.FindName("SimpleRamVal")).Text);
                hud.AllowClose = true;
                hud.Close();

                var reportDlg = new SystemOptimizer.Components.ReportDialog("Test Title", "Sample details");
                reportDlg.Resources.MergedDictionaries.Add(tokens);
                reportDlg.Resources.MergedDictionaries.Add(icons);
                reportDlg.Resources.MergedDictionaries.Add(typography);
                Assert.IsTrue(((System.Windows.Controls.Button)reportDlg.FindName("CloseButton")).IsCancel, "ReportDialog Close button must support Escape key.");
                Assert.IsNotNull(reportDlg.FindName("CopyButton"));
                reportDlg.Close();
        });
    }

    [TestMethod]
    public void FrameRateTracker_ComputesSteadyFpsOnePercentLowAndIgnoresExcludedPid()
    {
        const uint selfPid = 9999;
        const uint gamePid = 4242;
        var tracker = new FrameRateTracker(excludedPid: selfPid);

        // Start at an arbitrary 100ns FileTime epoch
        long t = 133_500_000_000_000_000L;
        long frame144Ticks = 69_444L; // ~6.9444 ms (~144 FPS)
        long stutter25Ticks = 250_000L; // 25.0 ms (40 FPS stutter spike)

        // Interleave ignored selfPid presents and 100 real game frames with 2 stutters
        for (int i = 0; i < 100; i++)
        {
            tracker.RecordPresent(selfPid, t);
            tracker.RecordPresent(gamePid, t);
            t += (i == 40 || i == 80) ? stutter25Ticks : frame144Ticks;
        }

        var active = tracker.ComputeSnapshot(foregroundPid: gamePid, now100ns: t, pid => pid == gamePid ? "cs2" : $"PID {pid}");
        Assert.AreEqual(FpsMonitorState.Active, active.State);
        Assert.AreEqual(gamePid, active.ActiveProcessId);
        Assert.AreEqual("cs2", active.ActiveProcessName);
        Assert.IsTrue(active.Fps is > 130.0 and < 146.0, $"Expected ~136 FPS with 2 stutters, got {active.Fps}");
        Assert.IsTrue(active.OnePercentLowFps is > 38.0 and < 42.0, $"Expected ~40 FPS 1% low from 25ms spikes, got {active.OnePercentLowFps}");
        Assert.IsTrue(active.AvgFrametimeMs is > 6.5 and < 8.0, $"Expected ~7.3ms avg frametime, got {active.AvgFrametimeMs}");
        Assert.AreEqual(60, active.FrametimeHistoryMs.Length);

        // Focusing ZeroInertia's own PID must still fall back to the active borderless 3D game
        var borderlessFallback = tracker.ComputeSnapshot(foregroundPid: selfPid, now100ns: t, pid => pid == gamePid ? "cs2" : $"PID {pid}");
        Assert.AreEqual(FpsMonitorState.Active, borderlessFallback.State);
        Assert.AreEqual(gamePid, borderlessFallback.ActiveProcessId);

        // Advancing time > 2.5 seconds with no presents must transition cleanly to Idle
        var idle = tracker.ComputeSnapshot(foregroundPid: gamePid, now100ns: t + 25_000_000L, pid => "cs2");
        Assert.AreEqual(FpsMonitorState.Idle, idle.State);
        Assert.IsTrue(double.IsNaN(idle.Fps));
        Assert.AreEqual(0, idle.FrametimeHistoryMs.Length);
    }

    [TestMethod]
    public void OverlayStudioAndMiniHud_SupportLayoutsFpsReadoutsAndThemeSwitching()
    {
        WpfTestRunner.Run(() =>
        {
            var tokens = new System.Windows.ResourceDictionary { Source = new Uri("pack://application:,,,/ZeroInertia;component/Theme/Tokens.xaml", UriKind.Absolute) };
            var icons = new System.Windows.ResourceDictionary { Source = new Uri("pack://application:,,,/ZeroInertia;component/Theme/Icons.xaml", UriKind.Absolute) };
            var typography = new System.Windows.ResourceDictionary { Source = new Uri("pack://application:,,,/ZeroInertia;component/Theme/Typography.xaml", UriKind.Absolute) };
            var highContrast = new System.Windows.ResourceDictionary { Source = new Uri("pack://application:,,,/ZeroInertia;component/Theme/HighContrast.xaml", UriKind.Absolute) };

                var host = new System.Windows.Controls.ContentControl();
                host.Resources.MergedDictionaries.Add(tokens);
                host.Resources.MergedDictionaries.Add(icons);
                host.Resources.MergedDictionaries.Add(typography);

                var overlay = new SystemOptimizer.Views.OverlayView();
                host.Content = overlay;
                overlay.SyncOverlayState();

                // Verify remade studio controls exist and are interactive
                Assert.IsNotNull(overlay.FindName("MiniHudToggle"));
                Assert.IsNotNull(overlay.FindName("ClickThroughToggle"));
                Assert.IsNotNull(overlay.FindName("ModeSimple"));
                Assert.IsNotNull(overlay.FindName("ModeComplex"));
                Assert.IsNotNull(overlay.FindName("ModeStrip"));
                Assert.IsNotNull(overlay.FindName("BackdropGlass"));
                Assert.IsNotNull(overlay.FindName("BackdropCard"));
                Assert.IsNotNull(overlay.FindName("BackdropBorderless"));
                Assert.IsNotNull(overlay.FindName("OpacitySlider"));
                Assert.IsNotNull(overlay.FindName("ScaleSlider"));
                Assert.IsNotNull(overlay.FindName("ResetDefaultsBtn"));
                Assert.IsTrue(((System.Windows.Controls.Button)overlay.FindName("BtnExport")).IsEnabled);

                // Verify honest idle state (zero fake FPS numbers) and real active state updates
                var idleFps = new FpsSnapshot(FpsMonitorState.Idle, double.NaN, double.NaN, double.NaN, [], "Waiting for 3D game", 0, "ETW DXGI/D3D9 active");
                overlay.UpdateLiveEngineStatus(idleFps);
                Assert.AreEqual("IDLE", ((System.Windows.Controls.TextBlock)overlay.FindName("PreviewSimpleFpsVal")).Text);
                Assert.AreEqual("IDLE", ((System.Windows.Controls.TextBlock)overlay.FindName("PrevCplxFpsVal")).Text);
                Assert.AreEqual(0, ((System.Windows.Shapes.Polyline)overlay.FindName("PreviewFtPolyline")).Points.Count);

                var activeFps = new FpsSnapshot(FpsMonitorState.Active, 144.2, 118.4, 6.93, [6.8, 7.0, 6.9, 7.1, 6.9], "cs2", 4242, "ETW DXGI · cs2 (PID 4242)", "DXGI");
                var liveTel = TelemetrySnapshot.FromSample(new(28.5, 12.0, 32.0, 5.0, 1.0, 52.0), DateTimeOffset.UtcNow);
                var liveHw = new OverlayHardwareSnapshot(64.0, 98.0, 1920.0, 191.2, 7558.0, 16384.0, 4093.0, 53.4, "Test", DateTimeOffset.UtcNow);
                overlay.UpdateLiveTelemetry(liveTel);
                overlay.UpdateLiveHardware(liveHw);
                overlay.UpdateLiveEngineStatus(activeFps);
                Assert.AreEqual("144", ((System.Windows.Controls.TextBlock)overlay.FindName("PreviewSimpleFpsVal")).Text);
                Assert.AreEqual("DXGI", ((System.Windows.Controls.TextBlock)overlay.FindName("PrevCplxApiLbl")).Text);
                Assert.AreEqual("144", ((System.Windows.Controls.TextBlock)overlay.FindName("PrevCplxFpsVal")).Text);
                Assert.AreEqual("1% 118", ((System.Windows.Controls.TextBlock)overlay.FindName("PrevCplxLowVal")).Text);
                Assert.AreEqual("6.9 ms", ((System.Windows.Controls.TextBlock)overlay.FindName("PrevCplxFtVal")).Text);
                Assert.AreEqual("64", ((System.Windows.Controls.TextBlock)overlay.FindName("PrevCplxGpuTempVal")).Text);
                Assert.AreEqual("cs2", ((System.Windows.Controls.TextBlock)overlay.FindName("PreviewProcText")).Text);
                Assert.AreEqual(5, ((System.Windows.Shapes.Polyline)overlay.FindName("PreviewFtPolyline")).Points.Count);

                // Layout verification at compact & desktop sizes + High-Contrast swap
                foreach (var size in new[] { new System.Windows.Size(760, 560), new System.Windows.Size(1280, 800) })
                {
                    overlay.Measure(size);
                    overlay.Arrange(new System.Windows.Rect(size));
                    overlay.UpdateLayout();
                }
                host.Resources.MergedDictionaries.Add(highContrast);
                overlay.SyncOverlayState();
                host.Resources.MergedDictionaries.Remove(highContrast);

                // Verify remade MiniHudWindow across Simple, Complex, Strip, ring gauges, backdrop, units, FPS states, and corner snapping
                var hud = new SystemOptimizer.Views.MiniHudWindow();
                hud.Resources.MergedDictionaries.Add(tokens);
                hud.Resources.MergedDictionaries.Add(typography);

                var simpleSettings = new AppSettings
                {
                    OverlayLayoutMode = "Simple",
                    OverlayBackdropStyle = "Glass",
                    OverlayAccentPreset = "Cyan",
                    OverlayOpacity = 0.0,
                    OverlayScale = 1.2,
                    OverlayShowRingGauges = true,
                    OverlayClickThrough = false
                };
                hud.ApplySettings(simpleSettings);
                Assert.AreEqual(System.Windows.Visibility.Visible, ((System.Windows.Controls.StackPanel)hud.FindName("SimplePanel")).Visibility);
                Assert.AreEqual(System.Windows.Visibility.Collapsed, ((System.Windows.Controls.StackPanel)hud.FindName("ComplexPanel")).Visibility);
                Assert.AreEqual(System.Windows.Visibility.Collapsed, ((System.Windows.Controls.StackPanel)hud.FindName("StripPanel")).Visibility);
                Assert.IsNull(hud.FindName("LockBadgeText"));
                Assert.AreEqual(System.Windows.Visibility.Visible, ((System.Windows.Controls.Button)hud.FindName("HudCloseBtn")).Visibility);
                Assert.AreEqual(System.Windows.Visibility.Visible, ((SystemOptimizer.Components.MiniRingGauge)hud.FindName("SimpleGpuRing")).Visibility);

                var complexSettings = new AppSettings
                {
                    OverlayLayoutMode = "Complex",
                    OverlayBackdropStyle = "Borderless",
                    OverlayOpacity = 0.0,
                    OverlayUseFahrenheit = true,
                    OverlayUseMegabytes = true,
                    OverlayShowPower = false,
                    OverlayShowClocks = true,
                    OverlayClickThrough = true
                };
                hud.ApplySettings(complexSettings);
                hud.UpdateSnapshot(liveTel, [28.5], [37.5], 1);
                hud.UpdateHardwareSnapshot(liveHw);
                Assert.AreEqual(System.Windows.Visibility.Collapsed, ((System.Windows.Controls.StackPanel)hud.FindName("SimplePanel")).Visibility);
                Assert.AreEqual(System.Windows.Visibility.Visible, ((System.Windows.Controls.StackPanel)hud.FindName("ComplexPanel")).Visibility);
                Assert.AreEqual(System.Windows.Visibility.Collapsed, ((System.Windows.Controls.Button)hud.FindName("HudCloseBtn")).Visibility);
                Assert.AreEqual(System.Windows.Visibility.Collapsed, ((System.Windows.Controls.StackPanel)hud.FindName("CplxGpuPowerCell")).Visibility);
                Assert.AreEqual("°F", ((System.Windows.Controls.TextBlock)hud.FindName("CplxGpuTempUnit")).Text);
                Assert.AreEqual("MB", ((System.Windows.Controls.TextBlock)hud.FindName("CplxRamUnit")).Text);

                var stripSettings = new AppSettings { OverlayLayoutMode = "Strip", OverlayBackdropStyle = "Card", OverlayClickThrough = false };
                hud.ApplySettings(stripSettings);
                Assert.AreEqual(System.Windows.Visibility.Visible, ((System.Windows.Controls.StackPanel)hud.FindName("StripPanel")).Visibility);
                Assert.AreEqual(System.Windows.Visibility.Collapsed, ((System.Windows.Controls.Grid)hud.FindName("EditHeaderBar")).Visibility);

                // Verify Active, Idle, and Unavailable FPS snapshots on MiniHudWindow
                hud.ApplySettings(new AppSettings { OverlayLayoutMode = "Complex", OverlayShowFrametimeGraph = true });
                hud.UpdateFpsSnapshot(activeFps);
                Assert.AreEqual("DXGI", ((System.Windows.Controls.TextBlock)hud.FindName("CplxApiLabel")).Text);
                Assert.AreEqual("144", ((System.Windows.Controls.TextBlock)hud.FindName("CplxFpsVal")).Text);
                Assert.AreEqual("118", ((System.Windows.Controls.TextBlock)hud.FindName("CplxLowVal")).Text);
                Assert.AreEqual("6.9", ((System.Windows.Controls.TextBlock)hud.FindName("CplxFtVal")).Text);
                Assert.AreEqual(5, ((System.Windows.Shapes.Polyline)hud.FindName("FrametimeGraph")).Points.Count);

                hud.UpdateFpsSnapshot(idleFps);
                Assert.AreEqual("IDLE", ((System.Windows.Controls.TextBlock)hud.FindName("SimpleFpsVal")).Text);
                Assert.AreEqual("IDLE", ((System.Windows.Controls.TextBlock)hud.FindName("CplxFpsVal")).Text);
                Assert.AreEqual(0, ((System.Windows.Shapes.Polyline)hud.FindName("FrametimeGraph")).Points.Count);

                var unavailFps = new FpsSnapshot(FpsMonitorState.Unavailable, double.NaN, double.NaN, double.NaN, [], "Unavailable", 0, "Admin required");
                hud.UpdateFpsSnapshot(unavailFps);
                Assert.AreEqual("N/A", ((System.Windows.Controls.TextBlock)hud.FindName("SimpleFpsVal")).Text);
                Assert.AreEqual("N/A", ((System.Windows.Controls.TextBlock)hud.FindName("CplxFpsVal")).Text);

                foreach (string corner in new[] { "TopLeft", "TopRight", "BottomLeft", "BottomRight" })
                {
                    hud.ApplyCornerPosition(corner);
                    Assert.IsTrue(hud.Left >= System.Windows.SystemParameters.WorkArea.Left);
                    Assert.IsTrue(hud.Top >= System.Windows.SystemParameters.WorkArea.Top);
                }

                hud.Resources.MergedDictionaries.Add(highContrast);
                hud.UpdateFpsSnapshot(activeFps);
                hud.AllowClose = true;
                hud.Close();
        });
    }
}
