using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using SystemOptimizer.Components;
using SystemOptimizer.Core;
using SystemOptimizer.Services;
using SystemOptimizer.ViewModels;

namespace SystemOptimizer.Views;

public partial class DashboardView : UserControl, IOperationGateAware
{
    private string _activeMetric = "CPU";
    private double[]? _lastCpuHist;
    private double[]? _lastMemHist;
    private double[]? _lastDiskHist;
    private double[]? _lastNetHist;
    private int _lastHistoryCount;
    private bool _isActionBusy;
    private int _boostAnimGeneration;
    
    public DashboardView()
    {
        InitializeComponent();
        SparklineCanvas.SizeChanged += (_, _) => RenderActiveSparkline();
        PopulateSystemSummary();
        UpdateActiveLineStyling();
        Loaded += (_, _) =>
        {
            SyncToggleStates();
            SyncOverlayQuickButton();
        };
    }

    private void PopulateSystemSummary()
    {
        bool elevated = false;
        try { elevated = ElevationManager.IsElevated(); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"SystemSummary elevation check: {ex.Message}"); }

        string arch = Environment.Is64BitOperatingSystem ? "x64" : "x86";
        string priv = elevated ? "Admin" : "Standard";
        SystemSummaryText.Text = $"Win {Environment.OSVersion.Version.Build} ({arch}) · {Environment.ProcessorCount} threads · {priv}";
    }

    public void SyncOverlayQuickButton()
    {
        bool visible = Window.GetWindow(this) is MainWindow mw ? mw.IsMiniHudVisible : UserSettings.Current.MiniHudEnabled;
        if (ToggleHudQuickText != null)
            ToggleHudQuickText.Text = visible ? "HIDE FPS HUD" : "SHOW FPS HUD";
    }

    private void ToggleHudQuick_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow mw)
        {
            mw.ToggleMiniHudFromShell();
            SyncOverlayQuickButton();
        }
    }

    private void OpenOverlay_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow window) window.NavigateTo("Overlay");
    }

    private void OpenSystemTweaks_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow window) window.NavigateTo("Debloat");
    }

    private void OpenPackages_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow window) window.NavigateTo("Packages");
    }

    private void OpenNetwork_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow window) window.NavigateTo("Network");
    }

    public void SyncToggleStates()
    {
        GameModeToggle.IsChecked = TweakRegistry.TweakStates.TryGetValue("Game Mode", out bool gm) && gm;
        AutoGameToggle.IsChecked = TweakRegistry.TweakStates.TryGetValue("Auto-Game Detector", out bool ag) && ag;
        TimerToggle.IsChecked = TweakRegistry.TweakStates.TryGetValue("High Precision Timer (0.5ms)", out bool tm) && tm;
        NetworkToggle.IsChecked = TweakRegistry.TweakStates.TryGetValue("Network Bandwidth Guard", out bool ng) && ng;
        UpdateActiveLineStyling();
    }

    public void UpdateTelemetrySnapshot(TelemetrySnapshot snapshot, double[] cpuHist, double[] memHist,
        double[] diskHist, double[] netHist, int count)
    {
        var now = DateTimeOffset.UtcNow;
        UpdateTelemetry(snapshot.Cpu.Value ?? double.NaN, snapshot.RamUsedGb, snapshot.RamTotalGb,
            snapshot.Disk.Value ?? double.NaN, snapshot.Network.Value ?? double.NaN,
            cpuHist, memHist, diskHist, netHist, count);
        CpuValue.Text = snapshot.Cpu.Display("%", now);
        MemValue.Text = snapshot.MemoryDisplay(now);
        DiskValue.Text = snapshot.Disk.Display("%", now);
        NetValue.Text = snapshot.Network.Display(" Mbps", now);
        CpuCard.ToolTip = snapshot.Cpu.Describe(now);
        MemCard.ToolTip = snapshot.Memory.Describe(now);
        DiskCard.ToolTip = snapshot.Disk.Describe(now);
        NetCard.ToolTip = snapshot.Network.Describe(now);
        SampleStatusText.Text = "CPU · " + snapshot.Cpu.Describe(now) + "\nRAM · " + snapshot.Memory.Describe(now) +
            "\nDisk · " + snapshot.Disk.Describe(now) + "\nNetwork · " + snapshot.Network.Describe(now);
    }

    public void UpdateTelemetry(
        double cpuUsage, double ramUsedGB, double ramTotalGB, double diskUsagePct, double netThroughputMbps,
        double[] cpuHist, double[] memHist, double[] diskHist, double[] netHist, int count)
    {
        CpuValue.Text = double.IsFinite(cpuUsage) ? $"{cpuUsage:F1}%" : "Unavailable";
        MemValue.Text = double.IsFinite(ramUsedGB) && double.IsFinite(ramTotalGB) ? $"{ramUsedGB:F1} / {ramTotalGB:F1} GB" : "Unavailable";
        DiskValue.Text = double.IsFinite(diskUsagePct) ? $"{diskUsagePct:F1}%" : "Unavailable";
        NetValue.Text = double.IsFinite(netThroughputMbps) ? $"{netThroughputMbps:F1} Mbps" : "Unavailable";

        _lastCpuHist = cpuHist;
        _lastMemHist = memHist;
        _lastDiskHist = diskHist;
        _lastNetHist = netHist;
        _lastHistoryCount = count;

        RenderActiveSparkline();

        TimeSpan uptime = TimeSpan.FromMilliseconds(Environment.TickCount64);
        UptimeText.Text = $"UPTIME: {(int)uptime.TotalHours}h {uptime.Minutes}m";
    }

    public void SetStatusMessage(string message)
    {
        Dispatcher.InvokeAsync(() =>
        {
            StatusText.Text = message;
        });
    }

    private void RenderActiveSparkline()
    {
        if (_lastHistoryCount <= 0)
        {
            string unit = _activeMetric == "NET" ? " Mbps" : "%";
            GraphMaxLabel.Text = _activeMetric == "NET" ? $"10.0{unit}" : $"100{unit}";
            GraphMinLabel.Text = $"0{unit}";
            return;
        }

        double canvasWidth = SparklineCanvas.ActualWidth > 0 ? SparklineCanvas.ActualWidth : 600;
        double canvasHeight = SparklineCanvas.ActualHeight > 0 ? SparklineCanvas.ActualHeight : 60;

        double activeMin = 0;
        double activeMax = 100;
        string suffix = "%";

        switch (_activeMetric)
        {
            case "CPU":
                if (_lastCpuHist != null)
                {
                    CpuLine.Points = BuildPolylinePoints(_lastCpuHist, _lastHistoryCount, canvasWidth, canvasHeight, out activeMin, out activeMax);
                    CpuArea.Points = BuildPolygonPoints(CpuLine.Points, canvasWidth, canvasHeight);
                }
                break;
            case "MEM":
                if (_lastMemHist != null)
                {
                    MemLine.Points = BuildPolylinePoints(_lastMemHist, _lastHistoryCount, canvasWidth, canvasHeight, out activeMin, out activeMax);
                    MemArea.Points = BuildPolygonPoints(MemLine.Points, canvasWidth, canvasHeight);
                }
                break;
            case "DISK":
                if (_lastDiskHist != null)
                {
                    DiskLine.Points = BuildPolylinePoints(_lastDiskHist, _lastHistoryCount, canvasWidth, canvasHeight, out activeMin, out activeMax);
                    DiskArea.Points = BuildPolygonPoints(DiskLine.Points, canvasWidth, canvasHeight);
                }
                break;
            case "NET":
                suffix = " Mbps";
                if (_lastNetHist != null)
                {
                    NetLine.Points = BuildPolylinePoints(_lastNetHist, _lastHistoryCount, canvasWidth, canvasHeight, out activeMin, out activeMax);
                    NetArea.Points = BuildPolygonPoints(NetLine.Points, canvasWidth, canvasHeight);
                }
                break;
        }

        if (activeMax - activeMin < 1.0)
        {
            activeMax += 0.5;
            activeMin = Math.Max(0, activeMin - 0.5);
        }

        GraphMaxLabel.Text = $"{activeMax:F1}{suffix}";
        GraphMinLabel.Text = $"{activeMin:F1}{suffix}";
    }

    private static PointCollection BuildPolylinePoints(double[] history, int count, double width, double height, out double outMin, out double outMax)
    {
        // Show only the latest uninterrupted valid run; never plot missing samples as zero or bridge gaps.
        count = Math.Min(count, history.Length);
        int start = count;
        while (start > 0 && double.IsFinite(history[start - 1])) start--;
        history = history[start..count];
        count = history.Length;
        var points = new PointCollection(count);
        outMin = 0;
        outMax = 100;

        if (history == null || count == 0)
        {
            return points;
        }

        int maxPoints = 60;
        double step = width / (maxPoints - 1);

        outMin = history[0];
        outMax = history[0];
        for (int j = 1; j < count; j++)
        {
            double v = history[j];
            if (v < outMin) outMin = v;
            if (v > outMax) outMax = v;
        }

        double range = outMax - outMin;
        double minRange = 25.0; 
        
        if (range < minRange)
        {
            range = minRange;
        }
        else
        {
            range = range * 1.2;
        }
        
        double mid = (outMax + outMin) / 2.0;
        double graphMin = Math.Max(0, mid - (range / 2.0));
        double graphMax = graphMin + range;

        if (graphMax > 100.0 && outMax <= 100.0)
        {
             graphMax = 100.0;
             graphMin = Math.Max(0, graphMax - range);
        }

        // Report actual Y-axis bounds so GraphMinLabel/GraphMaxLabel match plotted coordinates
        outMin = graphMin;
        outMax = graphMax;

        double graphRange = Math.Max(0.001, graphMax - graphMin);
        double startX = width - ((count - 1) * step);

        for (int i = 0; i < count; i++)
        {
            double v = history[i];
            double x = startX + (i * step);
            double normalized = Math.Clamp((v - graphMin) / graphRange, 0.0, 1.0);
            double y = height - (normalized * height);
            points.Add(new Point(x, y));
        }

        return points;
    }

    private static PointCollection BuildPolygonPoints(PointCollection linePoints, double width, double height)
    {
        var points = new PointCollection(linePoints.Count + 2);
        foreach (var pt in linePoints) points.Add(pt);
        if (points.Count > 0)
        {
            points.Add(new Point(linePoints[linePoints.Count - 1].X, height));
            points.Add(new Point(linePoints[0].X, height));
        }
        return points;
    }

    private void MetricCard_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string tag)
        {
            fe.Focus();
            _activeMetric = tag;
            UpdateActiveLineStyling();
            RenderActiveSparkline();
        }
    }

    private void MetricCard_KeyDown(object sender, KeyEventArgs e)
    {
        if ((e.Key == Key.Enter || e.Key == Key.Space) && sender is FrameworkElement fe && fe.Tag is string tag)
        {
            _activeMetric = tag;
            UpdateActiveLineStyling();
            RenderActiveSparkline();
            e.Handled = true;
        }
    }

    private void MetricCard_MouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is Border card)
        {
            UpdateSingleCardStyle(card);
        }
    }

    private void MetricCard_MouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is Border card)
        {
            UpdateSingleCardStyle(card);
        }
    }

    private void MetricCard_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is Border card)
        {
            UpdateSingleCardStyle(card);
        }
    }

    private void MetricCard_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is Border card)
        {
            UpdateSingleCardStyle(card);
        }
    }

    private void UpdateSingleCardStyle(Border card)
    {
        string tag = card.Tag as string ?? "";
        bool isActive = string.Equals(_activeMetric, tag, StringComparison.OrdinalIgnoreCase);

        card.SetResourceReference(Border.BackgroundProperty, (isActive || card.IsMouseOver) ? "BgHover" : "BgTertiary");

        if (isActive || card.IsKeyboardFocused)
            card.SetResourceReference(Border.BorderBrushProperty, "AccentPrimary");
        else if (card.IsMouseOver)
            card.SetResourceReference(Border.BorderBrushProperty, "BorderMuted");
        else
            card.SetResourceReference(Border.BorderBrushProperty, "BorderSubtle");
    }

    private void UpdateActiveLineStyling()
    {
        CpuLine.Visibility = _activeMetric == "CPU" ? Visibility.Visible : Visibility.Hidden;
        CpuArea.Visibility = _activeMetric == "CPU" ? Visibility.Visible : Visibility.Hidden;
        
        MemLine.Visibility = _activeMetric == "MEM" ? Visibility.Visible : Visibility.Hidden;
        MemArea.Visibility = _activeMetric == "MEM" ? Visibility.Visible : Visibility.Hidden;
        
        DiskLine.Visibility = _activeMetric == "DISK" ? Visibility.Visible : Visibility.Hidden;
        DiskArea.Visibility = _activeMetric == "DISK" ? Visibility.Visible : Visibility.Hidden;
        
        NetLine.Visibility = _activeMetric == "NET" ? Visibility.Visible : Visibility.Hidden;
        NetArea.Visibility = _activeMetric == "NET" ? Visibility.Visible : Visibility.Hidden;

        if (ActiveGraphLabel != null)
        {
            ActiveGraphLabel.Text = _activeMetric switch
            {
                "MEM" => "LIVE GRAPH · MEMORY USAGE",
                "DISK" => "LIVE GRAPH · DISK ACTIVITY",
                "NET" => "LIVE GRAPH · NETWORK THROUGHPUT",
                _ => "LIVE GRAPH · CPU UTILIZATION"
            };
        }

        UpdateSingleCardStyle(CpuCard);
        UpdateSingleCardStyle(MemCard);
        UpdateSingleCardStyle(DiskCard);
        UpdateSingleCardStyle(NetCard);
    }

    void IOperationGateAware.OnOperationGateChanged() => SetQuickActionsEnabled(!_isActionBusy);

    private void SetQuickActionsEnabled(bool requested)
    {
        bool enabled = requested && !OperationGate.IsBusy;
        GameModeToggle.IsEnabled = enabled;
        AutoGameToggle.IsEnabled = enabled;
        TimerToggle.IsEnabled = enabled;
        NetworkToggle.IsEnabled = enabled;
        ProfileGamingBtn.IsEnabled = enabled;
        ProfileStreamingBtn.IsEnabled = enabled;
        ProfileBatteryBtn.IsEnabled = enabled;
        ProfileSilentBtn.IsEnabled = enabled;
        ActionTelemetryBtn.IsEnabled = enabled;
        ActionFlushNetBtn.IsEnabled = enabled;
        ActionSetPriorityBtn.IsEnabled = enabled;
        ActionPurgeCachesBtn.IsEnabled = enabled;
        ActionRestoreDefaultsBtn.IsEnabled = enabled;
        BoostBtn.IsEnabled = enabled;
    }

    private async Task RunDashboardActionAsync(Func<MainWindow, Task> action)
    {
        if (_isActionBusy || Window.GetWindow(this) is not MainWindow mw)
        {
            SyncToggleStates();
            return;
        }
        _isActionBusy = true;
        SetQuickActionsEnabled(false);
        try
        {
            await action(mw);
        }
        finally
        {
            _isActionBusy = false;
            SetQuickActionsEnabled(true);
            SyncToggleStates();
        }
    }

    private async void GameModeToggle_Click(object sender, RoutedEventArgs e)
        => await RunDashboardActionAsync(mw => mw.ToggleGameModeAsync());

    private async void AutoGameToggle_Click(object sender, RoutedEventArgs e)
        => await RunDashboardActionAsync(mw => mw.ToggleAutoGameDetectAsync());

    private async void TimerToggle_Click(object sender, RoutedEventArgs e)
        => await RunDashboardActionAsync(mw => mw.ToggleTimerResolutionAsync());

    private async void NetworkToggle_Click(object sender, RoutedEventArgs e)
        => await RunDashboardActionAsync(mw => mw.ToggleNetworkGuardAsync());

    private async void ProfileGaming_Click(object sender, RoutedEventArgs e)
        => await RunDashboardActionAsync(mw => mw.ApplyGamingProfileAsync());

    private async void ProfileStreaming_Click(object sender, RoutedEventArgs e)
        => await RunDashboardActionAsync(mw => mw.ApplyStreamingProfileAsync());

    private async void ProfileBattery_Click(object sender, RoutedEventArgs e)
        => await RunDashboardActionAsync(mw => mw.ApplyBatteryProfileAsync());

    private async void ProfileSilent_Click(object sender, RoutedEventArgs e)
        => await RunDashboardActionAsync(mw => mw.ApplySilentProfileAsync());

    private async void ActionTelemetry_Click(object sender, RoutedEventArgs e)
        => await RunDashboardActionAsync(mw => mw.DisableTelemetryAsync());

    private async void ActionFlushNet_Click(object sender, RoutedEventArgs e)
        => await RunDashboardActionAsync(mw => mw.FlushNetworkAsync());

    private async void ActionPurgeCaches_Click(object sender, RoutedEventArgs e)
        => await RunDashboardActionAsync(mw => mw.PurgeCachesAsync());

    private async void ActionRestoreDefaults_Click(object sender, RoutedEventArgs e)
        => await RunDashboardActionAsync(mw => mw.RestoreDefaultsAsync());

    private async void ActionSetPriority_Click(object sender, RoutedEventArgs e)
    {
        if (_isActionBusy) return;
        using var gate = OperationGate.TryEnter("Setting app priority");
        if (gate == null)
        {
            StatusText.Text = OperationGate.BusyMessage;
            return;
        }
        _isActionBusy = true;
        SetQuickActionsEnabled(false);
        StatusText.Text = "Looking for the app you were last using...";
        try
        {
            var target = await Task.Run(ActiveAppPriority.FindTarget);
            if (target == null)
            {
                StatusText.Text = "No open app was found. Open your game first, then try again.";
                return;
            }

            var result = await SafetyCore.ExecuteWithSafetyResultAsync(
                $"Set Priority: {target.ProcessName}",
                RiskTier.Advanced,
                $"Raise {target.ProcessName} ({target.Title}) to AboveNormal priority. Windows resets this when the app closes.",
                () => Task.Run(() => ActiveAppPriority.Raise(target)),
                requiresElevation: false,
                createBackup: false);

            StatusText.Text = result.Success
                ? $"{target.ProcessName} now runs at AboveNormal priority or higher."
                : result.Cancelled
                    ? "Set priority cancelled. Nothing was changed."
                    : $"The priority of {target.ProcessName} was not changed: {result.Error}";
            if (!result.Success && !result.Cancelled)
                ReportDialog.ShowDialog("Set Priority", StatusText.Text);
        }
        catch (Exception ex)
        {
            ErrorRouter.Report("DashboardView", "SetPriority", ex);
            StatusText.Text = "Set priority failed: " + ex.Message;
        }
        finally
        {
            _isActionBusy = false;
            SetQuickActionsEnabled(true);
        }
    }
    private void StartMemoryOptimizeAnimation()
    {
        BoostZapIcon.Visibility = Visibility.Collapsed;
        BoostCheckIcon.Visibility = Visibility.Collapsed;
        BoostSpinnerIcon.Visibility = Visibility.Visible;
        BoostBtnLabel.Text = "OPTIMIZING...";

        OptimizeMemoryCard.SetResourceReference(Border.BorderBrushProperty, "AccentPrimary");
        MemoryActionTitle.Text = "OPTIMIZING MEMORY";
        MemoryActionDesc.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        MemoryActionDesc.Text = "Trimming the working sets of background apps...";
        MemoryResultBadge.Visibility = Visibility.Collapsed;
        MemoryResultBadge.Opacity = 0;

        bool animate = SystemParameters.ClientAreaAnimation;
        if (animate)
        {
            var spin = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(650))
            {
                RepeatBehavior = RepeatBehavior.Forever
            };
            BoostSpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, spin);

            double cardWidth = OptimizeMemoryCard.ActualWidth > 0 ? OptimizeMemoryCard.ActualWidth : 760;
            MemorySweepBar.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 0.9, TimeSpan.FromMilliseconds(180)));
            var sweep = new DoubleAnimation(-220, cardWidth + 40, TimeSpan.FromMilliseconds(950))
            {
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
            };
            MemorySweepTransform.BeginAnimation(TranslateTransform.XProperty, sweep);

            MemoryProgressTrack.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 0.9, TimeSpan.FromMilliseconds(150)));
            var progress = new DoubleAnimation(0.05, 0.82, TimeSpan.FromMilliseconds(700))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            MemoryProgressScale.BeginAnimation(ScaleTransform.ScaleXProperty, progress);
        }
        else
        {
            MemoryProgressTrack.Opacity = 0.85;
            MemoryProgressScale.ScaleX = 0.75;
        }
    }

    private void PlayMemoryCompleteAnimation(string badgeText, string summary, bool isError)
    {
        bool animate = SystemParameters.ClientAreaAnimation;

        // Stop continuous loops cleanly
        BoostSpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, null);
        BoostSpinnerRotate.Angle = 0;
        MemorySweepTransform.BeginAnimation(TranslateTransform.XProperty, null);
        MemorySweepBar.BeginAnimation(OpacityProperty, animate ? new DoubleAnimation(0, TimeSpan.FromMilliseconds(180)) : null);
        if (!animate) MemorySweepBar.Opacity = 0;

        BoostSpinnerIcon.Visibility = Visibility.Collapsed;
        BoostZapIcon.Visibility = isError ? Visibility.Visible : Visibility.Collapsed;
        BoostCheckIcon.Visibility = isError ? Visibility.Collapsed : Visibility.Visible;
        BoostBtnLabel.Text = isError ? "OPTIMIZE MEMORY" : "MEMORY TRIMMED";

        MemoryActionTitle.Text = isError ? "OPTIMIZATION FAILED" : "MEMORY TRIMMED";
        MemoryActionDesc.SetResourceReference(TextBlock.ForegroundProperty, isError ? "StatusError" : "TextSecondary");
        MemoryActionDesc.Text = summary;

        string accentKey = isError ? "StatusError" : "AccentPrimary";
        OptimizeMemoryCard.SetResourceReference(Border.BorderBrushProperty, isError ? "StatusError" : "BorderSubtle");
        MemoryResultBadge.SetResourceReference(Border.BorderBrushProperty, accentKey);
        MemoryResultBadge.SetResourceReference(Border.BackgroundProperty, isError ? "BgSecondary" : "AccentDim");
        MemoryResultBadgeText.SetResourceReference(TextBlock.ForegroundProperty, accentKey);
        MemoryResultBadgeText.Text = badgeText;
        MemoryResultBadge.Visibility = Visibility.Visible;

        if (animate)
        {
            // Complete bottom progress track then fade it away
            var finishScale = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            MemoryProgressScale.BeginAnimation(ScaleTransform.ScaleXProperty, finishScale);

            var fadeTrack = new DoubleAnimation(0, TimeSpan.FromMilliseconds(320))
            {
                BeginTime = TimeSpan.FromMilliseconds(260)
            };
            MemoryProgressTrack.BeginAnimation(OpacityProperty, fadeTrack);

            // Slide-in result badge
            MemoryResultBadge.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)));
            MemoryResultBadgeTransform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });

            if (!isError)
            {
                // Soft emerald pulse on OptimizeMemoryCard and MemCard
                var pulse = new DoubleAnimationUsingKeyFrames();
                pulse.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
                pulse.KeyFrames.Add(new EasingDoubleKeyFrame(0.55, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(160)), new CubicEase { EasingMode = EasingMode.EaseOut }));
                pulse.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(520)), new CubicEase { EasingMode = EasingMode.EaseIn }));
                MemoryCompleteGlow.BeginAnimation(OpacityProperty, pulse);
                MemCardPulseOverlay.BeginAnimation(OpacityProperty, pulse.Clone());
            }
        }
        else
        {
            MemoryProgressTrack.Opacity = 0;
            MemoryProgressScale.ScaleX = 0;
            MemoryResultBadge.Opacity = 1;
            MemoryResultBadgeTransform.X = 0;
        }
    }

    private async void BoostBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isActionBusy) return;
        using var gate = OperationGate.TryEnter("Optimizing memory");
        if (gate == null)
        {
            StatusText.Text = OperationGate.BusyMessage;
            return;
        }
        _isActionBusy = true;
        int animGen = ++_boostAnimGeneration;
        SetQuickActionsEnabled(false);
        StatusText.Text = "Optimizing background process working sets...";
        StartMemoryOptimizeAnimation();

        var sw = Stopwatch.StartNew();
        try
        {
            var report = await OptimizerEngine.RunOneClickBoostAsync();

            // Ensure the optimizing animation is clearly visible even on fast trims
            int minAnimMs = SystemParameters.ClientAreaAnimation ? 680 : 0;
            int remainingMs = minAnimMs - (int)sw.ElapsedMilliseconds;
            if (remainingMs > 0)
                await Task.Delay(remainingMs);

            // Trimmed pages move to standby and come back when an app needs them, so this is not called "freed".
            double trimmedMB = report.MemoryFreedBytes / (1024.0 * 1024.0);

            string summary;
            string badge;
            if (trimmedMB > 1)
            {
                string amount = trimmedMB > 1024 ? $"{trimmedMB / 1024.0:F2} GB" : $"{trimmedMB:F0} MB";
                summary = $"Trimmed {report.ProcessesTrimmed} background processes by {amount}";
                badge = $"TRIMMED {amount}";
            }
            else
            {
                summary = $"Trimmed {report.ProcessesTrimmed} background processes";
                badge = $"{report.ProcessesTrimmed} TRIMMED";
            }

            StatusText.Text = summary;
            PlayMemoryCompleteAnimation(badge, summary, isError: false);

            var owner = Window.GetWindow(this);
            if (owner is MainWindow mw)
                mw.ShowToast(summary);
        }
        catch (Exception ex)
        {
            ErrorRouter.Report("DashboardView", "BoostMemory", ex);
            StatusText.Text = "Memory optimization failed: " + ex.Message;
            PlayMemoryCompleteAnimation("FAILED", ex.Message, isError: true);
        }
        finally
        {
            _isActionBusy = false;
            gate.Dispose();
            SetQuickActionsEnabled(true);
        }

        // Restore button label/icon after brief success hold while keeping result badge visible
        await Task.Delay(2200);
        if (_boostAnimGeneration == animGen && !_isActionBusy)
        {
            BoostCheckIcon.Visibility = Visibility.Collapsed;
            BoostZapIcon.Visibility = Visibility.Visible;
            BoostBtnLabel.Text = "OPTIMIZE MEMORY";
        }
    }
}
