using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using SystemOptimizer.Components;
using SystemOptimizer.Core;
using SystemOptimizer.Core.RegistryOperations;
using SystemOptimizer.Core.Tweaks;
using SystemOptimizer.ViewModels;

namespace SystemOptimizer.Views;

public partial class DebloaterView : UserControl, IOperationGateAware
{
    private string _activeFilter = "All";
    private bool _activeOnly;
    private bool _isMutationBusy;
    private Button? _workingButton;
    private readonly List<ToggleButton> _filterChips;
    private readonly List<Border> _tweakItems;
    private readonly List<Button> _tweakButtons = new();
    private readonly Dictionary<string, TextBlock> _statusBadges = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Border, string> _cardSearchIndex = new();
    private readonly Dictionary<Border, string> _cardTweakId = new();

    public DebloaterView()
    {
        InitializeComponent();

        _filterChips = new List<ToggleButton>
        {
            FilterAll, FilterWinUtilEssential, FilterWinUtilAdvanced, FilterPreferences,
            FilterBloatware, FilterTelemetry, FilterVisual, FilterUX, FilterStartup, FilterSecurity
        };

        _statusBadges["Classic Context Menu"] = ClassicContextMenuBadge;
        PopulateWinUtilSections();

        _tweakItems = new List<Border>();
        CollectTweakItems(SectionWinUtilEssential);
        CollectTweakItems(SectionWinUtilPreferences);
        CollectTweakItems(SectionWinUtilAdvanced);
        CollectTweakItems(SectionDebloat);
        CollectTweakItems(SectionUX);
        CollectTweakItems(SectionStartup);
        CollectTweakItems(SectionSecurity);

        Loaded += (_, _) => SyncButtonStates();
    }

    private void PopulateWinUtilSections()
    {
        foreach (var spec in WinUtilCatalog.AllSpecs)
        {
            if (spec.Category == WinUtilCatalog.CategoryUpdates) continue;

            StackPanel targetSection = spec.Category switch
            {
                WinUtilCatalog.CategoryEssential => SectionWinUtilEssential,
                WinUtilCatalog.CategoryAdvanced => SectionWinUtilAdvanced,
                WinUtilCatalog.CategoryPreferences => SectionWinUtilPreferences,
                _ => SectionWinUtilEssential
            };

            targetSection.Children.Add(BuildWinUtilCard(spec));
        }
    }

