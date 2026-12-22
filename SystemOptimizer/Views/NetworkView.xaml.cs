using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SystemOptimizer.Components;
using SystemOptimizer.Services;
using SystemOptimizer.ViewModels;

namespace SystemOptimizer.Views;

public partial class NetworkView : UserControl, IOperationGateAware
{
    internal sealed record AdapterEntry(
        string Name,
        string Description,
        string Ipv4,
        string Gateway,
        double LinkSpeedMbps,
        string DnsDisplay,
        bool HasGateway,
        AdapterDnsState? PreviousDns = null)
    {
        public string DisplayLabel => LinkSpeedMbps > 0
            ? $"{Name} ({Ipv4} · {LinkSpeedMbps:0} Mbps{(HasGateway ? " · Gateway" : "")})"
            : $"{Name} ({Ipv4})";

        // Screen readers announce a ComboBox item through ToString.
        public override string ToString() => DisplayLabel;
    }

    private readonly Dictionary<string, (Border Bar, TextBlock LatencyText, Button ApplyBtn)> _providerRows = new(StringComparer.OrdinalIgnoreCase);
    private List<AdapterEntry> _adapters = new();
    private DnsProfile? _fastestBenchmarkedProfile;
    private bool _isMutationBusy;
    private bool _isUpdatingAdapters;

    public NetworkView()
    {
        InitializeComponent();
        BuildDnsProviderRows();
        Loaded += NetworkView_Loaded;
    }

    private void SetAllActionsEnabled(bool enabled)
    {
        _isMutationBusy = !enabled;
        bool hasAdapter = _adapters.Count > 0;
        bool canChange = enabled && !OperationGate.IsBusy;
        BenchmarkBtn.IsEnabled = enabled;
        RefreshAdapterBtn.IsEnabled = enabled;
        AdapterComboBox.IsEnabled = enabled && hasAdapter;
        if (ResetDhcpBtn != null) ResetDhcpBtn.IsEnabled = canChange && hasAdapter;
        ApplyFastestDnsBtn.IsEnabled = canChange && _fastestBenchmarkedProfile != null && hasAdapter;
        RestoreDnsBtn.IsEnabled = canChange && (AdapterComboBox.SelectedItem as AdapterEntry)?.PreviousDns != null;
        FlushDnsBtn.IsEnabled = canChange;
        ClearArpBtn.IsEnabled = canChange;
        ResetWinsockBtn.IsEnabled = canChange;
        foreach (var row in _providerRows.Values)
            row.ApplyBtn.IsEnabled = canChange && hasAdapter;
    }

    void IOperationGateAware.OnOperationGateChanged() => SetAllActionsEnabled(!_isMutationBusy);

