using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SystemOptimizer.Components;
using SystemOptimizer.Core;
using SystemOptimizer.Core.Automation;
using SystemOptimizer.Services;
using SystemOptimizer.ViewModels;
using SystemOptimizer.Views;

namespace SystemOptimizer
{
    public partial class MainWindow : Window
    {
        private const string NetworkGuardTweak = "Network Bandwidth Guard";

        private readonly DispatcherTimer _timer;
        private readonly DashboardViewModel _dashboardViewModel;
        private readonly Dictionary<string, UserControl> _viewCache = new();
        private readonly TrayHudController _trayHud;
        private readonly TweakExecutionController _tweakController;
        private readonly FullscreenPriorityAgent _fullscreenAgent;
        private readonly ScheduledMaintenance _scheduledMaintenance;
        private bool _isTimerTicking;
        private bool _isSyncingNav;
        private bool _isExplicitExit;
        private int _toastGeneration;
        private int _busyDepth;
        private bool _closeWhenIdle;
        private bool _networkGuardEnabledHere;
        private IInputElement? _previousCommandFocus;

        public bool IsFullscreenAgentRunning { get; private set; }
        public string? LastFullscreenAgentError { get; private set; }
        public bool IsAutoGameAgentRunning => TweakRegistry.TweakStates.GetValueOrDefault("Auto-Game Detector");
        public bool IsNetworkGuardAgentRunning => TweakRegistry.TweakStates.GetValueOrDefault(NetworkGuardTweak);
        public List<(string Timestamp, string Message)> AgentLogs { get; } = new();
        public event Action<string, string>? AgentLogAdded;

        public MainWindow()
        {
            InitializeComponent();

            _dashboardViewModel = new DashboardViewModel();
            _fullscreenAgent = new FullscreenPriorityAgent();
            _scheduledMaintenance = new ScheduledMaintenance(TimeSpan.FromMinutes(15), msg => AppendAgentLog(msg));
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += Timer_Tick;

            _tweakController = new TweakExecutionController(
                Dispatcher,
                UpdateDashboardStatus,
                AppendAgentLog,
                SyncAllTweakViews,
                SetBusyState);

            _trayHud = new TrayHudController(
                owner: this,
                restoreOwnerFromTray: RestoreFromTray,
                requestExplicitExit: () => { _isExplicitExit = true; Close(); },
                restoreClassicContextMenuAsync: async () =>
                {
                    try { await RevertTweakAsync("Classic Context Menu"); }
                    catch (Exception ex)
                    {
                        ErrorRouter.Report("MainWindow", "TrayRestoreClassicMenu", ex);
                        UpdateDashboardStatus($"Restore failed: {ex.Message}");
                    }
                },
                onFpsUpdated: fps =>
                {
                    if (ViewHost.Content is OverlayView overlayView)
                        overlayView.UpdateLiveEngineStatus(fps);
                },
                onHudStateChanged: _ =>
                {
                    if (_viewCache.TryGetValue("Overlay", out var ovView) && ovView is OverlayView ov)
                        ov.SyncOverlayState();
                    if (_viewCache.TryGetValue("Dashboard", out var dView) && dView is DashboardView dv)
                        dv.SyncOverlayQuickButton();
                },
                ensureTelemetryTimer: shouldRun =>
                {
                    if (shouldRun)
                    {
                        if (!_timer.IsEnabled) _timer.Start();
                    }
                    else
                    {
                        _timer.Stop();
                    }
                });

            FullscreenPriorityAgent.FullscreenStateChanged += OnFullscreenStateChanged;

            OperationGate.Changed += OnOperationGateChanged;
            App.ShowRequested += RestoreFromTray;

            Loaded += (_, _) => { if (UserSettings.Current.MiniHudEnabled) ToggleMiniHud(true); };

            _timer.Start();

            if (VersionBadgeText != null)
                VersionBadgeText.Text = AppVersion.Tag;
            AppendAgentLog("Zero Inertia agents initialized.");
            UpdateElevationBadge();
            Loaded += MainWindow_Loaded;
        }

