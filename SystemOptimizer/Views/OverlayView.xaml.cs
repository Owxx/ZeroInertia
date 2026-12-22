using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using SystemOptimizer.Components;
using SystemOptimizer.Core;
using SystemOptimizer.Services;

namespace SystemOptimizer.Views
{
    public partial class OverlayView : UserControl
    {
        private bool _isInitializing;
        private TelemetrySnapshot _liveTelemetry = TelemetrySnapshot.Loading;
        private OverlayHardwareSnapshot _liveHardware = OverlayHardwareSnapshot.Empty;
        private FpsSnapshot _lastFps = new(FpsMonitorState.Idle, double.NaN, double.NaN, double.NaN, [], "Waiting for 3D game", 0, "Ready");

        public OverlayView()
        {
            _isInitializing = true;
            try
            {
                InitializeComponent();
            }
            finally
            {
                _isInitializing = false;
            }
            Loaded += (_, _) => SyncOverlayState();
        }

        public void SyncOverlayState()
        {
            _isInitializing = true;
            try
            {
                var s = UserSettings.Current;
                UserSettings.NormalizeOverlaySettings(s);

                ShowPersistenceWarning();
                HighContrastToggle.IsChecked = s.HighContrastEnabled;
                MiniHudToggle.IsChecked = s.MiniHudEnabled;
                ClickThroughToggle.IsChecked = s.OverlayClickThrough;

                ModeSimple.IsChecked = s.OverlayLayoutMode == "Simple";
                ModeComplex.IsChecked = s.OverlayLayoutMode == "Complex";
                ModeStrip.IsChecked = s.OverlayLayoutMode == "Strip";

                BackdropGlass.IsChecked = s.OverlayBackdropStyle == "Glass";
                BackdropCard.IsChecked = s.OverlayBackdropStyle == "Card";
                BackdropBorderless.IsChecked = s.OverlayBackdropStyle == "Borderless";

                OpacitySlider.Value = Math.Clamp(Math.Round(s.OverlayOpacity * 100.0), 0, 100);
                OpacityValueText.Text = $"{OpacitySlider.Value:0}%";
                ScaleSlider.Value = Math.Clamp(Math.Round(s.OverlayScale * 100.0), 80, 140);
                ScaleValueText.Text = $"{ScaleSlider.Value:0}%";

                TglColorLabels.IsChecked = s.OverlayColorCodedLabels;
                TglRings.IsChecked = s.OverlayShowRingGauges;
                TglFahrenheit.IsChecked = s.OverlayUseFahrenheit;
                TglMegabytes.IsChecked = s.OverlayUseMegabytes;

                TglFps.IsChecked = s.OverlayShowFps;
                TglOnePct.IsChecked = s.OverlayShowOnePercentLow;
                TglFtGraph.IsChecked = s.OverlayShowFrametimeGraph;
                TglGpu.IsChecked = s.OverlayShowGpu;
                TglVram.IsChecked = s.OverlayShowVram;
                TglCpu.IsChecked = s.OverlayShowCpu;
                TglRam.IsChecked = s.OverlayShowRam;
                TglDiskNet.IsChecked = s.OverlayShowDiskNet;
                TglProcess.IsChecked = s.OverlayShowProcessName;

                TglColTemp.IsChecked = s.OverlayShowTemperatures;
                TglColUtil.IsChecked = s.OverlayShowUtilization;
                TglColClock.IsChecked = s.OverlayShowClocks;
                TglColPower.IsChecked = s.OverlayShowPower;

                if (Window.GetWindow(this) is MainWindow mw)
                {
                    _liveTelemetry = mw.GetCurrentTelemetrySnapshot();
                    _liveHardware = mw.GetCurrentHardwareSnapshot();
                    _lastFps = mw.GetCurrentFpsSnapshot();
                }

                UpdatePreviewVisuals();
                RenderPreviewData();
            }
            finally
            {
                _isInitializing = false;
            }
        }

        public void UpdateLiveTelemetry(TelemetrySnapshot snapshot)
        {
            _liveTelemetry = snapshot;
            RenderPreviewData();
        }

        public void UpdateLiveHardware(OverlayHardwareSnapshot hardware)
        {
            _liveHardware = hardware;
            if (!string.IsNullOrWhiteSpace(hardware.SourceSummary) && hardware.ObservedAt != DateTimeOffset.MinValue)
            {
                HardwareSourceNote.Text = $"Active sensors: {hardware.SourceSummary}. Unavailable readings show '--' honestly.";
            }
            RenderPreviewData();
        }

