using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SystemOptimizer.Components;
using SystemOptimizer.Core;
using SystemOptimizer.Core.Recovery;
using SystemOptimizer.Core.RegistryOperations;
using SystemOptimizer.Models;
using SystemOptimizer.Services;
using SystemOptimizer.Services.Interfaces;
using SystemOptimizer.ViewModels;
using SystemOptimizer.Views;

namespace SystemOptimizer.Tests;

[TestClass]
public class UiBehaviourTests
{
    private sealed class FakeTweak(string name, bool applied = false, bool recorded = false, bool oneShot = false) : ITweakAction
    {
        public string Name => name;
        public string Description => $"{name} description.";
        public RiskTier RiskLevel => RiskTier.Safe;
        public bool IsSecuritySensitive => false;
        public bool IsApplied { get; private set; } = applied;
        public bool IsOneShot => oneShot;
        public bool HasRecordedState { get; private set; } = recorded;
        public int Applies { get; private set; }
        public int Reverts { get; private set; }
        public void Apply() { Applies++; IsApplied = true; HasRecordedState = true; }
        public void Revert() { Reverts++; IsApplied = false; HasRecordedState = false; }
        public IEnumerable<string> GetModifiedRegistryKeys() => [];
        public IEnumerable<string> GetModifiedServices() => [];
        public IEnumerable<string> GetModifiedFiles() => [];
        public IEnumerable<string> GetExecutedCommands() => [];
    }

    private sealed class FakeRegistryTweak(string name, bool recorded) : IAsyncTweakAction
    {
        public string Name => name;
        public string ActionId => "fake." + name;
        public string Preview => name;
        public string Description => $"{name} description.";
        public RiskTier RiskLevel => RiskTier.Safe;
        public bool IsSecuritySensitive => false;
        public bool IsApplied { get; private set; } = true;
        public bool HasRecordedState => recorded;
        public Task<TweakOperationResult> ApplyAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<TweakOperationResult> RevertAsync(CancellationToken cancellationToken = default)
        {
            if (!recorded) return Task.FromResult(new TweakOperationResult(null, OperationOutcome.NoChange, "Nothing saved."));
            IsApplied = false;
            return Task.FromResult(new TweakOperationResult(Guid.NewGuid(), OperationOutcome.Succeeded, "Restored."));
        }
        public void Apply() => throw new NotSupportedException();
        public void Revert() => throw new NotSupportedException();
        public IEnumerable<string> GetModifiedRegistryKeys() => [];
        public IEnumerable<string> GetModifiedServices() => [];
        public IEnumerable<string> GetModifiedFiles() => [];
        public IEnumerable<string> GetExecutedCommands() => [];
    }

    /// <summary>Puts only fake tweaks in the registry and replaces every SafetyCore service, then restores them.</summary>
    private sealed class FakeSystem : IDisposable
    {
        private readonly List<ITweakAction> _tweaks = [.. TweakRegistry.RegisteredTweaks];
        private readonly KeyValuePair<string, bool>[] _states = TweakRegistry.TweakStates.ToArray();
        private readonly Func<bool>? _elevated = SafetyCore.IsElevatedOverride;
        private readonly Func<string, string, bool>? _confirm = SafetyCore.ConfirmationOverride;
        private readonly IAuditLogger _audit = SafetyCore.AuditLogger;
        private readonly ISnapshotService _snapshots = SafetyCore.SnapshotService;

        public List<string> Status { get; } = [];
        public List<string> Prompts { get; } = [];

        public FakeSystem(params ITweakAction[] tweaks)
        {
            Fill(tweaks, tweaks.Where(t => !t.IsOneShot).Select(t => KeyValuePair.Create(t.Name, t.IsApplied)));
            SafetyCore.IsElevatedOverride = () => true;
            SafetyCore.ConfirmationOverride = (_, _) => true;
            SafetyCore.AuditLogger = new MockAuditLogger();
            SafetyCore.SnapshotService = new MockSnapshotService();
        }

        public TweakExecutionController Controller(bool confirm = true, string? recoveryError = null)
        {
            Dispatcher dispatcher = null!;
            WpfTestRunner.Run(() => dispatcher = Dispatcher.CurrentDispatcher);
            return new TweakExecutionController(dispatcher, Status.Add, _ => { }, () => { }, (_, _) => { },
                (_, message) => { Prompts.Add(message); return confirm; },
                () => new RecoveryInspection([], recoveryError));
        }

