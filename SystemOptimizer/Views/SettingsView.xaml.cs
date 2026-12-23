using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using SystemOptimizer.Components;
using SystemOptimizer.Core;
using SystemOptimizer.Services;
using SystemOptimizer.ViewModels;

namespace SystemOptimizer.Views;

public partial class SettingsView : UserControl, IOperationGateAware
{
    private bool _isInitializing;
    private bool _isRecoveryBusy;
    private bool _isUpdatePolicyBusy;
    private bool _canPruneRecovery;
    private Guid? _recoveryOperationId;
    private int _recoveryRefreshGeneration;

    public SettingsView()
    {
        InitializeComponent();
        PopulateAboutMetadata();
        PopulateLegacyPanels();
        Loaded += async (s, e) =>
        {
            SyncSettingsState();
            await RefreshRecoveryAsync();
        };
    }

    void IOperationGateAware.OnOperationGateChanged() => UpdateChangeButtons();

    private void UpdateChangeButtons()
    {
        bool canChange = !OperationGate.IsBusy;
        foreach (var button in new[]
                 {
                     RevertAllTweaksButton, CreateBackupBtn, ImportFingerprintBtn, TrimSsdBtn, PurgeShadersBtn,
                     FixRuntimesBtn, StripAudioBtn, KillCopilotBtn
                 })
            button.IsEnabled = canChange;

        UpdatesSecurityBtn.IsEnabled = canChange && !_isUpdatePolicyBusy;
        UpdatesDisableBtn.IsEnabled = canChange && !_isUpdatePolicyBusy;
        UpdatesDefaultBtn.IsEnabled = canChange && !_isUpdatePolicyBusy;
        RestoreOperationButton.IsEnabled = canChange && !_isRecoveryBusy && _recoveryOperationId != null;
        KeepCurrentValuesButton.IsEnabled = RestoreOperationButton.IsEnabled;
        RetainRecoveryButton.IsEnabled = canChange && !_isRecoveryBusy && _canPruneRecovery;
    }

    private static IDisposable? EnterGate(string operationName, string dialogTitle)
    {
        var gate = OperationGate.TryEnter(operationName);
        if (gate == null) ReportDialog.ShowDialog(dialogTitle, OperationGate.BusyMessage);
        return gate;
    }

    private void ShowPersistenceWarning()
    {
        SettingsPersistenceText.Text = UserSettings.PersistenceWarning ?? "";
        SyncPersistenceVisibility();
    }

