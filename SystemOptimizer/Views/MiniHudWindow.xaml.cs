using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SystemOptimizer.Core;
using SystemOptimizer.Services;

namespace SystemOptimizer.Views
{
    public partial class MiniHudWindow : Window
    {
        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hwnd, int index);

        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hwnd, int index, int newStyle);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MonitorInfo
        {
            public int Size;
            public NativeRect Monitor;
            public NativeRect WorkArea;
            public uint Flags;
        }

        private const uint MONITOR_DEFAULTTONEAREST = 2;
        private const double ScreenMargin = 16.0;
        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_NOACTIVATE = 0x08000000;

        private AppSettings _activeSettings = UserSettings.Current;
        private TelemetrySnapshot _lastTelemetry = TelemetrySnapshot.Loading;
        private OverlayHardwareSnapshot _lastHardware = OverlayHardwareSnapshot.Empty;
        private FpsSnapshot _lastFps = new(FpsMonitorState.Idle, double.NaN, double.NaN, double.NaN, [], "Waiting for 3D game", 0, "Ready");

        private bool _clickThrough;
        private string _layoutMode = "Simple";
        private SolidColorBrush _accentBrush = OverlayFormatting.CreateFrozenBrush(OverlayFormatting.ResolveAccentColor(null, highContrast: false));

        private string? _anchorPreset;
        private Point _anchorPosition;
        private bool _isPositioning;

        internal bool AllowClose { get; set; }
        public event Action? HudClosedByUser;

        public MiniHudWindow()
        {
            InitializeComponent();
            ApplySettings(UserSettings.Current);
            Loaded += (_, _) => ApplyCornerPosition(UserSettings.Current.OverlayPositionPreset);
            SizeChanged += (_, _) => KeepOnScreen();
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            ApplyExtendedWindowStyle();
        }

        private void ApplyExtendedWindowStyle()
        {
            IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            int style = GetWindowLong(hwnd, GWL_EXSTYLE);
            style |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
            if (_clickThrough)
                style |= WS_EX_TRANSPARENT;
            else
                style &= ~WS_EX_TRANSPARENT;

            _ = SetWindowLong(hwnd, GWL_EXSTYLE, style);
        }

        public void ApplySettings(AppSettings settings)
        {
            _activeSettings = settings;
            bool highContrast = settings.HighContrastEnabled;
            _layoutMode = string.IsNullOrWhiteSpace(settings.OverlayLayoutMode) ? "Simple" : settings.OverlayLayoutMode;
            _clickThrough = settings.OverlayClickThrough;

            double scale = Math.Clamp(double.IsFinite(settings.OverlayScale) ? settings.OverlayScale : 1.0, 0.8, 1.4);
            HudScaleTransform.ScaleX = scale;
            HudScaleTransform.ScaleY = scale;

            Color accent = OverlayFormatting.ResolveAccentColor(settings.OverlayAccentPreset, highContrast);
            _accentBrush = OverlayFormatting.CreateFrozenBrush(accent);
            OverlayFormatting.ApplyBackdropVisuals(HudRootBorder, settings, highContrast);

            bool isSimple = _layoutMode.Equals("Simple", StringComparison.OrdinalIgnoreCase);
            bool isComplex = _layoutMode.Equals("Complex", StringComparison.OrdinalIgnoreCase);
            bool isStrip = _layoutMode.Equals("Strip", StringComparison.OrdinalIgnoreCase);

            SimplePanel.Visibility = isSimple ? Visibility.Visible : Visibility.Collapsed;
            ComplexPanel.Visibility = isComplex ? Visibility.Visible : Visibility.Collapsed;
            StripPanel.Visibility = isStrip ? Visibility.Visible : Visibility.Collapsed;

            // Header bar: shown only in non-strip layouts when unlocked or Process Name is visible
            bool showHeader = !isStrip && (!_clickThrough || settings.OverlayShowProcessName);
            EditHeaderBar.Visibility = showHeader ? Visibility.Visible : Visibility.Collapsed;
            ProcessNameText.Visibility = settings.OverlayShowProcessName ? Visibility.Visible : Visibility.Collapsed;
            HudCloseBtn.Visibility = _clickThrough ? Visibility.Collapsed : Visibility.Visible;

            // Simple mode pill visibility & ring gauges
            SimpleFpsPill.Visibility = settings.OverlayShowFps ? Visibility.Visible : Visibility.Collapsed;
            SimpleFpsSub.Visibility = settings.OverlayShowOnePercentLow ? Visibility.Visible : Visibility.Collapsed;
            SimpleGpuPill.Visibility = settings.OverlayShowGpu ? Visibility.Visible : Visibility.Collapsed;
            SimpleCpuPill.Visibility = settings.OverlayShowCpu ? Visibility.Visible : Visibility.Collapsed;
            SimpleRamPill.Visibility = settings.OverlayShowRam ? Visibility.Visible : Visibility.Collapsed;
            SimpleDiskNetPill.Visibility = settings.OverlayShowDiskNet ? Visibility.Visible : Visibility.Collapsed;
            SimpleFrametimeSection.Visibility = (settings.OverlayShowFrametimeGraph && settings.OverlayShowFps)
                ? Visibility.Visible : Visibility.Collapsed;

            Visibility ringVis = settings.OverlayShowRingGauges ? Visibility.Visible : Visibility.Collapsed;
            SimpleGpuRing.Visibility = ringVis;
            SimpleCpuRing.Visibility = ringVis;
            SimpleRamRing.Visibility = ringVis;
            SimpleGpuRing.RingBrush = _accentBrush;
            SimpleCpuRing.RingBrush = _accentBrush;
            SimpleRamRing.SetResourceReference(Components.MiniRingGauge.RingBrushProperty, "StatusInfo");
            SimpleFrametimeGraph.Stroke = _accentBrush;
            FrametimeGraph.Stroke = _accentBrush;

            // Color-coded vs monochrome labels (theme-aware via SetResourceReference)
            ApplyLabelBrush(CplxGpuLabel, settings.OverlayColorCodedLabels ? _accentBrush : null);
            ApplyLabelBrush(CplxMemLabel, settings.OverlayColorCodedLabels ? _accentBrush : null);
            ApplyLabelResource(CplxCpuLabel, settings.OverlayColorCodedLabels ? "OverlayCpuAccent" : "TextSecondary");
            ApplyLabelResource(CplxRamLabel, settings.OverlayColorCodedLabels ? "OverlayCpuAccent" : "TextSecondary");
            ApplyLabelResource(CplxApiLabel, settings.OverlayColorCodedLabels ? "OverlayFpsAccent" : "TextSecondary");
            ApplyLabelBrush(BarGpuLabel, settings.OverlayColorCodedLabels ? _accentBrush : null);
            ApplyLabelResource(BarCpuLabel, settings.OverlayColorCodedLabels ? "OverlayCpuAccent" : "TextSecondary");
            ApplyLabelResource(BarRamLabel, settings.OverlayColorCodedLabels ? "OverlayCpuAccent" : "TextSecondary");

            // Complex mode row + column visibility
            Visibility gpuRow = settings.OverlayShowGpu ? Visibility.Visible : Visibility.Collapsed;
            Visibility vramRow = settings.OverlayShowVram ? Visibility.Visible : Visibility.Collapsed;
            Visibility cpuRow = settings.OverlayShowCpu ? Visibility.Visible : Visibility.Collapsed;
            Visibility ramRow = settings.OverlayShowRam ? Visibility.Visible : Visibility.Collapsed;
            Visibility fpsRow = settings.OverlayShowFps ? Visibility.Visible : Visibility.Collapsed;
            Visibility ioRow = settings.OverlayShowDiskNet ? Visibility.Visible : Visibility.Collapsed;

            CplxGpuLabel.Visibility = gpuRow;
            CplxGpuTempCell.Visibility = settings.OverlayShowGpu && settings.OverlayShowTemperatures ? Visibility.Visible : Visibility.Collapsed;
            CplxGpuUtilCell.Visibility = settings.OverlayShowGpu && settings.OverlayShowUtilization ? Visibility.Visible : Visibility.Collapsed;
            CplxGpuClockCell.Visibility = settings.OverlayShowGpu && settings.OverlayShowClocks ? Visibility.Visible : Visibility.Collapsed;
            CplxGpuPowerCell.Visibility = settings.OverlayShowGpu && settings.OverlayShowPower ? Visibility.Visible : Visibility.Collapsed;

            CplxMemLabel.Visibility = vramRow;
            CplxMemCell.Visibility = vramRow;
            CplxMemCapText.Visibility = vramRow;

            CplxCpuLabel.Visibility = cpuRow;
            CplxCpuTempCell.Visibility = settings.OverlayShowCpu && settings.OverlayShowTemperatures ? Visibility.Visible : Visibility.Collapsed;
            CplxCpuUtilCell.Visibility = settings.OverlayShowCpu && settings.OverlayShowUtilization ? Visibility.Visible : Visibility.Collapsed;
            CplxCpuClockCell.Visibility = settings.OverlayShowCpu && settings.OverlayShowClocks ? Visibility.Visible : Visibility.Collapsed;
            CplxCpuPowerCell.Visibility = settings.OverlayShowCpu && settings.OverlayShowPower ? Visibility.Visible : Visibility.Collapsed;

            CplxRamLabel.Visibility = ramRow;
            CplxRamCell.Visibility = ramRow;
            CplxRamUtilCell.Visibility = settings.OverlayShowRam && settings.OverlayShowUtilization ? Visibility.Visible : Visibility.Collapsed;

            CplxApiLabel.Visibility = fpsRow;
            CplxFpsCell.Visibility = fpsRow;
            CplxLowCell.Visibility = settings.OverlayShowFps && settings.OverlayShowOnePercentLow ? Visibility.Visible : Visibility.Collapsed;
            CplxFtCell.Visibility = settings.OverlayShowFps && settings.OverlayShowOnePercentLow ? Visibility.Visible : Visibility.Collapsed;

            CplxIoLabel.Visibility = ioRow;
            CplxIoVal.Visibility = ioRow;
            ComplexFrametimeSection.Visibility = (settings.OverlayShowFrametimeGraph && settings.OverlayShowFps)
                ? Visibility.Visible : Visibility.Collapsed;

            // Pill backgrounds adapt to Borderless vs Glass/Card
            Brush pillBg;
            Brush pillBorder;
            if (settings.OverlayBackdropStyle == "Borderless")
            {
                double pillAlpha = Math.Clamp(settings.OverlayOpacity * 0.68, 0.0, 0.72);
                pillBg = OverlayFormatting.CreateFrozenBrush((TryFindResource("BgTertiary") as SolidColorBrush)?.Color ?? Colors.Black, pillAlpha);
                pillBorder = OverlayFormatting.CreateFrozenBrush(accent, pillAlpha > 0.15 ? 0.30 : 0.0);
            }
            else
            {
                pillBg = (TryFindResource("BgTertiary") as Brush) ?? Brushes.Black;
                pillBorder = (TryFindResource("BorderSubtle") as Brush) ?? Brushes.DimGray;
            }
            foreach (var pill in new[] { SimpleFpsPill, SimpleGpuPill, SimpleCpuPill, SimpleRamPill, SimpleDiskNetPill })
            {
                pill.Background = pillBg;
                pill.BorderBrush = pillBorder;
            }

            // Strip visibility
            BarFpsItem.Visibility = settings.OverlayShowFps ? Visibility.Visible : Visibility.Collapsed;
            BarLowItem.Visibility = settings.OverlayShowOnePercentLow && settings.OverlayShowFps ? Visibility.Visible : Visibility.Collapsed;
            bool showStripSensors = settings.OverlayShowTemperatures || settings.OverlayShowUtilization;
            BarGpuItem.Visibility = settings.OverlayShowGpu && showStripSensors ? Visibility.Visible : Visibility.Collapsed;
            BarCpuItem.Visibility = settings.OverlayShowCpu && showStripSensors ? Visibility.Visible : Visibility.Collapsed;
            BarRamItem.Visibility = settings.OverlayShowRam ? Visibility.Visible : Visibility.Collapsed;
            BarDiskNetText.Visibility = settings.OverlayShowDiskNet ? Visibility.Visible : Visibility.Collapsed;
            BarProcessText.Visibility = settings.OverlayShowProcessName ? Visibility.Visible : Visibility.Collapsed;
            BarCloseBtn.Visibility = _clickThrough ? Visibility.Collapsed : Visibility.Visible;

            ApplyExtendedWindowStyle();
            RenderAllMetrics();
        }

        private static void ApplyLabelBrush(TextBlock tb, Brush? brush)
        {
            if (brush != null) tb.Foreground = brush;
            else tb.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        }

        private static void ApplyLabelResource(TextBlock tb, string resourceKey)
        {
            tb.SetResourceReference(TextBlock.ForegroundProperty, resourceKey);
        }

        public void SnapToCorner(string? preset) => ApplyCornerPosition(preset);

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            if (!AllowClose)
            {
                e.Cancel = true;
                Hide();
                HudClosedByUser?.Invoke();
                return;
            }
            base.OnClosing(e);
        }

        public void ApplyCornerPosition(string? preset)
        {
            if (_isPositioning) return;
            _isPositioning = true;
            try
            {
                UpdateLayout();
                double w = ActualWidth > 0 ? ActualWidth : (DesiredSize.Width > 0 ? DesiredSize.Width : 280);
                double h = ActualHeight > 0 ? ActualHeight : (DesiredSize.Height > 0 ? DesiredSize.Height : 180);
                Rect area = CurrentWorkArea();
                Point target = CornerPosition(preset, area, new Size(w, h));
                Left = target.X;
                Top = target.Y;
                _anchorPreset = preset ?? "TopRight";
                _anchorPosition = target;
            }
            finally
            {
                _isPositioning = false;
            }
        }

        internal static Point CornerPosition(string? preset, Rect area, Size size)
        {
            double left = area.Left + ScreenMargin;
            double top = area.Top + ScreenMargin;
            double right = Math.Max(left, area.Right - size.Width - ScreenMargin);
            double bottom = Math.Max(top, area.Bottom - size.Height - ScreenMargin);
            return preset switch
            {
                "TopLeft" => new Point(left, top),
                "BottomLeft" => new Point(left, bottom),
                "BottomRight" => new Point(right, bottom),
                _ => new Point(right, top)
            };
        }

        // The HUD sizes to its content, so it grows and shrinks when a game starts or a row is toggled. It stays
        // in its corner unless the user dragged it, and never grows past the edge of the screen it is on.
        private void KeepOnScreen()
        {
            if (_isPositioning || !IsVisible || !double.IsFinite(Left) || !double.IsFinite(Top)) return;

            if (_anchorPreset != null && Math.Abs(Left - _anchorPosition.X) < 1 && Math.Abs(Top - _anchorPosition.Y) < 1)
            {
                ApplyCornerPosition(_anchorPreset);
                return;
            }

            Rect area = CurrentWorkArea();
            double left = Math.Max(area.Left, Math.Min(Left, area.Right - ActualWidth));
            double top = Math.Max(area.Top, Math.Min(Top, area.Bottom - ActualHeight));
            if (left != Left) Left = left;
            if (top != Top) Top = top;
        }

        private Rect CurrentWorkArea()
        {
            IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero || PresentationSource.FromVisual(this)?.CompositionTarget is not { } target)
                return SystemParameters.WorkArea;

            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfo(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST), ref info))
                return SystemParameters.WorkArea;

            return new Rect(
                target.TransformFromDevice.Transform(new Point(info.WorkArea.Left, info.WorkArea.Top)),
                target.TransformFromDevice.Transform(new Point(info.WorkArea.Right, info.WorkArea.Bottom)));
        }

        private void Window_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (!_clickThrough && e.ChangedButton == MouseButton.Left && e.ButtonState == MouseButtonState.Pressed)
            {
                DragMove();
            }
        }

        private void CloseBtn_Click(object sender, RoutedEventArgs e)
        {
            Hide();
            HudClosedByUser?.Invoke();
        }

        public void UpdateFpsSnapshot(FpsSnapshot fps)
        {
            _lastFps = fps;
            RenderFps();
        }

        public void UpdateHardwareSnapshot(OverlayHardwareSnapshot hardware)
        {
            _lastHardware = hardware;
            RenderHardware();
        }

        public void UpdateSnapshot(TelemetrySnapshot snapshot, double[] cpuHistory, double[] ramHistory, int count)
        {
            _lastTelemetry = snapshot;
            RenderHardware();
        }

        private void RenderAllMetrics()
        {
            RenderFps();
            RenderHardware();
        }

        private void RenderFps()
        {
            var fps = _lastFps;
            ProcessNameText.Text = fps.ActiveProcessName;
            BarProcessText.Text = fps.ActiveProcessName;
            HudRootBorder.ToolTip = fps.StatusDetail;

            if (fps.State == FpsMonitorState.Active && double.IsFinite(fps.Fps))
            {
                string fpsStr = $"{Math.Round(fps.Fps):0}";
                string lowStr = double.IsFinite(fps.OnePercentLowFps) ? $"{Math.Round(fps.OnePercentLowFps):0}" : "--";
                string ftStr = double.IsFinite(fps.AvgFrametimeMs) ? $"{fps.AvgFrametimeMs:F1}" : "--";

                SimpleFpsVal.Text = fpsStr;
                SimpleFpsSub.Text = $"1% {lowStr} · {ftStr}ms";
                CplxApiLabel.Text = string.IsNullOrWhiteSpace(fps.GraphicsApi) ? "FPS" : fps.GraphicsApi;
                CplxFpsVal.Text = fpsStr;
                CplxLowVal.Text = lowStr;
                CplxFtVal.Text = ftStr;

                BarApiText.Text = (string.IsNullOrWhiteSpace(fps.GraphicsApi) ? "FPS" : fps.GraphicsApi) + " ";
                BarFpsText.Text = fpsStr;
                BarOnePctText.Text = lowStr;
                BarFtText.Text = $"{ftStr} ms";

                if (fps.Fps >= 60)
                {
                    SimpleFpsVal.Foreground = _accentBrush;
                    CplxFpsVal.Foreground = _accentBrush;
                    BarFpsText.Foreground = _accentBrush;
                }
                else
                {
                    string tierKey = fps.Fps >= 30 ? "StatusWarning" : "StatusError";
                    SimpleFpsVal.SetResourceReference(TextBlock.ForegroundProperty, tierKey);
                    CplxFpsVal.SetResourceReference(TextBlock.ForegroundProperty, tierKey);
                    BarFpsText.SetResourceReference(TextBlock.ForegroundProperty, tierKey);
                }

                FpsStateDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "StatusSuccess");
                BarStateDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "StatusSuccess");

                SimpleFrametimeGraph.Points = OverlayFormatting.BuildFrametimePoints(fps.FrametimeHistoryMs, 214.0, 22.0);
                FrametimeGraph.Points = OverlayFormatting.BuildFrametimePoints(fps.FrametimeHistoryMs, 276.0, 26.0);
            }
            else
            {
                string idleLabel = fps.State == FpsMonitorState.Unavailable ? "N/A" : "IDLE";
                string dotKey = fps.State == FpsMonitorState.Unavailable ? "StatusWarning" : "TextTertiary";

                SimpleFpsVal.Text = idleLabel;
                SimpleFpsSub.Text = fps.State == FpsMonitorState.Unavailable ? "Admin ETW" : "1% --";
                CplxApiLabel.Text = "FPS";
                CplxFpsVal.Text = idleLabel;
                CplxLowVal.Text = "--";
                CplxFtVal.Text = "--";

                BarApiText.Text = "FPS ";
                BarFpsText.Text = idleLabel;
                BarOnePctText.Text = "--";
                BarFtText.Text = "-- ms";

                SimpleFpsVal.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
                CplxFpsVal.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
                BarFpsText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
                FpsStateDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, dotKey);
                BarStateDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, dotKey);

                SimpleFrametimeGraph.Points = new PointCollection();
                FrametimeGraph.Points = new PointCollection();
            }
        }

        private void RenderHardware()
        {
            var s = _activeSettings;
            var t = _lastTelemetry;
            var hw = _lastHardware;
            bool useF = s.OverlayUseFahrenheit;
            bool useMb = s.OverlayUseMegabytes;

            // GPU
            var gpuTemp = OverlayFormatting.FormatTemperature(hw.GpuTempC, useF);
            var gpuLoad = OverlayFormatting.FormatPercent(hw.GpuLoadPct);
            var gpuClock = OverlayFormatting.FormatClockMhz(hw.GpuClockMhz);
            var gpuPower = OverlayFormatting.FormatPowerWatts(hw.GpuPowerW);

            SimpleGpuRing.Percentage = hw.GpuLoadPct ?? double.NaN;
            if (s.OverlayShowTemperatures && hw.GpuTempC.HasValue)
            {
                SimpleGpuVal.Text = gpuTemp.Value;
                SimpleGpuUnit.Text = gpuTemp.Unit;
            }
            else if (hw.GpuLoadPct.HasValue)
            {
                SimpleGpuVal.Text = gpuLoad.Value;
                SimpleGpuUnit.Text = "%";
            }
            else
            {
                SimpleGpuVal.Text = "--";
                SimpleGpuUnit.Text = s.OverlayShowTemperatures ? gpuTemp.Unit : "%";
            }

            CplxGpuTempVal.Text = gpuTemp.Value;
            CplxGpuTempUnit.Text = gpuTemp.Unit;
            CplxGpuUtilVal.Text = gpuLoad.Value;
            CplxGpuClockVal.Text = gpuClock.Value;
            CplxGpuPowerVal.Text = gpuPower.Value;
            BarGpuText.Text = OverlayStripText.Sensor(hw.GpuTempC, hw.GpuLoadPct, s) ?? "";

            // VRAM
            var vramUsed = OverlayFormatting.FormatMemoryFromMb(hw.VramUsedMb, useMb);
            CplxMemVal.Text = vramUsed.Value;
            CplxMemUnit.Text = vramUsed.Unit;
            CplxMemCapText.Text = hw.VramTotalMb.HasValue
                ? (useMb ? $"/ {hw.VramTotalMb.Value:0} MB" : $"/ {hw.VramTotalMb.Value / 1024.0:F1} GB")
                : "";

            // CPU
            double? cpuLoadVal = t.Cpu.Value;
            double? cpuTempVal = t.Temperature.Value;
            var cpuTemp = OverlayFormatting.FormatTemperature(cpuTempVal, useF);
            var cpuLoad = OverlayFormatting.FormatPercent(cpuLoadVal);
            var cpuClock = OverlayFormatting.FormatClockMhz(hw.CpuClockMhz);
            var cpuPower = OverlayFormatting.FormatPowerWatts(hw.CpuPowerW);

            SimpleCpuRing.Percentage = cpuLoadVal ?? double.NaN;
            if (s.OverlayShowTemperatures && cpuTempVal.HasValue)
            {
                SimpleCpuVal.Text = cpuTemp.Value;
                SimpleCpuUnit.Text = cpuTemp.Unit;
            }
            else if (cpuLoadVal.HasValue)
            {
                SimpleCpuVal.Text = cpuLoad.Value;
                SimpleCpuUnit.Text = "%";
            }
            else
            {
                SimpleCpuVal.Text = "--";
                SimpleCpuUnit.Text = s.OverlayShowTemperatures ? cpuTemp.Unit : "%";
            }

            CplxCpuTempVal.Text = cpuTemp.Value;
            CplxCpuTempUnit.Text = cpuTemp.Unit;
            CplxCpuUtilVal.Text = cpuLoad.Value;
            CplxCpuClockVal.Text = cpuClock.Value;
            CplxCpuPowerVal.Text = cpuPower.Value;
            BarCpuText.Text = OverlayStripText.Sensor(cpuTempVal, cpuLoadVal, s) ?? "";

            // RAM
            double? ramUsedGb = double.IsFinite(t.RamUsedGb) ? t.RamUsedGb : null;
            double? ramPct = t.Memory.Value;
            var ramFmt = OverlayFormatting.FormatMemoryFromGb(ramUsedGb, useMb);
            var ramLoad = OverlayFormatting.FormatPercent(ramPct);

            SimpleRamRing.Percentage = ramPct ?? double.NaN;
            SimpleRamVal.Text = ramFmt.Value;
            SimpleRamUnit.Text = ramFmt.Unit;

            CplxRamVal.Text = ramFmt.Value;
            CplxRamUnit.Text = ramFmt.Unit;
            CplxRamUtilVal.Text = ramLoad.Value;
            BarRamText.Text = OverlayStripText.Memory(t, s);

            // Disk & Network
            string diskNet = OverlayStripText.DiskAndNetwork(t);
            SimpleDiskNetText.Text = diskNet;
            CplxIoVal.Text = diskNet;
            BarDiskNetText.Text = diskNet;
        }
    }
}
