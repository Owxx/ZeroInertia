using System.IO;
using SystemOptimizer.Core;

namespace SystemOptimizer.Tests;

/// <summary>
/// Redirects every Zero Inertia storage path to a throwaway folder before the first test. Without this the suite
/// saved default preferences over the developer's real settings.json and wrote test errors to the real audit log.
/// </summary>
[TestClass]
public class TestStorageIsolation
{
    internal static string Root { get; } = Path.Combine(Path.GetTempPath(), "ZeroInertia.Tests", Guid.NewGuid().ToString("N"));

    [AssemblyInitialize]
    public static void RedirectStorage(TestContext _) => AppPaths.RedirectForTests(Root);

    [AssemblyCleanup]
    public static void RemoveStorage()
    {
        try { if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"Test storage left behind: {ex.Message}");
        }
    }

    [TestMethod]
    public void AllAppStorage_IsRedirectedAwayFromTheRealProfile()
    {
        foreach (string path in new[]
        {
            AppPaths.LocalData, AppPaths.RoamingData, SystemOptimizer.Services.AuditLogger.DefaultDirectory,
            SystemOptimizer.Services.PackageIconService.CacheDirectory, TweaksEngine.GameModeStatePath,
            SystemOptimizer.Core.Tweaks.TweakStateStore.GetDefaultDirectory()
        })
            StringAssert.StartsWith(path, Root);
    }
}