        private static void Fill(IEnumerable<ITweakAction> tweaks, IEnumerable<KeyValuePair<string, bool>> states)
        {
            TweakRegistry.RegisteredTweaks.Clear();
            TweakRegistry.RegisteredTweaks.AddRange(tweaks);
            TweakRegistry.TweakStates.Clear();
            foreach (var (name, state) in states) TweakRegistry.TweakStates[name] = state;
        }

        public void Dispose()
        {
            Fill(_tweaks, _states);
            SafetyCore.IsElevatedOverride = _elevated;
            SafetyCore.ConfirmationOverride = _confirm;
            SafetyCore.AuditLogger = _audit;
            SafetyCore.SnapshotService = _snapshots;
        }
    }

    [TestMethod]
    public void OperationGate_AllowsOneOperation_AndReleasesOnce()
    {
        var first = OperationGate.TryEnter("First");
        Assert.IsNotNull(first);
        try
        {
            Assert.IsNull(OperationGate.TryEnter("Second"));
            StringAssert.Contains(OperationGate.BusyMessage, "First");
        }
        finally { first.Dispose(); }

        using var next = OperationGate.TryEnter("Next");
        Assert.IsNotNull(next);
        first.Dispose();
        Assert.IsTrue(OperationGate.IsBusy, "A second dispose must not release someone else's operation.");
    }

    [TestMethod]
    public async Task Controller_RefusesATweak_WhileAnotherOperationRuns()
    {
        var tweak = new FakeTweak("Fake gate");
        using var system = new FakeSystem(tweak);
        var controller = system.Controller();
        using (OperationGate.TryEnter("Installing apps"))
        {
            Assert.IsFalse(await controller.ExecuteTweakAsync(tweak.Name, restore: false));
            Assert.AreEqual(RevertAllOutcome.Busy, (await controller.RevertAllAppliedTweaksAsync()).Outcome);
        }
        Assert.AreEqual(0, tweak.Applies);
        Assert.IsTrue(await controller.ExecuteTweakAsync(tweak.Name, restore: false));
        Assert.AreEqual(1, tweak.Applies);
        Assert.IsFalse(OperationGate.IsBusy);
    }

    [TestMethod]
    public async Task Controller_OneShot_IsNeverActive_AndRefusesRevert()
    {
        var tweak = new FakeTweak("Fake purge", oneShot: true);
        using var system = new FakeSystem(tweak);
        var controller = system.Controller();

        Assert.IsTrue(await controller.ExecuteTweakAsync(tweak.Name, restore: false));
        Assert.IsFalse(TweakRegistry.TweakStates.ContainsKey(tweak.Name));

        Assert.IsFalse(await controller.ExecuteTweakAsync(tweak.Name, restore: true));
        Assert.AreEqual(0, tweak.Reverts);
        StringAssert.Contains(system.Status[^1], "cannot be reverted");
    }

    [TestMethod]
    public async Task Controller_ReportsCancelSeparatelyFromFailure()
    {
        var tweak = new FakeTweak("Fake policy", applied: true, recorded: true);
        using var system = new FakeSystem(tweak);
        Assert.AreEqual(TweakRunOutcome.Cancelled,
            await system.Controller(confirm: false).ExecuteTweakWithOutcomeAsync(tweak.Name, restore: true));
        Assert.AreEqual(TweakRunOutcome.Failed,
            await system.Controller().ExecuteTweakWithOutcomeAsync("No such tweak", restore: true));
        Assert.AreEqual(TweakRunOutcome.Succeeded,
            await system.Controller().ExecuteTweakWithOutcomeAsync(tweak.Name, restore: true));
    }

    [TestMethod]
    public async Task Controller_SaysWhenRevertWritesADefault()
    {
        var outside = new FakeTweak("Fake outside", applied: true);
        using var system = new FakeSystem(outside);
        await system.Controller(confirm: false).ExecuteTweakAsync(outside.Name, restore: true);
        StringAssert.Contains(system.Prompts.Single(), "no record of the earlier value");
    }

