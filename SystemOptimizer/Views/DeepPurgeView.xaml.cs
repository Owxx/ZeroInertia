using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using SystemOptimizer.Components;
using SystemOptimizer.Core;
using SystemOptimizer.Core.Tweaks;
using SystemOptimizer.Models;
using SystemOptimizer.Services;
using SystemOptimizer.ViewModels;

namespace SystemOptimizer.Views
{
    public partial class DeepPurgeView : UserControl, IOperationGateAware
    {
        private readonly DeepPurgeService _purgeService;
        private List<InstalledAppInfo> _allApps = new();
        private string _sortMode = "Name";
        private bool _isLoading;

        public DeepPurgeView()
        {
            InitializeComponent();
            _purgeService = new DeepPurgeService();
            Loaded += async (_, _) => { if (_allApps.Count == 0) await LoadAppsAsync(); };
        }

        internal static List<InstalledAppInfo> SortApps(IEnumerable<InstalledAppInfo> apps, string sortMode)
        {
            return sortMode switch
            {
                "Publisher" => apps
                    .OrderBy(a => string.IsNullOrWhiteSpace(a.Publisher) ? "\uFFFF" : a.Publisher, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase)
                    .ToList(),
                "Version" => apps
                    .Select(a => (App: a, Parsed: ParseVersion(a.DisplayVersion)))
                    .OrderBy(x => string.IsNullOrWhiteSpace(x.App.DisplayVersion) ? 2 : x.Parsed == null ? 1 : 0)
                    .ThenBy(x => x.Parsed)
                    .ThenBy(x => x.App.DisplayVersion, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(x => x.App.DisplayName, StringComparer.OrdinalIgnoreCase)
                    .Select(x => x.App)
                    .ToList(),
                _ => apps
                    .OrderBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase)
                    .ToList()
            };
        }

        private static Version? ParseVersion(string? text)
        {
            string value = text?.Trim().TrimStart('v', 'V') ?? "";
            if (value.Length > 0 && value.All(char.IsAsciiDigit)) value += ".0";
            return Version.TryParse(value, out var version) ? version : null;
        }

        void IOperationGateAware.OnOperationGateChanged() => UpdateSelectionButtons();

        private void UpdateSelectionButtons()
        {
            bool hasSelection = !_isLoading && AppListView.SelectedItem is InstalledAppInfo;
            if (ScanLeftoversBtn != null) ScanLeftoversBtn.IsEnabled = hasSelection;
            if (PurgeBtn != null) PurgeBtn.IsEnabled = hasSelection && !OperationGate.IsBusy;
        }

        private void AppListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            UpdateSelectionButtons();
        }

