using System;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SystemOptimizer.Components;
using SystemOptimizer.Core;
using SystemOptimizer.Core.Recovery;
using SystemOptimizer.Core.RegistryOperations;
using SystemOptimizer.Core.Tweaks;
using SystemOptimizer.Services;
using SystemOptimizer.Services.Interfaces;
using SystemOptimizer.ViewModels;
using SystemOptimizer.Views;

namespace SystemOptimizer.Tests;

[TestClass]
public class AuditRegressionTests
{
    private sealed class CapturingAuditLogger : IAuditLogger
    {
        public void LogAction(string tweakName, RiskTier risk, string description, string previousState, string newState) { }
        public System.Collections.Generic.IEnumerable<AuditLogEntry> GetLogs() => [];
    }

    [TestMethod]
    public void WinUtilAppCatalog_AllEntriesHaveValidPackageIds_AndStoreFormatSupported()
    {
        var apps = WinUtilAppCatalog.AllApps;
        Assert.IsTrue(apps.Count >= 200, $"Expected full WinUtil catalog, found {apps.Count}.");

        foreach (var app in apps)
        {
            if (!string.IsNullOrWhiteSpace(app.WingetId))
            {
                Assert.IsTrue(InstallerService.IsValidPackageId(app.WingetId),
                    $"Catalog app '{app.Name}' has invalid WingetId '{app.WingetId}'.");
            }
            if (!string.IsNullOrWhiteSpace(app.ChocoId))
            {
                Assert.IsFalse(app.ChocoId.Contains(';'),
                    $"Catalog app '{app.Name}' ChocoId '{app.ChocoId}' must not contain semicolons.");
                Assert.IsTrue(InstallerService.IsValidPackageId(app.ChocoId),
                    $"Catalog app '{app.Name}' has invalid ChocoId '{app.ChocoId}'.");
            }
        }

        Assert.IsFalse(InstallerService.IsValidPackageId("--help"), "Leading '-' must be rejected to block CLI flag injection.");
        Assert.ThrowsException<ArgumentException>(() => InstallerService.BuildInstallArgs(PackageManagerBackend.Winget, "-evil"));

        var storeArgs = InstallerService.BuildInstallArgs(PackageManagerBackend.Winget, "msstore:9WZDNCRFJ3TJ");
        CollectionAssert.Contains(storeArgs, "--source");
        CollectionAssert.Contains(storeArgs, "msstore");
        CollectionAssert.Contains(storeArgs, "9WZDNCRFJ3TJ");
    }

    [TestMethod]
    public void InstallerService_MatchInstalledWingetIds_AvoidsSubstringCollisions()
    {
        const string wingetListOutput = """
            Name                 Id                  Version
            -------------------------------------------------
            Mozilla Firefox ESR  Mozilla.Firefox.ESR 128.4.0
            Git                  Git.Git             2.47.0
            """;

        var matched = InstallerService.MatchInstalledWingetIds(
            wingetListOutput,
            new[] { "Mozilla.Firefox", "Mozilla.Firefox.ESR", "Git.Git", "Git" });

        CollectionAssert.Contains(matched.ToList(), "Mozilla.Firefox.ESR");
        CollectionAssert.Contains(matched.ToList(), "Git.Git");
        CollectionAssert.DoesNotContain(matched.ToList(), "Mozilla.Firefox");
        CollectionAssert.DoesNotContain(matched.ToList(), "Git");
    }

    [TestMethod]
    public void FrameRateTracker_HandlesOutOfOrderHighFpsAndSlidingWindowPruning()
    {
        var tracker = new FrameRateTracker(excludedPid: 999);
        long t0 = 10_000_000_000L; // 1000s in 100ns ticks

        // ~125 FPS frames (8ms = 80,000 ticks) plus an out-of-order stale timestamp
        tracker.RecordPresent(42, t0);
        tracker.RecordPresent(42, t0 + 80_000);
        tracker.RecordPresent(42, t0 + 40_000); // Out-of-order earlier than LastTimestamp; must be ignored
        tracker.RecordPresent(42, t0 + 160_000);
        tracker.RecordPresent(42, t0 + 240_000);

        var active = tracker.ComputeSnapshot(42, t0 + 250_000, pid => $"Game({pid})");
        Assert.AreEqual(FpsMonitorState.Active, active.State);
        Assert.IsTrue(active.Fps > 100.0 && active.Fps < 140.0, $"Expected ~125 FPS without 64 FPS cap, got {active.Fps}.");
        Assert.AreEqual("Game(42)", active.ActiveProcessName);

        // Advance past the 1.5s sliding window + 2.0s active cutoff -> stale frames pruned to Idle
        var expired = tracker.ComputeSnapshot(42, t0 + 25_000_000, pid => $"Game({pid})");
        Assert.AreEqual(FpsMonitorState.Idle, expired.State);
    }