    [TestMethod]
    public async Task RevertAll_RevertsOnlyRecordedTweaks()
    {
        var ours = new FakeTweak("Fake ours", applied: true, recorded: true);
        var outside = new FakeTweak("Fake outside", applied: true);
        using var system = new FakeSystem(ours, outside);

        var result = await system.Controller().RevertAllAppliedTweaksAsync();

        Assert.AreEqual(RevertAllOutcome.Completed, result.Outcome);
        Assert.AreEqual(1, result.Reverted);
        Assert.AreEqual(0, result.Failed);
        Assert.AreEqual(1, ours.Reverts);
        Assert.AreEqual(0, outside.Reverts);
        StringAssert.Contains(result.Summary, outside.Name);
    }

    [TestMethod]
    public async Task RevertAll_ReportsUnreadableRecoveryStoreAsFailure()
    {
        using var system = new FakeSystem();
        var result = await system.Controller(recoveryError: "manifest is corrupt").RevertAllAppliedTweaksAsync();
        Assert.AreEqual(1, result.Failed);
        StringAssert.Contains(result.Summary, "manifest is corrupt");
    }

    [TestMethod]
    public async Task RevertAll_CancelIsNotSuccess()
    {
        var ours = new FakeTweak("Fake ours", applied: true, recorded: true);
        using var system = new FakeSystem(ours);
        var result = await system.Controller(confirm: false).RevertAllAppliedTweaksAsync();
        Assert.AreEqual(RevertAllOutcome.Cancelled, result.Outcome);
        Assert.AreEqual(0, ours.Reverts);
    }

    [TestMethod]
    public void UpdateRestoreText_TellsNoneCancelledAndFailedApart()
    {
        StringAssert.Contains(SettingsView.DescribeUpdateRestore([]), "Nothing was changed");
        string text = SettingsView.DescribeUpdateRestore(
            [("A", TweakRunOutcome.Cancelled), ("B", TweakRunOutcome.Failed), ("C", TweakRunOutcome.Succeeded)]);
        StringAssert.Contains(text, "A: cancelled");
        StringAssert.Contains(text, "B: could not be restored");
        StringAssert.Contains(text, "C: restored");
    }

    [TestMethod]
    public void PaletteAndDebloater_OfferNoRevertForOneShotTweaks()
    {
        const string name = "Deep UWP Bloatware Stripper";
        using var system = new FakeSystem(new FakeTweak(name, oneShot: true), new FakeTweak("Fake normal"));
        WpfTestRunner.Run(() =>
        {
            var palette = new CommandPaletteView();
            palette.RefreshCommands();
            var names = palette.CommandList.Items.Cast<CommandItem>().Select(c => c.Name).ToList();
            CollectionAssert.Contains(names, $"Tweak: Run {name}");
            CollectionAssert.DoesNotContain(names, $"Tweak: Revert {name}");
            CollectionAssert.Contains(names, "Tweak: Revert Fake normal");

            var debloater = new DebloaterView();
            debloater.SyncButtonStates();
            Assert.AreEqual("RUN", FindTweakButton(debloater, name).Content);
        });
    }

    [TestMethod]
    public void Debloater_LabelsSettingsMadeOutsideTheApp_AndStaysLockedWhileBusy()
    {
        const string name = "Deep UWP Bloatware Stripper";
        using var system = new FakeSystem(new FakeTweak(name, applied: true));
        WpfTestRunner.Run(() =>
        {
            var debloater = new DebloaterView();
            var button = FindTweakButton(debloater, name);
            using (OperationGate.TryEnter("Another page"))
            {
                debloater.SyncButtonStates();
                Assert.IsFalse(button.IsEnabled);
            }
            debloater.SyncButtonStates();
            Assert.IsTrue(button.IsEnabled);
            Assert.AreEqual("RESET TO DEFAULT", button.Content);
        });
    }

    [TestMethod]
    public void Debloater_OffersRevertForARegistryTweak_OnlyWithASavedChange()
    {
        using var system = new FakeSystem(
            new FakeRegistryTweak("Disable Activity History", recorded: true),
            new FakeRegistryTweak("Disable Consumer Features", recorded: false));
        WpfTestRunner.Run(() =>
        {
            var debloater = new DebloaterView();
            debloater.SyncButtonStates();
            Assert.IsTrue(FindTweakButton(debloater, "Disable Activity History").IsEnabled);
            Assert.IsFalse(FindTweakButton(debloater, "Disable Consumer Features").IsEnabled);
        });
    }

