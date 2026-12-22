using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using SystemOptimizer.Services;

namespace SystemOptimizer.Tests
{
    [TestClass]
    public class NetworkScanTests
    {
        [TestMethod]
        public async Task VerifyOnlineNetworkPolicyAndDnsCatalog()
        {
            Assert.AreEqual(8, NetworkService.WinUtilDnsProfiles.Count);
            Assert.AreEqual(8, NetworkService.WinUtilDnsProfiles.Select(p => p.Id).Distinct().Count());

            foreach (var profile in NetworkService.WinUtilDnsProfiles)
            {
                Assert.IsTrue(IPAddress.TryParse(profile.PrimaryIpv4, out _), $"Invalid IPv4 primary: {profile.PrimaryIpv4}");
                Assert.IsTrue(IPAddress.TryParse(profile.SecondaryIpv4, out _), $"Invalid IPv4 secondary: {profile.SecondaryIpv4}");
                Assert.IsTrue(IPAddress.TryParse(profile.PrimaryIpv6, out _), $"Invalid IPv6 primary: {profile.PrimaryIpv6}");
                Assert.IsTrue(IPAddress.TryParse(profile.SecondaryIpv6, out _), $"Invalid IPv6 secondary: {profile.SecondaryIpv6}");
                Assert.IsTrue(profile.DohTemplate.StartsWith("https://"), $"Invalid DoH template: {profile.DohTemplate}");
            }

            // Input validation must still reject unsafe adapter names or invalid IPs before invoking netsh
            var badAdapter = await NetworkService.SetAdapterDnsAsync("Ethernet; whoami", "1.1.1.1");
            Assert.IsFalse(badAdapter.Success);

            var badIp = await NetworkService.SetAdapterDnsAsync("Ethernet", "not-an-ip");
            Assert.IsFalse(badIp.Success);

            var badMaint = await NetworkService.RunMaintenanceCommandAsync("arbitrary-cmd");
            Assert.IsFalse(badMaint.Success);
        }
    }
}
