using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using SystemOptimizer.Core;

namespace SystemOptimizer.Services;

public enum UpdateCheckStatus { UpToDate, Available, NoRelease, Failed }

/// <param name="Page">Release page to open; only set when a newer version is available.</param>
public sealed record UpdateCheckResult(UpdateCheckStatus Status, string Message, Uri? Page = null);

/// <summary>
/// Asks GitHub for the newest published release and compares it with this version. It only reads the version number:
/// nothing is downloaded or installed.
/// </summary>
public static partial class AppUpdateService
{
    private const string Repository = "Owxx/ZeroInertia";
    internal static readonly Uri LatestRelease = new($"https://api.github.com/repos/{Repository}/releases/latest");
    private static readonly TimeSpan CheckInterval = TimeSpan.FromDays(1);
    private static readonly HttpClient Http = CreateClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

    internal static HttpClient CreateClient(HttpMessageHandler handler)
    {
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(10),
            MaxResponseContentBufferSize = 1024 * 1024
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(AppVersion.UserAgent);
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    /// <summary>A last check in the future means the clock was changed, so the check is due.</summary>
    public static bool IsCheckDue(DateTime? lastCheckUtc, DateTime nowUtc)
        => lastCheckUtc is not { } last || last > nowUtc || nowUtc - last >= CheckInterval;

    public static Task<UpdateCheckResult> CheckAsync() => CheckAsync(Http, LatestRelease, AppVersion.Display);

    internal static async Task<UpdateCheckResult> CheckAsync(HttpClient http, Uri address, string currentVersion)
    {
        try
        {
            using var response = await http.GetAsync(address);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return new(UpdateCheckStatus.NoRelease, "No public release was found yet.");
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                return new(UpdateCheckStatus.Failed, "GitHub is limiting requests right now. Try again in an hour.");
            response.EnsureSuccessStatusCode();
            return Compare(await response.Content.ReadAsStringAsync(), currentVersion);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            return new(UpdateCheckStatus.Failed, "Could not reach GitHub. Check your internet connection and try again.");
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            ErrorRouter.Report("AppUpdateService", "Check", ex);
            return new(UpdateCheckStatus.Failed, "GitHub's answer could not be read.");
        }
    }

    internal static UpdateCheckResult Compare(string releaseJson, string currentVersion)
    {
        using var document = JsonDocument.Parse(releaseJson);
        string tag = document.RootElement.GetProperty("tag_name").GetString() ?? "";
        var latest = ParseVersion(tag);

        // A test version such as 1.1.0-beta is older than the finished 1.1.0.
        string[] current = currentVersion.Split('-', 2);
        int order = latest.CompareTo(ParseVersion(current[0]));
        if (order < 0 || (order == 0 && current.Length == 1))
            return new(UpdateCheckStatus.UpToDate, $"You have the newest version (v{currentVersion}).");

        // The address is built here instead of taken from the answer, so it always stays on this project's page.
        return new(UpdateCheckStatus.Available, $"Update available: v{latest}. You have v{currentVersion}.",
            new Uri($"https://github.com/{Repository}/releases/tag/{tag}"));
    }

    private static Version ParseVersion(string text)
    {
        var match = VersionPattern().Match(text);
        if (!match.Success) throw new FormatException($"Unexpected version '{text}'.");
        return Version.Parse(match.Groups[1].Value);
    }

    [GeneratedRegex(@"\Av?([0-9]{1,6}\.[0-9]{1,6}\.[0-9]{1,6})\z")]
    private static partial Regex VersionPattern();
}