    [TestMethod]
    public async Task Controller_TellsMissingRecordApartFromFailure()
    {
        var ours = new FakeRegistryTweak("Ours", recorded: true);
        var outside = new FakeRegistryTweak("Outside", recorded: false);
        using var system = new FakeSystem(ours, outside);
        var controller = system.Controller();
        Assert.AreEqual(TweakRunOutcome.Succeeded, await controller.ExecuteTweakWithOutcomeAsync(ours.Name, restore: true));
        Assert.AreEqual(TweakRunOutcome.NoRecord, await controller.ExecuteTweakWithOutcomeAsync(outside.Name, restore: true));
    }

    [TestMethod]
    public void MainWindow_ThatWasAskedToClose_ClosesWhenTheOperationEnds()
    {
        WpfTestRunner.Run(() =>
        {
            var window = new MainWindow();
            bool closed = false;
            window.Closed += (_, _) => closed = true;
            using (OperationGate.TryEnter("Installing apps"))
            {
                typeof(MainWindow).GetField("_closeWhenIdle", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, true);
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                Assert.IsFalse(closed);
            }
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
            Assert.IsTrue(closed);
        });
    }

    [TestMethod]
    public void MainWindow_HiddenInTheTray_DoesNotCloseDuringAnOperation()
    {
        WpfTestRunner.Run(() =>
        {
            var window = new MainWindow();
            bool closed = false;
            window.Closed += (_, _) => closed = true;
            using (OperationGate.TryEnter("Installing apps"))
            {
                Assert.IsFalse(window.IsVisible);
                window.Close();
                Assert.IsFalse(closed);
                // Keeps the queued restore from putting a real window on the screen.
                typeof(MainWindow).GetField("_isClosed", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(window, true);
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                Assert.IsFalse(closed);
            }
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
            Assert.IsTrue(closed);
        });
    }

    [TestMethod]
    public void FilterToggledByAScreenReader_FiltersThePage()
    {
        WpfTestRunner.Run(() =>
        {
            var settings = new SettingsView();
            var hardware = (ToggleButton)settings.FindName("SettingsCatHardware");
            var all = (ToggleButton)settings.FindName("SettingsCatAll");
            var peer = UIElementAutomationPeer.CreatePeerForElement(hardware);
            ((IToggleProvider)peer.GetPattern(PatternInterface.Toggle)).Toggle();
            settings.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);

            Assert.IsTrue(hardware.IsChecked == true);
            Assert.IsFalse(all.IsChecked == true);
            var sections = ((Panel)settings.FindName("SettingsRootStack")).Children.OfType<FrameworkElement>()
                .Where(e => e.Tag is string tag && tag.StartsWith("Cat:", StringComparison.Ordinal)).ToList();
            Assert.IsTrue(sections.Any(e => e.Visibility == Visibility.Visible));
            Assert.IsTrue(sections.Where(e => e.Visibility == Visibility.Visible).All(e => (string)e.Tag == "Cat:Hardware"));
        });
    }

    [TestMethod]
    public void MaximizeIcon_ScalesToItsBox()
    {
        WpfTestRunner.Run(() =>
        {
            var window = new MainWindow();
            try { Assert.AreEqual(Stretch.Uniform, window.MaximizeIconPath.Stretch); }
            finally { window.Close(); }
        });
    }

    [TestMethod]
    public void Shortcuts_IgnoreAltGr()
    {
        Assert.IsTrue(ShortcutKeys.IsCtrlOnly(ModifierKeys.Control));
        Assert.IsFalse(ShortcutKeys.IsCtrlOnly(ModifierKeys.Control | ModifierKeys.Alt));
        Assert.IsFalse(ShortcutKeys.IsCtrlOnly(ModifierKeys.Control | ModifierKeys.Shift));
        Assert.IsTrue(ShortcutKeys.IsCtrlShiftOnly(ModifierKeys.Control | ModifierKeys.Shift));
        Assert.IsFalse(ShortcutKeys.IsCtrlShiftOnly(ModifierKeys.Control | ModifierKeys.Shift | ModifierKeys.Alt));
    }

