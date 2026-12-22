using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using SystemOptimizer.Core;
using SystemOptimizer.ViewModels;

namespace SystemOptimizer.Views;

public class LogEntry
{
    public required string Timestamp { get; set; } = "";
    public required string Message { get; set; } = "";
}

public partial class AgentControlView : UserControl, IOperationGateAware
{
    private readonly ObservableCollection<LogEntry> _logEntries = new();
    private bool _isInitializing;
    private MainWindow? _subscribedWindow;
    private DateTime _clearedAfterUtc = DateTime.MinValue;
    private int _loadGeneration;

    public AgentControlView()
    {
        InitializeComponent();
        LogList.ItemsSource = _logEntries;

        Loaded += AgentControlView_Loaded;
        Unloaded += AgentControlView_Unloaded;
    }

    private async void AgentControlView_Loaded(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is not MainWindow mw) return;

        SyncAgentStates();

        if (_subscribedWindow != null)
        {
            _subscribedWindow.AgentLogAdded -= OnMainWindowAgentLogAdded;
        }
        _subscribedWindow = mw;
        _subscribedWindow.AgentLogAdded += OnMainWindowAgentLogAdded;

        int gen = ++_loadGeneration;
        _logEntries.Clear();
        foreach (var entry in mw.AgentLogs)
        {
            _logEntries.Add(new LogEntry { Timestamp = entry.Timestamp, Message = entry.Message });
        }

        try
        {
            DateTime cutoff = _clearedAfterUtc;
            var auditEntries = await System.Threading.Tasks.Task.Run(() =>
                SafetyCore.AuditLogger.GetLogs()
                    .Where(a => a.Timestamp > cutoff)
                    .TakeLast(25)
                    .ToArray());
            if (gen != _loadGeneration) return;

            int insertIdx = 0;
            foreach (var audit in auditEntries)
            {
                _logEntries.Insert(insertIdx++, new LogEntry
                {
                    Timestamp = audit.Timestamp.ToLocalTime().ToString("HH:mm:ss"),
                    Message = $"[Audit/{audit.AfterState}] {audit.TweakName}: {audit.ActionDetails}"
                });
            }
        }
        catch (Exception ex)
        {
            if (gen == _loadGeneration)
            {
                _logEntries.Add(new LogEntry
                {
                    Timestamp = DateTime.Now.ToString("HH:mm:ss"),
                    Message = $"[Warning] Could not read audit history: {ex.Message}"
                });
            }
        }