        private void UpdateElevationBadge()
        {
            if (ElevationBadgeText == null || ElevationBadgeBorder == null) return;
            bool elevated = false;
            try { elevated = ElevationManager.IsElevated(); }
            catch (Exception ex) { Debug.WriteLine($"Elevation check warning: {ex.Message}"); }

            ElevationBadgeText.Text = elevated ? "ADMIN" : "STANDARD · ELEVATE";
            ElevationBadgeText.SetResourceReference(TextBlock.ForegroundProperty, elevated ? "StatusSuccess" : "StatusWarning");
            ElevationBadgeBorder.SetResourceReference(Border.BorderBrushProperty, elevated ? "BorderSubtle" : "StatusWarning");
            if (ElevationBadgeBtn != null)
            {
                ElevationBadgeBtn.Cursor = elevated ? Cursors.Arrow : Cursors.Hand;
                ElevationBadgeBtn.IsHitTestVisible = !elevated;
                ElevationBadgeBtn.Focusable = !elevated;
            }
            ElevationBadgeBorder.ToolTip = elevated
                ? "Running elevated as Administrator — system tweaks and ETW FPS capture are unlocked."
                : "Running as Standard user — click to restart Zero Inertia as Administrator for system tweaks and ETW FPS capture.";
        }

        private void ElevationBadgeBtn_Click(object sender, RoutedEventArgs e)
        {
            if (ElevationManager.IsElevated()) return;
            if (OperationGate.IsBusy)
            {
                UpdateDashboardStatus(OperationGate.BusyMessage);
                return;
            }
            var confirm = new ConfirmationDialog(
                "RESTART AS ADMINISTRATOR",
                "Zero Inertia is currently running in Standard mode.\n\nRestart elevated as Administrator to unlock system registry tweaks, service controls, and ETW FPS capture?")
            {
                Owner = this
            };
            if (confirm.ShowDialog() == true && !ElevationManager.RestartElevated())
                ShowToast("Administrator prompt declined. Nothing was changed.");
        }

        private void SetBusyState(bool busy, string? message)
        {
            if (!Dispatcher.CheckAccess())
            {
                _ = Dispatcher.InvokeAsync(() => SetBusyState(busy, message));
                return;
            }

            _busyDepth = busy ? _busyDepth + 1 : Math.Max(0, _busyDepth - 1);
            UpdateBusyIndicator();
            if (busy && !string.IsNullOrWhiteSpace(message) && StatusBarText != null)
                StatusBarText.Text = message;
        }

        private void UpdateBusyIndicator()
        {
            bool active = _busyDepth > 0 || OperationGate.IsBusy;
            if (StatusBarDot != null)
                StatusBarDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, active ? "StatusWarning" : "StatusSuccess");
            if (StatusBarModeText != null)
                StatusBarModeText.Text = active ? "BUSY" : "LOCAL MONITORING";
        }

        private void OnOperationGateChanged()
        {
            if (!Dispatcher.CheckAccess())
            {
                _ = Dispatcher.InvokeAsync(OnOperationGateChanged);
                return;
            }

            UpdateBusyIndicator();
            foreach (var view in _viewCache.Values.OfType<IOperationGateAware>())
                view.OnOperationGateChanged();

            if (_closeWhenIdle && !OperationGate.IsBusy)
            {
                // Posted so the operation that just finished can complete its own clean-up first.
                _ = Dispatcher.InvokeAsync(() =>
                {
                    if (OperationGate.IsBusy) return;
                    _isExplicitExit = true;
                    Close();
                }, DispatcherPriority.Background);
            }
        }

        public void AppendAgentLog(string message)
        {
            string ts = DateTime.Now.ToString("HH:mm:ss");
            Dispatcher.InvokeAsync(() =>
            {
                AgentLogs.Add((ts, message));
                if (AgentLogs.Count > 200) AgentLogs.RemoveAt(0);
                AgentLogAdded?.Invoke(ts, message);
            });
        }

