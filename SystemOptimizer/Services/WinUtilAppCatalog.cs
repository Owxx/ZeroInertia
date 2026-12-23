using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SystemOptimizer.Services;

public sealed record WinUtilAppDefinition(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("category")] string Category,
    [property: JsonPropertyName("winget")] string WingetId,
    [property: JsonPropertyName("choco")] string ChocoId,
    [property: JsonPropertyName("link")] string Link,
    [property: JsonPropertyName("foss")] bool IsFoss);

/// <summary>
/// Embedded 239-application WinGet/Chocolatey catalog adapted from WinUtil (v26.11.13, see NOTICES.md).
/// </summary>
public static class WinUtilAppCatalog
{
    private const string ResourceName = "SystemOptimizer.Data.winutil_applications.json";
    private static readonly Lazy<IReadOnlyList<WinUtilAppDefinition>> LazyApps = new(LoadEmbeddedCatalog);

    public static IReadOnlyList<WinUtilAppDefinition> AllApps => LazyApps.Value;

    public static IReadOnlyList<string> Categories { get; } =
    [
        "All",
        "Browsers",
        "Communications",
        "Development",
        "Document",
        "Games",
        "Microsoft Tools",
        "Multimedia Tools",
        "Pro Tools",
        "Selfhosted Tools",
        "Utilities"
    ];

    private static IReadOnlyList<WinUtilAppDefinition> LoadEmbeddedCatalog()
    {
        var assembly = Assembly.GetExecutingAssembly();
        using Stream? stream = assembly.GetManifestResourceStream(ResourceName);
        if (stream == null)
            throw new InvalidOperationException($"Embedded catalog resource '{ResourceName}' was not found.");

        var parsed = JsonSerializer.Deserialize<List<WinUtilAppDefinition>>(stream)
            ?? throw new InvalidDataException("WinUtil application catalog JSON was empty.");
        return parsed.AsReadOnly();
    }
}