    private void BuildDnsProviderRows()
    {
        DnsProvidersPanel.Children.Clear();
        _providerRows.Clear();

        foreach (var profile in NetworkService.WinUtilDnsProfiles)
        {
            var card = new Border
            {
                BorderThickness = new Thickness(1),
                Padding = new Thickness(16, 12, 16, 12),
                Margin = new Thickness(0, 0, 0, 8),
                ToolTip = $"{profile.Description}\nIPv6: {profile.PrimaryIpv6} / {profile.SecondaryIpv6}\nDoH: {profile.DohTemplate}"
            };
            card.SetResourceReference(Border.BackgroundProperty, "BgTertiary");
            card.SetResourceReference(Border.BorderBrushProperty, "BorderSubtle");
            card.SetResourceReference(Border.CornerRadiusProperty, "RadiusMedium");

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.35, GridUnitType.Star), MinWidth = 160 });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.25, GridUnitType.Star), MinWidth = 136 });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(78) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var nameRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            nameRow.Children.Add(IconHelper.CreateBadge(
                IconHelper.ResolveDnsIconKey(profile.Id),
                "AccentPrimary",
                26, 13,
                new Thickness(0, 0, 10, 0)));

            var nameText = new TextBlock
            {
                Text = profile.Name,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            nameText.SetResourceReference(StyleProperty, "HeadingSmall");
            nameText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
            nameRow.Children.Add(nameText);
            Grid.SetColumn(nameRow, 0);
            grid.Children.Add(nameRow);

            var ipText = new TextBlock
            {
                Text = $"{profile.PrimaryIpv4} / {profile.SecondaryIpv4}",
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(8, 0, 0, 0),
                FontSize = 11
            };
            ipText.SetResourceReference(StyleProperty, "Mono");
            ipText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            Grid.SetColumn(ipText, 1);
            grid.Children.Add(ipText);

            var bar = new Border
            {
                CornerRadius = new CornerRadius(3),
                Height = 6,
                Width = 0,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 8, 0)
            };
            bar.SetResourceReference(Border.BackgroundProperty, "AccentPrimary");
            Grid.SetColumn(bar, 2);
            grid.Children.Add(bar);

            var latencyText = new TextBlock
            {
                Text = "-- ms",
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 12, 0)
            };
            latencyText.SetResourceReference(StyleProperty, "HeadingSmall");
            latencyText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimary");
            Grid.SetColumn(latencyText, 3);
            grid.Children.Add(latencyText);

            var applyBtn = new Button
            {
                Content = "APPLY",
                Tag = profile.Id,
                MinWidth = 104,
                Padding = new Thickness(14, 6, 14, 6),
                Margin = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center
            };
            applyBtn.SetResourceReference(StyleProperty, "GhostButton");
            AutomationProperties.SetName(applyBtn, $"Apply {profile.Name} DNS");
            applyBtn.Click += ApplyDns_Click;
            Grid.SetColumn(applyBtn, 4);
            grid.Children.Add(applyBtn);

            card.Child = grid;
            DnsProvidersPanel.Children.Add(card);
            _providerRows[profile.Name] = (bar, latencyText, applyBtn);
        }
    }

    private async void NetworkView_Loaded(object sender, RoutedEventArgs e) => await DetectAdapterAsync();

    private async void RefreshAdapter_Click(object sender, RoutedEventArgs e)
    {
        RefreshAdapterBtn.IsEnabled = false;
        BenchmarkStatus.Text = await DetectAdapterAsync()
            ? "Network adapter details refreshed."
            : $"{AdapterName.Text}. Check the cable or Wi-Fi connection, then refresh again.";
    }

    internal static int SelectPreferredAdapterIndex(IReadOnlyList<AdapterEntry> adapters)
    {
        if (adapters == null || adapters.Count == 0) return -1;
        for (int i = 0; i < adapters.Count; i++)
        {
            if (adapters[i].HasGateway) return i;
        }
        return 0;
    }

    private static List<AdapterEntry> DiscoverAdapters()
    {
        var discovered = new List<AdapterEntry>();
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces()
                     .Where(n => n.OperationalStatus == OperationalStatus.Up
                                 && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
                                 && n.NetworkInterfaceType != NetworkInterfaceType.Tunnel))
        {
            var ipProps = adapter.GetIPProperties();
            string ipv4 = ipProps.UnicastAddresses
                .FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork)?
                .Address.ToString() ?? "No IPv4";
            string gateway = ipProps.GatewayAddresses
                .FirstOrDefault(g => g.Address.AddressFamily == AddressFamily.InterNetwork)?
                .Address.ToString() ?? "";
            bool hasGateway = !string.IsNullOrWhiteSpace(gateway) && gateway != "0.0.0.0";
            double linkMbps = adapter.Speed > 0 ? Math.Round(adapter.Speed / 1_000_000.0) : 0;
            var dnsList = ipProps.DnsAddresses
                .Where(d => d.AddressFamily == AddressFamily.InterNetwork)
                .Select(d => d.ToString())
                .ToArray();
            string dnsDisplay = dnsList.Length > 0
                ? $"Current IPv4 DNS: {string.Join(", ", dnsList)}"
                : "Current IPv4 DNS: Automatic / None reported";

            discovered.Add(new AdapterEntry(adapter.Name, adapter.Description, ipv4, gateway, linkMbps, dnsDisplay, hasGateway,
                NetworkService.GetPreviousDns(adapter.Name)));
        }
        return discovered;
    }

    /// <summary>Returns true when at least one active adapter was found.</summary>
    private async Task<bool> DetectAdapterAsync()
    {
        string failure = "No active adapter found";
        var discovered = new List<AdapterEntry>();
        try
        {
            discovered = await Task.Run(DiscoverAdapters);
        }
        catch (Exception ex)
        {
            ErrorRouter.Report("NetworkView", "DetectAdapter", ex);
            failure = "Detection failed";
        }

        _isUpdatingAdapters = true;
        try
        {
            string? previousSelection = (AdapterComboBox.SelectedItem as AdapterEntry)?.Name;
            _adapters = discovered;
            AdapterComboBox.ItemsSource = _adapters;

            if (_adapters.Count > 0)
            {
                int index = !string.IsNullOrEmpty(previousSelection)
                    ? _adapters.FindIndex(a => a.Name.Equals(previousSelection, StringComparison.OrdinalIgnoreCase))
                    : -1;
                if (index < 0) index = SelectPreferredAdapterIndex(_adapters);
                AdapterComboBox.Visibility = Visibility.Visible;
                AdapterComboBox.SelectedIndex = index;
                ApplySelectedAdapterDetails(_adapters[index]);
                return true;
            }

            AdapterComboBox.SelectedIndex = -1;
            AdapterComboBox.Visibility = Visibility.Collapsed;
            AdapterName.Text = failure;
            AdapterIP.Text = "N/A";
            AdapterDnsText.Text = "Current IPv4 DNS: Unavailable";
            return false;
        }
        finally
        {
            _isUpdatingAdapters = false;
            SetAllActionsEnabled(!_isMutationBusy);
        }
    }
    private void AdapterComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingAdapters) return;
        if (AdapterComboBox.SelectedItem is AdapterEntry entry)
        {
            ApplySelectedAdapterDetails(entry);
            SetAllActionsEnabled(!_isMutationBusy);
        }
    }

    private void ApplySelectedAdapterDetails(AdapterEntry entry)
    {
        AdapterName.Text = entry.Name;
        string gwPart = entry.HasGateway ? $" · GW {entry.Gateway}" : "";
        string spdPart = entry.LinkSpeedMbps > 0 ? $" · {entry.LinkSpeedMbps:0} Mbps" : "";
        AdapterIP.Text = $"{entry.Ipv4}{gwPart}{spdPart}";
        AdapterDnsText.Text = entry.DnsDisplay;
    }

    private async void BenchmarkBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isMutationBusy) return;
        SetAllActionsEnabled(false);
        BenchmarkBtn.Content = "BENCHMARKING...";
        BenchmarkStatus.Text = "Probing all 8 WinUtil DNS providers (3 ICMP pings each)...";

        try
        {
            var results = await NetworkService.BenchmarkDnsAsync();
            long maxLatency = Math.Max(1, results.Where(r => r.PingMs >= 0).Select(r => r.PingMs).DefaultIfEmpty(1).Max());
            const double maxBarWidth = 120.0;
            var best = results.Where(r => r.PingMs >= 0).OrderBy(r => r.PingMs).FirstOrDefault();

            foreach (var result in results)
            {
                if (!_providerRows.TryGetValue(result.Name, out var row)) continue;

                row.Bar.Width = result.PingMs >= 0
                    ? Math.Max(10, (result.PingMs / (double)maxLatency) * maxBarWidth)
                    : 0;
                row.LatencyText.Text = result.PingMs >= 0 ? $"{result.PingMs} ms" : "Timeout";

                bool isBest = best != null && result.Name == best.Name;
                row.LatencyText.SetResourceReference(TextBlock.ForegroundProperty,
                    result.PingMs < 0 ? "StatusError" : (isBest ? "StatusSuccess" : "TextPrimary"));
            }

            _fastestBenchmarkedProfile = best != null ? NetworkService.FindProfile(best.IpAddress) : null;
            if (best != null && _fastestBenchmarkedProfile != null)
            {
                ApplyFastestDnsBtn.Content = $"APPLY FASTEST ({best.Name} · {best.PingMs} ms)";
                ApplyFastestDnsBtn.Tag = _fastestBenchmarkedProfile.Id;
                ApplyFastestDnsBtn.ToolTip = $"Apply fastest benchmarked DNS: {_fastestBenchmarkedProfile.Name} ({_fastestBenchmarkedProfile.PrimaryIpv4})";
                BenchmarkStatus.Text = $"Fastest ICMP response: {best.Name} ({best.IpAddress}) — {best.PingMs} ms";
            }
            else
            {
                ApplyFastestDnsBtn.Content = "APPLY FASTEST";
                ApplyFastestDnsBtn.Tag = null;
                BenchmarkStatus.Text = "All DNS probes timed out (check internet connectivity or ICMP firewall rules).";
            }
        }
        catch (Exception ex)
        {
            ErrorRouter.Report("NetworkView", "BenchmarkDns", ex);
            BenchmarkStatus.Text = $"DNS benchmark failed: {ex.Message}";
        }
        finally
        {
            BenchmarkBtn.Content = "BENCHMARK ALL 8";
            SetAllActionsEnabled(true);
        }
    }

    private async void ApplyFastestDns_Click(object sender, RoutedEventArgs e)
    {
        if (_fastestBenchmarkedProfile == null) return;
        await ApplyDnsTargetAsync(ApplyFastestDnsBtn, _fastestBenchmarkedProfile.Id);
    }

    private async void ApplyDns_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string targetId) return;
        await ApplyDnsTargetAsync(btn, targetId);
    }

    private async Task ApplyDnsTargetAsync(Button btn, string targetId)
    {
        if (_isMutationBusy) return;

        string adapter = AdapterName.Text;
        if (string.IsNullOrEmpty(adapter) || adapter is "No active adapter found" or "Detection failed" or "Detecting adapter...")
        {
            BenchmarkStatus.Text = "Error: No active network adapter detected.";
            return;
        }

        string primary = "Default";
        string? secondary = null;
        string label = "Automatic (DHCP)";
        string ipv6Note = " IPv4 and IPv6 DNS both go back to automatic.";
        if (!targetId.Equals("Default", StringComparison.OrdinalIgnoreCase))
        {
            var profile = NetworkService.FindProfile(targetId);
            if (profile != null)
            {
                primary = profile.PrimaryIpv4;
                secondary = profile.SecondaryIpv4;
                label = $"{profile.Name} ({primary} / {secondary})";
                ipv6Note = " If the adapter uses IPv6, its IPv6 DNS servers are set to the same provider.";
            }
            else
            {
                ipv6Note = "";
                primary = targetId;
                label = targetId;
            }
        }

        string dohNote = NetworkService.HasEncryptedDns(adapter)
            ? "\n\nThis adapter has encrypted DNS (DoH) settings. Zero Inertia changes and restores only the server addresses, so check DNS encryption in Windows Settings afterwards."
            : "";
        if (!ConfirmationDialog.Show("Update Adapter DNS",
            $"Apply DNS settings '{label}' to network adapter '{adapter}'?{ipv6Note}{dohNote}\n\nYou can undo this with Restore Previous DNS."))
            return;

        await ChangeDnsAsync(btn, "APPLYING...", $"Applying {label} to '{adapter}'...",
            () => NetworkService.SetAdapterDnsAsync(adapter, primary, secondary));
    }

    private async void RestoreDns_Click(object sender, RoutedEventArgs e)
    {
        if (_isMutationBusy || AdapterComboBox.SelectedItem is not AdapterEntry { PreviousDns: { } previous } entry) return;
        if (!ConfirmationDialog.Show("Restore Previous DNS",
            $"Put back the DNS settings '{entry.Name}' had before Zero Inertia changed them?\n\n{previous.Describe()}"))
            return;
        await ChangeDnsAsync((Button)sender, "RESTORING...", $"Restoring the previous DNS on '{entry.Name}'...",
            () => NetworkService.RestorePreviousDnsAsync(entry.Name));
    }

    private async Task ChangeDnsAsync(Button btn, string busyContent, string busyStatus, Func<Task<(bool Success, string Message)>> change)
    {
        using var gate = OperationGate.TryEnter("Changing DNS");
        if (gate == null)
        {
            BenchmarkStatus.Text = OperationGate.BusyMessage;
            return;
        }

        object originalContent = btn.Content ?? "APPLY";
        SetAllActionsEnabled(false);
        btn.Content = busyContent;
        BenchmarkStatus.Text = busyStatus;

        try
        {
            var (ok, message) = await change();
            // A failed change may still have been partly applied and put back, so the shown servers are always read again.
            await DetectAdapterAsync();
            BenchmarkStatus.Text = message;
            if (!ok) ReportDialog.ShowDialog("DNS Update Failed", message);
        }
        catch (Exception ex)
        {
            ErrorRouter.Report("NetworkView", "ApplyDns", ex);
            BenchmarkStatus.Text = $"DNS update failed: {ex.Message}";
            ReportDialog.ShowDialog("DNS Update Failed", ex.Message);
        }
        finally
        {
            btn.Content = originalContent;
            gate.Dispose();
            SetAllActionsEnabled(true);
        }
    }

    private async void FlushDns_Click(object sender, RoutedEventArgs e)
        => await RunMaintenanceAsync((Button)sender, "flush-dns", "Flush DNS Cache", confirm: false);

    private async void ClearArp_Click(object sender, RoutedEventArgs e)
        => await RunMaintenanceAsync((Button)sender, "clear-arp", "Clear ARP Table", confirm: false);

    private async void ResetWinsock_Click(object sender, RoutedEventArgs e)
        => await RunMaintenanceAsync((Button)sender, "reset-winsock", "Reset Winsock", confirm: true);

    private async Task RunMaintenanceAsync(Button btn, string actionId, string label, bool confirm)
    {
        if (_isMutationBusy) return;
        if (confirm && !ConfirmationDialog.Show("Reset Winsock Catalog",
            "Resetting the Windows Sockets catalog repairs corrupted network stacks and may require a system restart. Continue?"))
            return;

        using var gate = OperationGate.TryEnter(label);
        if (gate == null)
        {
            BenchmarkStatus.Text = OperationGate.BusyMessage;
            return;
        }

        object originalContent = btn.Content ?? label;
        SetAllActionsEnabled(false);
        btn.Content = "RUNNING...";
        BenchmarkStatus.Text = $"Running {label}...";
        try
        {
            var (ok, message) = await NetworkService.RunMaintenanceCommandAsync(actionId);
            BenchmarkStatus.Text = message;
            if (!ok) ReportDialog.ShowDialog(label, message);
        }
        catch (Exception ex)
        {
            ErrorRouter.Report("NetworkView", actionId, ex);
            BenchmarkStatus.Text = $"{label} failed: {ex.Message}";
            ReportDialog.ShowDialog(label, ex.Message);
        }
        finally
        {
            btn.Content = originalContent;
            gate.Dispose();
            SetAllActionsEnabled(true);
        }
    }
}
