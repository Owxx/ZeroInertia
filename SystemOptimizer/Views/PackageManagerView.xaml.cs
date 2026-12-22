using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using SystemOptimizer.Components;
using SystemOptimizer.Services;
using SystemOptimizer.ViewModels;

namespace SystemOptimizer.Views;

public enum AppStatus
{
    Available,
    Selected,
    Installing,
    Uninstalling,
    Done,
    Error
}

public class AppItem : INotifyPropertyChanged
{
    public required string Key { get; set; } = "";
    public required string Name { get; set; } = "";
    public required string WingetId { get; set; } = "";
    public string ChocoId { get; set; } = "";
    public required string Category { get; set; } = "";
    public string Description { get; set; } = "";
    public string Link { get; set; } = "";
    public bool IsFoss { get; set; }

    private PackageManagerBackend _backend = PackageManagerBackend.Winget;
    public PackageManagerBackend ActiveBackend
    {
        get => _backend;
        set
        {
            _backend = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ActivePackageId));
            OnPropertyChanged(nameof(IsAvailableOnBackend));
            OnPropertyChanged(nameof(StatusText));
        }
    }

    public string ActivePackageId => ActiveBackend == PackageManagerBackend.Winget
        ? (string.IsNullOrEmpty(WingetId) ? "(Choco only)" : WingetId)
        : (string.IsNullOrEmpty(ChocoId) ? "(WinGet only)" : ChocoId);

    public string CurrentBackendId => ActiveBackend == PackageManagerBackend.Winget ? WingetId : ChocoId;
    public bool IsAvailableOnBackend => !string.IsNullOrEmpty(CurrentBackendId);
    public Visibility FossVisibility => IsFoss ? Visibility.Visible : Visibility.Collapsed;
    public string IconKey => IconHelper.ResolveAppCategoryIconKey(Category);
    public Geometry? CategoryIcon => IconHelper.ResolveGeometry(IconKey);

    private ImageSource? _downloadedIcon;
    public ImageSource? DownloadedIcon
    {
        get => _downloadedIcon;
        set
        {
            if (ReferenceEquals(_downloadedIcon, value)) return;
            _downloadedIcon = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DownloadedIconVisibility));
            OnPropertyChanged(nameof(FallbackIconVisibility));
        }
    }

    public Visibility DownloadedIconVisibility => DownloadedIcon != null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility FallbackIconVisibility => DownloadedIcon == null ? Visibility.Visible : Visibility.Collapsed;

    public string FullToolTip =>
        $"{Name} ({Category})\n" +
        (string.IsNullOrWhiteSpace(Description) ? "" : Description + "\n") +
        $"WinGet: {(string.IsNullOrEmpty(WingetId) ? "N/A" : WingetId)} | Chocolatey: {(string.IsNullOrEmpty(ChocoId) ? "N/A" : ChocoId)}";

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            bool effective = value && IsAvailableOnBackend;
            if (_isSelected == effective) return;
            _isSelected = effective;
            if (Status is AppStatus.Available or AppStatus.Selected)
                Status = effective ? AppStatus.Selected : AppStatus.Available;
            OnPropertyChanged();
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private AppStatus _status = AppStatus.Available;
    public AppStatus Status
    {
        get => _status;
        set { _status = value; OnPropertyChanged(); OnPropertyChanged(nameof(StatusText)); OnPropertyChanged(nameof(StatusBrush)); }
    }

    public string StatusText => !IsAvailableOnBackend
        ? $"Unavailable on {ActiveBackend}"
        : Status switch
        {
            AppStatus.Available => "Available",
            AppStatus.Selected => "Selected",
            AppStatus.Installing => "Installing...",
            AppStatus.Uninstalling => "Uninstalling...",
            AppStatus.Done => "Installed",
            AppStatus.Error => "Failed",
            _ => ""
        };

    public Brush StatusBrush
    {
        get
        {
            string key = Status switch
            {
                AppStatus.Available => "TextTertiary",
                AppStatus.Selected => "AccentPrimary",
                AppStatus.Installing or AppStatus.Uninstalling => "StatusWarning",
                AppStatus.Done => "StatusSuccess",
                AppStatus.Error => "StatusError",
                _ => "TextTertiary"
            };
            if (Application.Current?.TryFindResource(key) is Brush b) return b;
            return Brushes.Gray;
        }
    }

    public event EventHandler? SelectionChanged;
    public event PropertyChangedEventHandler? PropertyChanged;
    public void NotifyThemeChanged() => OnPropertyChanged(nameof(StatusBrush));
    protected void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public partial class PackageManagerView : UserControl, IOperationGateAware
{
    private readonly List<AppItem> _allApps;
    private List<AppItem> _filteredApps;
    private readonly List<ToggleButton> _categoryChips = new();
    private readonly System.Windows.Threading.DispatcherTimer _searchDebounce;
    private string _activeCategory = "All";
    private PackageManagerBackend _backend = PackageManagerBackend.Winget;
    private bool _isBusy;

    public PackageManagerView()
    {
        InitializeComponent();

        _searchDebounce = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _searchDebounce.Tick += (_, _) => { _searchDebounce.Stop(); ApplyFilters(); };

        _allApps = new List<AppItem>(WinUtilAppCatalog.AllApps.Count);
        foreach (var def in WinUtilAppCatalog.AllApps)
        {
            var item = new AppItem
            {
                Key = def.Key,
                Name = def.Name,
                WingetId = def.WingetId,
                ChocoId = def.ChocoId,
                Category = def.Category,
                Description = def.Description,
                Link = def.Link,
                IsFoss = def.IsFoss,
                DownloadedIcon = PackageIconService.TryGetCachedInMemory(def.Key)
            };
            item.SelectionChanged += (_, _) => UpdateSelectionSummary();
            _allApps.Add(item);
        }

        BuildCategoryChips();

        int count = WinUtilAppCatalog.AllApps.Count;
        CatalogSubtitleText.Text = $"WinUtil {count}-application catalog supporting WinGet and Chocolatey install, upgrade, uninstall, and installed-app detection.";
        SearchPlaceholder.Text = $"Search {count} apps by name, description, package ID, or 'foss'...";
        AutomationProperties.SetName(SearchBox, $"Search {count} Packages");

        _filteredApps = new List<AppItem>(_allApps);
        AppList.ItemsSource = _filteredApps;
        Loaded += PackageManagerView_Loaded;
        Unloaded += (_, _) =>
        {
            _searchDebounce.Stop();
            _iconLoadCts?.Cancel();
        };
        UpdateSelectionSummary();
    }

    private CancellationTokenSource? _batchCts;
    private CancellationTokenSource? _iconLoadCts;
    private bool _iconsLoaded;

    private async void PackageManagerView_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_iconsLoaded || DesignerProperties.GetIsInDesignMode(this))
                return;
            if (!SystemOptimizer.Core.UserSettings.Current.AllowOnlinePackageIcons)
            {
                if (!_isBusy)
                    PackageStatusText.Text = "Ready — local category icons active (click REFRESH ICONS to fetch online app icons).";
                return;
            }
            await LoadAppIconsAsync(forceRefresh: false);
        }
        catch (Exception ex)
        {
            SystemOptimizer.Services.ErrorRouter.Report("PackageManagerView", "Loaded", ex);
        }
    }

    private async void RefreshIconsBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || RefreshIconsBtn == null || !RefreshIconsBtn.IsEnabled)
            return;

        object originalContent = RefreshIconsBtn.Content ?? "REFRESH ICONS";
        RefreshIconsBtn.IsEnabled = false;
        RefreshIconsBtn.Content = "LOADING ICONS...";
        try
        {
            await LoadAppIconsAsync(forceRefresh: true);
        }
        finally
        {
            RefreshIconsBtn.Content = originalContent;
            RefreshIconsBtn.IsEnabled = !_isBusy;
        }
    }

    private async Task LoadAppIconsAsync(bool forceRefresh)
    {
        _iconLoadCts?.Cancel();
        _iconLoadCts?.Dispose();
        var cts = new CancellationTokenSource();
        _iconLoadCts = cts;
        var ct = cts.Token;

        var prioritized = new List<AppItem>(_allApps.Count);
        var seen = new HashSet<AppItem>();
        foreach (var app in _filteredApps)
        {
            if ((forceRefresh || app.DownloadedIcon == null) && seen.Add(app))
                prioritized.Add(app);
        }
        foreach (var app in _allApps)
        {
            if ((forceRefresh || app.DownloadedIcon == null) && seen.Add(app))
                prioritized.Add(app);
        }

        if (prioritized.Count == 0)
        {
            _iconsLoaded = true;
            return;
        }

        int loaded = 0;
        int total = prioritized.Count;
        int reportedMilestone = 0;

        try
        {
            await Parallel.ForEachAsync(prioritized, new ParallelOptions
            {
                MaxDegreeOfParallelism = 6,
                CancellationToken = ct
            }, async (app, token) =>
            {
                var image = await PackageIconService.GetOrDownloadIconAsync(app.Key, app.Link, forceRefresh, token).ConfigureAwait(false);
                if (image != null)
                {
                    int current = Interlocked.Increment(ref loaded);
                    _ = Dispatcher.InvokeAsync(() =>
                    {
                        app.DownloadedIcon = image;
                        if (!ct.IsCancellationRequested && !_isBusy && (current - reportedMilestone >= 20 || current == total))
                        {
                            reportedMilestone = current;
                            PackageStatusText.Text = $"Downloading app icons: {current} / {total}...";
                        }
                    }, System.Windows.Threading.DispatcherPriority.Background);
                }
            });

            _iconsLoaded = !ct.IsCancellationRequested;
            if (_iconsLoaded && !_isBusy)
            {
                int readyCount = _allApps.Count(a => a.DownloadedIcon != null);
                int fallbackCount = _allApps.Count - readyCount;
                PackageStatusText.Text = readyCount > 0
                    ? $"Ready — {readyCount} app icons loaded ({fallbackCount} using category icons)."
                    : "Ready — offline or unavailable icon endpoints; showing category fallback icons.";
            }
        }
        catch (OperationCanceledException)
        {
            // A newer load replaces this one and reports its own progress.
            if (_iconLoadCts == cts && !_isBusy)
                PackageStatusText.Text = "Ready — app icon loading stopped. Click REFRESH ICONS to load the rest.";
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Package icon batch load warning: {ex.Message}");
        }
    }

    private void BuildCategoryChips()
    {
        CategoryChipsPanel.Children.Clear();
        _categoryChips.Clear();

        foreach (string category in WinUtilAppCatalog.Categories)
        {
            int count = category == "All"
                ? _allApps.Count
                : _allApps.Count(a => string.Equals(a.Category, category, StringComparison.OrdinalIgnoreCase));
            var chipPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            chipPanel.Children.Add(IconHelper.CreateInlineIcon(
                IconHelper.ResolveAppCategoryIconKey(category),
                "AccentPrimary",
                12,
                new Thickness(0, 0, 6, 0)));
            chipPanel.Children.Add(new TextBlock
            {
                Text = $"{category} ({count})",
                VerticalAlignment = VerticalAlignment.Center
            });

            var chip = new SystemOptimizer.Components.ActionToggleButton
            {
                Content = chipPanel,
                Tag = category,
                IsChecked = category == "All",
                Padding = new Thickness(12, 6, 12, 6),
                Margin = new Thickness(0, 0, 6, 6)
            };
            chip.SetResourceReference(StyleProperty, "ToggleCard");
            AutomationProperties.SetName(chip, $"Filter {category}");
            chip.Click += CategoryChip_Click;
            _categoryChips.Add(chip);
            CategoryChipsPanel.Children.Add(chip);
        }
    }

    public void RefreshThemeBrushes()
    {
        foreach (var app in _allApps)
        {
            app.NotifyThemeChanged();
        }
    }

    private void BackendToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        if (sender == BackendWingetBtn)
        {
            _backend = PackageManagerBackend.Winget;
            BackendWingetBtn.IsChecked = true;
            BackendChocoBtn.IsChecked = false;
        }
        else
        {
            _backend = PackageManagerBackend.Chocolatey;
            BackendWingetBtn.IsChecked = false;
            BackendChocoBtn.IsChecked = true;
        }

        foreach (var app in _allApps)
        {
            app.ActiveBackend = _backend;
            if (app.Status is AppStatus.Done or AppStatus.Error)
                app.Status = app.IsSelected ? AppStatus.Selected : AppStatus.Available;
            if (string.IsNullOrEmpty(app.CurrentBackendId))
                app.IsSelected = false;
        }

        UpdateSelectionSummary();
        PackageStatusText.Text = $"Active package backend: {_backend}.";
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        string query = SearchBox.Text;
        bool hasQuery = !string.IsNullOrEmpty(query);
        SearchPlaceholder.Visibility = hasQuery ? Visibility.Collapsed : Visibility.Visible;
        if (ClearSearchBtn != null) ClearSearchBtn.Visibility = hasQuery ? Visibility.Visible : Visibility.Collapsed;

        _searchDebounce.Stop();
        if (string.IsNullOrEmpty(query))
            ApplyFilters();
        else
            _searchDebounce.Start();
    }

    private void ClearSearchBtn_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    private void QuickFilter_Click(object sender, RoutedEventArgs e)
    {
        _searchDebounce.Stop();
        ApplyFilters();
    }

    private void CategoryChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton clicked)
        {
            _activeCategory = clicked.Tag?.ToString() ?? "All";
            foreach (var chip in _categoryChips)
            {
                chip.IsChecked = chip == clicked;
            }
            _searchDebounce.Stop();
            ApplyFilters();
        }
    }

    private void ApplyFilters()
    {
        string search = SearchText.Fold(SearchBox.Text?.Trim());
        bool fossOnly = FilterFossToggle?.IsChecked == true;
        bool selectedOnly = FilterSelectedToggle?.IsChecked == true;

        var matches = new List<AppItem>(_allApps.Count);
        foreach (var app in _allApps)
        {
            bool matchesCategory = _activeCategory == "All" ||
                                   string.Equals(app.Category, _activeCategory, StringComparison.OrdinalIgnoreCase);

            bool matchesFoss = !fossOnly || app.IsFoss;
            bool matchesSelected = !selectedOnly || app.IsSelected;

            bool matchesSearch = string.IsNullOrEmpty(search) ||
                                 SearchText.Matches(app.Name, search) ||
                                 SearchText.Matches(app.Description, search) ||
                                 SearchText.Matches(app.WingetId, search) ||
                                 SearchText.Matches(app.ChocoId, search) ||
                                 ((search == "foss" || search == "#foss") && app.IsFoss);

            if (matchesCategory && matchesFoss && matchesSelected && matchesSearch)
            {
                matches.Add(app);
            }
        }

        _filteredApps = matches;
        AppList.ItemsSource = _filteredApps;
        PackageScroll?.ScrollToTop();

        if (EmptyPackagesCard != null)
        {
            EmptyPackagesCard.Visibility = _filteredApps.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        UpdateSelectionSummary();
    }

    private void UpdateSelectionSummary()
    {
        int selectedCount = _allApps.Count(a => a.IsSelected);
        if (PackageCountText != null)
            PackageCountText.Text = $"{_filteredApps.Count} shown · {selectedCount} selected";
    }

    private void SetToolbarEnabled(bool enabled)
    {
        _isBusy = !enabled;
        AppList.IsEnabled = enabled;
        UpdateChangeButtons();
        ShowInstalledBtn.IsEnabled = enabled;
        ClearSelectionBtn.IsEnabled = enabled;
        if (RefreshIconsBtn != null) RefreshIconsBtn.IsEnabled = enabled;
        BackendWingetBtn.IsEnabled = enabled;
        BackendChocoBtn.IsEnabled = enabled;
        if (CancelBatchBtn != null)
        {
            CancelBatchBtn.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
            CancelBatchBtn.IsEnabled = !enabled;
        }
    }

    private void UpdateChangeButtons()
    {
        bool canChange = !_isBusy && !OperationGate.IsBusy;
        InstallBtn.IsEnabled = canChange;
        UninstallBtn.IsEnabled = canChange;
        UpgradeAllBtn.IsEnabled = canChange;
    }

    void IOperationGateAware.OnOperationGateChanged() => UpdateChangeButtons();

    private void CancelBatchBtn_Click(object sender, RoutedEventArgs e)
    {
        _batchCts?.Cancel();
        if (CancelBatchBtn != null) CancelBatchBtn.IsEnabled = false;
        PackageStatusText.Text = "Stopping. An installer that has already started will finish.";
    }

    private void ClearSelectionBtn_Click(object sender, RoutedEventArgs e)
    {
        foreach (var app in _allApps)
        {
            app.IsSelected = false;
            if (app.Status is AppStatus.Selected or AppStatus.Error)
                app.Status = AppStatus.Available;
        }
        UpdateSelectionSummary();
        PackageStatusText.Text = "Cleared application selection.";
    }

    private async void ShowInstalledBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        SetToolbarEnabled(false);
        ShowInstalledBtn.Content = "SCANNING...";
        PackageStatusText.Text = $"Querying installed applications via {_backend}...";
        _batchCts?.Dispose();
        _batchCts = new CancellationTokenSource();
        var ct = _batchCts.Token;
        try
        {
            var (success, installedIds, message) = await InstallerService.GetInstalledPackageIdsAsync(_backend, ct);
            if (success)
            {
                foreach (var app in _allApps)
                {
                    string id = app.CurrentBackendId;
                    if (!string.IsNullOrEmpty(id) && installedIds.Contains(id))
                        app.Status = AppStatus.Done;
                    else if (app.Status == AppStatus.Done)
                        app.Status = app.IsSelected ? AppStatus.Selected : AppStatus.Available;
                }
            }
            PackageStatusText.Text = message;
        }
        catch (OperationCanceledException)
        {
            PackageStatusText.Text = "Installed application scan cancelled by user.";
        }
        catch (Exception ex)
        {
            ErrorRouter.Report("PackageManagerView", "ShowInstalled", ex);
            PackageStatusText.Text = $"Installed query failed: {ex.Message}";
        }
        finally
        {
            ShowInstalledBtn.Content = "SHOW INSTALLED";
            SetToolbarEnabled(true);
        }
    }

    private async void InstallBtn_Click(object sender, RoutedEventArgs e)
    {
        try { await RunSelectedBatchAsync(uninstall: false); }
        catch (Exception ex) { ErrorRouter.Report("PackageManagerView", "Install", ex); }
    }

    private async void UninstallBtn_Click(object sender, RoutedEventArgs e)
    {
        try { await RunSelectedBatchAsync(uninstall: true); }
        catch (Exception ex) { ErrorRouter.Report("PackageManagerView", "Uninstall", ex); }
    }

    private async Task RunSelectedBatchAsync(bool uninstall)
    {
        if (_isBusy) return;
        var selected = _allApps.Where(a => a.IsSelected).ToList();
        if (selected.Count == 0)
        {
            PackageStatusText.Text = "Select at least one application first.";
            return;
        }

        string verb = uninstall ? "Uninstall" : "Install / Upgrade";
        string preview = string.Join("\n", selected.Take(12).Select(a => $"• {a.Name} ({a.ActivePackageId})"));
        if (selected.Count > 12) preview += $"\n• … and {selected.Count - 12} more.";

        if (!ConfirmationDialog.Show($"{verb} via {_backend}",
            $"{verb} {selected.Count} selected application(s) using {_backend}?\n\n{preview}"))
            return;

        using var gate = OperationGate.TryEnter(uninstall ? "Uninstalling apps" : "Installing apps");
        if (gate == null)
        {
            PackageStatusText.Text = OperationGate.BusyMessage;
            return;
        }

        SetToolbarEnabled(false);
        if (uninstall) UninstallBtn.Content = "UNINSTALLING...";
        else InstallBtn.Content = "INSTALLING...";

        _batchCts?.Dispose();
        _batchCts = new CancellationTokenSource();
        var ct = _batchCts.Token;

        int succeeded = 0, failed = 0;
        bool cancelled = false;
        var summaryLines = new List<string>();
        try
        {
            foreach (var app in selected)
            {
                if (ct.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }
                app.Status = uninstall ? AppStatus.Uninstalling : AppStatus.Installing;
                PackageStatusText.Text = $"{(uninstall ? "Uninstalling" : "Installing")} {app.Name} via {_backend}...";

                var res = await InstallerService.RunPackageActionAsync(_backend, app.CurrentBackendId, app.Name, uninstall, ct);
                if (res.Cancelled)
                {
                    app.Status = app.IsSelected ? AppStatus.Selected : AppStatus.Available;
                    summaryLines.Add($"[STOPPED] {res.Message}");
                    cancelled = true;
                    break;
                }
                if (res.Success)
                {
                    succeeded++;
                    app.IsSelected = false;
                    app.Status = uninstall ? AppStatus.Available : AppStatus.Done;
                    summaryLines.Add($"[OK] {res.Message}");
                }
                else
                {
                    failed++;
                    app.Status = AppStatus.Error;
                    summaryLines.Add($"[FAIL] {res.Message}");
                }
            }

            PackageStatusText.Text = cancelled
                ? $"Stopped: {succeeded} succeeded, {failed} failed."
                : $"{verb} complete: {succeeded} succeeded, {failed} failed.";
            ReportDialog.ShowDialog($"{verb} Summary ({_backend})",
                $"{(cancelled ? "Stopped by you. " : "")}{succeeded} succeeded, {failed} failed.\n\n" + string.Join("\n", summaryLines));
        }
        finally
        {
            InstallBtn.Content = "INSTALL / UPGRADE";
            UninstallBtn.Content = "UNINSTALL SELECTED";
            gate.Dispose();
            SetToolbarEnabled(true);
            if (FilterSelectedToggle?.IsChecked == true) ApplyFilters();
            else UpdateSelectionSummary();
        }
    }

    private async void UpgradeAllBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        if (!ConfirmationDialog.Show($"Upgrade All Applications ({_backend})",
            $"Run '{InstallerService.GetBackendExecutable(_backend)} {string.Join(' ', InstallerService.BuildUpgradeAllArgs(_backend))}' to upgrade all installed packages?"))
            return;

        using var gate = OperationGate.TryEnter("Upgrading all apps");
        if (gate == null)
        {
            PackageStatusText.Text = OperationGate.BusyMessage;
            return;
        }

        SetToolbarEnabled(false);
        UpgradeAllBtn.Content = "UPGRADING...";
        PackageStatusText.Text = $"Upgrading all applications via {_backend}...";
        _batchCts?.Dispose();
        _batchCts = new CancellationTokenSource();
        var ct = _batchCts.Token;
        try
        {
            var (ok, message) = await InstallerService.UpgradeAllAsync(_backend, ct);
            PackageStatusText.Text = message;
            ReportDialog.ShowDialog($"Upgrade All ({_backend})", message);
        }
        catch (OperationCanceledException)
        {
            PackageStatusText.Text = "Upgrade-all cancelled by user.";
        }
        catch (Exception ex)
        {
            ErrorRouter.Report("PackageManagerView", "UpgradeAll", ex);
            PackageStatusText.Text = $"Upgrade-all failed: {ex.Message}";
            ReportDialog.ShowDialog($"Upgrade All ({_backend})", ex.Message);
        }
        finally
        {
            UpgradeAllBtn.Content = "UPGRADE ALL";
            gate.Dispose();
            SetToolbarEnabled(true);
        }
    }
}
