using System.IO;

namespace SystemOptimizer.Core;

/// <summary>
/// Single source of truth for where Zero Inertia keeps its own files. Every settings, log, audit, recovery,
/// tweak-state, backup and cache path must be built from here so the test suite can redirect all of them at once
/// and never touch the real user's data.
/// </summary>
internal static class AppPaths
{
    private static string? _testRoot;

    /// <summary>%LOCALAPPDATA%\ZeroInertia: machine-specific state (audit, recovery, tweak-state, backups, caches).</summary>
    internal static string LocalData => _testRoot != null
        ? Path.Combine(_testRoot, "Local")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ZeroInertia");

    /// <summary>%APPDATA%\ZeroInertia: preferences and logs.</summary>
    internal static string RoamingData => _testRoot != null
        ? Path.Combine(_testRoot, "Roaming")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ZeroInertia");

    /// <summary>Redirects all storage. Called once by the test assembly before any test runs; never by the app.</summary>
    internal static void RedirectForTests(string root) => _testRoot = Path.GetFullPath(root);
}