    // The category filter shows every element of a category, so an empty warning has to be hidden again.
    private void SyncPersistenceVisibility()
    {
        bool categoryShown = SettingsRootStack.Children.OfType<FrameworkElement>()
            .Any(fe => fe != SettingsPersistenceText && Equals(fe.Tag, SettingsPersistenceText.Tag) && fe.Visibility == Visibility.Visible);
        SettingsPersistenceText.Visibility = categoryShown && !string.IsNullOrEmpty(SettingsPersistenceText.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void PopulateAboutMetadata()
    {
        if (AboutVersionText != null)
            AboutVersionText.Text = AppVersion.Tag;
        if (AboutRuntimeText != null)
        {
            string arch = Environment.Is64BitProcess ? "win-x64" : "win-x86";
            AboutRuntimeText.Text = $".NET {Environment.Version.Major} · {arch}";
        }
    }

    private void PopulateLegacyPanels()
    {
        LegacyPanelsWrap.Children.Clear();
        foreach (var panel in LegacyPanelService.Panels)
        {
            var slot = new Border { Margin = new Thickness(0, 0, 8, 8) };
            var contentPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            contentPanel.Children.Add(IconHelper.CreateInlineIcon(
                IconHelper.ResolveLegacyPanelIconKey(panel.Id),
                "AccentPrimary",
                13,
                new Thickness(0, 0, 8, 0)));
            contentPanel.Children.Add(new TextBlock
            {
                Text = panel.Name,
                VerticalAlignment = VerticalAlignment.Center
            });

            var btn = new Button
            {
                Content = contentPanel,
                MinWidth = 156,
                Margin = new Thickness(0),
                Tag = panel.Id,
                ToolTip = $"{panel.Description} ({panel.Target})"
            };
            btn.SetResourceReference(StyleProperty, "GhostButton");
            AutomationProperties.SetName(btn, $"Open {panel.Name}");
            btn.Click += LegacyPanel_Click;
            slot.Child = btn;
            LegacyPanelsWrap.Children.Add(slot);
        }
    }

    public void SelectCategory(string category)
    {
        string normalized = string.IsNullOrWhiteSpace(category) ? "All" : category.Trim();
        foreach (var child in SettingsCategoryChipsPanel.Children)
        {
            if (child is System.Windows.Controls.Primitives.ToggleButton chip)
            {
                chip.IsChecked = string.Equals(chip.Tag?.ToString(), normalized, StringComparison.OrdinalIgnoreCase);
            }
        }

        bool showAll = string.Equals(normalized, "All", StringComparison.OrdinalIgnoreCase);
        string targetTag = "Cat:" + normalized;
        foreach (var child in SettingsRootStack.Children)
        {
            if (child is FrameworkElement fe && fe.Tag is string tag && tag.StartsWith("Cat:", StringComparison.Ordinal))
            {
                fe.Visibility = (showAll || string.Equals(tag, targetTag, StringComparison.OrdinalIgnoreCase))
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
        }
        SyncPersistenceVisibility();
    }

    private void SettingsCategoryChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Primitives.ToggleButton chip)
        {
            SelectCategory(chip.Tag?.ToString() ?? "All");
        }
    }

    private void LegacyPanel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string id) return;
        var (launched, message) = LegacyPanelService.Launch(id);
        if (Application.Current?.MainWindow is MainWindow main)
            main.ShowToast(message);
        if (!launched)
            ReportDialog.ShowDialog("Legacy Windows Panel", message);
    }

    public void SyncSettingsState()
    {
        _isInitializing = true;
        try
        {
            TrayToggle.IsChecked = UserSettings.Current.MinimizeToTray;
            HighContrastToggle.IsChecked = UserSettings.Current.HighContrastEnabled;
            if (OnlineIconsToggle != null)
                OnlineIconsToggle.IsChecked = UserSettings.Current.AllowOnlinePackageIcons;
            UpdateCheckToggle.IsChecked = UserSettings.Current.CheckForUpdates == true;
            ShowPersistenceWarning();
            SyncUpdatePolicyButtons();
            SyncCopilotButton();
            SyncAudioButton();
        }
        finally
        {
            _isInitializing = false;
        }
    }

    private void SyncUpdatePolicyButtons()
    {
        bool securityApplied = TweakRegistry.TweakStates.TryGetValue("Windows Updates: Security Mode (Recommended)", out bool s) && s;
        bool disableApplied = TweakRegistry.TweakStates.TryGetValue("Windows Updates: Disable Auto-Update Policy", out bool d) && d;
        UpdatesSecurityBtn.Content = securityApplied ? "REVERT SECURITY" : "SECURITY MODE";
        UpdatesDisableBtn.Content = disableApplied ? "REVERT DISABLE" : "DISABLE POLICY";
        if (securityApplied)
            UpdatePolicyStatusText.Text = "Active policy: Security Mode (Feature +365d, Quality +4d, Driver updates excluded).";
        else if (disableApplied)
            UpdatePolicyStatusText.Text = "Active policy: Automatic Updates Disabled (Caution — restore when ready).";
        else
            UpdatePolicyStatusText.Text = "Active policy: Default Windows Update behavior (no WinUtil update policy active).";
    }

    private void SyncCopilotButton()
    {
        if (KillCopilotBtn == null) return;
        bool applied = TweakRegistry.TweakStates.TryGetValue("Kill Copilot & Recall", out bool state) && state;
        KillCopilotBtn.Content = applied ? "REVERT AI" : "BLOCK AI";
    }

    private void SyncAudioButton()
    {
        if (StripAudioBtn == null) return;
        bool applied = TweakRegistry.TweakStates.TryGetValue("Audio Latency Stripper", out bool state) && state;
        StripAudioBtn.Content = applied ? "REVERT AUDIO" : "STRIP AUDIO";
    }

    private void TrayToggle_Toggled(object sender, bool isChecked)
    {
        if (_isInitializing) return;
        UserSettings.Current.MinimizeToTray = isChecked;
        UserSettings.Save();
        ShowPersistenceWarning();
    }

    private void HighContrastToggle_Toggled(object sender, bool isChecked)
    {
        if (_isInitializing) return;
        UserSettings.Current.HighContrastEnabled = isChecked;
        UserSettings.Save();
        ShowPersistenceWarning();
        if (Application.Current is App app)
        {
            app.ApplyTheme(isChecked);
        }
    }

    private void OnlineIconsToggle_Toggled(object sender, bool isChecked)
    {
        if (_isInitializing) return;
        UserSettings.Current.AllowOnlinePackageIcons = isChecked;
        UserSettings.Save();
        ShowPersistenceWarning();
    }

    private void UpdateCheckToggle_Toggled(object sender, bool isChecked)
    {
        if (_isInitializing) return;
        UserSettings.Current.CheckForUpdates = isChecked;
        UserSettings.Save();
        ShowPersistenceWarning();
        if (Window.GetWindow(this) is MainWindow main) _ = main.StartUpdateChecksAsync();
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        CheckUpdatesBtn.IsEnabled = false;
        CheckUpdatesBtn.Content = "CHECKING...";
        try
        {
            var result = Window.GetWindow(this) is MainWindow main
                ? await main.CheckForUpdatesAsync()
                : await AppUpdateService.CheckAsync();
            UpdateStatusText.Text = result.Message;
        }
        catch (Exception ex)
        {
            ErrorRouter.Report("SettingsView", "CheckUpdates", ex);
            UpdateStatusText.Text = $"Could not check for updates: {ex.Message}";
        }
        finally
        {
            UpdateStatusText.Visibility = Visibility.Visible;
            CheckUpdatesBtn.Content = "CHECK FOR UPDATES";
            CheckUpdatesBtn.IsEnabled = true;
        }
    }

    private void ResetAppSettings_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmationDialog.Show(
                "Reset App Preferences",
                "Reset all Zero Inertia preferences (theme, tray behavior, online icon opt-in, update checks, and Overlay Studio layout) back to factory defaults?"))
            return;

        UserSettings.ResetAllToDefaults();
        if (Application.Current is App app)
            app.ApplyTheme(UserSettings.Current.HighContrastEnabled);
        if (Window.GetWindow(this) is MainWindow mw)
        {
            mw.ToggleMiniHud(false);
            mw.ApplyOverlaySettings();
            mw.ShowToast(UserSettings.PersistenceWarning ?? "App preferences reset to factory defaults");
        }
        SyncSettingsState();
    }

    private async void RevertAllTweaks_Click(object sender, RoutedEventArgs e)
    {
        if (_isRecoveryBusy || Window.GetWindow(this) is not MainWindow main) return;
        _isRecoveryBusy = true;
        RevertAllTweaksButton.IsEnabled = false;
        RevertAllTweaksButton.Content = "REVERTING...";
        try
        {
            var result = await main.RevertAllAppliedTweaksAsync();
            if (result.Outcome is RevertAllOutcome.Completed or RevertAllOutcome.NothingToRevert)
                ReportDialog.ShowDialog(
                    result.Failed > 0 ? "Revert Finished With Problems"
                        : result.Outcome == RevertAllOutcome.Completed ? "All Tweaks Reverted" : "Nothing To Revert",
                    result.Summary);
        }
        catch (Exception ex)
        {
            ErrorRouter.Report("SettingsView", "RevertAllTweaks", ex);
            ReportDialog.ShowDialog("Revert All Tweaks", ex.Message);
        }
        finally
        {
            RevertAllTweaksButton.Content = "REVERT ALL TWEAKS";
            _isRecoveryBusy = false;
            UpdateChangeButtons();
            await RefreshRecoveryAsync();
            SyncSettingsState();
        }
    }

    private async void CreateBackup_Click(object sender, RoutedEventArgs e)
    {
        if (_isRecoveryBusy) return;
        using var gate = EnterGate("Creating a restore point", "Windows System Restore");
        if (gate == null) return;
        _isRecoveryBusy = true;
        CreateBackupBtn.IsEnabled = false;
        CreateBackupBtn.Content = "CREATING...";
        try
        {
            var (ok, message) = await StateSnapshotService.CreateSystemRestorePointDetailedAsync("Zero Inertia Manual Backup");
            ReportDialog.ShowDialog(ok ? "System Restore Point Created" : "Windows System Restore", message);
            if (Window.GetWindow(this) is MainWindow mw)
                mw.ShowToast(ok ? "System Restore checkpoint created" : "System Restore check completed");
        }
        catch (Exception ex)
        {
            ErrorRouter.Report("SettingsView", "CreateBackup", ex);
            ReportDialog.ShowDialog("Windows System Restore", $"Failed to create restore point: {ex.Message}");
        }
        finally
        {
            CreateBackupBtn.Content = "CREATE BACKUP";
            _isRecoveryBusy = false;
            gate.Dispose();
            UpdateChangeButtons();
        }
    }

    private void RestoreBackup_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            SafetyCore.AuditLogger.LogAction("SystemRestoreWizard", RiskTier.Safe, "Launched native Windows System Restore wizard (rstrui.exe)", "Closed", "Launched");
            Process.Start(new ProcessStartInfo("rstrui.exe") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ErrorRouter.Report("SettingsView", "RestoreBackup", ex);
            ReportDialog.ShowDialog("Windows System Restore", $"Could not launch Windows System Restore (rstrui.exe): {ex.Message}\n\n{StateSnapshotService.SystemRestoreGuidance}");
        }
    }

    private async Task RefreshRecoveryAsync()
    {
        if (_isRecoveryBusy) return;
        int generation = ++_recoveryRefreshGeneration;
        var inspection = await Task.Run(StateSnapshotService.InspectRecovery);
        if (_isRecoveryBusy || generation != _recoveryRefreshGeneration) return;
        // One unreadable record must not block the others, so the readable ones stay restorable.
        _recoveryOperationId = inspection.Operations.FirstOrDefault(o => o.Stage != Core.Recovery.RecoveryStage.Restored)?.OperationId;
        RecoveryStatusText.Text = inspection.Description + "\n" + string.Join("\n", inspection.Operations.Take(5)
            .Select(o => $"{o.StartedAt.LocalDateTime:yyyy-MM-dd HH:mm} — {o.ActionId} — {o.Stage} — {o.OperationId}" +
                (string.IsNullOrEmpty(o.RecoveryError) ? "" : "\n    " + o.RecoveryError)));
        _canPruneRecovery = inspection.Error == null && inspection.Operations.Any(o => o.Stage == Core.Recovery.RecoveryStage.Restored);
        UpdateChangeButtons();
        string legacy = await Task.Run(StateSnapshotService.InspectLegacyStorage);
        if (!_isRecoveryBusy && generation == _recoveryRefreshGeneration) LegacyRecoveryText.Text = legacy;
    }

    private async void RefreshRecovery_Click(object sender, RoutedEventArgs e)
    {
        try { await RefreshRecoveryAsync(); }
        catch (Exception ex) { ErrorRouter.Report("SettingsView", "RefreshRecovery", ex); }
    }

    private static void ProbeAndSyncPolicyTweakStates()
    {
        foreach (string id in new[] { "winutil.updates.security", "winutil.updates.disable-policy" })
        {
            var action = TweakRegistry.RegisteredTweaks
                .OfType<Core.RegistryOperations.IAsyncTweakAction>()
                .FirstOrDefault(t => t.ActionId.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (action != null)
            {
                try { TweakRegistry.TweakStates[action.Name] = action.IsApplied; }
                catch (Exception ex) { Debug.WriteLine($"Policy probe error ({id}): {ex.Message}"); }
            }
        }
    }

    private static void ReprobeAllRecoverableTweaks()
    {
        foreach (var action in TweakRegistry.RegisteredTweaks.OfType<Core.RegistryOperations.IAsyncTweakAction>())
        {
            try { TweakRegistry.TweakStates[action.Name] = action.IsApplied; }
            catch (Exception ex) { Debug.WriteLine($"Tweak re-probe error ({action.ActionId}): {ex.Message}"); }
        }
    }

    private async void RestoreOperation_Click(object sender, RoutedEventArgs e)
    {
        if (_isRecoveryBusy || _recoveryOperationId is not { } selected) return;
        if (!ConfirmationDialog.Show("Restore recorded operation",
            $"Restore operation {selected}? Recorded resources are restored in reverse dependency order. External conflicts are preserved; failed recovery remains available. Explorer will not be terminated.")) return;
        using var gate = EnterGate("Restoring a recorded operation", "Restore recorded operation");
        if (gate == null) return;
        _isRecoveryBusy = true;
        RestoreOperationButton.IsEnabled = RetainRecoveryButton.IsEnabled = false;
        try
        {
            var result = await Task.Run(() => SafetyCore.RestoreLatestRecoveryAsync(selectedOperationId: selected));
            await Task.Run(ReprobeAllRecoverableTweaks);
            ReportDialog.ShowDialog(result.Success ? "Recovery result" : "Recovery needs attention",
                result.Message + (result.Error == null ? "" : "\nPrimary error: " + result.Error) +
                (result.RecoveryError == null ? "" : "\nRecovery error: " + result.RecoveryError));
            if (Application.Current?.MainWindow is MainWindow main) main.SyncAllTweakViews();
        }
        catch (Exception error)
        {
            ErrorRouter.Report("SettingsView", "RestoreOperation", error);
            ReportDialog.ShowDialog("Recovery needs attention", error.Message);
        }
        finally { _isRecoveryBusy = false; gate.Dispose(); SyncUpdatePolicyButtons(); await RefreshRecoveryAsync(); }
    }

    private async void KeepCurrentValues_Click(object sender, RoutedEventArgs e)
    {
        if (_isRecoveryBusy || _recoveryOperationId is not { } selected) return;
        if (!ConfirmationDialog.Show("Keep current values",
            $"Close record {selected} and keep the values that are set now? The original values can no longer be restored from it.")) return;
        using var gate = EnterGate("Closing a recovery record", "Keep current values");
        if (gate == null) return;
        _isRecoveryBusy = true;
        UpdateChangeButtons();
        try
        {
            var result = await SafetyCore.CloseRecoveryKeepingCurrentValuesAsync(selected);
            ReportDialog.ShowDialog(result.Success ? "Record closed" : "The record was not closed",
                result.Message + (result.Error == null ? "" : "\n" + result.Error));
        }
        catch (Exception error)
        {
            ErrorRouter.Report("SettingsView", "KeepCurrentValues", error);
            ReportDialog.ShowDialog("The record was not closed", error.Message);
        }
        finally { _isRecoveryBusy = false; gate.Dispose(); await RefreshRecoveryAsync(); }
    }

    private async void RetainRecovery_Click(object sender, RoutedEventArgs e)
    {
        if (_isRecoveryBusy) return;
        if (!ConfirmationDialog.Show("Prune completed recovery history",
            "Keep the newest 32 completed operation manifests. Active, interrupted and migrated legacy records are retained. Content backups are retained. Each manifest deletion is audited.")) return;
        using var gate = EnterGate("Pruning recovery history", "Recovery retention");
        if (gate == null) return;
        _isRecoveryBusy = true;
        RestoreOperationButton.IsEnabled = RetainRecoveryButton.IsEnabled = false;
        try { int removed = await SafetyCore.RetainCompletedRecoveryAsync(); ReportDialog.ShowDialog("Recovery retention", $"Removed {removed} completed operation manifests. Active recovery data was retained."); }
        catch (Exception error) { ReportDialog.ShowDialog("Retention incomplete", "History pruning did not finish. Review the audit before retrying.\n" + error.Message); }
        finally { _isRecoveryBusy = false; gate.Dispose(); await RefreshRecoveryAsync(); }
    }

    private async void ExportFingerprint_Click(object sender, RoutedEventArgs e)
    {
        if (TweakLoader.IsLoading)
        {
            ReportDialog.ShowDialog("Please wait", "Zero Inertia is still reading the current tweaks. Try again in a few seconds.");
            return;
        }
        var dlg = new SaveFileDialog
        {
            Filter = "JSON files (*.json)|*.json",
            FileName = $"ZeroInertia_Fingerprint_{DateTime.Now:yyyyMMdd_HHmmss}.json",
            Title = "Export System Fingerprint"
        };

        if (dlg.ShowDialog() == true)
        {
            var btn = (Button)sender;
            btn.IsEnabled = false;
            btn.Content = "EXPORTING...";

            try
            {
                await Task.Run(() => ProfileManager.ExportProfile(dlg.FileName));
                btn.Content = "EXPORTED";
                ReportDialog.ShowDialog("System Fingerprint Exported",
                    $"Saved current tweak fingerprint to:\n{dlg.FileName}");

                await Task.Delay(1200);
                btn.Content = "EXPORT";
                btn.IsEnabled = true;
            }
            catch (Exception ex)
            {
                ErrorRouter.Report("SettingsView", "ExportFingerprint", ex);
                btn.Content = "EXPORT";
                btn.IsEnabled = true;
                ReportDialog.ShowDialog("Export Failed", $"Could not export system fingerprint:\n{ex.Message}");
            }
        }
    }

    private async void ImportFingerprint_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Filter = "JSON files (*.json)|*.json",
            Title = "Import System Fingerprint"
        };

        if (dlg.ShowDialog() == true)
        {
            ProfilePreview preview;
            try { preview = await ProfileManager.PreviewProfileAsync(dlg.FileName); }
            catch (Exception ex)
            {
                ErrorRouter.Report("SettingsView", "PreviewFingerprint", ex);
                ReportDialog.ShowDialog("Import Failed", $"Could not read the fingerprint:\n{ex.Message}");
                return;
            }
            if (!preview.Success || preview.WillApplyCount == 0)
            {
                ReportDialog.ShowDialog(preview.Success ? "Import System Fingerprint" : "Import Failed", preview.Summary);
                return;
            }
            if (!ConfirmationDialog.Show("Import System Fingerprint",
                $"{preview.Summary}\n\nIf a step fails, the tweaks this import had applied are reverted."))
                return;

            using var gate = EnterGate("Importing a fingerprint", "Import System Fingerprint");
            if (gate == null) return;
            var btn = (Button)sender;
            btn.IsEnabled = false;
            btn.Content = "IMPORTING...";

            try
            {
                var result = await Task.Run(() => ProfileManager.ImportAndApplyProfileAsync(dlg.FileName));
                gate.Dispose();
                if (Application.Current?.MainWindow is MainWindow main)
                    main.SyncAllTweakViews();
                await RefreshRecoveryAsync();

                if (result.Success)
                {
                    btn.Content = "IMPORTED";
                    ReportDialog.ShowDialog("System Fingerprint Imported", result.Summary);
                    await Task.Delay(1200);
                }
                else
                {
                    ReportDialog.ShowDialog("Import Failed", result.Summary);
                }
            }
            catch (Exception ex)
            {
                ErrorRouter.Report("SettingsView", "ImportFingerprint", ex);
                ReportDialog.ShowDialog("Import Failed", $"Could not import system fingerprint:\n{ex.Message}");
            }
            finally
            {
                btn.Content = "IMPORT";
                gate.Dispose();
                UpdateChangeButtons();
            }
        }
    }

    private async void ExportEnvReport_Click(object sender, RoutedEventArgs e)
    {
        if (TweakLoader.IsLoading)
        {
            ReportDialog.ShowDialog("Please wait", "Zero Inertia is still reading the current tweaks. Try again in a few seconds.");
            return;
        }
        var dlg = new SaveFileDialog
        {
            Filter = "JSON files (*.json)|*.json",
            FileName = $"ZeroInertia_EnvironmentReport_{DateTime.Now:yyyyMMdd_HHmmss}.json",
            Title = "Export Offline Environment Report"
        };

        if (dlg.ShowDialog() == true)
        {
            var btn = (Button)sender;
            btn.IsEnabled = false;
            btn.Content = "EXPORTING...";
            try
            {
                await Task.Run(() => EnvironmentReportService.ExportToFile(dlg.FileName));
                btn.Content = "EXPORTED";
                ReportDialog.ShowDialog("Environment Report Exported",
                    $"Saved read-only offline diagnostics report to:\n{dlg.FileName}");
                await Task.Delay(1200);
            }
            catch (Exception ex)
            {
                ErrorRouter.Report("SettingsView", "ExportEnvReport", ex);
                ReportDialog.ShowDialog("Export Failed", $"Could not export environment report:\n{ex.Message}");
            }
            finally
            {
                btn.Content = "EXPORT REPORT";
                btn.IsEnabled = true;
            }
        }
    }

    private async void TrimSsd_Click(object sender, RoutedEventArgs e)
    {
        using var gate = EnterGate("Trimming the SSD", "Trim SSD");
        if (gate == null) return;
        var btn = (Button)sender;
        btn.IsEnabled = false;
        btn.Content = "TRIMMING...";
        try
        {
            var result = await Task.Run(() => HardwareService.TrimSsdWithResultAsync());
            gate.Dispose();
            if (result.Success)
            {
                if (Window.GetWindow(this) is MainWindow mw) mw.ShowToast("SSD TRIM optimization completed");
            }
            else if (result.Cancelled)
            {
                if (Window.GetWindow(this) is MainWindow mw) mw.ShowToast("SSD TRIM cancelled");
            }
            else
            {
                ReportDialog.ShowDialog("Trim SSD", result.Error ?? "SSD TRIM did not complete.");
            }
        }
        catch (Exception ex)
        {
            ErrorRouter.Report("SettingsView", "TrimSsd", ex);
            ReportDialog.ShowDialog("Trim SSD", ex.Message);
        }
        finally
        {
            btn.Content = "TRIM SSD";
            gate.Dispose();
            UpdateChangeButtons();
        }
    }

    private async void CheckSmart_Click(object sender, RoutedEventArgs e)
    {
        var btn = (Button)sender;
        btn.IsEnabled = false;
        btn.Content = "CHECKING...";
        try
        {
            var report = await HardwareService.GetDriveHealthAsync();
            SmartStatusText.Text = report.Summary;
            SmartStatusText.SetResourceReference(TextBlock.ForegroundProperty, report.Overall switch
            {
                DriveHealthStatus.Healthy => "StatusSuccess",
                DriveHealthStatus.Unhealthy => "StatusError",
                DriveHealthStatus.Warning => "StatusWarning",
                _ => "TextSecondary"
            });
            ReportDialog.ShowDialog("S.M.A.R.T. Drive Health", report.Details);
        }
        catch (Exception ex)
        {
            ErrorRouter.Report("SettingsView", "CheckSmart", ex);
            SmartStatusText.Text = $"Check failed: {ex.Message}";
            SmartStatusText.SetResourceReference(TextBlock.ForegroundProperty, "StatusError");
        }
        finally
        {
            btn.Content = "CHECK SMART";
            btn.IsEnabled = true;
        }
    }

    private async void CheckXmp_Click(object sender, RoutedEventArgs e)
    {
        var btn = (Button)sender;
        btn.IsEnabled = false;
        btn.Content = "CHECKING...";
        try
        {
            var result = await HardwareService.CheckXmpStatusAsync();
            XmpStatusText.Text = result.message;
            XmpStatusText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
        }
        catch (Exception ex)
        {
            ErrorRouter.Report("SettingsView", "CheckXmp", ex);
            XmpStatusText.Text = $"Check failed: {ex.Message}";
            XmpStatusText.SetResourceReference(TextBlock.ForegroundProperty, "StatusError");
        }
        finally
        {
            btn.Content = "CHECK RAM";
            btn.IsEnabled = true;
        }
    }

    private async void PurgeShaders_Click(object sender, RoutedEventArgs e)
    {
        using var gate = EnterGate("Deleting shader caches", "Purge Shaders");
        if (gate == null) return;
        var btn = (Button)sender;
        btn.IsEnabled = false;
        btn.Content = "PURGING...";
        try
        {
            var purge = await Task.Run(HardwareService.PurgeShaderCachesAsync);
            var result = purge.Execution;
            gate.Dispose();
            if (result.Success)
            {
                if (Window.GetWindow(this) is MainWindow mw) mw.ShowToast(purge.Message);
            }
            else if (result.Cancelled)
            {
                if (Window.GetWindow(this) is MainWindow mw) mw.ShowToast("Shader cache purge cancelled");
            }
            else
            {
                ReportDialog.ShowDialog("Purge Shaders", result.Error ?? "Shader cache purge failed.");
            }
        }
        catch (Exception ex)
        {
            ErrorRouter.Report("SettingsView", "PurgeShaders", ex);
            ReportDialog.ShowDialog("Purge Shaders", ex.Message);
        }
        finally
        {
            btn.Content = "PURGE SHADERS";
            gate.Dispose();
            UpdateChangeButtons();
        }
    }

    private async void StripAudio_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is not MainWindow main) return;
        const string actionId = "core.audio-latency";
        const string tweakName = "Audio Latency Stripper";
        bool applied = TweakRegistry.TweakStates.TryGetValue(tweakName, out bool state) && state;

        var btn = (Button)sender;
        btn.IsEnabled = false;
        btn.Content = applied ? "RESTORING..." : "STRIPPING...";
        try
        {
            bool ok = applied
                ? await main.RevertTweakAsync(actionId)
                : await main.ApplyTweakAsync(actionId);
            await RefreshRecoveryAsync();
            if (ok)
            {
                btn.Content = applied ? "RESTORED" : "APPLIED";
                await Task.Delay(1000);
            }
        }
        catch (Exception ex)
        {
            ErrorRouter.Report("SettingsView", "StripAudio", ex);
            ReportDialog.ShowDialog("Audio Latency Stripper", ex.Message);
        }
        finally
        {
            SyncAudioButton();
            UpdateChangeButtons();
        }
    }

    private async void CheckRefreshRate_Click(object sender, RoutedEventArgs e)
    {
        var btn = (Button)sender;
        btn.IsEnabled = false;
        btn.Content = "CHECKING...";
        try
        {
            int? hz = await HardwareService.GetDisplayRefreshRateAsync();
            ReportDialog.ShowDialog("Current Refresh Rate",
                hz.HasValue
                    ? $"Primary desktop display mode reports {hz.Value} Hz (EnumDisplaySettings).\nThis is a read-only check; no display setting was changed. Variable refresh behavior is not measured."
                    : "Refresh rate unavailable. Windows did not return a valid current primary display mode. No display setting was changed.");
        }
        catch (Exception ex)
        {
            ErrorRouter.Report("SettingsView", "CheckRefreshRate", ex);
            ReportDialog.ShowDialog("Refresh Rate Check", ex.Message);
        }
        finally
        {
            btn.Content = "CHECK REFRESH RATE";
            btn.IsEnabled = true;
        }
    }

    private async void FixRuntimes_Click(object sender, RoutedEventArgs e)
    {
        using var gate = EnterGate("Installing runtimes", "VC++ & DirectX Fix");
        if (gate == null) return;
        var btn = (Button)sender;
        btn.IsEnabled = false;
        btn.Content = "INSTALLING...";
        try
        {
            var result = await Task.Run(() => DebloatService.FixRuntimesWithResultAsync());
            gate.Dispose();
            if (result.Success)
            {
                if (Window.GetWindow(this) is MainWindow mw) mw.ShowToast("VC++ & DirectX runtimes verified/installed");
            }
            else if (result.Cancelled)
            {
                if (Window.GetWindow(this) is MainWindow mw) mw.ShowToast("Runtime installation cancelled");
            }
            else
            {
                ReportDialog.ShowDialog("VC++ & DirectX Fix", result.Error ?? "Runtime installation failed.");
            }
        }
        catch (Exception ex)
        {
            ErrorRouter.Report("SettingsView", "FixRuntimes", ex);
            ReportDialog.ShowDialog("VC++ & DirectX Fix", ex.Message);
        }
        finally
        {
            btn.Content = "FIX RUNTIMES";
            gate.Dispose();
            UpdateChangeButtons();
        }
    }

    private async void KillCopilot_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is not MainWindow main) return;
        const string actionId = "core.disable-copilot-recall";
        const string tweakName = "Kill Copilot & Recall";
        bool applied = TweakRegistry.TweakStates.TryGetValue(tweakName, out bool state) && state;

        var btn = (Button)sender;
        btn.IsEnabled = false;
        btn.Content = applied ? "RESTORING..." : "BLOCKING...";
        try
        {
            bool ok = applied
                ? await main.RevertTweakAsync(actionId)
                : await main.ApplyTweakAsync(actionId);
            await RefreshRecoveryAsync();
            if (ok)
            {
                btn.Content = applied ? "RESTORED" : "BLOCKED";
                await Task.Delay(1200);
            }
        }
        catch (Exception ex)
        {
            ErrorRouter.Report("SettingsView", "KillCopilot", ex);
            ReportDialog.ShowDialog("Copilot Blocker", ex.Message);
        }
        finally
        {
            SyncCopilotButton();
            UpdateChangeButtons();
        }
    }

    private void SetUpdatePolicyControlsEnabled(bool enabled)
    {
        _isUpdatePolicyBusy = !enabled;
        UpdateChangeButtons();
    }

    private async void UpdatesSecurity_Click(object sender, RoutedEventArgs e)
    {
        if (_isUpdatePolicyBusy || Window.GetWindow(this) is not MainWindow main) return;
        const string actionId = "winutil.updates.security";
        const string name = "Windows Updates: Security Mode (Recommended)";
        bool isApplied = TweakRegistry.TweakStates.TryGetValue(name, out bool s) && s;
        SetUpdatePolicyControlsEnabled(false);
        UpdatesSecurityBtn.Content = isApplied ? "RESTORING..." : "APPLYING...";
        try
        {
            if (isApplied) await main.RevertTweakAsync(actionId);
            else await main.ApplyTweakAsync(actionId);
            await Task.Run(ProbeAndSyncPolicyTweakStates);
            SyncUpdatePolicyButtons();
            await RefreshRecoveryAsync();
        }
        catch (Exception ex)
        {
            ErrorRouter.Report("SettingsView", "UpdatesSecurity", ex);
            ReportDialog.ShowDialog("Windows Update Policy", ex.Message);
        }
        finally
        {
            SetUpdatePolicyControlsEnabled(true);
            SyncUpdatePolicyButtons();
        }
    }

    private async void UpdatesDisable_Click(object sender, RoutedEventArgs e)
    {
        if (_isUpdatePolicyBusy || Window.GetWindow(this) is not MainWindow main) return;
        const string actionId = "winutil.updates.disable-policy";
        const string name = "Windows Updates: Disable Auto-Update Policy";
        bool isApplied = TweakRegistry.TweakStates.TryGetValue(name, out bool d) && d;
        SetUpdatePolicyControlsEnabled(false);
        UpdatesDisableBtn.Content = isApplied ? "RESTORING..." : "APPLYING...";
        try
        {
            if (isApplied) await main.RevertTweakAsync(actionId);
            else await main.ApplyTweakAsync(actionId);
            await Task.Run(ProbeAndSyncPolicyTweakStates);
            SyncUpdatePolicyButtons();
            await RefreshRecoveryAsync();
        }
        catch (Exception ex)
        {
            ErrorRouter.Report("SettingsView", "UpdatesDisable", ex);
            ReportDialog.ShowDialog("Windows Update Policy", ex.Message);
        }
        finally
        {
            SetUpdatePolicyControlsEnabled(true);
            SyncUpdatePolicyButtons();
        }
    }

    private async void UpdatesDefault_Click(object sender, RoutedEventArgs e)
    {
        if (_isUpdatePolicyBusy || Window.GetWindow(this) is not MainWindow main) return;
        SetUpdatePolicyControlsEnabled(false);
        UpdatesDefaultBtn.Content = "RESTORING...";
        try
        {
            await Task.Run(ProbeAndSyncPolicyTweakStates);
            var outcomes = new List<(string Name, TweakRunOutcome Outcome)>();
            var targets = new (string ActionId, string Name)[]
            {
                ("winutil.updates.disable-policy", "Windows Updates: Disable Auto-Update Policy"),
                ("winutil.updates.security", "Windows Updates: Security Mode (Recommended)")
            };
            foreach (var (actionId, name) in targets)
            {
                if (TweakRegistry.TweakStates.TryGetValue(name, out bool active) && active)
                {
                    outcomes.Add((name, await main.RevertTweakWithOutcomeAsync(actionId)));
                }
            }
            await Task.Run(ProbeAndSyncPolicyTweakStates);
            SyncUpdatePolicyButtons();
            await RefreshRecoveryAsync();
            ReportDialog.ShowDialog("Windows Update Policies", DescribeUpdateRestore(outcomes));
        }
        catch (Exception ex)
        {
            ErrorRouter.Report("SettingsView", "UpdatesDefault", ex);
            ReportDialog.ShowDialog("Windows Update Policies", ex.Message);
        }
        finally
        {
            UpdatesDefaultBtn.Content = "RESTORE DEFAULT";
            SetUpdatePolicyControlsEnabled(true);
        }
    }

    internal static string DescribeUpdateRestore(IReadOnlyList<(string Name, TweakRunOutcome Outcome)> outcomes)
    {
        if (outcomes.Count == 0)
            return "No Windows Update policy from Zero Inertia is active. Nothing was changed.";
        return string.Join("\n", outcomes.Select(o => o.Outcome switch
        {
            TweakRunOutcome.Succeeded => $"{o.Name}: restored.",
            TweakRunOutcome.Cancelled => $"{o.Name}: cancelled. The policy is still active.",
            TweakRunOutcome.NoRecord => $"{o.Name}: still active. It was set outside Zero Inertia, so it was left alone.",
            _ => $"{o.Name}: could not be restored. The policy may still be active. The agent log has the reason."
        }));
    }

    private void OpenLogsFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string logsDir = Path.Combine(
                SystemOptimizer.Core.AppPaths.RoamingData,
                "logs");
            Directory.CreateDirectory(logsDir);

            var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
            psi.ArgumentList.Add(logsDir);
            Process.Start(psi);

            if (Application.Current?.MainWindow is MainWindow main)
                main.ShowToast("Opened Zero Inertia logs folder");
        }
        catch (Exception ex)
        {
            ErrorRouter.Report("SettingsView", "OpenLogsFolder", ex);
            ReportDialog.ShowDialog("Open Logs Folder", $"Could not open the logs folder:\n{ex.Message}");
        }
    }

    private async void CopySystemInfo_Click(object sender, RoutedEventArgs e)
    {
        if (CopySystemInfoBtn == null || !CopySystemInfoBtn.IsEnabled) return;
        CopySystemInfoBtn.IsEnabled = false;
        try
        {
            bool elevated = false;
            try { elevated = ElevationManager.IsElevated(); }
            catch (Exception ex) { Debug.WriteLine($"SystemInfo elevation probe: {ex.Message}"); }

            var recovery = await Task.Run(StateSnapshotService.InspectRecovery);
            string arch = Environment.Is64BitOperatingSystem ? "x64" : "x86";
            string runtimeArch = Environment.Is64BitProcess ? "win-x64" : "win-x86";
            string summary = string.Join(Environment.NewLine, new[]
            {
                $"{AppVersion.ProductName} {AppVersion.Tag}",
                $"Runtime: .NET {Environment.Version} ({runtimeArch})",
                $"OS: {Environment.OSVersion.VersionString} (Build {Environment.OSVersion.Version.Build}, {arch}, {Environment.ProcessorCount} threads)",
                $"Privileges: {(elevated ? "Administrator" : "Standard")}",
                $"Recovery: {recovery.Description}"
            });

            Clipboard.SetText(summary);
            CopySystemInfoBtn.Content = "COPIED";
            if (Application.Current?.MainWindow is MainWindow main)
                main.ShowToast("Copied system information to clipboard");
            await Task.Delay(1200);
        }
        catch (Exception ex)
        {
            ErrorRouter.Report("SettingsView", "CopySystemInfo", ex);
            ReportDialog.ShowDialog("Copy System Info", $"Could not copy system information:\n{ex.Message}");
        }
        finally
        {
            CopySystemInfoBtn.Content = "COPY SYSTEM INFO";
            CopySystemInfoBtn.IsEnabled = true;
        }
    }
}
