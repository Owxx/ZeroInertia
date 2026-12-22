using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using SystemOptimizer.Core;
using SystemOptimizer.Services;
using SystemOptimizer.Views;

namespace SystemOptimizer.Components;

internal sealed class TrayHudController : IDisposable
{
    private readonly Window _owner;
    private readonly Action _restoreOwnerFromTray;
    private readonly Action _requestExplicitExit;
    private readonly Func<Task> _restoreClassicContextMenuAsync;
    private readonly Action<FpsSnapshot> _onFpsUpdated;
    private readonly Action<bool> _onHudStateChanged;
    private readonly Action<bool> _ensureTelemetryTimer;

    private readonly GameFpsMonitorService _fpsMonitor = new();
    private readonly OverlayHardwareSensorService _overlayHardwareService = new();
    private readonly DispatcherTimer _fpsTimer;
    private readonly MiniHudWindow _hudWindow;

    private System.Windows.Forms.NotifyIcon? _notifyIcon;
    private System.Windows.Forms.ContextMenuStrip? _trayContextMenu;
    private System.Drawing.Icon? _trayIcon;
    private OverlayHardwareSnapshot _lastOverlayHardware = OverlayHardwareSnapshot.Empty;
    private long _lastHardwareSampleTickMs;
    private bool _disposed;

    public MiniHudWindow HudWindow => _hudWindow;
    public bool IsHudVisible => _hudWindow.IsVisible;
    private bool IsOwnerInBackground => !_owner.IsVisible || _owner.WindowState == WindowState.Minimized;
    public OverlayHardwareSnapshot LastHardwareSnapshot => _lastOverlayHardware;

    public TrayHudController(
        Window owner,
        Action restoreOwnerFromTray,
        Action requestExplicitExit,
        Func<Task> restoreClassicContextMenuAsync,
        Action<FpsSnapshot> onFpsUpdated,
        Action<bool> onHudStateChanged,
        Action<bool> ensureTelemetryTimer)
    {
        _owner = owner;
        _restoreOwnerFromTray = restoreOwnerFromTray;
        _requestExplicitExit = requestExplicitExit;
        _restoreClassicContextMenuAsync = restoreClassicContextMenuAsync;
        _onFpsUpdated = onFpsUpdated;
        _onHudStateChanged = onHudStateChanged;
        _ensureTelemetryTimer = ensureTelemetryTimer;

        _hudWindow = new MiniHudWindow();
        _hudWindow.HudClosedByUser += OnHudClosedByUser;

        _fpsTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _fpsTimer.Tick += FpsTimer_Tick;

        InitializeTrayIcon();
    }

    private void InitializeTrayIcon()
    {
        string? exePath = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
        {
            try { _trayIcon = System.Drawing.Icon.ExtractAssociatedIcon(exePath); }
            catch (Exception ex) { Debug.WriteLine($"Tray icon load warning: {ex.Message}"); }
        }

        _notifyIcon = new System.Windows.Forms.NotifyIcon
        {
            Icon = _trayIcon,
            Text = "Zero Inertia",
            Visible = false
        };
        _notifyIcon.DoubleClick += (_, _) => _restoreOwnerFromTray();

        _trayContextMenu = new System.Windows.Forms.ContextMenuStrip { ShowImageMargin = false };

        var openItem = _trayContextMenu.Items.Add("Open Zero Inertia");
        openItem.Click += (_, _) => _restoreOwnerFromTray();

        var hudTrayItem = _trayContextMenu.Items.Add("Toggle In-Game FPS HUD (Ctrl+Shift+O)");
        hudTrayItem.Click += (_, _) => ToggleMiniHudFromShell();

        var panicItem = _trayContextMenu.Items.Add("Restore latest Classic Context Menu operation");
        panicItem.Tag = "StatusWarning";
        panicItem.Click += async (_, _) => await _restoreClassicContextMenuAsync();

        var exitItem = _trayContextMenu.Items.Add("Exit");
        exitItem.Click += (_, _) => _requestExplicitExit();

        _notifyIcon.ContextMenuStrip = _trayContextMenu;
        TrayTheme.Apply(_owner, _trayContextMenu);
    }