        private async Task LoadAppsAsync(string? resultText = null)
        {
            if (_isLoading) return;
            _isLoading = true;
            RefreshBtn.IsEnabled = false;
            RefreshBtn.Content = "REFRESHING...";
            UpdateSelectionButtons();
            StatusText.Text = "Loading installed applications...";
            EmptyAppsCard.Visibility = Visibility.Collapsed;
            AppListView.ItemsSource = null;

            try
            {
                var apps = await _purgeService.GetInstalledAppsAsync();
                _allApps = apps.ToList();
                ApplySearchFilter();
                if (resultText != null) StatusText.Text = resultText;
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Could not load installed applications: {ex.Message}";
                EmptyAppsCard.Visibility = Visibility.Visible;
            }
            finally
            {
                RefreshBtn.Content = "REFRESH";
                RefreshBtn.IsEnabled = true;
                _isLoading = false;
                UpdateSelectionButtons();
            }
        }

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            string query = SearchBox.Text ?? "";
            bool hasQuery = !string.IsNullOrEmpty(query);
            SearchPlaceholder.Visibility = hasQuery ? Visibility.Collapsed : Visibility.Visible;
            if (ClearSearchBtn != null) ClearSearchBtn.Visibility = hasQuery ? Visibility.Visible : Visibility.Collapsed;
            ApplySearchFilter();
        }

        private void ClearSearchBtn_Click(object sender, RoutedEventArgs e)
        {
            SearchBox.Clear();
            SearchBox.Focus();
        }

        private void SortChip_Click(object sender, RoutedEventArgs e)
        {
            if (sender is ToggleButton clicked)
            {
                _sortMode = clicked.Tag?.ToString() ?? "Name";
                SortNameBtn.IsChecked = clicked == SortNameBtn;
                SortPublisherBtn.IsChecked = clicked == SortPublisherBtn;
                SortVersionBtn.IsChecked = clicked == SortVersionBtn;
                ApplySearchFilter();
            }
        }

        private void ApplySearchFilter()
        {
            string query = SearchBox.Text?.Trim() ?? "";
            IEnumerable<InstalledAppInfo> source = string.IsNullOrEmpty(query)
                ? _allApps
                : _allApps.Where(a =>
                    SearchText.Matches(a.DisplayName, query) || SearchText.Matches(a.Publisher, query));

            var sorted = SortApps(source, _sortMode);
            AppListView.ItemsSource = sorted;
            StatusText.Text = string.IsNullOrEmpty(query)
                ? $"{sorted.Count} applications found."
                : $"Showing {sorted.Count} of {_allApps.Count} applications.";
            EmptyAppsCard.Visibility = sorted.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateSelectionButtons();
        }

        private async void ScanLeftoversBtn_Click(object sender, RoutedEventArgs e)
        {
            if (_isLoading) return;
            if (AppListView.SelectedItem is not InstalledAppInfo selectedApp) return;

            _isLoading = true;
            ScanLeftoversBtn.Content = "SCANNING...";
            UpdateSelectionButtons();
            RefreshBtn.IsEnabled = false;
            try
            {
                StatusText.Text = $"Scanning read-only leftover candidates for {selectedApp.DisplayName}...";
                var leftovers = await _purgeService.ScanForLeftoversAsync(selectedApp);
                if (leftovers.AppStillInstalled)
                {
                    StatusText.Text = $"{selectedApp.DisplayName} is still installed. Uninstall it first, then its leftovers can be found.";
                    ReportDialog.ShowDialog("Leftover Preview", StatusText.Text);
                    return;
                }
                int total = leftovers.LeftoverDirectories.Count + leftovers.LeftoverRegistryKeys.Count;

                var lines = new List<string>
                {
                    $"Application: {selectedApp.DisplayName}",
                    $"Publisher: {selectedApp.Publisher ?? "Unknown"}",
                    $"Found {leftovers.LeftoverDirectories.Count} folder(s) and {leftovers.LeftoverRegistryKeys.Count} registry key(s) matching app/publisher heuristics (nothing modified):"
                };
                if (leftovers.SkippedReason != null)
                {
                    lines.Add($"\nLeftovers were not searched. {leftovers.SkippedReason}");
                }
                else if (total == 0)
                {
                    lines.Add("\n• No leftover directories or registry keys matched.");
                }
                else
                {
                    if (leftovers.LeftoverDirectories.Count > 0)
                    {
                        lines.Add("\nFolders:");
                        lines.AddRange(leftovers.LeftoverDirectories.Select(d => $"• {d}"));
                    }
                    if (leftovers.LeftoverRegistryKeys.Count > 0)
                    {
                        lines.Add("\nRegistry Keys:");
                        lines.AddRange(leftovers.LeftoverRegistryKeys.Select(k => $"• {k}"));
                    }
                }

                StatusText.Text = $"Preview complete: {total} leftover candidate(s) found for {selectedApp.DisplayName}.";
                ReportDialog.ShowDialog($"Leftover Preview — {selectedApp.DisplayName}", string.Join("\n", lines));
            }
            catch (Exception ex)
            {
                ErrorRouter.Report("DeepPurgeView", "ScanLeftovers", ex);
                StatusText.Text = $"Leftover scan failed: {ex.Message}";
                ReportDialog.ShowDialog("Leftover Scan Error", ex.Message);
            }
            finally
            {
                ScanLeftoversBtn.Content = "SCAN LEFTOVERS";
                RefreshBtn.IsEnabled = true;
                _isLoading = false;
                UpdateSelectionButtons();
            }
        }

        private async void RefreshBtn_Click(object sender, RoutedEventArgs e)
        {
            await LoadAppsAsync();
        }

        private async void PurgeBtn_Click(object sender, RoutedEventArgs e)
        {
            if (_isLoading) return;
            if (AppListView.SelectedItem is not InstalledAppInfo selectedApp)
            {
                ReportDialog.ShowDialog("Deep Purge Uninstaller", "Please select an installed application from the list before running Uninstall & Purge.");
                return;
            }

            using var gate = OperationGate.TryEnter($"Uninstalling {selectedApp.DisplayName}");
            if (gate == null)
            {
                StatusText.Text = OperationGate.BusyMessage;
                return;
            }

            if (!(SafetyCore.IsElevatedOverride?.Invoke() ?? ElevationManager.IsElevated()))
            {
                const string message = "Deep Purge needs administrator rights. Restart Zero Inertia as administrator, then try again. Nothing was uninstalled.";
                StatusText.Text = message;
                ReportDialog.ShowDialog("Deep Purge Uninstaller", message);
                return;
            }

            bool confirmed = ConfirmationDialog.Show(
                "Confirm Deep Purge",
                $"Are you sure you want to completely uninstall '{selectedApp.DisplayName}'?\n\nIf the uninstall finishes, you will see a list of leftover folders and registry keys before anything else is deleted.");

            if (!confirmed) return;

            _isLoading = true;
            PurgeBtn.Content = "PURGING...";
            UpdateSelectionButtons();
            AppListView.IsEnabled = false;
            RefreshBtn.IsEnabled = false;
            string result;
            try
            {
                StatusText.Text = $"Uninstalling {selectedApp.DisplayName}...";
                StatusText.SetResourceReference(TextBlock.ForegroundProperty, "AccentPrimary");
                result = await UninstallAndPurgeAsync(selectedApp);
            }
            catch (Exception ex)
            {
                ErrorRouter.Report("DeepPurgeView", "PurgeBtn_Click", ex);
                result = $"Deep purge failed: {ex.Message}";
            }
            finally
            {
                PurgeBtn.Content = "UNINSTALL & PURGE";
                StatusText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
                AppListView.IsEnabled = true;
                RefreshBtn.IsEnabled = true;
                _isLoading = false;
                gate.Dispose();
                UpdateSelectionButtons();
            }

            await LoadAppsAsync(result);
            ReportDialog.ShowDialog("Deep Purge Uninstaller", result);
        }

        private async Task<string> UninstallAndPurgeAsync(InstalledAppInfo app)
        {
            var uninstall = await _purgeService.UninstallAsync(app);
            if (uninstall.Outcome != UninstallOutcome.Removed) return uninstall.Message;

            StatusText.Text = "Scanning for leftover orphans...";
            var leftovers = await _purgeService.ScanForLeftoversAsync(app);
            if (leftovers.AppStillInstalled)
                return $"{app.DisplayName} is registered as installed again, so its files were left alone.";
            var items = leftovers.LeftoverDirectories.Concat(leftovers.LeftoverRegistryKeys).ToList();
            if (items.Count == 0)
                return leftovers.SkippedReason == null
                    ? $"{uninstall.Message} No leftovers were found."
                    : $"{uninstall.Message} Leftovers were not searched. {leftovers.SkippedReason}";

            StatusText.Text = $"Found {items.Count} leftover item(s).";
            var action = new DeepPurgeCleanupAction(app, leftovers);
            // Leftover deletion is permanent: show exactly what will be removed and run it at the
            // action's own Expert tier so SafetyCore confirms it and will not continue silently
            // when no complete backup or restore point could be made.
            string listing = string.Join("\n", items.Take(15).Select(p => "• " + p));
            if (items.Count > 15) listing += $"\n… and {items.Count - 15} more";
            var purge = await Task.Run(() => SafetyCore.ExecuteWithSafetyResultAsync(
                action.Name,
                action.RiskLevel,
                $"{app.DisplayName} was uninstalled. Permanently delete {items.Count} leftover item(s)? This cannot be undone from Zero Inertia.\n\n{listing}",
                () => { action.Apply(); return Task.CompletedTask; },
                dryRunInfo: action,
                requiresElevation: true,
                skipConfirmation: false));

            if (purge.Success)
                return $"{uninstall.Message} {items.Count} leftover item(s) were deleted.";
            return purge.Cancelled
                ? $"{uninstall.Message} The {items.Count} leftover item(s) were kept: {purge.Error ?? "the deletion was cancelled."}"
                : $"{uninstall.Message} Its leftovers were not fully deleted: {purge.Error ?? purge.Outcome.ToString()}";
        }
    }
}