    [TestMethod]
    public void DeepPurgeService_TryParseUninstallCommand_ParsesQuotedUnquotedAndInvalid()
    {
        Assert.IsTrue(DeepPurgeService.TryParseUninstallCommand(
            "\"C:\\Program Files\\Vendor\\App\\uninstall.exe\" /S /norestart",
            out var qExe, out var qArgs));
        Assert.AreEqual("C:\\Program Files\\Vendor\\App\\uninstall.exe", qExe);
        Assert.AreEqual("/S /norestart", qArgs);

        Assert.IsTrue(DeepPurgeService.TryParseUninstallCommand(
            "C:\\Program Files\\Vendor App\\unins000.exe /VERYSILENT",
            out var uExe, out var uArgs));
        Assert.AreEqual("C:\\Program Files\\Vendor App\\unins000.exe", uExe);
        Assert.AreEqual("/VERYSILENT", uArgs);

        Assert.IsFalse(DeepPurgeService.TryParseUninstallCommand("", out _, out _));
        Assert.IsFalse(DeepPurgeService.TryParseUninstallCommand("\"C:\\unclosed.exe /S", out _, out _));
    }

    [TestMethod]
    public void GroupedRecovery_PreservesRequestedActionId_AndFileRecoveryRestoresReadOnlyFiles()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "ZeroInertia-recovery-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            LocalStorage.EnsurePrivateDirectory(tempRoot);
            string storeRoot = Path.Combine(tempRoot, "store");
            var store = new RecoveryStore(storeRoot, Environment.MachineName + ":test-user");
            var coordinator = new GroupedRecoveryCoordinator(store, new CapturingAuditLogger());

            var missing = coordinator.RestoreLatest("WinUtil.Edge");
            Assert.AreEqual(OperationOutcome.NoChange, missing.Outcome);
            Assert.AreEqual("WinUtil.Edge", missing.ActionId, "Missing restore must retain the requested ActionId rather than falling back to Classic Context Menu.");

            // Verify FileRecoveryResource restores a ReadOnly file cleanly
            string targetFile = Path.Combine(tempRoot, "sample.cfg");
            File.WriteAllText(targetFile, "original-content");
            // Windows gives files made by an elevated process to the Administrators group; recovery accepts only the user's own files.
            using (var user = System.Security.Principal.WindowsIdentity.GetCurrent())
            {
                var info = new FileInfo(targetFile);
                var security = info.GetAccessControl();
                security.SetOwner(user.User!);
                info.SetAccessControl(security);
            }
            File.SetAttributes(targetFile, FileAttributes.ReadOnly);

            var resource = new FileRecoveryResource("cfg", targetFile);
            using (store.AcquireLease())
            {
                var original = resource.Capture(store);
                File.SetAttributes(targetFile, FileAttributes.Normal);
                File.WriteAllText(targetFile, "modified-content");
                File.SetAttributes(targetFile, FileAttributes.ReadOnly);

                resource.Restore(original, store);
            }