        private void OnFullscreenStateChanged(bool isFullscreen)
        {
            AppendAgentLog(isFullscreen
                ? "Fullscreen 3D application detected -> promoted process priority & activated Game Boost."
                : "Fullscreen application exited -> restored standard priority & power profile.");
        }

        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            try
            {
                IsFullscreenAgentRunning = false;
                AppendAgentLog("Zero Inertia engine ready: all optimization, WinUtil, and agent features are active.");
                var loadingTweaks = TweakLoader.LoadAsync();
                _ = StartUpdateChecksAsync();
                if (ViewHost.Content == null) NavigateTo("Dashboard");
                if (await Task.Run(FullscreenPriorityAgent.RestoreInterruptedBoost))
                    AppendAgentLog("Restored the power plan after a game boost that was interrupted.");
                await loadingTweaks;
                SyncAllTweakViews();
                if (CommandPaletteOverlay.Visibility == Visibility.Visible) CommandPalette.RefreshCommands();
                var recovery = await Task.Run(StateSnapshotService.InspectRecovery);
                if (recovery.Error != null || recovery.Operations.Any(o => o.Stage != Core.Recovery.RecoveryStage.Restored))
                {
                    UpdateDashboardStatus(recovery.Description);
                    AppendAgentLog(recovery.Description);
                }
            }
            catch (Exception ex)
            {
                ErrorRouter.Report("MainWindow", "Loaded", ex);
                AppendAgentLog($"Startup recovery inspection failed: {ex.Message}");
            }
        }

        public void SetFullscreenAgent(bool enabled)
        {
            MutationAvailability.RequireMigrated();
            LastFullscreenAgentError = null;
            if (enabled)
            {
                IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                _fullscreenAgent.Start(hwnd);
                IsFullscreenAgentRunning = _fullscreenAgent.IsActive;
                if (IsFullscreenAgentRunning)
                {
                    AppendAgentLog("Fullscreen Priority Agent enabled.");
                }
                else
                {
                    LastFullscreenAgentError = _fullscreenAgent.LastStartFailureReason ?? "Fullscreen Priority Agent could not attach foreground window hook.";
                    AppendAgentLog($"Fullscreen Priority Agent blocked: {LastFullscreenAgentError}");
                    UpdateDashboardStatus(LastFullscreenAgentError);
                }
            }
            else
            {
                _fullscreenAgent.Dispose();
                IsFullscreenAgentRunning = false;
                AppendAgentLog("Fullscreen Priority Agent stopped.");
            }
        }

        public async Task SetAutoGameAgentAsync(bool enabled)
        {
            MutationAvailability.RequireMigrated();
            bool ok = enabled
                ? await ApplyTweakAsync("Auto-Game Detector")
                : await RevertTweakAsync("Auto-Game Detector");
            if (ok)
                AppendAgentLog(enabled
                    ? "Auto-Game Detector enabled (AllowAutoGameMode=1)."
                    : "Auto-Game Detector set to idle.");
        }

        public async Task SetNetworkGuardAgentAsync(bool enabled)
        {
            MutationAvailability.RequireMigrated();
            bool ok = enabled
                ? await ApplyTweakAsync(NetworkGuardTweak)
                : await RevertTweakAsync(NetworkGuardTweak);
            if (ok)
            {
                _networkGuardEnabledHere = enabled;
                SyncScheduledMaintenance();
            }
        }

        // Maintenance deletes old temp files, so it runs only when Network Guard was turned on in Zero Inertia,
        // not when Windows or another tool set the same policy.
        private void SyncScheduledMaintenance()
        {
            if (TweakLoader.IsLoading) return;
            bool shouldRun = IsNetworkGuardAgentRunning && (_networkGuardEnabledHere ||
                TweakRegistry.RegisteredTweaks.Any(t => t.Name == NetworkGuardTweak && HasRecord(t)));
            if (shouldRun == _scheduledMaintenance.IsRunning) return;

            if (shouldRun) _scheduledMaintenance.Start();
            else _scheduledMaintenance.Stop();
            AppendAgentLog(shouldRun ? "Scheduled maintenance started." : "Scheduled maintenance stopped.");
        }

        private static bool HasRecord(ITweakAction tweak)
        {
            try { return tweak.HasRecordedState; }
            catch (Exception ex)
            {
                ErrorRouter.Report("MainWindow", $"RecordedState:{tweak.Name}", ex);
                return false;
            }
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;

            int trueValue = 1;
            DwmSetWindowAttribute(hwnd, 20, ref trueValue, sizeof(int));

            var surface = ((SolidColorBrush)FindResource("BgPrimary")).Color;
            int color = surface.R | (surface.G << 8) | (surface.B << 16);
            DwmSetWindowAttribute(hwnd, 35, ref color, sizeof(int));
        }

        private async void Timer_Tick(object? sender, EventArgs e)
        {
            RefreshTelemetryViews();
            if (_isTimerTicking) return;
            _isTimerTicking = true;
            try
            {
                await _dashboardViewModel.SampleAsync();
                await _trayHud.SampleHardwareIfDueAsync(ViewHost.Content is OverlayView);
                RefreshTelemetryViews();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Telemetry Timer_Tick error: {ex.Message}");
            }
            finally
            {
                _isTimerTicking = false;
            }
        }

        private void RefreshTelemetryViews()
        {
            if (ViewHost.Content is DashboardView dashboard)
                dashboard.UpdateTelemetrySnapshot(_dashboardViewModel.Current, _dashboardViewModel.CpuHistory,
                    _dashboardViewModel.MemHistory, _dashboardViewModel.DiskHistory, _dashboardViewModel.NetHistory,
                    _dashboardViewModel.HistoryCount);
            if (ViewHost.Content is OverlayView overlayView)
            {
                overlayView.UpdateLiveTelemetry(_dashboardViewModel.Current);
                overlayView.UpdateLiveHardware(_trayHud.LastHardwareSnapshot);
            }
            _trayHud.PushTelemetryToHud(_dashboardViewModel.Current, _dashboardViewModel.CpuHistory,
                _dashboardViewModel.MemHistory, _dashboardViewModel.HistoryCount);
        }

        private bool _isClosed;

        private void RestoreFromTray()
        {
            if (_isClosed) return;
            Show();
            // Goes back to maximized when the window was maximized before.
            if (WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(this);
            Activate();
            _trayHud.SetTrayVisible(false);
            if (!_timer.IsEnabled) _timer.Start();
            _trayHud.EnsureFpsTimerIfHudEnabled();
        }

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2) MaximizeBtn_Click(sender, e);
            else if (e.ChangedButton == MouseButton.Left && e.ButtonState == MouseButtonState.Pressed) DragMove();
        }

        private void MinimizeBtn_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

        internal MiniHudWindow MiniHud => _trayHud.HudWindow;
        public bool IsMiniHudVisible => _trayHud.IsHudVisible;
        public FpsSnapshot GetCurrentFpsSnapshot() => _trayHud.GetCurrentFpsSnapshot();
        public TelemetrySnapshot GetCurrentTelemetrySnapshot() => _dashboardViewModel.Current;
        public OverlayHardwareSnapshot GetCurrentHardwareSnapshot() => _trayHud.LastHardwareSnapshot;
        public void ApplyOverlaySettings() => _trayHud.ApplyOverlaySettings();
        public void ToggleMiniHud(bool show) => _trayHud.ToggleMiniHud(show);

        public bool ToggleMiniHudFromShell()
        {
            bool next = _trayHud.ToggleMiniHudFromShell();
            ShowToast(next ? "In-Game FPS HUD enabled" : "In-Game FPS HUD hidden");
            return next;
        }

        private void CommandPaletteBtn_Click(object sender, RoutedEventArgs e) => ShowCommandPalette();

        protected override void OnStateChanged(EventArgs e)
        {
            base.OnStateChanged(e);
            if (WindowState == WindowState.Maximized)
            {
                MaxHeight = SystemParameters.WorkArea.Height;
                MaxWidth = SystemParameters.WorkArea.Width;
                if (MaximizeIconPath != null && TryFindResource("Icon.Restore") is Geometry restoreGeom)
                    MaximizeIconPath.Data = restoreGeom;
            }
            else
            {
                MaxHeight = double.PositiveInfinity;
                MaxWidth = double.PositiveInfinity;
                if (MaximizeIconPath != null && TryFindResource("Icon.Maximize") is Geometry maxGeom)
                    MaximizeIconPath.Data = maxGeom;
            }

            if (WindowState == WindowState.Minimized)
            {
                if (!_trayHud.IsHudVisible) _timer.Stop();
            }
            else if (!_timer.IsEnabled)
            {
                _timer.Start();
            }
        }

        private void MaximizeBtn_Click(object sender, RoutedEventArgs e)
            => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            if (!_isExplicitExit && UserSettings.Current.MinimizeToTray)
            {
                e.Cancel = true;
                Hide();
                if (!_trayHud.IsHudVisible) _timer.Stop();
                _trayHud.SetTrayVisible(true);
                return;
            }

            // Startup probes only read, so they never hold up closing.
            if (OperationGate.IsBusy && !TweakLoader.IsLoading)
            {
                e.Cancel = true;
                _closeWhenIdle = true;
                // A window cannot be shown while it handles its own closing.
                if (!IsVisible) _ = Dispatcher.InvokeAsync(RestoreFromTray);
                UpdateDashboardStatus($"{OperationGate.CurrentName} is still running. Zero Inertia will close when it finishes.");
                return;
            }
            base.OnClosing(e);
        }

        private void CloseBtn_Click(object sender, RoutedEventArgs e) => Close();

        protected override void OnClosed(EventArgs e)
        {
            _isClosed = true;
            _timer.Stop();
            OperationGate.Changed -= OnOperationGateChanged;
            App.ShowRequested -= RestoreFromTray;
            _dashboardViewModel.Dispose();
            FullscreenPriorityAgent.FullscreenStateChanged -= OnFullscreenStateChanged;
            _fullscreenAgent.Dispose();
            _scheduledMaintenance.Dispose();
            _trayHud.Dispose();
            base.OnClosed(e);
        }

        public void RefreshTheme()
        {
            _trayHud.ApplyTheme();
            var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (handle != IntPtr.Zero)
            {
                var surface = ((SolidColorBrush)FindResource("BgPrimary")).Color;
                int color = surface.R | (surface.G << 8) | (surface.B << 16);
                DwmSetWindowAttribute(handle, 35, ref color, sizeof(int));
            }
            foreach (var cached in _viewCache.Values)
            {
                switch (cached)
                {
                    case DashboardView dv:
                        dv.SyncToggleStates();
                        break;
                    case SettingsView sv:
                        sv.SyncSettingsState();
                        break;
                    case OverlayView ov:
                        ov.SyncOverlayState();
                        break;
                    case DebloaterView dbv:
                        dbv.SyncButtonStates();
                        break;
                    case PackageManagerView pmv:
                        pmv.RefreshThemeBrushes();
                        break;
                    case AgentControlView acv:
                        acv.RefreshThemeBrushes();
                        break;
                }
            }
        }

        private void Nav_Checked(object sender, RoutedEventArgs e)
        {
            if (_isSyncingNav) return;
            if (sender is RadioButton rb && rb.Tag is string viewName)
                NavigateTo(viewName);
        }

        internal void NavigateTo(string viewName)
        {
            if (ViewHost == null) return;

            if (NavStack != null)
            {
                _isSyncingNav = true;
                try
                {
                    foreach (var child in NavStack.Children)
                    {
                        if (child is RadioButton rb && rb.Tag is string tag)
                            rb.IsChecked = string.Equals(tag, viewName, StringComparison.OrdinalIgnoreCase);
                    }
                }
                finally { _isSyncingNav = false; }
            }

            if (_viewCache.TryGetValue(viewName, out var cachedView))
            {
                ViewHost.Content = cachedView;
                if (cachedView is DebloaterView dbv) dbv.SyncButtonStates();
                else if (cachedView is SettingsView sv) sv.SyncSettingsState();
                (cachedView as IOperationGateAware)?.OnOperationGateChanged();
                return;
            }

            UserControl newView = viewName switch
            {
                "Dashboard" => new DashboardView(),
                "Debloat" => new DebloaterView(),
                "Packages" => new PackageManagerView(),
                "Network" => new NetworkView(),
                "Agents" => new AgentControlView(),
                "Settings" => new SettingsView(),
                "DeepPurge" => new DeepPurgeView(),
                "Overlay" => new OverlayView(),
                _ => new DashboardView()
            };

            _viewCache[viewName] = newView;
            ViewHost.Content = newView;
            (newView as IOperationGateAware)?.OnOperationGateChanged();
        }

        public Task<bool> ApplyTweakAsync(string tweakName) => _tweakController.ExecuteTweakAsync(tweakName, restore: false);
        public Task<bool> RevertTweakAsync(string tweakName) => _tweakController.ExecuteTweakAsync(tweakName, restore: true);
        public Task<TweakRunOutcome> RevertTweakWithOutcomeAsync(string tweakName) => _tweakController.ExecuteTweakWithOutcomeAsync(tweakName, restore: true);

        public Task<(int Applied, int Skipped, int Failed, string Summary)> ApplyTweakBatchAsync(string batchTitle, IReadOnlyList<string> actionIds)
            => _tweakController.ApplyTweakBatchAsync(batchTitle, actionIds);


        public void ApplyTweak(string tweakName) => _ = RunFireAndForgetTweakAsync(tweakName, revert: false);
        public void RevertTweak(string tweakName) => _ = RunFireAndForgetTweakAsync(tweakName, revert: true);

        private async Task RunFireAndForgetTweakAsync(string tweakName, bool revert)
        {
            try
            {
                _ = revert ? await RevertTweakAsync(tweakName) : await ApplyTweakAsync(tweakName);
            }
            catch (Exception ex)
            {
                ErrorRouter.Report("MainWindow", $"{(revert ? "Revert" : "Apply")}:{tweakName}", ex);
                UpdateDashboardStatus($"{tweakName} failed: {ex.Message}");
            }
        }

        public void SyncAllTweakViews()
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.Invoke(SyncAllTweakViews);
                return;
            }
            if (_viewCache.TryGetValue("Dashboard", out var dView) && dView is DashboardView dv)
            {
                dv.SyncToggleStates();
                dv.SyncOverlayQuickButton();
            }
            if (_viewCache.TryGetValue("Debloat", out var dbView) && dbView is DebloaterView dbv)
                dbv.SyncButtonStates();
            if (_viewCache.TryGetValue("Settings", out var sView) && sView is SettingsView sv)
                sv.SyncSettingsState();
            if (_viewCache.TryGetValue("Agents", out var aView) && aView is AgentControlView acv)
                acv.SyncAgentStates();
            SyncScheduledMaintenance();
        }

        public async void ShowToast(string message)
        {
            try
            {
                if (!Dispatcher.CheckAccess())
                {
                    _ = Dispatcher.InvokeAsync(() => ShowToast(message));
                    return;
                }
                if (ToastBanner == null || ToastMessageText == null) return;
                int currentGen = ++_toastGeneration;
                ToastMessageText.Text = message;
                ToastBanner.Visibility = Visibility.Visible;
                await Task.Delay(2600);
                if (_toastGeneration == currentGen)
                    ToastBanner.Visibility = Visibility.Collapsed;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"ShowToast warning: {ex.Message}");
            }
        }

        // ── UPDATE NOTICE ────────────────────────────────────────────

        private Uri? _updatePage;

        /// <summary>Asks once whether to look for updates; after a yes, looks at most once a day.</summary>
        internal async Task StartUpdateChecksAsync()
        {
            try
            {
                if (UserSettings.Current.CheckForUpdates is not { } allowed)
                {
                    ShowUpdateNotice(
                        "Look for a new version once a day? Zero Inertia asks GitHub when it opens. GitHub sees your IP address and app version, as with any website visit.",
                        "YES", "NO THANKS", page: null);
                    return;
                }

                // The answer may also come from Settings while the question is still shown.
                if (_updatePage == null) UpdateNotice.Visibility = Visibility.Collapsed;
                if (allowed && AppUpdateService.IsCheckDue(UserSettings.Current.LastUpdateCheckUtc, DateTime.UtcNow))
                    await CheckForUpdatesAsync();
            }
            catch (Exception ex)
            {
                ErrorRouter.Report("MainWindow", "UpdateCheck", ex);
            }
        }

        internal async Task<UpdateCheckResult> CheckForUpdatesAsync()
        {
            var result = await AppUpdateService.CheckAsync();
            // A failed check is tried again the next time the app opens.
            if (result.Status != UpdateCheckStatus.Failed)
            {
                UserSettings.Current.LastUpdateCheckUtc = DateTime.UtcNow;
                UserSettings.Save();
            }
            AppendAgentLog($"Update check: {result.Message}");
            ShowUpdateResult(result);
            return result;
        }

        internal void ShowUpdateResult(UpdateCheckResult result)
        {
            if (result.Page != null) ShowUpdateNotice(result.Message, "DOWNLOAD", "LATER", result.Page);
        }

        private void ShowUpdateNotice(string text, string yes, string no, Uri? page)
        {
            _updatePage = page;
            UpdateNoticeText.Text = text;
            UpdateNoticeYesBtn.Content = yes;
            UpdateNoticeNoBtn.Content = no;
            System.Windows.Automation.AutomationProperties.SetName(UpdateNoticeYesBtn, page == null ? "Look for updates once a day" : "Open the download page");
            System.Windows.Automation.AutomationProperties.SetName(UpdateNoticeNoBtn, page == null ? "Do not look for updates" : "Hide the update notice for now");
            UpdateNotice.Visibility = Visibility.Visible;
        }

        private void UpdateNoticeYes_Click(object sender, RoutedEventArgs e)
        {
            if (_updatePage is not { } page)
            {
                AnswerUpdateQuestion(true);
                return;
            }

            try
            {
                LinkOpener.Open(page);
                HideUpdateNotice();
            }
            catch (Exception ex)
            {
                ErrorRouter.Report("MainWindow", "OpenDownloadPage", ex);
                ReportDialog.ShowDialog("Download Page", $"The page could not be opened. Open this address in your browser:\n{page}");
            }
        }

        private void UpdateNoticeNo_Click(object sender, RoutedEventArgs e)
        {
            if (_updatePage == null) AnswerUpdateQuestion(false);
            else HideUpdateNotice();
        }

        private void HideUpdateNotice()
        {
            _updatePage = null;
            UpdateNotice.Visibility = Visibility.Collapsed;
        }

        private void AnswerUpdateQuestion(bool allowed)
        {
            UserSettings.Current.CheckForUpdates = allowed;
            UserSettings.Save();
            if (_viewCache.TryGetValue("Settings", out var view) && view is SettingsView settings) settings.SyncSettingsState();
            ShowToast(UserSettings.PersistenceWarning ?? (allowed ? "Daily update check is on" : "Daily update check is off. You can change this in Settings."));
            _ = StartUpdateChecksAsync();
        }

        private void UpdateDashboardStatus(string status)
        {
            if (!Dispatcher.CheckAccess())
            {
                _ = Dispatcher.InvokeAsync(() => UpdateDashboardStatus(status));
                return;
            }
            if (StatusBarText != null) StatusBarText.Text = status;
            if (StatusBarTimeText != null) StatusBarTimeText.Text = DateTime.Now.ToString("HH:mm:ss");
            ShowToast(status);

            if (_viewCache.TryGetValue("Dashboard", out var view) && view is DashboardView dashboard)
            {
                dashboard.SetStatusMessage(status);
                dashboard.SyncToggleStates();
            }
        }

        // ── DASHBOARD CORE PROFILES & QUICK ACTIONS ──────────────────

        public Task ToggleGameModeAsync()
            => _tweakController.ToggleNamedTweakAsync("Game Mode", "Game Mode Enabled", "Game Mode Disabled", "Game Mode");

        public async Task ToggleAutoGameDetectAsync()
        {
            try
            {
                bool isCurrentlyOn = TweakRegistry.TweakStates.TryGetValue("Auto-Game Detector", out bool s) && s;
                await SetAutoGameAgentAsync(!isCurrentlyOn);
            }
            catch (Exception ex)
            {
                ErrorRouter.Report("MainWindow", "ToggleAutoGameDetect", ex);
                UpdateDashboardStatus($"Auto-Detect Games unavailable: {ex.Message}");
            }
        }

        public Task ToggleTimerResolutionAsync()
            => _tweakController.ToggleNamedTweakAsync("High Precision Timer (0.5ms)", "0.5 ms timer on for Zero Inertia", "0.5 ms timer off", "0.5 ms timer");

        public async Task ToggleNetworkGuardAsync()
        {
            try
            {
                bool isCurrentlyOn = TweakRegistry.TweakStates.TryGetValue(NetworkGuardTweak, out bool s) && s;
                await SetNetworkGuardAgentAsync(!isCurrentlyOn);
            }
            catch (Exception ex)
            {
                ErrorRouter.Report("MainWindow", "ToggleNetworkGuard", ex);
                UpdateDashboardStatus($"Network Guard unavailable: {ex.Message}");
            }
        }

        public Task ApplyGamingProfileAsync()
            => _tweakController.RunProfileSafeAsync("ApplyGamingProfile", "Gaming Profile", "Profile Active: Gaming (Max FPS & Low Latency)",
                ("Game Mode", false), ("Ultimate Performance Plan", false), ("Disable USB Selective Suspend", false), ("Disable Sticky Keys", false));

        public Task ApplyStreamingProfileAsync()
            => _tweakController.RunProfileSafeAsync("ApplyStreamingProfile", "Streaming Profile", "Profile Active: Streaming (Audio Priority & QoS)",
                ("Game Mode", false), ("Audio Service High Priority", false), ("Gaming QoS Traffic Shaping", false));

        public Task ApplyBatteryProfileAsync()
            => _tweakController.RunProfileSafeAsync("ApplyBatteryProfile", "Battery Saver Profile", "Profile Active: Battery Saver (Eco Power State)",
                ("Ultimate Performance Plan", true), ("High Precision Timer (0.5ms)", true), ("Edge Background Killer", false));

        public Task ApplySilentProfileAsync()
            => _tweakController.RunProfileSafeAsync("ApplySilentProfile", "Silent Workstation Profile", "Profile Active: Silent Workstation",
                ("Ultimate Performance Plan", true), ("Disable Taskbar Clutter", false), ("Edge Background Killer", false));

        public Task DisableTelemetryAsync()
            => _tweakController.RunNamedActionAsync("Disable Telemetry Service", null, "Disable Telemetry");

        public Task FlushNetworkAsync()
            => _tweakController.RunNamedActionAsync("Flush Network Cache", "DNS and ARP caches cleared", "Flush Network");

        public Task PurgeCachesAsync()
            => _tweakController.RunNamedActionAsync("Purge Temp Caches", "Old temp files deleted. Files in use were skipped.", "Purge Caches");

        public Task<RevertAllResult> RevertAllAppliedTweaksAsync()
            => _tweakController.RevertAllAppliedTweaksAsync();

        public async Task RestoreDefaultsAsync()
        {
            try
            {
                var result = await _tweakController.RevertAllAppliedTweaksAsync();
                if (result.Outcome is RevertAllOutcome.Completed or RevertAllOutcome.NothingToRevert)
                    ReportDialog.ShowDialog("Restore Defaults", result.Summary);
            }
            catch (Exception ex)
            {
                ErrorRouter.Report("MainWindow", "RestoreDefaults", ex);
                UpdateDashboardStatus($"Restore Defaults unavailable: {ex.Message}");
            }
        }

        // ── KEYBOARD NAVIGATION & COMMAND PALETTE ────────────────────

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            bool paletteOpen = CommandPaletteOverlay.Visibility == Visibility.Visible;
            if ((e.Key == Key.K || e.Key == Key.P) && ShortcutKeys.IsCtrlOnly(Keyboard.Modifiers))
            {
                if (paletteOpen) HideCommandPalette();
                else ShowCommandPalette();
                e.Handled = true;
            }
            else if (!paletteOpen && e.Key == Key.O && ShortcutKeys.IsCtrlShiftOnly(Keyboard.Modifiers))
            {
                ToggleMiniHudFromShell();
                e.Handled = true;
            }
            else if (paletteOpen && e.Key == Key.Escape)
            {
                HideCommandPalette();
                e.Handled = true;
            }
            else if (!paletteOpen && ShortcutKeys.IsCtrlOnly(Keyboard.Modifiers))
            {
                string? targetView = e.Key switch
                {
                    Key.D1 => "Dashboard",
                    Key.D2 => "Debloat",
                    Key.D3 => "Packages",
                    Key.D4 => "Network",
                    Key.D5 => "Agents",
                    Key.D6 => "DeepPurge",
                    Key.D7 => "Overlay",
                    Key.D8 => "Settings",
                    _ => null
                };
                if (targetView != null)
                {
                    NavigateTo(targetView);
                    e.Handled = true;
                }
            }
        }

        private void ShowCommandPalette()
        {
            _previousCommandFocus = Keyboard.FocusedElement;
            CommandPaletteOverlay.Visibility = Visibility.Visible;
            CommandPalette.FocusSearchBox();
        }

        private void HideCommandPalette()
        {
            CommandPaletteOverlay.Visibility = Visibility.Collapsed;
            if (_previousCommandFocus is UIElement el && el.Focusable) el.Focus();
            _previousCommandFocus = null;
        }

        private void CommandPalette_CloseRequested(object? sender, EventArgs e) => HideCommandPalette();

        private void CommandPaletteOverlay_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.OriginalSource == CommandPaletteOverlay) HideCommandPalette();
        }
    }
}