    private Border BuildWinUtilCard(RegistryTweakSpec spec)
    {
        var card = new Border
        {
            BorderThickness = new Thickness(1),
            Padding = new Thickness(16, 14, 16, 14),
            Margin = new Thickness(0, 0, 0, 8),
            Tag = spec.Category
        };
        card.SetResourceReference(Border.BackgroundProperty, "BgTertiary");
        card.SetResourceReference(Border.BorderBrushProperty, "BorderSubtle");
        card.SetResourceReference(Border.CornerRadiusProperty, "RadiusMedium");

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        string iconKey = IconHelper.ResolveTweakIconKey(spec.ActionId, spec.Category);
        string strokeKey = spec.IsSecuritySensitive ? "StatusWarning" : "AccentPrimary";
        var iconBadge = IconHelper.CreateBadge(iconKey, strokeKey, 32, 15);
        Grid.SetColumn(iconBadge, 0);
        grid.Children.Add(iconBadge);

        var infoStack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 16, 0)
        };

        var headerRow = new WrapPanel { Orientation = Orientation.Horizontal };
        var titleText = new TextBlock { Text = spec.Name, TextWrapping = TextWrapping.Wrap };
        titleText.SetResourceReference(StyleProperty, "HeadingSmall");
        titleText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
        headerRow.Children.Add(titleText);

        var stateBadge = new TextBlock
        {
            Text = "DEFAULT",
            FontSize = 10,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0)
        };
        stateBadge.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiary");
        _statusBadges[spec.Name] = stateBadge;
        headerRow.Children.Add(stateBadge);

        if (spec.IsSecuritySensitive || spec.RiskLevel >= RiskTier.Advanced)
        {
            var riskBadge = new TextBlock
            {
                Text = spec.IsSecuritySensitive ? "SECURITY" : "CAUTION",
                FontSize = 10,
                FontWeight = FontWeights.Bold,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 0, 0)
            };
            riskBadge.SetResourceReference(TextBlock.ForegroundProperty, "StatusWarning");
            headerRow.Children.Add(riskBadge);
        }

        var descText = new TextBlock
        {
            Text = spec.Description,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0)
        };
        descText.SetResourceReference(StyleProperty, "Body");
        descText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");

        string meta = $"{spec.Targets.Length} registry value{(spec.Targets.Length == 1 ? "" : "s")} · Exact-state recoverable" +
                      (spec.RequiresRestart ? " · Sign-out/restart recommended" : "");
        var metaText = new TextBlock
        {
            Text = meta,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0)
        };
        metaText.SetResourceReference(StyleProperty, "Caption");
        metaText.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiary");

        infoStack.Children.Add(headerRow);
        infoStack.Children.Add(descText);
        infoStack.Children.Add(metaText);
        Grid.SetColumn(infoStack, 1);
        grid.Children.Add(infoStack);

        var button = new Button
        {
            Content = "APPLY",
            MinWidth = 96,
            Margin = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            Tag = spec.Name
        };
        button.SetResourceReference(StyleProperty, "GhostButton");
        AutomationProperties.SetName(button, $"{spec.Name} Action");
        button.Click += ApplyTweak_Click;
        Grid.SetColumn(button, 2);
        grid.Children.Add(button);

        card.Child = grid;
        _cardSearchIndex[card] = SearchText.Fold($"{spec.Name} {spec.ActionId} {spec.Category} {spec.Description}");
        return card;
    }

    private void CollectTweakItems(StackPanel section)
    {
        foreach (var child in section.Children)
        {
            if (child is Border border && border.Tag != null)
            {
                _tweakItems.Add(border);
                if (!_cardSearchIndex.ContainsKey(border))
                {
                    _cardSearchIndex[border] = SearchText.Fold($"{border.Tag} {GetAllText(border)}");
                }
                if (border.Child is Grid grid)
                {
                    string detectedTweakId = "";
                    foreach (var gChild in grid.Children.OfType<Button>().ToList())
                    {
                        if (gChild.Tag != null)
                        {
                            _tweakButtons.Add(gChild);
                            detectedTweakId = gChild.Tag.ToString() ?? "";
                            _cardTweakId[border] = detectedTweakId;
                            EnsureCardStatusBadge(grid, detectedTweakId);
                        }
                    }

                    if (grid.ColumnDefinitions.Count == 2)
                    {
                        grid.ColumnDefinitions.Insert(0, new ColumnDefinition { Width = GridLength.Auto });
                        foreach (UIElement element in grid.Children)
                        {
                            Grid.SetColumn(element, Grid.GetColumn(element) + 1);
                            if (element is StackPanel infoPanel)
                            {
                                foreach (var tb in infoPanel.Children.OfType<TextBlock>())
                                {
                                    tb.TextWrapping = TextWrapping.Wrap;
                                }
                            }
                        }

                        string category = border.Tag?.ToString() ?? "";
                        bool isSecurity = string.Equals(category, "Security", StringComparison.OrdinalIgnoreCase);
                        var iconBadge = IconHelper.CreateBadge(
                            IconHelper.ResolveTweakIconKey(detectedTweakId, category),
                            isSecurity ? "StatusWarning" : "AccentPrimary",
                            32, 15);
                        Grid.SetColumn(iconBadge, 0);
                        grid.Children.Add(iconBadge);
                    }
                }
            }
        }
    }

    private void EnsureCardStatusBadge(Grid cardGrid, string tweakId)
    {
        if (string.IsNullOrEmpty(tweakId) || _statusBadges.ContainsKey(tweakId)) return;
        var infoStack = cardGrid.Children.OfType<StackPanel>().FirstOrDefault();
        if (infoStack == null || infoStack.Children.Count == 0) return;

        var badge = new TextBlock
        {
            Text = "DEFAULT",
            FontSize = 10,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0)
        };
        badge.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiary");
        _statusBadges[tweakId] = badge;

        if (infoStack.Children[0] is Panel headerPanel)
        {
            headerPanel.Children.Add(badge);
        }
        else if (infoStack.Children[0] is TextBlock titleTb)
        {
            infoStack.Children.RemoveAt(0);
            var row = new WrapPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(titleTb);
            row.Children.Add(badge);
            infoStack.Children.Insert(0, row);
        }
    }

    private enum CardState { NotActive, Active, ActiveOutside, OneShot }

    private static CardState ResolveState(ITweakAction? tweak, string tweakId)
    {
        if (tweak?.IsOneShot == true) return CardState.OneShot;
        if (!TweakRegistry.TweakStates.GetValueOrDefault(tweakId)) return CardState.NotActive;
        if (tweak is null) return CardState.Active;
        try { return tweak.HasRecordedState ? CardState.Active : CardState.ActiveOutside; }
        catch (Exception ex)
        {
            Services.ErrorRouter.Report("DebloaterView", $"RecordedState:{tweakId}", ex);
            return CardState.ActiveOutside;
        }
    }

    public void SyncButtonStates()
    {
        bool canChange = !_isMutationBusy && !OperationGate.IsBusy;
        SetPresetControlsEnabled(canChange);
        BatchUninstallBtn.IsEnabled = canChange;
        if (TweakLoader.IsLoading)
        {
            foreach (var btn in _tweakButtons) btn.IsEnabled = false;
            return;
        }

        var tweaks = new Dictionary<string, ITweakAction>(StringComparer.OrdinalIgnoreCase);
        foreach (var tweak in TweakRegistry.RegisteredTweaks) tweaks.TryAdd(tweak.Name, tweak);

        foreach (var btn in _tweakButtons)
        {
            string tweakId = btn.Tag?.ToString() ?? "";
            var tweak = tweaks.GetValueOrDefault(tweakId);
            var state = ResolveState(tweak, tweakId);
            if (btn != _workingButton) SetButtonMode(btn, state, tweak is IAsyncTweakAction);
            // Without a saved change a registry tweak has nothing to restore.
            btn.IsEnabled = canChange && !(state == CardState.ActiveOutside && tweak is IAsyncTweakAction);
            SetBadge(tweakId, state);
        }
        if (_activeOnly) ApplyFilters();
    }

    void IOperationGateAware.OnOperationGateChanged() => SyncButtonStates();

    private void SetButtonMode(Button btn, CardState state, bool recoverable)
    {
        btn.Click -= ApplyTweak_Click;
        btn.Click -= RevertTweak_Click;
        string tweakId = btn.Tag?.ToString() ?? "";
        switch (state)
        {
            case CardState.OneShot:
                btn.Content = "RUN";
                btn.ToolTip = $"Run {tweakId} once. This cannot be reverted.";
                btn.Click += ApplyTweak_Click;
                break;
            case CardState.Active:
                btn.Content = "REVERT";
                btn.ToolTip = recoverable ? $"Restore original recorded registry state for {tweakId}" : $"Revert {tweakId}";
                btn.Click += RevertTweak_Click;
                break;
            case CardState.ActiveOutside when recoverable:
                btn.Content = "REVERT";
                btn.ToolTip = RegistryTweakRecords.ReadFailed
                    ? "The recovery records could not be read. Open Settings > Recovery to see which one is damaged."
                    : $"There is no saved value to restore for {tweakId}.";
                ToolTipService.SetShowOnDisabled(btn, true);
                btn.Click += RevertTweak_Click;
                break;
            case CardState.ActiveOutside:
                btn.Content = "RESET TO DEFAULT";
                btn.ToolTip = $"Zero Inertia has no record of the earlier value. This writes the Windows default for {tweakId}.";
                btn.Click += RevertTweak_Click;
                break;
            default:
                btn.Content = "APPLY";
                btn.ToolTip = recoverable ? $"Preview, back up, and apply {tweakId}" : $"Apply {tweakId} (Audited)";
                btn.Click += ApplyTweak_Click;
                break;
        }
    }

    private void SetBadge(string tweakId, CardState state)
    {
        if (!_statusBadges.TryGetValue(tweakId, out var badge)) return;
        (badge.Text, string brushKey) = state switch
        {
            CardState.Active => ("ACTIVE", "StatusSuccess"),
            CardState.ActiveOutside when RegistryTweakRecords.ReadFailed => ("ACTIVE", "StatusInfo"),
            CardState.ActiveOutside => ("ACTIVE · SET OUTSIDE ZERO INERTIA", "StatusInfo"),
            CardState.OneShot => ("RUNS ONCE", "TextTertiary"),
            _ => ("DEFAULT", "TextTertiary")
        };
        badge.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
    }
    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        string query = SearchBox.Text;
        bool hasQuery = !string.IsNullOrEmpty(query);
        SearchPlaceholder.Visibility = hasQuery ? Visibility.Collapsed : Visibility.Visible;
        if (ClearSearchBtn != null) ClearSearchBtn.Visibility = hasQuery ? Visibility.Visible : Visibility.Collapsed;

        ApplyFilters();
    }

    private void ClearSearchBtn_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    private void FilterActiveOnly_Click(object sender, RoutedEventArgs e)
    {
        _activeOnly = FilterActiveOnly.IsChecked == true;
        ApplyFilters();
    }

    private void FilterChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton clicked)
        {
            _activeFilter = clicked.Content?.ToString() ?? "All";

            foreach (var chip in _filterChips)
            {
                chip.IsChecked = chip == clicked;
            }

            ApplyFilters();
        }
    }

    private void ApplyFilters()
    {
        string searchText = SearchText.Fold(SearchBox.Text?.Trim());
        int visibleCount = 0;

        foreach (var item in _tweakItems)
        {
            bool matchesCategory = _activeFilter == "All" ||
                                   string.Equals(item.Tag?.ToString(), _activeFilter, StringComparison.OrdinalIgnoreCase);

            bool matchesActive = !_activeOnly ||
                                 (_cardTweakId.TryGetValue(item, out var tid) &&
                                  TweakRegistry.TweakStates.TryGetValue(tid, out bool active) && active);

            bool matchesSearch = true;
            if (!string.IsNullOrEmpty(searchText))
            {
                if (!_cardSearchIndex.TryGetValue(item, out string? indexed))
                {
                    indexed = SearchText.Fold(GetAllText(item));
                    _cardSearchIndex[item] = indexed;
                }
                matchesSearch = indexed.Contains(searchText, StringComparison.Ordinal);
            }

            bool visible = matchesCategory && matchesActive && matchesSearch;
            item.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            if (visible) visibleCount++;
        }

        UpdateSectionVisibility(SectionWinUtilEssential);
        UpdateSectionVisibility(SectionWinUtilPreferences);
        UpdateSectionVisibility(SectionWinUtilAdvanced);
        UpdateSectionVisibility(SectionDebloat);
        UpdateSectionVisibility(SectionUX);
        UpdateSectionVisibility(SectionStartup);
        UpdateSectionVisibility(SectionSecurity);

        if (EmptyStateCard != null)
        {
            EmptyStateCard.Visibility = visibleCount == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private static void UpdateSectionVisibility(StackPanel section)
    {
        bool hasVisible = false;
        foreach (var child in section.Children)
        {
            if (child is Border border && border.Tag != null && border.Visibility == Visibility.Visible)
            {
                hasVisible = true;
                break;
            }
        }
        section.Visibility = hasVisible ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string GetAllText(DependencyObject parent)
    {
        var texts = new List<string>();
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is TextBlock tb)
            {
                texts.Add(tb.Text ?? "");
            }
            texts.Add(GetAllText(child));
        }
        return string.Join(" ", texts);
    }

    private void BeginWork(Button? button = null, string? label = null)
    {
        _isMutationBusy = true;
        _workingButton = button;
        if (button != null && label != null) button.Content = label;
        SyncButtonStates();
    }

    private void EndWork()
    {
        _isMutationBusy = false;
        _workingButton = null;
        SyncButtonStates();
    }

    private async void ApplyTweak_Click(object sender, RoutedEventArgs e)
    {
        if (_isMutationBusy) return;
        if (sender is Button btn && Window.GetWindow(this) is MainWindow mainWindow)
        {
            string tweakId = btn.Tag?.ToString() ?? "";
            BeginWork(btn, "WORKING...");
            try
            {
                await mainWindow.ApplyTweakAsync(tweakId);
            }
            catch (Exception ex)
            {
                Services.ErrorRouter.Report("DebloaterView", $"Apply:{tweakId}", ex);
                ReportDialog.ShowDialog("Tweak Error", ex.Message);
            }
            finally
            {
                EndWork();
            }
        }
    }

    private async void RevertTweak_Click(object sender, RoutedEventArgs e)
    {
        if (_isMutationBusy) return;
        if (sender is Button btn && Window.GetWindow(this) is MainWindow mainWindow)
        {
            string tweakId = btn.Tag?.ToString() ?? "";
            BeginWork(btn, "RESTORING...");
            try
            {
                await mainWindow.RevertTweakAsync(tweakId);
            }
            catch (Exception ex)
            {
                Services.ErrorRouter.Report("DebloaterView", $"Revert:{tweakId}", ex);
                ReportDialog.ShowDialog("Revert Error", ex.Message);
            }
            finally
            {
                EndWork();
            }
        }
    }

    private async void ApplyPreset_Click(object sender, RoutedEventArgs e)
    {
        if (_isMutationBusy || sender is not Button btn || Window.GetWindow(this) is not MainWindow mainWindow) return;
        string presetName = btn.Tag?.ToString() ?? "";
        var specs = WinUtilCatalog.GetPreset(presetName);
        if (specs.Count == 0) return;

        string originalLabel = btn.Content?.ToString() ?? presetName.ToUpperInvariant();
        btn.Content = "APPLYING...";
        BeginWork();
        try
        {
            var result = await mainWindow.ApplyTweakBatchAsync($"WinUtil {presetName} Preset", specs.Select(s => s.ActionId).ToArray());
            ReportDialog.ShowDialog($"WinUtil {presetName} Preset", result.Summary);
        }
        catch (Exception ex)
        {
            Services.ErrorRouter.Report("DebloaterView", $"Preset:{presetName}", ex);
            ReportDialog.ShowDialog($"WinUtil {presetName} Preset Error", ex.Message);
        }
        finally
        {
            btn.Content = originalLabel;
            EndWork();
        }
    }

    private async void DetectTweaksBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isMutationBusy) return;
        using var gate = OperationGate.TryEnter("Checking tweak states");
        if (gate == null)
        {
            PresetSummaryText.Text = OperationGate.BusyMessage;
            return;
        }
        BeginWork();
        DetectTweaksBtn.Content = "DETECTING...";
        try
        {
            var (results, probeErrors) = await Task.Run(() =>
            {
                var map = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                int errors = 0;
                foreach (var action in TweakRegistry.RegisteredTweaks.Where(t => !t.IsOneShot))
                {
                    try { map[action.Name] = action.IsApplied; }
                    catch (Exception ex)
                    {
                        errors++;
                        Services.ErrorRouter.Report("DebloaterView", $"DetectState:{action.Name}", ex);
                        map[action.Name] = false;
                    }
                }
                return (map, errors);
            });

            foreach (var kv in results)
                TweakRegistry.TweakStates[kv.Key] = kv.Value;

            (Window.GetWindow(this) as MainWindow)?.SyncAllTweakViews();
            int activeCount = results.Values.Count(v => v);
            PresetSummaryText.Text = probeErrors > 0
                ? $"Live scan complete: {activeCount} of {results.Count} tweak(s) active ({probeErrors} probe error(s) logged)."
                : $"Live system scan complete: {activeCount} of {results.Count} registered tweak(s) currently active on this machine.";
        }
        catch (Exception ex)
        {
            Services.ErrorRouter.Report("DebloaterView", "DetectTweaks", ex);
            PresetSummaryText.Text = $"Detection failed: {ex.Message}";
        }
        finally
        {
            DetectTweaksBtn.Content = "DETECT STATE";
            gate.Dispose();
            EndWork();
        }
    }

    private void SetPresetControlsEnabled(bool enabled)
    {
        PresetMinimalBtn.IsEnabled = enabled;
        PresetStandardBtn.IsEnabled = enabled;
        PresetAdvancedBtn.IsEnabled = enabled;
        DetectTweaksBtn.IsEnabled = enabled;
    }

    private async void ScanBloatBtn_Click(object? sender, RoutedEventArgs? e) => await ScanBloatAsync();

    private async Task ScanBloatAsync()
    {
        ScanBloatBtn.IsEnabled = false;
        ScanBloatBtn.Content = "SCANNING...";

        try
        {
            int score = await SystemOptimizer.Services.DebloatService.ScanBloatScoreAsync();

            BloatScoreText.Text = score > 0 ? $"{score} found" : "Clean";
            BloatScoreText.SetResourceReference(TextBlock.ForegroundProperty, score > 0 ? "StatusWarning" : "StatusSuccess");
            BatchUninstallBtn.IsEnabled = !_isMutationBusy && !OperationGate.IsBusy;
        }
        catch (Exception ex)
        {
            Services.ErrorRouter.Report("DebloaterView", "ScanBloat", ex);
            BloatScoreText.Text = "Error";
        }
        finally
        {
            ScanBloatBtn.Content = "SCAN NOW";
            ScanBloatBtn.IsEnabled = true;
        }
    }

    private async void BatchUninstallBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isMutationBusy) return;
        using var gate = OperationGate.TryEnter("Uninstalling bundled apps");
        if (gate == null)
        {
            ReportDialog.ShowDialog("Batch Uninstall", OperationGate.BusyMessage);
            return;
        }
        BeginWork();
        BatchUninstallBtn.Content = "UNINSTALLING...";

        try
        {
            var result = await SystemOptimizer.Services.DebloatService.BatchUninstallBloatwareWithResultAsync();
            if (result.Success)
            {
                await ScanBloatAsync();
                if (Window.GetWindow(this) is MainWindow mw)
                    mw.ShowToast("Promotional bloatware batch uninstall completed");
            }
            else if (result.Cancelled)
            {
                if (Window.GetWindow(this) is MainWindow mw)
                    mw.ShowToast("Batch uninstall cancelled");
            }
            else
            {
                ReportDialog.ShowDialog("Batch Uninstall", result.Error ?? "Batch uninstall did not complete.");
            }
        }
        catch (Exception ex)
        {
            Services.ErrorRouter.Report("DebloaterView", "BatchUninstall", ex);
            ReportDialog.ShowDialog("Batch Uninstall", ex.Message);
        }
        finally
        {
            BatchUninstallBtn.Content = "BATCH UNINSTALL";
            gate.Dispose();
            EndWork();
        }
    }
}
