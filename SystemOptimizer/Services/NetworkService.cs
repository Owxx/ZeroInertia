using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using SystemOptimizer.Core;
using SystemOptimizer.Core.Tweaks;

namespace SystemOptimizer.Services;

public sealed record DnsProfile(
    string Id,
    string Name,
    string Description,
    string PrimaryIpv4,
    string SecondaryIpv4,
    string PrimaryIpv6,
    string SecondaryIpv6,
    string DohTemplate);

public static class NetworkService
{
    public class DnsResult
    {
        public required string Name { get; set; }
        public required string IpAddress { get; set; }
        public long PingMs { get; set; }
    }

    /// <summary>
    /// Complete 8-provider DNS catalog ported from Chris Titus Tech WinUtil (v26.11.13).
    /// </summary>
    public static IReadOnlyList<DnsProfile> WinUtilDnsProfiles { get; } =
    [
        new("cloudflare", "Cloudflare", "Fast public resolver (1.1.1.1 / 1.0.0.1)",
            "1.1.1.1", "1.0.0.1", "2606:4700:4700::1111", "2606:4700:4700::1001", "https://cloudflare-dns.com/dns-query"),
        new("google", "Google", "Google Public DNS (8.8.8.8 / 8.8.4.4)",
            "8.8.8.8", "8.8.4.4", "2001:4860:4860::8888", "2001:4860:4860::8844", "https://dns.google/dns-query"),
        new("quad9", "Quad9", "Threat-blocking resolver (9.9.9.9 / 149.112.112.112)",
            "9.9.9.9", "149.112.112.112", "2620:fe::fe", "2620:fe::9", "https://dns.quad9.net/dns-query"),
        new("opendns", "OpenDNS", "Cisco OpenDNS Home (208.67.222.222 / 208.67.220.220)",
            "208.67.222.222", "208.67.220.220", "2620:119:35::35", "2620:119:53::53", "https://doh.opendns.com/dns-query"),
        new("cloudflare_malware", "Cloudflare Malware", "Blocks malware domains (1.1.1.2 / 1.0.0.2)",
            "1.1.1.2", "1.0.0.2", "2606:4700:4700::1112", "2606:4700:4700::1002", "https://security.cloudflare-dns.com/dns-query"),
        new("cloudflare_family", "Cloudflare Family", "Blocks malware & adult content (1.1.1.3 / 1.0.0.3)",
            "1.1.1.3", "1.0.0.3", "2606:4700:4700::1113", "2606:4700:4700::1003", "https://family.cloudflare-dns.com/dns-query"),
        new("adguard", "AdGuard Ads & Trackers", "Blocks ads and trackers (94.140.14.14 / 94.140.15.15)",
            "94.140.14.14", "94.140.15.15", "2a10:50c0::ad1:ff", "2a10:50c0::ad2:ff", "https://dns.adguard-dns.com/dns-query"),
        new("adguard_family", "AdGuard Family", "Blocks ads, trackers, malware & adult content (94.140.14.15 / 94.140.15.16)",
            "94.140.14.15", "94.140.15.16", "2a10:50c0::bad1:ff", "2a10:50c0::bad2:ff", "https://family.adguard-dns.com/dns-query")
    ];

    public static DnsProfile? FindProfile(string idOrPrimaryIp) =>
        WinUtilDnsProfiles.FirstOrDefault(p =>
            p.Id.Equals(idOrPrimaryIp, StringComparison.OrdinalIgnoreCase) ||
            p.PrimaryIpv4.Equals(idOrPrimaryIp, StringComparison.OrdinalIgnoreCase));

    public static async Task<List<DnsResult>> BenchmarkDnsAsync(CancellationToken cancellationToken = default)
    {
        var tasks = WinUtilDnsProfiles.Select(async profile =>
        {
            long latency = await MeasureIcmpLatencyAsync(profile.PrimaryIpv4, cancellationToken).ConfigureAwait(false);
            return new DnsResult
            {
                Name = profile.Name,
                IpAddress = profile.PrimaryIpv4,
                PingMs = latency
            };
        });

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        return results.ToList();
    }