    public FpsSnapshot GetCurrentFpsSnapshot() => _fpsMonitor.GetSnapshot();

    public void ApplyOverlaySettings() => _hudWindow.ApplySettings(UserSettings.Current);

    public void ApplyTheme()
    {
        if (_notifyIcon?.ContextMenuStrip is { } menu)
            TrayTheme.Apply(_owner, menu);
        _hudWindow.ApplySettings(UserSettings.Current);
    }

    public void SetTrayVisible(bool visible)
    {
        if (_notifyIcon != null)
            _notifyIcon.Visible = visible;
    }

    public void EnsureFpsTimerIfHudEnabled()
    {
        if (UserSettings.Current.MiniHudEnabled && !_fpsTimer.IsEnabled)
            _fpsTimer.Start();
    }

    public async Task<OverlayHardwareSnapshot> SampleHardwareIfDueAsync(bool forceVisible)
    {
        if (_hudWindow.IsVisible || forceVisible)
        {
            long nowMs = Environment.TickCount64;
            if (nowMs - _lastHardwareSampleTickMs >= 1500)
            {
                _lastHardwareSampleTickMs = nowMs;
                _lastOverlayHardware = await _overlayHardwareService.SampleAsync();
            }
        }
        return _lastOverlayHardware;
    }

    public void PushTelemetryToHud(TelemetrySnapshot snapshot, double[] cpuHistory, double[] memHistory, int historyCount)
    {
        if (!_hudWindow.IsVisible) return;
        _hudWindow.UpdateSnapshot(snapshot, cpuHistory, memHistory, historyCount);
        _hudWindow.UpdateHardwareSnapshot(_lastOverlayHardware);
    }

    public void ToggleMiniHud(bool show)
    {
        if (show)
        {
            _ensureTelemetryTimer(true);
            _hudWindow.ApplySettings(UserSettings.Current);
            _fpsMonitor.Start();
            _fpsTimer.Start();
            _hudWindow.UpdateFpsSnapshot(_fpsMonitor.GetSnapshot());
            _hudWindow.UpdateHardwareSnapshot(_lastOverlayHardware);
            bool wasVisible = _hudWindow.IsVisible;
            _hudWindow.Show();
            if (!wasVisible)
                _hudWindow.SnapToCorner(UserSettings.Current.OverlayPositionPreset);
        }
        else
        {
            _hudWindow.Hide();
            _fpsTimer.Stop();
            _fpsMonitor.Stop();
            if (IsOwnerInBackground)
                _ensureTelemetryTimer(false);
        }
    }

    public bool ToggleMiniHudFromShell()
    {
        bool next = !_hudWindow.IsVisible;
        UserSettings.Current.MiniHudEnabled = next;
        UserSettings.Save();
        ToggleMiniHud(next);
        _onHudStateChanged(next);
        return next;
    }

    private void OnHudClosedByUser()
    {
        UserSettings.Current.MiniHudEnabled = false;
        UserSettings.Save();
        _fpsTimer.Stop();
        _fpsMonitor.Stop();
        if (IsOwnerInBackground)
            _ensureTelemetryTimer(false);
        _onHudStateChanged(false);
    }

    private void FpsTimer_Tick(object? sender, EventArgs e)
    {
        var fps = _fpsMonitor.GetSnapshot();
        if (_hudWindow.IsVisible)
            _hudWindow.UpdateFpsSnapshot(fps);
        _onFpsUpdated(fps);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _fpsTimer.Stop();
        _fpsMonitor.Dispose();
        _overlayHardwareService.Dispose();

        _hudWindow.HudClosedByUser -= OnHudClosedByUser;
        _hudWindow.AllowClose = true;
        try { _hudWindow.Close(); }
        catch (Exception ex) { Debug.WriteLine($"HUD close notice: {ex.Message}"); }

        if (_notifyIcon != null)
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _notifyIcon = null;
        }
        _trayContextMenu?.Dispose();
        _trayContextMenu = null;
        _trayIcon?.Dispose();
        _trayIcon = null;
    }
}
