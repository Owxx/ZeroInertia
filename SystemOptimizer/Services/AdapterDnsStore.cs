using System.ComponentModel;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace SystemOptimizer.Services;

/// <summary>
/// DNS servers of one IP version on one adapter. Windows keeps an adapter-wide list and, on Windows 11, a second list
/// for the connected network that wins when it is set. Both are empty when the servers come from the router.
/// </summary>
public sealed record DnsFamilySettings(string NameServer, string ProfileNameServer)
{
    public static DnsFamilySettings Automatic { get; } = new("", "");

    [JsonIgnore]
    public IReadOnlyList<string> Servers => Split(ProfileNameServer.Length > 0 ? ProfileNameServer : NameServer);

    [JsonIgnore]
    public bool IsAutomatic => Servers.Count == 0;

    public bool SameAs(DnsFamilySettings other) =>
        Split(NameServer).SequenceEqual(Split(other.NameServer), StringComparer.OrdinalIgnoreCase) &&
        Split(ProfileNameServer).SequenceEqual(Split(other.ProfileNameServer), StringComparer.OrdinalIgnoreCase);

    public override string ToString() => IsAutomatic ? "automatic" : string.Join(", ", Servers);

    private static string[] Split(string list) => list.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries);
}

/// <summary>DNS configuration of an adapter. <see cref="Ipv6"/> is null when IPv6 is off on the adapter.</summary>
public sealed record AdapterDnsState(string AdapterName, DnsFamilySettings Ipv4, DnsFamilySettings? Ipv6)
{
    public string Describe() => Ipv6 == null ? $"IPv4: {Ipv4}" : $"IPv4: {Ipv4}; IPv6: {Ipv6}";

    public bool SameAs(AdapterDnsState other) =>
        Ipv4.SameAs(other.Ipv4) &&
        (Ipv6 == null ? other.Ipv6 == null : other.Ipv6 != null && Ipv6.SameAs(other.Ipv6));
}

internal interface IAdapterDnsStore
{
    (Guid Id, bool HasIpv6)? Find(string adapterName);
    DnsFamilySettings Read(Guid adapterId, bool ipv6);
    void Write(Guid adapterId, bool ipv6, DnsFamilySettings settings, bool includeProfile);
}

/// <summary>
/// Reads and writes adapter DNS through the documented IP Helper API. A whole server list is written in one call and
/// is not probed first, so an unreachable server cannot leave the list half-applied.
/// </summary>
internal sealed class WindowsAdapterDnsStore : IAdapterDnsStore
{
    private const uint SettingsVersion1 = 1;
    private const ulong FlagIpv6 = 0x0001;
    private const ulong FlagNameServer = 0x0002;
    private const ulong FlagProfileNameServer = 0x0200;
    private const uint ErrorFileNotFound = 2;

    public (Guid Id, bool HasIpv6)? Find(string adapterName)
    {
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.Name.Equals(adapterName, StringComparison.OrdinalIgnoreCase) && Guid.TryParse(adapter.Id, out Guid id))
                return (id, adapter.Supports(NetworkInterfaceComponent.IPv6));
        }
        return null;
    }

    public DnsFamilySettings Read(Guid adapterId, bool ipv6)
    {
        var native = new DnsInterfaceSettings { Version = SettingsVersion1, Flags = ipv6 ? FlagIpv6 : 0 };
        uint error = GetInterfaceDnsSettings(adapterId, ref native);
        if (error == ErrorFileNotFound) return DnsFamilySettings.Automatic;
        if (error != 0) throw new Win32Exception((int)error);
        try
        {
            return new(Marshal.PtrToStringUni(native.NameServer) ?? "", Marshal.PtrToStringUni(native.ProfileNameServer) ?? "");
        }
        finally { FreeInterfaceDnsSettings(ref native); }
    }

    public void Write(Guid adapterId, bool ipv6, DnsFamilySettings settings, bool includeProfile)
    {
        IntPtr nameServer = Marshal.StringToHGlobalUni(settings.NameServer);
        IntPtr profileNameServer = Marshal.StringToHGlobalUni(settings.ProfileNameServer);
        try
        {
            var native = new DnsInterfaceSettings
            {
                Version = SettingsVersion1,
                Flags = FlagNameServer | (ipv6 ? FlagIpv6 : 0) | (includeProfile ? FlagProfileNameServer : 0),
                NameServer = nameServer,
                ProfileNameServer = profileNameServer
            };
            uint error = SetInterfaceDnsSettings(adapterId, ref native);
            if (error != 0) throw new Win32Exception((int)error);
        }
        finally
        {
            Marshal.FreeHGlobal(nameServer);
            Marshal.FreeHGlobal(profileNameServer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DnsInterfaceSettings
    {
        public uint Version;
        public ulong Flags;
        public IntPtr Domain;
        public IntPtr NameServer;
        public IntPtr SearchList;
        public uint RegistrationEnabled;
        public uint RegisterAdapterName;
        public uint EnableLlmnr;
        public uint QueryAdapterName;
        public IntPtr ProfileNameServer;
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint GetInterfaceDnsSettings(Guid adapterId, ref DnsInterfaceSettings settings);

    [DllImport("iphlpapi.dll")]
    private static extern uint SetInterfaceDnsSettings(Guid adapterId, ref DnsInterfaceSettings settings);

    [DllImport("iphlpapi.dll")]
    private static extern void FreeInterfaceDnsSettings(ref DnsInterfaceSettings settings);
}