        public void UpdateLiveEngineStatus(FpsSnapshot fps)
        {
            _lastFps = fps;
            PreviewEngineStatus.Text = fps.StatusDetail;
            string dotKey = fps.State switch
            {
                FpsMonitorState.Active => "StatusSuccess",
                FpsMonitorState.Idle => "AccentPrimary",
                FpsMonitorState.Unavailable => "StatusWarning",
                _ => "TextTertiary"
            };
            PreviewEngineDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, dotKey);
            PreviewCardDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, dotKey);
            PreviewBarDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, dotKey);
            RenderPreviewData();
        }

        private void RenderPreviewData()
        {
            var s = UserSettings.Current;
            var fps = _lastFps;
            var t = _liveTelemetry;
            var hw = _liveHardware;
            bool useF = s.OverlayUseFahrenheit;
            bool useMb = s.OverlayUseMegabytes;
            Color accent = OverlayFormatting.ResolveAccentColor(s.OverlayAccentPreset, s.HighContrastEnabled);
            Brush accentBrush = OverlayFormatting.CreateFrozenBrush(accent);

            PreviewProcText.Text = fps.ActiveProcessName;

            string fpsStr;
            string lowStr;
            string ftStr;
            string apiStr;
            if (fps.State == FpsMonitorState.Active && double.IsFinite(fps.Fps))
            {
                fpsStr = $"{Math.Round(fps.Fps):0}";
                lowStr = double.IsFinite(fps.OnePercentLowFps) ? $"{Math.Round(fps.OnePercentLowFps):0}" : "--";
                ftStr = double.IsFinite(fps.AvgFrametimeMs) ? $"{fps.AvgFrametimeMs:F1}" : "--";
                apiStr = string.IsNullOrWhiteSpace(fps.GraphicsApi) ? "FPS" : fps.GraphicsApi;
                PreviewSimpleFpsVal.Foreground = fps.Fps >= 60 ? accentBrush : (Brush)FindResource(fps.Fps >= 30 ? "StatusWarning" : "StatusError");
                PrevCplxFpsVal.Foreground = PreviewSimpleFpsVal.Foreground;
                PreviewFtPolyline.Points = OverlayFormatting.BuildFrametimePoints(fps.FrametimeHistoryMs, 218.0, 16.0);
            }
            else
            {
                fpsStr = fps.State == FpsMonitorState.Unavailable ? "N/A" : "IDLE";
                lowStr = "--";
                ftStr = "--";
                apiStr = "FPS";
                PreviewSimpleFpsVal.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
                PrevCplxFpsVal.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
                PreviewFtPolyline.Points = new PointCollection();
            }

            PreviewSimpleFpsVal.Text = fpsStr;
            PreviewSimpleFpsSub.Text = $"1% {lowStr} · {ftStr}ms";
            PrevCplxApiLbl.Text = apiStr;
            PrevCplxFpsVal.Text = fpsStr;
            PrevCplxLowVal.Text = $"1% {lowStr}";
            PrevCplxFtVal.Text = $"{ftStr} ms";

            // GPU
            var gpuTemp = OverlayFormatting.FormatTemperature(hw.GpuTempC, useF);
            var gpuLoad = OverlayFormatting.FormatPercent(hw.GpuLoadPct);
            var gpuClk = OverlayFormatting.FormatClockMhz(hw.GpuClockMhz);
            var gpuPwr = OverlayFormatting.FormatPowerWatts(hw.GpuPowerW);

            PreviewSimpleGpuRing.Percentage = hw.GpuLoadPct ?? double.NaN;
            if (s.OverlayShowTemperatures && hw.GpuTempC.HasValue)
            {
                PreviewSimpleGpuVal.Text = gpuTemp.Value;
                PreviewSimpleGpuUnit.Text = gpuTemp.Unit;
            }
            else if (hw.GpuLoadPct.HasValue)
            {
                PreviewSimpleGpuVal.Text = gpuLoad.Value;
                PreviewSimpleGpuUnit.Text = "%";
            }
            else
            {
                PreviewSimpleGpuVal.Text = "--";
                PreviewSimpleGpuUnit.Text = s.OverlayShowTemperatures ? gpuTemp.Unit : "%";
            }

            PrevCplxGpuTempVal.Text = gpuTemp.Value;
            PrevCplxGpuTempUnit.Text = gpuTemp.Unit;
            PrevCplxGpuUtilVal.Text = gpuLoad.Value;
            PrevCplxGpuClockVal.Text = gpuClk.Value;
            PrevCplxGpuPowerVal.Text = gpuPwr.Value;

            // VRAM
            var vram = OverlayFormatting.FormatMemoryFromMb(hw.VramUsedMb, useMb);
            PrevCplxMemVal.Text = vram.Value;
            PrevCplxMemUnit.Text = vram.Unit;

            // CPU
            double? cpuLoadVal = t.Cpu.Value;
            double? cpuTempVal = t.Temperature.Value;
            var cpuTemp = OverlayFormatting.FormatTemperature(cpuTempVal, useF);
            var cpuLoad = OverlayFormatting.FormatPercent(cpuLoadVal);
            var cpuClk = OverlayFormatting.FormatClockMhz(hw.CpuClockMhz);
            var cpuPwr = OverlayFormatting.FormatPowerWatts(hw.CpuPowerW);

            PreviewSimpleCpuRing.Percentage = cpuLoadVal ?? double.NaN;
            if (s.OverlayShowTemperatures && cpuTempVal.HasValue)
            {
                PreviewSimpleCpuVal.Text = cpuTemp.Value;
                PreviewSimpleCpuUnit.Text = cpuTemp.Unit;
            }
            else if (cpuLoadVal.HasValue)
            {
                PreviewSimpleCpuVal.Text = cpuLoad.Value;
                PreviewSimpleCpuUnit.Text = "%";
            }
            else
            {
                PreviewSimpleCpuVal.Text = "--";
                PreviewSimpleCpuUnit.Text = s.OverlayShowTemperatures ? cpuTemp.Unit : "%";
            }

            PrevCplxCpuTempVal.Text = cpuTemp.Value;
            PrevCplxCpuTempUnit.Text = cpuTemp.Unit;
            PrevCplxCpuUtilVal.Text = cpuLoad.Value;
            PrevCplxCpuClockVal.Text = cpuClk.Value;
            PrevCplxCpuPowerVal.Text = cpuPwr.Value;

            // RAM
            double? ramGb = double.IsFinite(t.RamUsedGb) ? t.RamUsedGb : null;
            double? ramPct = t.Memory.Value;
            var ramFmt = OverlayFormatting.FormatMemoryFromGb(ramGb, useMb);
            var ramLoad = OverlayFormatting.FormatPercent(ramPct);

            PreviewSimpleRamRing.Percentage = ramPct ?? double.NaN;
            PreviewSimpleRamVal.Text = ramFmt.Value;
            PreviewSimpleRamUnit.Text = ramFmt.Unit;
            PrevCplxRamVal.Text = ramFmt.Value;
            PrevCplxRamUnit.Text = ramFmt.Unit;
            PrevCplxRamUtilVal.Text = ramLoad.Value;

            // Disk & Network
            string diskNet = OverlayStripText.DiskAndNetwork(t);
            PreviewSimpleDiskNetText.Text = diskNet;
            PrevCplxIoVal.Text = diskNet;

            // Compact Strip summary
            var stripParts = new System.Collections.Generic.List<string>();
            if (s.OverlayShowFps) stripParts.Add($"{apiStr} {fpsStr}");
            if (s.OverlayShowOnePercentLow && s.OverlayShowFps) stripParts.Add($"1% {lowStr} · {ftStr}ms");
            if (s.OverlayShowGpu && OverlayStripText.Sensor(hw.GpuTempC, hw.GpuLoadPct, s) is { } gpuStrip) stripParts.Add($"GPU {gpuStrip}");
            if (s.OverlayShowCpu && OverlayStripText.Sensor(cpuTempVal, cpuLoadVal, s) is { } cpuStrip) stripParts.Add($"CPU {cpuStrip}");
            if (s.OverlayShowRam) stripParts.Add($"RAM {OverlayStripText.Memory(t, s)}");
            if (s.OverlayShowDiskNet) stripParts.Add(diskNet);
            if (s.OverlayShowProcessName) stripParts.Add(fps.ActiveProcessName);
            PreviewBarText.Text = stripParts.Count > 0 ? string.Join("  ·  ", stripParts) : "HUD metrics hidden";
        }

        private void UpdatePreviewVisuals()
        {
            var s = UserSettings.Current;
            bool isSimple = s.OverlayLayoutMode == "Simple";
            bool isComplex = s.OverlayLayoutMode == "Complex";
            bool isStrip = s.OverlayLayoutMode == "Strip";

            PreviewSimplePanel.Visibility = isSimple ? Visibility.Visible : Visibility.Collapsed;
            PreviewComplexPanel.Visibility = isComplex ? Visibility.Visible : Visibility.Collapsed;
            PreviewStripPanel.Visibility = isStrip ? Visibility.Visible : Visibility.Collapsed;

            // Clamp visual preview scale subtly inside viewport so controls stay framed cleanly
            double previewScale = Math.Clamp(s.OverlayScale, 0.8, 1.18);
            PreviewScaleTransform.ScaleX = previewScale;
            PreviewScaleTransform.ScaleY = previewScale;

            OverlayFormatting.ApplyBackdropVisuals(PreviewHudFrame, s, s.HighContrastEnabled);
            Color accent = OverlayFormatting.ResolveAccentColor(s.OverlayAccentPreset, s.HighContrastEnabled);
            Brush accentBrush = OverlayFormatting.CreateFrozenBrush(accent);
            PreviewSimpleGpuRing.RingBrush = accentBrush;
            PreviewSimpleCpuRing.RingBrush = accentBrush;
            PreviewSimpleRamRing.SetResourceReference(Components.MiniRingGauge.RingBrushProperty, "StatusInfo");
            PreviewFtPolyline.Stroke = accentBrush;

            HorizontalAlignment hAlign = s.OverlayPositionPreset is "TopLeft" or "BottomLeft"
                ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            VerticalAlignment vAlign = s.OverlayPositionPreset is "BottomLeft" or "BottomRight"
                ? VerticalAlignment.Bottom : VerticalAlignment.Top;
            PreviewHudFrame.HorizontalAlignment = hAlign;
            PreviewHudFrame.VerticalAlignment = vAlign;

            bool showHeader = !isStrip && s.OverlayShowProcessName;
            PreviewHeaderBar.Visibility = showHeader ? Visibility.Visible : Visibility.Collapsed;
            PreviewProcText.Visibility = s.OverlayShowProcessName ? Visibility.Visible : Visibility.Collapsed;

            // Simple visibility
            PreviewSimpleFpsPill.Visibility = s.OverlayShowFps ? Visibility.Visible : Visibility.Collapsed;
            PreviewSimpleFpsSub.Visibility = s.OverlayShowOnePercentLow ? Visibility.Visible : Visibility.Collapsed;
            PreviewSimpleGpuPill.Visibility = s.OverlayShowGpu ? Visibility.Visible : Visibility.Collapsed;
            PreviewSimpleCpuPill.Visibility = s.OverlayShowCpu ? Visibility.Visible : Visibility.Collapsed;
            PreviewSimpleRamPill.Visibility = s.OverlayShowRam ? Visibility.Visible : Visibility.Collapsed;
            PreviewSimpleDiskNetPill.Visibility = s.OverlayShowDiskNet ? Visibility.Visible : Visibility.Collapsed;
            Visibility ringVis = s.OverlayShowRingGauges ? Visibility.Visible : Visibility.Collapsed;
            PreviewSimpleGpuRing.Visibility = ringVis;
            PreviewSimpleCpuRing.Visibility = ringVis;
            PreviewSimpleRamRing.Visibility = ringVis;

            // Complex visibility
            PrevCplxGpuLbl.Visibility = s.OverlayShowGpu ? Visibility.Visible : Visibility.Collapsed;
            PrevCplxGpuTempCell.Visibility = s.OverlayShowGpu && s.OverlayShowTemperatures ? Visibility.Visible : Visibility.Collapsed;
            PrevCplxGpuUtilCell.Visibility = s.OverlayShowGpu && s.OverlayShowUtilization ? Visibility.Visible : Visibility.Collapsed;
            PrevCplxGpuClockCell.Visibility = s.OverlayShowGpu && s.OverlayShowClocks ? Visibility.Visible : Visibility.Collapsed;
            PrevCplxGpuPowerCell.Visibility = s.OverlayShowGpu && s.OverlayShowPower ? Visibility.Visible : Visibility.Collapsed;

            PrevCplxMemLbl.Visibility = s.OverlayShowVram ? Visibility.Visible : Visibility.Collapsed;
            PrevCplxMemCell.Visibility = s.OverlayShowVram ? Visibility.Visible : Visibility.Collapsed;

            PrevCplxCpuLbl.Visibility = s.OverlayShowCpu ? Visibility.Visible : Visibility.Collapsed;
            PrevCplxCpuTempCell.Visibility = s.OverlayShowCpu && s.OverlayShowTemperatures ? Visibility.Visible : Visibility.Collapsed;
            PrevCplxCpuUtilCell.Visibility = s.OverlayShowCpu && s.OverlayShowUtilization ? Visibility.Visible : Visibility.Collapsed;
            PrevCplxCpuClockCell.Visibility = s.OverlayShowCpu && s.OverlayShowClocks ? Visibility.Visible : Visibility.Collapsed;
            PrevCplxCpuPowerCell.Visibility = s.OverlayShowCpu && s.OverlayShowPower ? Visibility.Visible : Visibility.Collapsed;

            PrevCplxRamLbl.Visibility = s.OverlayShowRam ? Visibility.Visible : Visibility.Collapsed;
            PrevCplxRamCell.Visibility = s.OverlayShowRam ? Visibility.Visible : Visibility.Collapsed;
            PrevCplxRamUtilCell.Visibility = s.OverlayShowRam && s.OverlayShowUtilization ? Visibility.Visible : Visibility.Collapsed;

            PrevCplxApiLbl.Visibility = s.OverlayShowFps ? Visibility.Visible : Visibility.Collapsed;
            PrevCplxFpsCell.Visibility = s.OverlayShowFps ? Visibility.Visible : Visibility.Collapsed;
            PrevCplxLowVal.Visibility = s.OverlayShowFps && s.OverlayShowOnePercentLow ? Visibility.Visible : Visibility.Collapsed;
            PrevCplxFtVal.Visibility = s.OverlayShowFps && s.OverlayShowOnePercentLow ? Visibility.Visible : Visibility.Collapsed;
            PrevCplxIoLbl.Visibility = s.OverlayShowDiskNet ? Visibility.Visible : Visibility.Collapsed;
            PrevCplxIoVal.Visibility = s.OverlayShowDiskNet ? Visibility.Visible : Visibility.Collapsed;

            // Color-coded labels (theme-aware via SetResourceReference)
            ApplyLabelBrush(PrevCplxGpuLbl, s.OverlayColorCodedLabels ? accentBrush : null);
            ApplyLabelBrush(PrevCplxMemLbl, s.OverlayColorCodedLabels ? accentBrush : null);
            PrevCplxCpuLbl.SetResourceReference(TextBlock.ForegroundProperty, s.OverlayColorCodedLabels ? "OverlayCpuAccent" : "TextSecondary");
            PrevCplxRamLbl.SetResourceReference(TextBlock.ForegroundProperty, s.OverlayColorCodedLabels ? "OverlayCpuAccent" : "TextSecondary");
            PrevCplxApiLbl.SetResourceReference(TextBlock.ForegroundProperty, s.OverlayColorCodedLabels ? "OverlayFpsAccent" : "TextSecondary");

            PreviewFtBar.Visibility = (!isStrip && s.OverlayShowFrametimeGraph && s.OverlayShowFps)
                ? Visibility.Visible : Visibility.Collapsed;

            HighlightCornerButton(PosTopLeftBtn, s.OverlayPositionPreset == "TopLeft");
            HighlightCornerButton(PosTopRightBtn, s.OverlayPositionPreset == "TopRight");
            HighlightCornerButton(PosBottomLeftBtn, s.OverlayPositionPreset == "BottomLeft");
            HighlightCornerButton(PosBottomRightBtn, s.OverlayPositionPreset == "BottomRight");

            HighlightAccentSwatch(AccentEmeraldBtn, s.OverlayAccentPreset == "Emerald");
            HighlightAccentSwatch(AccentCyanBtn, s.OverlayAccentPreset == "Cyan");
            HighlightAccentSwatch(AccentAmberBtn, s.OverlayAccentPreset == "Amber");
            HighlightAccentSwatch(AccentCrimsonBtn, s.OverlayAccentPreset == "Crimson");
            HighlightAccentSwatch(AccentWhiteBtn, s.OverlayAccentPreset == "White");

            string modeLabel = s.OverlayLayoutMode.ToUpperInvariant();
            string posLabel = s.OverlayPositionPreset switch
            {
                "TopLeft" => "TOP LEFT",
                "BottomLeft" => "BOTTOM LEFT",
                "BottomRight" => "BOTTOM RIGHT",
                _ => "TOP RIGHT"
            };
            PreviewPositionLabel.Text = $"{modeLabel} · {posLabel} · {Math.Round(s.OverlayScale * 100):0}% · {Math.Round(s.OverlayOpacity * 100):0}%";
        }

        private static void ApplyLabelBrush(TextBlock tb, Brush? brush)
        {
            if (brush != null) tb.Foreground = brush;
            else tb.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        }

        private static void HighlightCornerButton(Button btn, bool active)
        {
            btn.SetResourceReference(Button.BorderBrushProperty, active ? "AccentPrimary" : "BorderSubtle");
            btn.FontWeight = active ? FontWeights.Bold : FontWeights.SemiBold;
        }

        private static void HighlightAccentSwatch(Button btn, bool active)
        {
            btn.SetResourceReference(Button.BorderBrushProperty, active ? "TextPrimary" : "BorderSubtle");
        }

        private void ApplyPreviewOnly()
        {
            UpdatePreviewVisuals();
            RenderPreviewData();
            if (Window.GetWindow(this) is MainWindow mw)
            {
                mw.ApplyOverlaySettings();
            }
        }

        private void SaveSettings()
        {
            UserSettings.Save();
            ShowPersistenceWarning();
        }

        private void ShowPersistenceWarning()
        {
            OverlayPersistenceText.Text = UserSettings.PersistenceWarning ?? "";
            OverlayPersistenceText.Visibility = string.IsNullOrEmpty(UserSettings.PersistenceWarning)
                ? Visibility.Collapsed
                : Visibility.Visible;
        }

        private void PersistAndApplyHud()
        {
            SaveSettings();
            ApplyPreviewOnly();
        }

        private void QuickPreset_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string key)
            {
                ApplyStudioPreset(key);
            }
        }

        internal void ApplyStudioPreset(string presetKey)
        {
            var s = UserSettings.Current;
            switch (presetKey)
            {
                case "MinimalPill":
                    s.OverlayLayoutMode = "Simple";
                    s.OverlayBackdropStyle = "Glass";
                    s.OverlayAccentPreset = "Emerald";
                    s.OverlayOpacity = 0.90;
                    s.OverlayScale = 1.0;
                    s.OverlayShowRingGauges = true;
                    s.OverlayUseMegabytes = false;
                    s.OverlayShowFps = true;
                    s.OverlayShowOnePercentLow = false;
                    s.OverlayShowFrametimeGraph = false;
                    s.OverlayShowGpu = true;
                    s.OverlayShowCpu = true;
                    s.OverlayShowRam = true;
                    s.OverlayShowDiskNet = false;
                    s.OverlayShowTemperatures = true;
                    break;
                case "ProMatrix":
                    s.OverlayLayoutMode = "Complex";
                    s.OverlayBackdropStyle = "Borderless";
                    s.OverlayAccentPreset = "Amber";
                    s.OverlayColorCodedLabels = true;
                    s.OverlayOpacity = 0.86;
                    s.OverlayScale = 1.0;
                    s.OverlayUseMegabytes = true;
                    s.OverlayShowFps = true;
                    s.OverlayShowOnePercentLow = true;
                    s.OverlayShowFrametimeGraph = true;
                    s.OverlayShowGpu = true;
                    s.OverlayShowVram = true;
                    s.OverlayShowCpu = true;
                    s.OverlayShowRam = true;
                    s.OverlayShowTemperatures = true;
                    s.OverlayShowUtilization = true;
                    s.OverlayShowClocks = true;
                    s.OverlayShowPower = true;
                    break;
                case "EsportsStrip":
                    s.OverlayLayoutMode = "Strip";
                    s.OverlayBackdropStyle = "Card";
                    s.OverlayAccentPreset = "Cyan";
                    s.OverlayOpacity = 0.88;
                    s.OverlayScale = 0.95;
                    s.OverlayUseMegabytes = false;
                    s.OverlayShowFps = true;
                    s.OverlayShowOnePercentLow = true;
                    s.OverlayShowFrametimeGraph = false;
                    s.OverlayShowGpu = true;
                    s.OverlayShowCpu = true;
                    s.OverlayShowRam = true;
                    s.OverlayShowDiskNet = false;
                    s.OverlayShowProcessName = false;
                    s.OverlayShowTemperatures = true;
                    s.OverlayShowUtilization = true;
                    break;
            }
            UserSettings.NormalizeOverlaySettings(s);
            SaveSettings();
            SyncOverlayState();
            if (Window.GetWindow(this) is MainWindow mw)
            {
                mw.ApplyOverlaySettings();
                mw.ShowToast($"Applied Overlay Preset: {presetKey}");
            }
        }

        private void ResetDefaults_Click(object sender, RoutedEventArgs e)
        {
            AppSettings.ResetOverlayDefaults(UserSettings.Current);
            SaveSettings();
            SyncOverlayState();
            if (Window.GetWindow(this) is MainWindow mw)
            {
                mw.ApplyOverlaySettings();
                mw.MiniHud.SnapToCorner(UserSettings.Current.OverlayPositionPreset);
            }
        }

        private void HighContrast_Toggled(object sender, bool isChecked)
        {
            if (_isInitializing) return;
            UserSettings.Current.HighContrastEnabled = isChecked;
            SaveSettings();
            if (Application.Current is App app)
            {
                app.ApplyTheme(isChecked);
            }
        }

        private void MiniHud_Toggled(object sender, bool isChecked)
        {
            if (_isInitializing) return;
            UserSettings.Current.MiniHudEnabled = isChecked;
            SaveSettings();
            if (Window.GetWindow(this) is MainWindow mw)
            {
                mw.ToggleMiniHud(isChecked);
                UpdateLiveEngineStatus(mw.GetCurrentFpsSnapshot());
            }
        }

        private void ClickThrough_Toggled(object sender, bool isChecked)
        {
            if (_isInitializing) return;
            UserSettings.Current.OverlayClickThrough = isChecked;
            PersistAndApplyHud();
        }

        private void LayoutMode_Checked(object sender, RoutedEventArgs e)
        {
            if (_isInitializing || sender is not RadioButton rb || rb.Tag is not string mode) return;
            UserSettings.Current.OverlayLayoutMode = mode;
            PersistAndApplyHud();
        }

        private void BackdropStyle_Checked(object sender, RoutedEventArgs e)
        {
            if (_isInitializing || sender is not RadioButton rb || rb.Tag is not string style) return;
            UserSettings.Current.OverlayBackdropStyle = style;
            PersistAndApplyHud();
        }

        private void AccentPreset_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not string preset) return;
            UserSettings.Current.OverlayAccentPreset = preset;
            PersistAndApplyHud();
        }

        private void PositionPreset_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not string preset) return;
            UserSettings.Current.OverlayPositionPreset = preset;
            PersistAndApplyHud();
            if (Window.GetWindow(this) is MainWindow mw)
            {
                mw.MiniHud.SnapToCorner(preset);
            }
        }

        private void OpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (OpacityValueText != null)
                OpacityValueText.Text = $"{e.NewValue:0}%";
            if (_isInitializing) return;
            UserSettings.Current.OverlayOpacity = Math.Clamp(e.NewValue / 100.0, 0.0, 1.0);
            ApplyPreviewOnly();
        }

        private void ScaleSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (ScaleValueText != null)
                ScaleValueText.Text = $"{e.NewValue:0}%";
            if (_isInitializing) return;
            UserSettings.Current.OverlayScale = Math.Clamp(e.NewValue / 100.0, 0.8, 1.4);
            ApplyPreviewOnly();
        }

        private void Slider_CommitSave(object sender, System.Windows.Input.MouseEventArgs e)
        {
            if (_isInitializing) return;
            SaveSettings();
        }

        private void Slider_CommitKeySave(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (_isInitializing) return;
            SaveSettings();
        }

        private void OptionToggle_Toggled(object sender, bool isChecked)
        {
            if (_isInitializing) return;
            var s = UserSettings.Current;
            s.OverlayColorCodedLabels = TglColorLabels.IsChecked;
            s.OverlayShowRingGauges = TglRings.IsChecked;
            s.OverlayUseFahrenheit = TglFahrenheit.IsChecked;
            s.OverlayUseMegabytes = TglMegabytes.IsChecked;

            s.OverlayShowFps = TglFps.IsChecked;
            s.OverlayShowOnePercentLow = TglOnePct.IsChecked;
            s.OverlayShowFrametimeGraph = TglFtGraph.IsChecked;
            s.OverlayShowGpu = TglGpu.IsChecked;
            s.OverlayShowVram = TglVram.IsChecked;
            s.OverlayShowCpu = TglCpu.IsChecked;
            s.OverlayShowRam = TglRam.IsChecked;
            s.OverlayShowDiskNet = TglDiskNet.IsChecked;
            s.OverlayShowProcessName = TglProcess.IsChecked;

            s.OverlayShowTemperatures = TglColTemp.IsChecked;
            s.OverlayShowUtilization = TglColUtil.IsChecked;
            s.OverlayShowClocks = TglColClock.IsChecked;
            s.OverlayShowPower = TglColPower.IsChecked;

            PersistAndApplyHud();
        }

        private async void BtnExport_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new SaveFileDialog
            {
                Filter = "Text file (*.txt)|*.txt|All files (*.*)|*.*",
                FileName = "ZeroInertia_OverlayLayout.txt",
                Title = "Save Overlay Layout Summary"
            };
            if (dlg.ShowDialog() != true) return;

            BtnExport.IsEnabled = false;
            try
            {
                string summary = BuildLayoutSummary(UserSettings.Current);
                await File.WriteAllTextAsync(dlg.FileName, summary);
                ReportDialog.ShowDialog("Layout Summary Saved", $"Saved the overlay layout summary to:\n{dlg.FileName}");
            }
            catch (Exception ex)
            {
                ErrorRouter.Report("OverlayView", "SaveLayoutSummary", ex);
                ReportDialog.ShowDialog("Save Error", $"The layout summary was not saved:\n{ex.Message}");
            }
            finally
            {
                BtnExport.IsEnabled = true;
            }
        }

        internal static string BuildLayoutSummary(AppSettings s)
        {
            static string OnOff(bool value) => value ? "on" : "off";
            var sb = new StringBuilder();
            sb.AppendLine("Zero Inertia overlay layout");
            sb.AppendLine();
            sb.AppendLine($"Layout: {s.OverlayLayoutMode}");
            sb.AppendLine($"Position: {s.OverlayPositionPreset}");
            sb.AppendLine($"Backdrop: {s.OverlayBackdropStyle}");
            sb.AppendLine($"Accent: {s.OverlayAccentPreset}");
            sb.AppendLine(FormattableString.Invariant($"Opacity: {s.OverlayOpacity * 100:0}%"));
            sb.AppendLine(FormattableString.Invariant($"Scale: {s.OverlayScale * 100:0}%"));
            sb.AppendLine($"Temperature unit: {(s.OverlayUseFahrenheit ? "°F" : "°C")}");
            sb.AppendLine($"Memory unit: {(s.OverlayUseMegabytes ? "MB" : "GB")}");
            sb.AppendLine($"Click-through: {OnOff(s.OverlayClickThrough)}");
            sb.AppendLine();
            sb.AppendLine("Rows");
            sb.AppendLine($"FPS: {OnOff(s.OverlayShowFps)}");
            sb.AppendLine($"1% low: {OnOff(s.OverlayShowOnePercentLow)}");
            sb.AppendLine($"Frametime graph: {OnOff(s.OverlayShowFrametimeGraph)}");
            sb.AppendLine($"GPU: {OnOff(s.OverlayShowGpu)}");
            sb.AppendLine($"VRAM: {OnOff(s.OverlayShowVram)}");
            sb.AppendLine($"CPU: {OnOff(s.OverlayShowCpu)}");
            sb.AppendLine($"RAM: {OnOff(s.OverlayShowRam)}");
            sb.AppendLine($"Disk and network: {OnOff(s.OverlayShowDiskNet)}");
            sb.AppendLine($"Game process: {OnOff(s.OverlayShowProcessName)}");
            sb.AppendLine();
            sb.AppendLine("Columns");
            sb.AppendLine($"Temperatures: {OnOff(s.OverlayShowTemperatures)}");
            sb.AppendLine($"Utilization: {OnOff(s.OverlayShowUtilization)}");
            sb.AppendLine($"Clocks: {OnOff(s.OverlayShowClocks)}");
            sb.AppendLine($"Power: {OnOff(s.OverlayShowPower)}");
            return sb.ToString();
        }
    }
}
