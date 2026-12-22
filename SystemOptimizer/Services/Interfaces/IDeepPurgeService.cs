using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SystemOptimizer.Models;

namespace SystemOptimizer.Services.Interfaces
{
    public interface IDeepPurgeService
    {
        Task<IEnumerable<InstalledAppInfo>> GetInstalledAppsAsync();
        Task<UninstallResult> UninstallAsync(InstalledAppInfo app, CancellationToken cancellationToken = default);
        Task<LeftoverScanResult> ScanForLeftoversAsync(InstalledAppInfo app);
    }
}