    [DataTestMethod]
    [DataRow("Disk cleanup", "d\u0131sk", true)]
    [DataRow("Input latency", "\u0130nput", true)]
    [DataRow("INPUT LATENCY", "input", true)]
    [DataRow("Gen\u00e7lik", "genclik", true)]
    [DataRow("Disk cleanup", "", true)]
    [DataRow("Disk cleanup", "ram", false)]
    [DataRow(null, "ram", false)]
    public void Search_FoldsTurkishLetters(string? text, string query, bool expected)
        => Assert.AreEqual(expected, SearchText.Matches(text, query));

    [TestMethod]
    public void DeepPurge_SortsVersionsAsNumbers()
    {
        static InstalledAppInfo App(string name, string version) => new()
        {
            DisplayName = name, DisplayVersion = version, Publisher = "", InstallLocation = "", UninstallString = "", QuietUninstallString = ""
        };
        var sorted = DeepPurgeView.SortApps(
            [App("ten", "10.1"), App("blank", ""), App("text", "beta"), App("nine", "9.12"), App("two", "2")], "Version");
        CollectionAssert.AreEqual(new[] { "two", "nine", "ten", "text", "blank" }, sorted.Select(a => a.DisplayName).ToArray());
    }

    [TestMethod]
    public void StripText_FollowsTheColumnToggles()
    {
        var settings = new AppSettings { OverlayShowTemperatures = true, OverlayShowUtilization = true };
        string both = OverlayStripText.Sensor(45, 30, settings)!;
        StringAssert.Contains(both, "45");
        StringAssert.Contains(both, "30%");
        settings.OverlayShowTemperatures = false;
        Assert.AreEqual("30%", OverlayStripText.Sensor(45, 30, settings));
        settings.OverlayShowUtilization = false;
        Assert.IsNull(OverlayStripText.Sensor(45, 30, settings));
    }

    [TestMethod]
    public void Hud_StaysInsideTheWorkArea_InEveryCorner()
    {
        var area = new Rect(-1920, 40, 1920, 1000);
        var size = new Size(700, 120);
        foreach (string preset in new[] { "TopLeft", "TopRight", "BottomLeft", "BottomRight" })
            Assert.IsTrue(area.Contains(new Rect(MiniHudWindow.CornerPosition(preset, area, size), size)), preset);
    }

    [TestMethod]
    public void LayoutSummary_MakesNoRtssClaim()
    {
        string text = OverlayView.BuildLayoutSummary(new AppSettings());
        StringAssert.Contains(text, "Layout: Simple");
        Assert.IsFalse(text.Contains("RTSS", StringComparison.OrdinalIgnoreCase) || text.Contains("%GPU_TEMP%"));
    }

    [TestMethod]
    public void SetPriority_PicksTheAppInFront_NotZeroInertiaOrTheShell()
    {
        ActiveAppPriority.AppWindow[] windows =
        [
            new(100, "ZeroInertia", "Zero Inertia"), new(200, "explorer", "Program Manager"),
            new(300, "game", ""), new(400, "game", "Game"), new(500, "browser", "Browser")
        ];
        Assert.AreEqual(400, ActiveAppPriority.PickTarget(windows, ownProcessId: 100)?.ProcessId);
        Assert.IsNull(ActiveAppPriority.PickTarget(windows.Take(3), ownProcessId: 100));
    }

    [DataTestMethod]
    [DataRow(0x00000008, false, DisplayName = "Always on top, like a fullscreen game")]
    [DataRow(0x00040100, false, DisplayName = "Normal app window")]
    [DataRow(0x00000028, true, DisplayName = "Click-through overlay")]
    [DataRow(0x00000088, true, DisplayName = "Tool window")]
    [DataRow(0x08000008, true, DisplayName = "Window that never takes focus")]
    public void SetPriority_SkipsOverlays(int extendedStyle, bool overlay) =>
        Assert.AreEqual(overlay, ActiveAppPriority.IsOverlay(extendedStyle));

    [DataTestMethod]
    [DataRow("Hyper-V Virtual Ethernet Adapter", true)]
    [DataRow("WireGuard Tunnel", true)]
    [DataRow("Realtek PCIe GbE Family Controller", false)]
    [DataRow("Intel(R) Wi-Fi 6 AX200", false)]
    public void NetworkTotals_SkipVirtualAdapters(string description, bool isVirtual)
        => Assert.AreEqual(isVirtual, DashboardViewModel.IsVirtualAdapter(description));

