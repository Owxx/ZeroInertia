using System.Reflection;

namespace SystemOptimizer.Core;

/// <summary>
/// Single source of truth for Zero Inertia's product name, version string, and HTTP User-Agent.
/// </summary>
public static class AppVersion
{
    public const string ProductName = "Zero Inertia";
    private const string FallbackVersion = "1.0.0";

    public static string Display { get; } = ResolveDisplayVersion();
    public static string Tag => $"v{Display}";
    public static string UserAgent => $"ZeroInertia/{Display}";

    internal static string NormalizeVersion(string? rawVersion)
    {
        if (string.IsNullOrWhiteSpace(rawVersion))
            return FallbackVersion;

        int plusIndex = rawVersion.IndexOf('+');
        string trimmed = (plusIndex >= 0 ? rawVersion[..plusIndex] : rawVersion).Trim();
        return string.IsNullOrEmpty(trimmed) ? FallbackVersion : trimmed;
    }

    private static string ResolveDisplayVersion()
    {
        var assembly = typeof(AppVersion).Assembly;
        string? info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
            return NormalizeVersion(info);

        var version = assembly.GetName().Version;
        if (version != null && (version.Major > 0 || version.Minor > 0 || version.Build > 0))
            return $"{version.Major}.{version.Minor}.{Math.Max(0, version.Build)}";

        return FallbackVersion;
    }
}