            Assert.AreEqual("original-content", File.ReadAllText(targetFile));
            Assert.IsTrue(File.GetAttributes(targetFile).HasFlag(FileAttributes.ReadOnly),
                "Original ReadOnly attribute should be re-applied after restoration.");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                foreach (var file in Directory.EnumerateFiles(tempRoot, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [TestMethod]
    public void MiniHudWindow_PreservesDraggedPosition()
    {
        WpfTestRunner.Run(() =>
        {
            var hud = new MiniHudWindow();
            try
            {
                hud.Show();
                hud.Left = 321;
                hud.Top = 222;

                // Re-applying settings while already visible must preserve custom dragged coordinates
                hud.ApplySettings(UserSettings.Current);
                Assert.AreEqual(321, hud.Left, 0.5);
                Assert.AreEqual(222, hud.Top, 0.5);

                // Non-explicit close must hide (cancel close) and invoke HudClosedByUser
                bool closedEventFired = false;
                hud.HudClosedByUser += () => closedEventFired = true;
                hud.AllowClose = false;
                hud.Close();
                Assert.IsTrue(closedEventFired);
                Assert.IsFalse(hud.IsVisible);
            }
            finally
            {
                hud.AllowClose = true;
                hud.Close();
            }
        });
    }

    [TestMethod]
    public void OverlayHardwareSensorService_ParsesNvidiaSmiCsvAndMissingFields()
    {
        var valid = OverlayHardwareSensorService.ParseNvidiaSmiCsv(
            "64, 98, 1920, 191.2, 7558, 16384",
            4093.0,
            DateTimeOffset.UtcNow);
        Assert.IsNotNull(valid);
        Assert.AreEqual(64.0, valid.GpuTempC);
        Assert.AreEqual(98.0, valid.GpuLoadPct);
        Assert.AreEqual(1920.0, valid.GpuClockMhz);
        Assert.AreEqual(191.2, valid.GpuPowerW);
        Assert.AreEqual(7558.0, valid.VramUsedMb);
        Assert.AreEqual(16384.0, valid.VramTotalMb);
        Assert.AreEqual(4093.0, valid.CpuClockMhz);

        var partialNa = OverlayHardwareSensorService.ParseNvidiaSmiCsv(
            "52, 41, 1500, [N/A], 3200, 8192",
            null,
            DateTimeOffset.UtcNow);
        Assert.IsNotNull(partialNa);
        Assert.AreEqual(52.0, partialNa.GpuTempC);
        Assert.IsNull(partialNa.GpuPowerW);

        Assert.IsNull(OverlayHardwareSensorService.ParseNvidiaSmiCsv("", null, DateTimeOffset.UtcNow));
        Assert.IsNull(OverlayHardwareSensorService.ParseNvidiaSmiCsv("not,valid,row", null, DateTimeOffset.UtcNow));
    }

    [TestMethod]
    public void UserSettings_NormalizesLegacyOverlayModesAndClampsScaleOpacity()
    {
        var legacyCard = new AppSettings { OverlayLayoutMode = "TelemetryCard", OverlayOpacity = 0.0, OverlayScale = 2.5 };
        UserSettings.NormalizeOverlaySettings(legacyCard);
        Assert.AreEqual("Complex", legacyCard.OverlayLayoutMode);
        Assert.AreEqual(0.0, legacyCard.OverlayOpacity);
        Assert.AreEqual(1.4, legacyCard.OverlayScale);

        var legacyBar = new AppSettings { OverlayLayoutMode = "CompactBar", OverlayOpacity = -1.0, OverlayScale = 0.3 };
        UserSettings.NormalizeOverlaySettings(legacyBar);
        Assert.AreEqual("Strip", legacyBar.OverlayLayoutMode);
        Assert.AreEqual(0.0, legacyBar.OverlayOpacity);
        Assert.AreEqual(0.8, legacyBar.OverlayScale);

        var legacyMin = new AppSettings { OverlayLayoutMode = "EsportsMinimal", OverlayBackdropStyle = "Invalid", OverlayAccentPreset = "Unknown" };
        UserSettings.NormalizeOverlaySettings(legacyMin);
        Assert.AreEqual("Simple", legacyMin.OverlayLayoutMode);
        Assert.AreEqual("Glass", legacyMin.OverlayBackdropStyle);
        Assert.AreEqual("Emerald", legacyMin.OverlayAccentPreset);
    }

    [TestMethod]
    public void MiniRingGauge_And_FrameRateTrackerApiTag_RenderCleanly()
    {
        var tracker = new FrameRateTracker(excludedPid: 999);
        long t0 = 10_000_000_000L;
        tracker.RecordPresent(77, t0, "D3D9");
        tracker.RecordPresent(77, t0 + 100_000, "D3D9");
        tracker.RecordPresent(77, t0 + 200_000, "D3D9");
        var snap = tracker.ComputeSnapshot(77, t0 + 210_000, _ => "hl2");
        Assert.AreEqual(FpsMonitorState.Active, snap.State);
        Assert.AreEqual("D3D9", snap.GraphicsApi);

        WpfTestRunner.Run(() =>
        {
            var ring = new MiniRingGauge { RingSize = 24, StrokeThickness = 3 };
            foreach (double pct in new[] { double.NaN, 0.0, 50.0, 100.0 })
            {
                ring.Percentage = pct;
                ring.Measure(new System.Windows.Size(30, 30));
                ring.Arrange(new System.Windows.Rect(0, 0, 30, 30));
            }
            Assert.IsNotNull(((System.Windows.Shapes.Path)ring.FindName("ValueArcPath")).Data);
        });
    }

    [TestMethod]
    public void ReleaseV1_UnlockedFeaturesAndReleaseBranding_AreActive()
    {
        Assert.IsTrue(MutationAvailability.IsUnlocked);
        var report = EnvironmentReportService.BuildReport();
        Assert.AreEqual(AppVersion.Display, report.ApplicationVersion);
        Assert.AreEqual("1.0.0", report.ApplicationVersion);
        Assert.IsFalse(report.ApplicationVersion.Contains("beta", StringComparison.OrdinalIgnoreCase),
            "v1.0.0 release version must not contain pre-release 'beta' suffix.");

        WpfTestRunner.Run(() =>
        {
            var dashboard = new DashboardView();
            var agents = new AgentControlView();
            var debloater = new DebloaterView();
            var deepPurge = new DeepPurgeView();
            var settings = new SettingsView();

            Assert.IsTrue(((System.Windows.Controls.Button)dashboard.FindName("BoostBtn")).IsEnabled);
            Assert.IsTrue(((System.Windows.Controls.Primitives.ToggleButton)dashboard.FindName("GameModeToggle")).IsEnabled);
            Assert.IsTrue(((ToggleSwitch)agents.FindName("FsaToggle")).IsEnabled);
            Assert.IsTrue(((ToggleSwitch)agents.FindName("GameToggle")).IsEnabled);
            Assert.IsTrue(((ToggleSwitch)agents.FindName("NetToggle")).IsEnabled);
            Assert.IsTrue(((System.Windows.Controls.Button)debloater.FindName("BatchUninstallBtn")).IsEnabled);
            Assert.IsNotNull(deepPurge.FindName("EmptyAppsCard"));
            Assert.IsNotNull(settings.FindName("ExportEnvReportBtn"));
        });
    }

    [TestMethod]
    public void SettingsView_CategoryFiltering_FiltersSectionsAndPreservesTwoColumnGridInvariant()
    {
        WpfTestRunner.Run(() =>
        {
            var settings = new SettingsView();
            var scroll = (System.Windows.Controls.ScrollViewer)settings.Content;
            var rootStack = (System.Windows.Controls.StackPanel)scroll.Content;

            var twoColGrids = rootStack.Children.OfType<System.Windows.Controls.Grid>()
                .Where(g => g.ColumnDefinitions.Count == 3 && g.ColumnDefinitions[1].Width.Value == 12)
                .ToList();
            Assert.AreEqual(2, twoColGrids.Count, "Direct-child 2-column grid invariant must hold.");

            settings.SelectCategory("Hardware");
            Assert.AreEqual(System.Windows.Visibility.Visible, twoColGrids[0].Visibility);
            Assert.AreEqual(System.Windows.Visibility.Collapsed, twoColGrids[1].Visibility);

            settings.SelectCategory("Updates");
            Assert.AreEqual(System.Windows.Visibility.Collapsed, twoColGrids[0].Visibility);
            Assert.AreEqual(System.Windows.Visibility.Visible, twoColGrids[1].Visibility);

            settings.SelectCategory("All");
            Assert.AreEqual(System.Windows.Visibility.Visible, twoColGrids[0].Visibility);
            Assert.AreEqual(System.Windows.Visibility.Visible, twoColGrids[1].Visibility);
        });
    }

    [TestMethod]
    public void NetworkView_AdapterSelection_PrefersDefaultGatewayAdapter()
    {
        var adapters = new[]
        {
            new NetworkView.AdapterEntry("vEthernet (WSL)", "Hyper-V Virtual Ethernet", "172.24.0.1", "", 10000, "Automatic", HasGateway: false),
            new NetworkView.AdapterEntry("Ethernet", "Intel Gigabit Network", "192.168.1.42", "192.168.1.1", 1000, "1.1.1.1", HasGateway: true),
            new NetworkView.AdapterEntry("Wi-Fi", "Intel Wi-Fi 6E", "192.168.1.43", "192.168.1.1", 866, "Automatic", HasGateway: true)
        };

        int selected = NetworkView.SelectPreferredAdapterIndex(adapters);
        Assert.AreEqual(1, selected, "Default-route Ethernet adapter should be preferred over virtual adapters lacking a gateway.");
        Assert.AreEqual(-1, NetworkView.SelectPreferredAdapterIndex([]));
        Assert.AreEqual(0, NetworkView.SelectPreferredAdapterIndex([adapters[0]]));

        WpfTestRunner.Run(() =>
        {
            var view = new NetworkView();
            Assert.IsNotNull(view.FindName("AdapterComboBox"));
            var applyFastest = (System.Windows.Controls.Button)view.FindName("ApplyFastestDnsBtn");
            Assert.IsNotNull(applyFastest);
            Assert.IsFalse(applyFastest.IsEnabled, "Apply Fastest DNS must stay disabled until benchmark finishes.");
        });
    }

    [TestMethod]
    public void PackageManagerView_QuickFilters_FilterFossAndSelectedAndPreserveElevenCategoryChips()
    {
        WpfTestRunner.Run(() =>
        {
            var packages = new PackageManagerView();
            var chipsPanel = (System.Windows.Controls.WrapPanel)packages.FindName("CategoryChipsPanel");
            Assert.AreEqual(11, chipsPanel.Children.Count, "Expected All + 10 category chips.");

            var appList = (System.Windows.Controls.ItemsControl)packages.FindName("AppList");
            int totalCount = appList.Items.Count;
            Assert.IsTrue(totalCount >= 200);

            var fossToggle = (System.Windows.Controls.Primitives.ToggleButton)packages.FindName("FilterFossToggle");
            var selectedToggle = (System.Windows.Controls.Primitives.ToggleButton)packages.FindName("FilterSelectedToggle");
            var cancelBtn = (System.Windows.Controls.Button)packages.FindName("CancelBatchBtn");
            Assert.IsNotNull(cancelBtn);
            Assert.AreEqual(System.Windows.Visibility.Collapsed, cancelBtn.Visibility);

            fossToggle.IsChecked = true;
            fossToggle.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            int fossCount = appList.Items.Count;
            Assert.IsTrue(fossCount > 0 && fossCount < totalCount, "FOSS filter should narrow to only FOSS entries.");

            fossToggle.IsChecked = false;
            selectedToggle.IsChecked = true;
            selectedToggle.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Assert.AreEqual(0, appList.Items.Count, "Selected Only filter with 0 selected apps should show 0 items.");
        });
    }

    [TestMethod]
    [DataRow(892, 656, 350, DisplayName = "Package list keeps its height in the default window")]
    [DataRow(692, 496, 170, DisplayName = "Package list keeps its height in the smallest window")]
    public void PackageManagerView_ListKeepsRoom_AndFilteringReturnsToTop(double width, double height, double minimumList)
    {
        WpfTestRunner.Run(() =>
        {
            var packages = new PackageManagerView();
            void Layout()
            {
                packages.Measure(new System.Windows.Size(width, height));
                packages.Arrange(new System.Windows.Rect(0, 0, width, height));
                packages.UpdateLayout();
            }
            Layout();

            var scroll = (System.Windows.Controls.ScrollViewer)packages.FindName("PackageScroll");
            var install = (System.Windows.Controls.Button)packages.FindName("InstallBtn");
            Assert.IsTrue(scroll.ActualHeight >= minimumList, $"The app list only has {scroll.ActualHeight:0} px.");
            Assert.IsFalse(scroll.IsAncestorOf(install), "Install must stay visible while the list scrolls.");

            scroll.ScrollToVerticalOffset(500);
            Layout();
            Assert.AreEqual(500, scroll.VerticalOffset);
            var foss = (System.Windows.Controls.Primitives.ToggleButton)packages.FindName("FilterFossToggle");
            foss.IsChecked = true;
            foss.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Layout();
            Assert.AreEqual(0, scroll.VerticalOffset);
        });
    }

    [TestMethod]
    public void DeepPurgeView_SortApps_OrdersByNamePublisherAndVersion()
    {
        var apps = new[]
        {
            new Models.InstalledAppInfo { DisplayName = "Zebra", Publisher = "Beta Corp", DisplayVersion = "2.0", UninstallString = "unins000.exe", QuietUninstallString = "", InstallLocation = "" },
            new Models.InstalledAppInfo { DisplayName = "Alpha", Publisher = "Gamma Inc", DisplayVersion = "1.0", UninstallString = "unins000.exe", QuietUninstallString = "", InstallLocation = "" },
            new Models.InstalledAppInfo { DisplayName = "Middle", Publisher = "Acme Co", DisplayVersion = "3.0", UninstallString = "unins000.exe", QuietUninstallString = "", InstallLocation = "" }
        };

        var byName = DeepPurgeView.SortApps(apps, "Name");
        CollectionAssert.AreEqual(new[] { "Alpha", "Middle", "Zebra" }, byName.Select(a => a.DisplayName).ToArray());

        var byPub = DeepPurgeView.SortApps(apps, "Publisher");
        CollectionAssert.AreEqual(new[] { "Middle", "Zebra", "Alpha" }, byPub.Select(a => a.DisplayName).ToArray());

        var byVer = DeepPurgeView.SortApps(apps, "Version");
        CollectionAssert.AreEqual(new[] { "Alpha", "Zebra", "Middle" }, byVer.Select(a => a.DisplayName).ToArray());

        WpfTestRunner.Run(() =>
        {
            var view = new DeepPurgeView();
            var scanBtn = (System.Windows.Controls.Button)view.FindName("ScanLeftoversBtn");
            var purgeBtn = (System.Windows.Controls.Button)view.FindName("PurgeBtn");
            Assert.IsNotNull(scanBtn);
            Assert.IsNotNull(purgeBtn);
            Assert.IsFalse(scanBtn.IsEnabled, "Scan Leftovers must be disabled when nothing is selected.");
            Assert.IsFalse(purgeBtn.IsEnabled, "Purge must be disabled when nothing is selected.");
        });
    }

    [TestMethod]
    public void DebloaterView_ActiveOnlyFilter_ShowsOnlyActiveTweaks()
    {
        WpfTestRunner.Run(() =>
        {
            TweakRegistry.Initialize();
            bool hadState = TweakRegistry.TweakStates.TryGetValue("Classic Context Menu", out bool prevState);
            try
            {
                TweakRegistry.TweakStates["Classic Context Menu"] = true;
                var debloater = new DebloaterView();
                debloater.SyncButtonStates();

                var activeOnly = (System.Windows.Controls.Primitives.ToggleButton)debloater.FindName("FilterActiveOnly");
                Assert.IsNotNull(activeOnly);

                activeOnly.IsChecked = true;
                activeOnly.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

                var classicCard = ((System.Windows.Controls.StackPanel)debloater.FindName("SectionUX"))
                    .Children.OfType<System.Windows.Controls.Border>()
                    .First(b => b.Child is System.Windows.Controls.Grid g &&
                                g.Children.OfType<System.Windows.Controls.Button>()
                                    .Any(btn => string.Equals(btn.Tag?.ToString(), "Classic Context Menu", StringComparison.OrdinalIgnoreCase)));
                Assert.AreEqual(System.Windows.Visibility.Visible, classicCard.Visibility);

                TweakRegistry.TweakStates["Classic Context Menu"] = false;
                debloater.SyncButtonStates();
                Assert.AreEqual(System.Windows.Visibility.Collapsed, classicCard.Visibility);
            }
            finally
            {
                if (hadState) TweakRegistry.TweakStates["Classic Context Menu"] = prevState;
                else TweakRegistry.TweakStates.TryRemove("Classic Context Menu", out _);
            }
        });
    }

    [TestMethod]
    public void OverlayView_QuickPresets_ApplyExpectedModesAndSettings()
    {
        WpfTestRunner.Run(() =>
        {
            var s = UserSettings.Current;
            string prevMode = s.OverlayLayoutMode;
            string prevBackdrop = s.OverlayBackdropStyle;
            string prevAccent = s.OverlayAccentPreset;
            try
            {
                var overlay = new OverlayView();
                Assert.IsNotNull(overlay.FindName("PresetMinimalPillBtn"));
                Assert.IsNotNull(overlay.FindName("PresetProMatrixBtn"));
                Assert.IsNotNull(overlay.FindName("PresetEsportsStripBtn"));

                overlay.ApplyStudioPreset("MinimalPill");
                Assert.AreEqual("Simple", s.OverlayLayoutMode);
                Assert.AreEqual("Glass", s.OverlayBackdropStyle);
                Assert.AreEqual("Emerald", s.OverlayAccentPreset);

                overlay.ApplyStudioPreset("ProMatrix");
                Assert.AreEqual("Complex", s.OverlayLayoutMode);
                Assert.AreEqual("Borderless", s.OverlayBackdropStyle);
                Assert.AreEqual("Amber", s.OverlayAccentPreset);
                Assert.IsTrue(s.OverlayShowFrametimeGraph);

                overlay.ApplyStudioPreset("EsportsStrip");
                Assert.AreEqual("Strip", s.OverlayLayoutMode);
                Assert.AreEqual("Card", s.OverlayBackdropStyle);
                Assert.AreEqual("Cyan", s.OverlayAccentPreset);
            }
            finally
            {
                s.OverlayLayoutMode = prevMode;
                s.OverlayBackdropStyle = prevBackdrop;
                s.OverlayAccentPreset = prevAccent;
            }
        });
    }

    [TestMethod]
    public void MainWindow_NavRail_HasLabeledItemsAndPreserves68PxWidth()
    {
        WpfTestRunner.Run(() =>
        {
            var currentApp = (SystemOptimizer.App)System.Windows.Application.Current!;
            Assert.AreEqual(68.0, (double)currentApp.FindResource("NavRailWidth"));

            var window = new MainWindow();
            try
            {
                var navStack = (System.Windows.Controls.StackPanel)window.FindName("NavStack");
                Assert.AreEqual(8, navStack.Children.Count);

                foreach (var rb in navStack.Children.OfType<System.Windows.Controls.RadioButton>())
                {
                    var panel = rb.Content as System.Windows.Controls.StackPanel;
                    Assert.IsNotNull(panel, "Each NavItem should host an icon+label StackPanel.");
                    Assert.IsTrue(panel.Children.OfType<System.Windows.Shapes.Path>().Any(), "NavItem must contain an icon Path.");
                    var label = panel.Children.OfType<System.Windows.Controls.TextBlock>().FirstOrDefault();
                    Assert.IsNotNull(label, "NavItem must contain a text label.");
                    Assert.IsFalse(string.IsNullOrWhiteSpace(label.Text), "NavItem label must not be blank.");
                }

                Assert.IsNotNull(window.FindName("ElevationBadgeText"));
            }
            finally
            {
                window.MiniHud.AllowClose = true;
                window.MiniHud.Close();
                window.Close();
            }
        });
    }

    [TestMethod]
    public void IconRegistry_AllRequiredIconsExistAndParseCleanly()
    {
        WpfTestRunner.Run(() =>
        {
            foreach (string key in IconHelper.AllRequiredIconKeys)
            {
                var geom = IconHelper.ResolveGeometry(key);
                Assert.IsNotNull(geom, $"Required vector icon key '{key}' is missing or failed to parse in Icons.xaml.");
            }

            foreach (var spec in WinUtilCatalog.AllSpecs)
            {
                string key = IconHelper.ResolveTweakIconKey(spec.ActionId, spec.Category);
                Assert.IsNotNull(IconHelper.ResolveGeometry(key), $"Resolved icon key '{key}' for tweak '{spec.ActionId}' missing.");
            }

            foreach (string cat in WinUtilAppCatalog.Categories)
            {
                string key = IconHelper.ResolveAppCategoryIconKey(cat);
                Assert.IsNotNull(IconHelper.ResolveGeometry(key), $"Resolved icon key '{key}' for category '{cat}' missing.");
            }

            foreach (var panel in LegacyPanelService.Panels)
            {
                string key = IconHelper.ResolveLegacyPanelIconKey(panel.Id);
                Assert.IsNotNull(IconHelper.ResolveGeometry(key), $"Resolved icon key '{key}' for panel '{panel.Id}' missing.");
            }

            foreach (var dns in NetworkService.WinUtilDnsProfiles)
            {
                string key = IconHelper.ResolveDnsIconKey(dns.Id);
                Assert.IsNotNull(IconHelper.ResolveGeometry(key), $"Resolved icon key '{key}' for DNS '{dns.Id}' missing.");
            }
        });
    }

    [TestMethod]
    public void DebloaterView_AllCardsHaveIconBadgesAndTextWrapping()
    {
        WpfTestRunner.Run(() =>
        {
            TweakRegistry.Initialize();
            var debloater = new DebloaterView();

            var essential = (System.Windows.Controls.StackPanel)debloater.FindName("SectionWinUtilEssential");
            var sectionUx = (System.Windows.Controls.StackPanel)debloater.FindName("SectionUX");

            var winUtilCard = essential.Children.OfType<System.Windows.Controls.Border>().First();
            var winUtilGrid = (System.Windows.Controls.Grid)winUtilCard.Child;
            Assert.AreEqual(3, winUtilGrid.ColumnDefinitions.Count, "WinUtil card must have 3 columns [Icon, Info, Button].");
            var badgeBorder = winUtilGrid.Children.OfType<System.Windows.Controls.Border>().FirstOrDefault();
            Assert.IsNotNull(badgeBorder, "WinUtil card must contain an icon badge Border.");
            Assert.IsTrue(badgeBorder.Child is System.Windows.Shapes.Path, "Icon badge must render a Path.");
            var infoStack = winUtilGrid.Children.OfType<System.Windows.Controls.StackPanel>().First();
            foreach (var tb in infoStack.Children.OfType<System.Windows.Controls.TextBlock>())
            {
                Assert.AreEqual(System.Windows.TextWrapping.Wrap, tb.TextWrapping, "WinUtil card copy must wrap rather than clip.");
            }

            var legacyCard = sectionUx.Children.OfType<System.Windows.Controls.Border>().First();
            var legacyGrid = (System.Windows.Controls.Grid)legacyCard.Child;
            Assert.AreEqual(3, legacyGrid.ColumnDefinitions.Count, "Legacy card must have 3 columns [Icon, Info, Button].");
            Assert.IsTrue(legacyGrid.Children.OfType<System.Windows.Controls.Border>().Any(b => b.Child is System.Windows.Shapes.Path),
                "Legacy card must also contain a leading vector icon badge.");
        });
    }

    [TestMethod]
    public void PackageManagerView_AppItemsExposeCategoryIcons()
    {
        WpfTestRunner.Run(() =>
        {
            var packages = new PackageManagerView();
            var appList = (System.Windows.Controls.ItemsControl)packages.FindName("AppList");
            Assert.IsTrue(appList.Items.Count >= 200);
            foreach (AppItem item in appList.Items)
            {
                Assert.IsNotNull(item.CategoryIcon, $"Package '{item.Name}' ({item.Category}) should have a non-null CategoryIcon.");
            }
        });
    }

    [TestMethod]
    public void PackageIconService_BuildsCandidateUrlsForDirectAndGitHubLinks()
    {
        var ghUrls = PackageIconService.BuildCandidateIconUrls("https://github.com/PowerShell/PowerShell");
        Assert.IsTrue(ghUrls.Count >= 3);
        Assert.AreEqual("https://github.com/PowerShell.png?size=64", ghUrls[0].ToString());
        Assert.IsTrue(ghUrls.Any(u => u.Host.Equals("t2.gstatic.com", StringComparison.OrdinalIgnoreCase)));
        Assert.IsTrue(ghUrls.Any(u => u.Host.Equals("icons.duckduckgo.com", StringComparison.OrdinalIgnoreCase)));

        var webUrls = PackageIconService.BuildCandidateIconUrls("https://www.google.com/chrome/");
        Assert.IsTrue(webUrls.Count >= 3);
        Assert.IsTrue(webUrls[0].ToString().Contains("t2.gstatic.com/faviconV2", StringComparison.Ordinal));
        Assert.IsTrue(webUrls.Any(u => u.Host.Equals("www.google.com", StringComparison.OrdinalIgnoreCase)));

        Assert.AreEqual(0, PackageIconService.BuildCandidateIconUrls("").Count);
        Assert.AreEqual(0, PackageIconService.BuildCandidateIconUrls("file:///C:/Windows/notepad.exe").Count);
        Assert.AreEqual(0, PackageIconService.BuildCandidateIconUrls("javascript:alert(1)").Count);
    }

    [TestMethod]
    public void PackageIconService_ValidatesImagePayloadsAndDecodesFrozenPng()
    {
        Assert.IsFalse(PackageIconService.IsSupportedImagePayload(System.Text.Encoding.UTF8.GetBytes("<html><body>Not an image error response</body></html>")));
        Assert.IsFalse(PackageIconService.IsSupportedImagePayload(new byte[] { 0x89, 0x50, 0x4E, 0x47 })); // Undersized

        WpfTestRunner.Run(() =>
        {
            byte[] pngBytes;
            var wb = new System.Windows.Media.Imaging.WriteableBitmap(16, 16, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(wb));
            using (var ms = new MemoryStream())
            {
                encoder.Save(ms);
                pngBytes = ms.ToArray();
            }

            Assert.IsTrue(PackageIconService.IsSupportedImagePayload(pngBytes));
            var decoded = PackageIconService.TryDecodeFrozenImage(pngBytes);
            Assert.IsNotNull(decoded);
            Assert.IsTrue(decoded.IsFrozen, "Decoded app icon must be frozen for safe cross-thread UI binding.");
        });
    }

    [TestMethod]
    public void PackageManagerView_SupportsDownloadedIconSwapAndFallbackVisibility()
    {
        WpfTestRunner.Run(() =>
        {
            var packages = new PackageManagerView();
            Assert.IsNotNull(packages.FindName("RefreshIconsBtn"));
            var appList = (System.Windows.Controls.ItemsControl)packages.FindName("AppList");
            var first = appList.Items.Cast<AppItem>().First();
            Assert.IsFalse(string.IsNullOrWhiteSpace(first.Key));
            Assert.IsFalse(string.IsNullOrWhiteSpace(first.Link));

            first.DownloadedIcon = null;
            Assert.AreEqual(System.Windows.Visibility.Visible, first.FallbackIconVisibility);
            Assert.AreEqual(System.Windows.Visibility.Collapsed, first.DownloadedIconVisibility);

            var wb = new System.Windows.Media.Imaging.WriteableBitmap(16, 16, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null);
            wb.Freeze();
            first.DownloadedIcon = wb;
            Assert.AreEqual(System.Windows.Visibility.Collapsed, first.FallbackIconVisibility);
            Assert.AreEqual(System.Windows.Visibility.Visible, first.DownloadedIconVisibility);
        });
    }
}