    private sealed record LabelledItem(string Label);

    [TestMethod]
    public void ComboBox_ClosedState_ShowsTheDisplayMember()
    {
        WpfTestRunner.Run(() =>
        {
            var combo = new ComboBox
            {
                Style = (Style)Application.Current.FindResource("DarkComboBox"),
                DisplayMemberPath = nameof(LabelledItem.Label),
                ItemsSource = new[] { new LabelledItem("Ethernet (10.0.0.2)") },
                SelectedIndex = 0
            };
            Arrange(combo, 400, 40);
            var texts = VisualDescendants<TextBlock>(combo).Select(t => t.Text).ToList();
            CollectionAssert.Contains(texts, "Ethernet (10.0.0.2)");
            Assert.IsFalse(texts.Any(t => t.Contains(nameof(LabelledItem))), string.Join(" | ", texts));
        });
    }

    [TestMethod]
    public void ToggleCard_KeepsLongContentInsideTheCard()
    {
        WpfTestRunner.Run(() =>
        {
            var text = new TextBlock { Text = new string('W', 200), TextTrimming = TextTrimming.CharacterEllipsis };
            var card = new ToggleButton
            {
                Style = (Style)Application.Current.FindResource("ToggleCard"),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = text
            };
            Arrange(card, 248, 80);
            Assert.IsTrue(text.ActualWidth is > 0 and < 248, $"Text is {text.ActualWidth} wide.");
        });
    }

    [TestMethod]
    public void Settings_HidesTheEmptyWarning_InEveryCategory()
    {
        WpfTestRunner.Run(() =>
        {
            var settings = new SettingsView();
            foreach (string category in new[] { "All", "Behavior", "Recovery", "All" })
            {
                settings.SelectCategory(category);
                Assert.AreEqual(Visibility.Collapsed, settings.SettingsPersistenceText.Visibility, category);
            }

            settings.SettingsPersistenceText.Text = "Settings cannot be saved.";
            settings.SelectCategory("Behavior");
            Assert.AreEqual(Visibility.Visible, settings.SettingsPersistenceText.Visibility);
            settings.SelectCategory("Recovery");
            Assert.AreEqual(Visibility.Collapsed, settings.SettingsPersistenceText.Visibility);
        });
    }

    [TestMethod]
    public void ToggleSwitch_ExposesItsStateToScreenReaders()
    {
        WpfTestRunner.Run(() =>
        {
            var toggle = new ToggleSwitch();
            var peer = UIElementAutomationPeer.CreatePeerForElement(toggle);
            var provider = peer.GetPattern(PatternInterface.Toggle) as IToggleProvider;
            Assert.IsNotNull(provider);
            Assert.AreEqual(ToggleState.Off, provider.ToggleState);
            provider.Toggle();
            Assert.IsTrue(toggle.IsChecked);
            Assert.AreEqual(ToggleState.On, provider.ToggleState);
        });
    }

    [TestMethod]
    public void Packages_LeavingThePage_DoesNotCancelARunningBatch()
    {
        WpfTestRunner.Run(() =>
        {
            var view = new PackageManagerView();
            using var batch = new CancellationTokenSource();
            typeof(PackageManagerView).GetField("_batchCts", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(view, batch);
            view.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent, view));
            Assert.IsFalse(batch.IsCancellationRequested);
        });
    }

    private static Button FindTweakButton(DependencyObject view, string tweakName)
        => LogicalDescendants<Button>(view).First(b => Equals(b.Tag, tweakName));

    private static void Arrange(FrameworkElement element, double width, double height)
    {
        element.Width = width;
        element.Height = height;
        element.Measure(new Size(width, height));
        element.Arrange(new Rect(0, 0, width, height));
        element.UpdateLayout();
    }

    private static IEnumerable<T> VisualDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var nested in VisualDescendants<T>(child)) yield return nested;
        }
    }

    private static IEnumerable<T> LogicalDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is T match) yield return match;
            foreach (var nested in LogicalDescendants<T>(child)) yield return nested;
        }
    }
}