    public static async Task<long> MeasureIcmpLatencyAsync(string ipAddress, CancellationToken cancellationToken = default)
    {
        if (!IPAddress.TryParse(ipAddress, out _)) return -1;
        try
        {
            using var ping = new Ping();
            long total = 0;
            int successCount = 0;
            for (int i = 0; i < 3; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var reply = await ping.SendPingAsync(ipAddress, 1500).WaitAsync(cancellationToken).ConfigureAwait(false);
                if (reply.Status == IPStatus.Success)
                {
                    total += reply.RoundtripTime;
                    successCount++;
                }
            }
            return successCount > 0 ? total / successCount : -1;
        }
        catch (OperationCanceledException)
        {
            return -1;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"DNS latency probe failed for {ipAddress}: {ex.Message}");
            return -1;
        }
    }

    /// <summary>
    /// Sets the adapter's DNS servers, or returns it to automatic when <paramref name="primaryDns"/> is empty or
    /// "Default". A catalog profile address also sets that profile's IPv6 servers when the adapter uses IPv6, because
    /// Windows would otherwise keep asking the router over IPv6. Call <see cref="RestorePreviousDnsAsync"/> to undo.
    /// </summary>
    public static async Task<(bool Success, string Message)> SetAdapterDnsAsync(
        string adapterName,
        string primaryDns,
        string? secondaryDns = null,
        CancellationToken cancellationToken = default)
    {
        if (!IsValidAdapterName(adapterName))
            return (false, "Invalid network adapter name.");

        bool resetDhcp = string.IsNullOrWhiteSpace(primaryDns) ||
                         primaryDns.Equals("Default", StringComparison.OrdinalIgnoreCase);

        IPAddress? primaryIp = null;
        if (!resetDhcp)
        {
            string trimmedPrimary = primaryDns.Trim();
            if (!IPAddress.TryParse(trimmedPrimary, out primaryIp) ||
                (primaryIp.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                 !trimmedPrimary.Equals(primaryIp.ToString(), StringComparison.OrdinalIgnoreCase)))
                return (false, $"Invalid primary DNS IP address '{primaryDns}'.");
            primaryDns = primaryIp.ToString();
        }

        IPAddress? secondaryIp = null;
        if (!string.IsNullOrWhiteSpace(secondaryDns))
        {
            string trimmedSecondary = secondaryDns.Trim();
            if (!IPAddress.TryParse(trimmedSecondary, out secondaryIp) ||
                (secondaryIp.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                 !trimmedSecondary.Equals(secondaryIp.ToString(), StringComparison.OrdinalIgnoreCase)))
                return (false, $"Invalid secondary DNS IP address '{secondaryDns}'.");
            secondaryDns = secondaryIp.ToString();
        }

        if (primaryIp != null && secondaryIp != null && primaryIp.AddressFamily != secondaryIp.AddressFamily)
            return (false, $"Primary ({primaryIp.AddressFamily}) and secondary ({secondaryIp.AddressFamily}) DNS addresses must match IP version.");

        DnsChange change;
        if (primaryIp == null)
        {
            change = new("network.dns.reset", "automatic", _ => DnsFamilySettings.Automatic, _ => DnsFamilySettings.Automatic);
        }
        else
        {
            var profile = WinUtilDnsProfiles.FirstOrDefault(p => p.PrimaryIpv4 == primaryDns && p.SecondaryIpv4 == secondaryDns);
            var requested = UseServers(primaryDns, secondaryDns);
            change = profile != null
                ? new("network.dns.set", profile.Name, requested, UseServers(profile.PrimaryIpv6, profile.SecondaryIpv6))
                : primaryIp.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
                    ? new("network.dns.set", "custom servers", null, requested)
                    : new("network.dns.set", "custom servers", requested, null);
        }
        return await Task.Run(() => ChangeAdapterDns(new WindowsAdapterDnsStore(), adapterName, change), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The DNS settings the adapter had before this app changed them, or null when there is nothing to undo.</summary>
    public static AdapterDnsState? GetPreviousDns(string adapterName) =>
        IsValidAdapterName(adapterName) ? LoadDnsUndo(new WindowsAdapterDnsStore(), adapterName)?.Original : null;

    /// <summary>Puts back the settings returned by <see cref="GetPreviousDns"/>.</summary>
    public static async Task<(bool Success, string Message)> RestorePreviousDnsAsync(
        string adapterName,
        CancellationToken cancellationToken = default)
    {
        if (!IsValidAdapterName(adapterName))
            return (false, "Invalid network adapter name.");
        return await Task.Run(() => RestorePreviousDns(new WindowsAdapterDnsStore(), adapterName), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A requested change per IP version, computed from the current settings. Null leaves that version alone.</summary>
    internal sealed record DnsChange(
        string ActionId,
        string Label,
        Func<DnsFamilySettings, DnsFamilySettings>? Ipv4,
        Func<DnsFamilySettings, DnsFamilySettings>? Ipv6);

    internal sealed record DnsUndo(AdapterDnsState Original, AdapterDnsState Applied);

    private static bool IsValidAdapterName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= 256 && name.IndexOfAny(['\r', '\n', '"', ';', '|', '&']) < 0;

    internal static Func<DnsFamilySettings, DnsFamilySettings> UseServers(string primary, string? secondary)
    {
        string list = string.IsNullOrWhiteSpace(secondary) ? primary : $"{primary},{secondary}";
        return current => new(list, current.ProfileNameServer.Length > 0 ? list : "");
    }

    private static string DnsUndoKey(Guid adapterId) => $"dns-previous-{adapterId:N}";

    private static DnsUndo? LoadDnsUndo(IAdapterDnsStore store, string adapterName) =>
        store.Find(adapterName) is { } adapter ? TweakStateStore.Load<DnsUndo>(DnsUndoKey(adapter.Id)) : null;

    internal static (bool Success, string Message) RestorePreviousDns(IAdapterDnsStore store, string adapterName)
    {
        if (LoadDnsUndo(store, adapterName) is not { } undo)
            return (false, $"No previous DNS settings are saved for '{adapterName}'.");
        var (ipv4, ipv6) = (undo.Original.Ipv4, undo.Original.Ipv6);
        try
        {
            // The saved servers may belong to another network. Only undo what this app itself set.
            if (store.Find(adapterName) is not { } adapter ||
                !IsOurs(store.Read(adapter.Id, ipv6: false), undo.Applied.Ipv4, ipv4) ||
                (adapter.HasIpv6 && ipv6 != null && !IsOurs(store.Read(adapter.Id, ipv6: true), undo.Applied.Ipv6, ipv6)))
                return (false, $"DNS on '{adapterName}' was changed outside Zero Inertia, or you are on another network, so nothing was restored. " +
                    $"The saved settings are kept: {undo.Original.Describe()}.");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return (false, $"DNS on '{adapterName}' could not be read, so nothing was restored. {ex.Message}");
        }
        return ChangeAdapterDns(store, adapterName,
            new("network.dns.restore", "the previous settings", _ => ipv4, ipv6 == null ? null : _ => ipv6));
    }

    private static bool IsOurs(DnsFamilySettings current, DnsFamilySettings? applied, DnsFamilySettings original) =>
        current.SameAs(original) || (applied != null && current.SameAs(applied));

    /// <summary>True when Windows has encrypted DNS (DoH) settings for this adapter. This app does not save or change those.</summary>
    public static bool HasEncryptedDns(string adapterName)
    {
        try
        {
            if (!IsValidAdapterName(adapterName) || new WindowsAdapterDnsStore().Find(adapterName) is not { } adapter) return false;
            using var root = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                $@"SYSTEM\CurrentControlSet\Services\Dnscache\InterfaceSpecificParameters\{adapter.Id:B}", writable: false);
            return root != null && root.GetSubKeyNames().Any(settings => new[] { "Doh", "Doh6" }.Any(family =>
            {
                using var servers = root.OpenSubKey($@"{settings}\{family}", writable: false);
                return servers?.SubKeyCount > 0;
            }));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Encrypted DNS check: {ex.Message}");
            return false;
        }
    }

    internal static (bool Success, string Message) ChangeAdapterDns(IAdapterDnsStore store, string adapterName, DnsChange change)
    {
        if (store.Find(adapterName) is not { } adapter)
            return (false, $"Network adapter '{adapterName}' was not found.");
        if (change.Ipv4 == null && !adapter.HasIpv6)
            return (false, $"IPv6 is off on '{adapterName}', so IPv6 DNS servers cannot be used.");

        AdapterDnsState ReadState() =>
            new(adapterName, store.Read(adapter.Id, ipv6: false), adapter.HasIpv6 ? store.Read(adapter.Id, ipv6: true) : null);
        void WriteState(AdapterDnsState current, AdapterDnsState target)
        {
            WriteFamily(ipv6: false, current.Ipv4, target.Ipv4);
            if (current.Ipv6 != null && target.Ipv6 != null) WriteFamily(ipv6: true, current.Ipv6, target.Ipv6);
        }
        void WriteFamily(bool ipv6, DnsFamilySettings current, DnsFamilySettings target)
        {
            if (!current.SameAs(target))
                store.Write(adapter.Id, ipv6, target, includeProfile: current.ProfileNameServer.Length > 0 || target.ProfileNameServer.Length > 0);
        }

        AdapterDnsState? before = null;
        try
        {
            before = ReadState();
            var target = before with
            {
                Ipv4 = change.Ipv4?.Invoke(before.Ipv4) ?? before.Ipv4,
                Ipv6 = before.Ipv6 == null ? null : change.Ipv6?.Invoke(before.Ipv6) ?? before.Ipv6
            };
            WriteState(before, target);
            var after = ReadState();
            if (!after.SameAs(target))
                throw new InvalidOperationException($"Windows did not keep the new servers ({after.Describe()}).");

            string undoNote = SaveDnsUndo(adapter.Id, before, after, restored: change.ActionId == "network.dns.restore");
            string message = $"DNS on '{adapterName}' is now set to {change.Label} ({after.Describe()}).{undoNote}";
            AuditNetwork(change.ActionId, adapterName, message, true, before.Describe(), after.Describe());
            return (true, message);
        }
        catch (Exception ex)
        {
            string reason = ex is System.ComponentModel.Win32Exception { NativeErrorCode: 5 }
                ? "Administrator rights are needed."
                : ex.Message;
            string outcome = "";
            if (before != null)
            {
                try
                {
                    WriteState(ReadState(), before);
                    outcome = " The previous settings are in place.";
                }
                catch (Exception rollbackEx)
                {
                    outcome = $" The previous settings could not be put back: {rollbackEx.Message} They were: {before.Describe()}.";
                }
            }
            string message = $"Could not change DNS on '{adapterName}'. {reason}{outcome}";
            AuditNetwork(change.ActionId, adapterName, message, false, before?.Describe() ?? "Unknown");
            return (false, message);
        }
    }

    /// <summary>
    /// Keeps the user's own settings through several changes in a row: while the adapter still has what this app last
    /// applied, the first original stays saved. A change made outside the app becomes the new original.
    /// </summary>
    private static string SaveDnsUndo(Guid adapterId, AdapterDnsState before, AdapterDnsState after, bool restored)
    {
        string key = DnsUndoKey(adapterId);
        try
        {
            var saved = TweakStateStore.Load<DnsUndo>(key);
            if (restored && before.Ipv6 == null && saved?.Original.Ipv6 is { } ipv6 && saved.Applied.Ipv6?.SameAs(ipv6) == false)
                return " IPv6 is off, so its earlier servers were not restored. Turn IPv6 on and restore again.";
            var original = saved != null && saved.Applied.SameAs(before) ? saved.Original : before;
            TweakStateStore.Delete(key);
            if (!restored && !original.SameAs(after))
                TweakStateStore.SaveIfAbsent(key, new DnsUndo(original, after));
            return "";
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"DNS undo state could not be saved: {ex.Message}");
            return " The previous servers could not be saved for undo, but they are in the history.";
        }
    }

    public static async Task<(bool Success, string Message)> RunMaintenanceCommandAsync(
        string actionId,
        CancellationToken cancellationToken = default)
    {
        (string exe, string[] args, string label) = actionId switch
        {
            "flush-dns" => ("ipconfig", new[] { "/flushdns" }, "DNS resolver cache flushed."),
            "clear-arp" => ("netsh", new[] { "interface", "ip", "delete", "arpcache" }, "ARP cache cleared."),
            "reset-winsock" => ("netsh", new[] { "winsock", "reset" }, "Winsock catalog reset (restart recommended)."),
            _ => ("", Array.Empty<string>(), "")
        };

        if (string.IsNullOrEmpty(exe))
            return (false, $"Unknown network maintenance action '{actionId}'.");

        var (code, output) = await RunNetToolAsync(exe, args, cancellationToken).ConfigureAwait(false);
        bool ok = code == 0;
        string message = ok ? label : $"Command failed (exit {code}): {TrimLine(output)}";
        AuditNetwork($"network.{actionId}", exe, message, ok);
        return (ok, message);
    }

    internal static bool TryNormalizeQosAppName(string? appName, out string baseName, out string exeName)
    {
        baseName = string.Empty;
        exeName = string.Empty;

        if (string.IsNullOrWhiteSpace(appName))
            return false;

        string trimmed = appName.Trim();
        if (trimmed.Length == 0 || trimmed.Length > 64 || !string.Equals(trimmed, appName, StringComparison.Ordinal))
            return false;

        if (!char.IsAsciiLetterOrDigit(trimmed[0]))
            return false;

        if (trimmed.Contains("..", StringComparison.Ordinal))
            return false;

        foreach (char c in trimmed)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'))
                return false;
        }

        string normalizedBase = trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? trimmed[..^4]
            : trimmed;

        if (string.IsNullOrEmpty(normalizedBase) || !char.IsAsciiLetterOrDigit(normalizedBase[0]))
            return false;

        baseName = normalizedBase;
        exeName = normalizedBase + ".exe";
        return true;
    }

    public static async Task SetQosPolicyAsync(string appName, int dscpValue, CancellationToken cancellationToken = default)
    {
        MutationAvailability.RequireMigrated();

        if (!TryNormalizeQosAppName(appName, out string baseName, out string exeName))
            throw new ArgumentException($"Invalid QoS application name '{appName}'. Only alphanumeric characters, '.', '_', and '-' are permitted.", nameof(appName));

        if (dscpValue is < 0 or > 63)
            throw new ArgumentOutOfRangeException(nameof(dscpValue), dscpValue, "DSCP value must be between 0 and 63.");

        string policyName = $"{baseName}_QoS";
        string script = RemoveQosScript(policyName,
            $"New-NetQosPolicy -Name '{policyName}' -AppPathNameMatchCondition '{exeName}' -DSCPAction {dscpValue} -NetworkProfile All | Out-Null; ");

        var (exitCode, output) = await RunNetToolAsync(
            "powershell.exe",
            ["-NoProfile", "-NonInteractive", "-Command", script],
            cancellationToken).ConfigureAwait(false);

        if (exitCode != 0)
        {
            string err = $"Failed to set QoS policy '{policyName}' (DSCP {dscpValue}) for '{exeName}' (exit {exitCode}): {TrimLine(output)}";
            AuditNetwork("network.qos.set", policyName, err, false);
            throw new InvalidOperationException(err);
        }

        AuditNetwork("network.qos.set", policyName, $"Applied DSCP {dscpValue} QoS policy for '{exeName}'.", true);
    }

    /// <summary>
    /// Asking for a missing policy by name is an error in PowerShell, and even a silenced error makes the process
    /// exit with 1. So this lists all policies, picks the one it needs and exits with 0 when nothing failed.
    /// </summary>
    internal static string RemoveQosScript(string policyName, string andThen = "") =>
        "$ErrorActionPreference = 'Stop'; " +
        $"$existing = @(Get-NetQosPolicy | Where-Object {{ $_.Name -eq '{policyName}' }}); " +
        $"if ($existing.Count -gt 0) {{ Remove-NetQosPolicy -Name '{policyName}' -Confirm:$false | Out-Null }}; " +
        andThen + "exit 0";

    public static async Task RemoveQosPolicyAsync(string appName, CancellationToken cancellationToken = default)
    {
        MutationAvailability.RequireMigrated();

        if (!TryNormalizeQosAppName(appName, out string baseName, out _))
            throw new ArgumentException($"Invalid QoS application name '{appName}'. Only alphanumeric characters, '.', '_', and '-' are permitted.", nameof(appName));

        string policyName = $"{baseName}_QoS";
        string script = RemoveQosScript(policyName);

        var (exitCode, output) = await RunNetToolAsync(
            "powershell.exe",
            ["-NoProfile", "-NonInteractive", "-Command", script],
            cancellationToken).ConfigureAwait(false);

        if (exitCode != 0)
        {
            string err = $"Failed to remove QoS policy '{policyName}' (exit {exitCode}): {TrimLine(output)}";
            AuditNetwork("network.qos.remove", policyName, err, false);
            throw new InvalidOperationException(err);
        }

        AuditNetwork("network.qos.remove", policyName, $"Removed QoS policy '{policyName}'.", true);
    }

    private static async Task<(int ExitCode, string Output)> RunNetToolAsync(
        string exe,
        string[] args,
        CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string arg in args) psi.ArgumentList.Add(arg);

        try
        {
            using var proc = Process.Start(psi);
            if (proc == null) return (-1, $"Could not start {exe}.");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(30));

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(cts.Token);

            try
            {
                await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); }
                catch (Exception killEx) { Debug.WriteLine($"Network tool kill error: {killEx.Message}"); }
                try { await Task.WhenAny(Task.WhenAll(stdoutTask, stderrTask), Task.Delay(250)).ConfigureAwait(false); }
                catch (Exception drainEx) { Debug.WriteLine($"Network tool drain notice: {drainEx.Message}"); }
                return (-2, cancellationToken.IsCancellationRequested ? "Cancelled by user." : $"{exe} timed out after 30s.");
            }

            using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            drainCts.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                string stdout = await stdoutTask.WaitAsync(drainCts.Token).ConfigureAwait(false);
                string stderr = await stderrTask.WaitAsync(drainCts.Token).ConfigureAwait(false);
                return (proc.ExitCode, string.IsNullOrWhiteSpace(stderr) ? stdout : $"{stdout}\n{stderr}".Trim());
            }
            catch (OperationCanceledException)
            {
                try { await Task.WhenAny(Task.WhenAll(stdoutTask, stderrTask), Task.Delay(250)).ConfigureAwait(false); }
                catch (Exception drainEx) { Debug.WriteLine($"Network tool drain notice: {drainEx.Message}"); }
                return (proc.ExitCode, string.Empty);
            }
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }

    private static void AuditNetwork(string actionId, string target, string message, bool ok, string before = "Not recorded", string after = "Applied")
    {
        try
        {
            SafetyCore.AuditLogger.LogAction(actionId, RiskTier.Safe, $"{target}: {message}", before, ok ? after : "Error");
        }
        catch (Exception ex) { Debug.WriteLine($"Network audit log warning: {ex.Message}"); }
    }

    private static string TrimLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "No details returned.";
        var line = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? text;
        return line.Length <= 160 ? line : line[..160] + "…";
    }
}