        _ = Dispatcher.InvokeAsync(() => LogScroller.ScrollToEnd(), DispatcherPriority.Background);
    }

    /// <summary>Shows the live agent states. Does nothing while the page is not on screen.</summary>
    public void SyncAgentStates()
    {
        if (Window.GetWindow(this) is not MainWindow mw) return;

        _isInitializing = true;
        try
        {
            FsaToggle.IsChecked = mw.IsFullscreenAgentRunning;
            if (mw.IsFullscreenAgentRunning || AgentFsaStatus.Text != "Blocked")
                UpdateAgentBadge("FullscreenPriority", mw.IsFullscreenAgentRunning ? "Running" : "Stopped");

            GameToggle.IsChecked = mw.IsAutoGameAgentRunning;
            UpdateAgentBadge("AutoGameDetect", mw.IsAutoGameAgentRunning ? "Running" : "Idle");

            NetToggle.IsChecked = mw.IsNetworkGuardAgentRunning;
            UpdateAgentBadge("NetworkGuard", mw.IsNetworkGuardAgentRunning ? "Running" : "Stopped");
        }
        finally
        {
            _isInitializing = false;
        }
    }

    void IOperationGateAware.OnOperationGateChanged()
    {
        GameToggle.IsEnabled = !OperationGate.IsBusy;
        NetToggle.IsEnabled = !OperationGate.IsBusy;
    }

    private void AgentControlView_Unloaded(object sender, RoutedEventArgs e)
    {
        if (_subscribedWindow != null)
        {
            _subscribedWindow.AgentLogAdded -= OnMainWindowAgentLogAdded;
            _subscribedWindow = null;
        }
    }

    private void OnMainWindowAgentLogAdded(string timestamp, string message)
    {
        Dispatcher.InvokeAsync(() =>
        {
            _logEntries.Add(new LogEntry { Timestamp = timestamp, Message = message });
            if (_logEntries.Count > 300)
            {
                _logEntries.RemoveAt(0);
            }
            LogScroller.ScrollToEnd();
        });
    }

    private void FsaToggle_Toggled(object sender, bool isChecked)
    {
        if (_isInitializing) return;
        if (Window.GetWindow(this) is MainWindow mw)
        {
            mw.SetFullscreenAgent(isChecked);
            _isInitializing = true;
            try
            {
                FsaToggle.IsChecked = mw.IsFullscreenAgentRunning;
                string status = mw.IsFullscreenAgentRunning
                    ? "Running"
                    : (isChecked && !string.IsNullOrEmpty(mw.LastFullscreenAgentError) ? "Blocked" : "Stopped");
                UpdateAgentBadge("FullscreenPriority", status);
            }
            finally { _isInitializing = false; }

            if (isChecked && !mw.IsFullscreenAgentRunning && !string.IsNullOrEmpty(mw.LastFullscreenAgentError))
            {
                Components.ReportDialog.ShowDialog("Fullscreen Priority Agent", mw.LastFullscreenAgentError);
            }
        }
    }

    private async void GameToggle_Toggled(object sender, bool isChecked)
    {
        if (_isInitializing) return;
        GameToggle.IsEnabled = false;
        try
        {
            if (Window.GetWindow(this) is MainWindow mw)
            {
                await mw.SetAutoGameAgentAsync(isChecked);
                SyncAgentStates();
            }
        }
        catch (Exception ex)
        {
            Services.ErrorRouter.Report("AgentControlView", "GameToggle", ex);
            SyncAgentStates(); // The switch goes back to what is really running.
            UpdateAgentBadge("AutoGameDetect", "Error");
        }
        finally
        {
            GameToggle.IsEnabled = !OperationGate.IsBusy;
        }
    }

    private async void NetToggle_Toggled(object sender, bool isChecked)
    {
        if (_isInitializing) return;
        NetToggle.IsEnabled = false;
        try
        {
            if (Window.GetWindow(this) is MainWindow mw)
            {
                await mw.SetNetworkGuardAgentAsync(isChecked);
                SyncAgentStates();
            }
        }
        catch (Exception ex)
        {
            Services.ErrorRouter.Report("AgentControlView", "NetToggle", ex);
            SyncAgentStates();
            UpdateAgentBadge("NetworkGuard", "Error");
        }
        finally
        {
            NetToggle.IsEnabled = !OperationGate.IsBusy;
        }
    }

    private void ClearLogs_Click(object sender, RoutedEventArgs e)
    {
        _clearedAfterUtc = DateTime.UtcNow;
        _logEntries.Clear();
        if (Window.GetWindow(this) is MainWindow mw)
        {
            mw.AgentLogs.Clear();
            mw.AppendAgentLog("Log view cleared by user.");
        }
    }


    private void UpdateAgentBadge(string agentName, string status)
    {
        switch (agentName)
        {
            case "FullscreenPriority":
                AgentFsaStatus.Text = status;
                SetStatusDot(AgentFsaDot, AgentFsaStatus, status);
                break;
            case "AutoGameDetect":
                AgentGameStatus.Text = status;
                SetStatusDot(AgentGameDot, AgentGameStatus, status);
                break;
            case "NetworkGuard":
                AgentNetStatus.Text = status;
                SetStatusDot(AgentNetDot, AgentNetStatus, status);
                break;
        }
    }

    public void RefreshThemeBrushes()
    {
        UpdateAgentBadge("FullscreenPriority", AgentFsaStatus.Text);
        UpdateAgentBadge("AutoGameDetect", AgentGameStatus.Text);
        UpdateAgentBadge("NetworkGuard", AgentNetStatus.Text);
    }

    private void SetStatusDot(System.Windows.Shapes.Ellipse dot, TextBlock label, string status)
    {
        string key = status switch
        {
            "Running" => "StatusSuccess",
            "Blocked" => "StatusWarning",
            "Idle" => "TextTertiary",
            "Stopped" => "TextTertiary",
            "Error" => "StatusError",
            _ => "TextTertiary"
        };

        dot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, key);
        label.SetResourceReference(TextBlock.ForegroundProperty, key);
    }
}
