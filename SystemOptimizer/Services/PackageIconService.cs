using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SystemOptimizer.Core;

namespace SystemOptimizer.Services;

/// <summary>
/// Downloads, validates, decodes (as frozen ImageSource), and disk-caches live application
/// icons for WinUtil Package Manager entries using bounded native HttpClient requests.
/// </summary>
public static class PackageIconService
{
    private const int MaxIconBytes = 512 * 1024;
    private const int MinIconBytes = 64;
    private static readonly TimeSpan DiskCacheTtl = TimeSpan.FromDays(14);
    private static readonly TimeSpan CandidateTimeout = TimeSpan.FromSeconds(6);

    private static readonly HashSet<string> GitHubReservedRoots = new(StringComparer.OrdinalIgnoreCase)
    {
        "about", "features", "orgs", "topics", "explore", "marketplace", "sponsors", "settings", "login", "join"
    };

    private static readonly ConcurrentDictionary<string, ImageSource> MemoryCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim DownloadGate = new(8, 8);

    private static readonly HttpClient Http = CreateHttpClient();

    public static string CacheDirectory { get; } = Path.Combine(
        SystemOptimizer.Core.AppPaths.LocalData,
        "icon-cache");

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5
        };
        var client = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan // Each candidate gets its own limit, which also covers the body.
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(AppVersion.UserAgent);
        return client;
    }

    public static IReadOnlyList<Uri> BuildCandidateIconUrls(string? link)
    {
        if (string.IsNullOrWhiteSpace(link) ||
            !Uri.TryCreate(link.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            string.IsNullOrWhiteSpace(uri.Host))
        {
            return Array.Empty<Uri>();
        }

        var candidates = new List<Uri>(4);
        string host = uri.Host;

        if (host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
            host.Equals("www.github.com", StringComparison.OrdinalIgnoreCase))
        {
            string[] segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length >= 1 && !GitHubReservedRoots.Contains(segments[0]))
            {
                string owner = Uri.EscapeDataString(segments[0]);
                if (Uri.TryCreate($"https://github.com/{owner}.png?size=64", UriKind.Absolute, out var ghAvatar))
                {
                    candidates.Add(ghAvatar);
                }
            }
        }

        string escapedFull = Uri.EscapeDataString(uri.ToString());
        if (Uri.TryCreate($"https://t2.gstatic.com/faviconV2?client=SOCIAL&type=FAVICON&fallback_opts=TYPE,SIZE,URL&url={escapedFull}&size=64",
                UriKind.Absolute, out var gstatic))
        {
            candidates.Add(gstatic);
        }

        string escapedHost = Uri.EscapeDataString(host);
        if (Uri.TryCreate($"https://www.google.com/s2/favicons?domain={escapedHost}&sz=64", UriKind.Absolute, out var googleS2))
        {
            candidates.Add(googleS2);
        }

        if (Uri.TryCreate($"https://icons.duckduckgo.com/ip3/{escapedHost}.ico", UriKind.Absolute, out var ddg))
        {
            candidates.Add(ddg);
        }

        return candidates;
    }

    public static bool IsSupportedImagePayload(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < MinIconBytes || bytes.Length > MaxIconBytes)
            return false;

        // PNG: 89 50 4E 47 0D 0A 1A 0A
        if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
            return true;

        // ICO / CUR: 00 00 01 00 or 00 00 02 00
        if (bytes[0] == 0x00 && bytes[1] == 0x00 && (bytes[2] == 0x01 || bytes[2] == 0x02) && bytes[3] == 0x00)
            return true;

        // JPEG: FF D8 FF
        if (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return true;

        // GIF: GIF8
        if (bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'8')
            return true;

        // BMP: BM
        if (bytes[0] == (byte)'B' && bytes[1] == (byte)'M')
            return true;

        // WEBP: RIFF....WEBP
        if (bytes.Length >= 12 &&
            bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F' &&
            bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
            return true;

        return false;
    }

    public static ImageSource? TryDecodeFrozenImage(byte[] bytes)
    {
        if (bytes == null || !IsSupportedImagePayload(bytes))
            return null;

        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bmp.DecodePixelWidth = 32;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"PackageIconService decode failure: {ex.Message}");
            return null;
        }
    }

    public static ImageSource? TryGetCachedInMemory(string appKey)
    {
        string safeKey = SanitizeKey(appKey);
        return string.IsNullOrEmpty(safeKey)
            ? null
            : (MemoryCache.TryGetValue(safeKey, out var cached) ? cached : null);
    }

    public static async Task<ImageSource?> GetOrDownloadIconAsync(
        string appKey,
        string? link,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        string safeKey = SanitizeKey(appKey);
        if (string.IsNullOrEmpty(safeKey))
            return null;

        if (!forceRefresh && MemoryCache.TryGetValue(safeKey, out var memCached))
            return memCached;

        string cachePath = Path.Combine(CacheDirectory, $"{safeKey}.bin");
        if (!forceRefresh)
        {
            var diskImage = await TryReadDiskCacheAsync(cachePath, cancellationToken).ConfigureAwait(false);
            if (diskImage != null)
            {
                MemoryCache[safeKey] = diskImage;
                return diskImage;
            }
        }

        var candidates = BuildCandidateIconUrls(link);
        if (candidates.Count == 0)
            return null;

        await DownloadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!forceRefresh && MemoryCache.TryGetValue(safeKey, out var raced))
                return raced;

            if (await DownloadFirstUsableAsync(Http, candidates, CandidateTimeout, cancellationToken).ConfigureAwait(false) is not { } icon)
                return null;

            MemoryCache[safeKey] = icon.Image;
            await TryWriteDiskCacheAsync(cachePath, icon.Bytes, cancellationToken).ConfigureAwait(false);
            return icon.Image;
        }
        finally
        {
            DownloadGate.Release();
        }
    }

    /// <summary>Tries each address in turn. A slow or broken one is skipped; only the caller's token aborts.</summary>
    internal static async Task<(ImageSource Image, byte[] Bytes)?> DownloadFirstUsableAsync(
        HttpClient http,
        IReadOnlyList<Uri> candidates,
        TimeSpan candidateTimeout,
        CancellationToken cancellationToken)
    {
        foreach (var candidateUrl in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(candidateTimeout);
            try
            {
                using var response = await http.GetAsync(candidateUrl, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    continue;

                if (response.Content.Headers.ContentLength is long len && len > MaxIconBytes)
                    continue;

                byte[]? bytes = await ReadBoundedBytesAsync(response.Content, MaxIconBytes, limit.Token).ConfigureAwait(false);
                if (bytes != null && TryDecodeFrozenImage(bytes) is { } image)
                    return (image, bytes);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                Debug.WriteLine($"Icon fetch skipped ({candidateUrl}): {ex.Message}");
            }
        }
        return null;
    }

    private static async Task<ImageSource?> TryReadDiskCacheAsync(string cachePath, CancellationToken cancellationToken)
    {
        try
        {
            if (!File.Exists(cachePath))
                return null;

            var info = new FileInfo(cachePath);
            if (info.Length < MinIconBytes || info.Length > MaxIconBytes)
                return null;

            if (DateTime.UtcNow - info.LastWriteTimeUtc > DiskCacheTtl)
                return null;

            byte[] bytes = await File.ReadAllBytesAsync(cachePath, cancellationToken).ConfigureAwait(false);
            return TryDecodeFrozenImage(bytes);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Icon disk cache read warning ({cachePath}): {ex.Message}");
            return null;
        }
    }

    private static async Task<byte[]?> ReadBoundedBytesAsync(HttpContent content, int maxBytes, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var ms = new MemoryStream();
        byte[] buffer = new byte[8192];
        int totalRead = 0;
        while (true)
        {
            int read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            totalRead += read;
            if (totalRead > maxBytes)
                return null;
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    private static async Task TryWriteDiskCacheAsync(string cachePath, byte[] bytes, CancellationToken cancellationToken)
    {
        string? tempPath = null;
        try
        {
            Directory.CreateDirectory(CacheDirectory);
            tempPath = cachePath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            await File.WriteAllBytesAsync(tempPath, bytes, cancellationToken).ConfigureAwait(false);
            File.Move(tempPath, cachePath, overwrite: true);
            tempPath = null;
        }
        catch (OperationCanceledException)
        {
            TryDeleteTempFile(tempPath);
            throw;
        }
        catch (Exception ex)
        {
            TryDeleteTempFile(tempPath);
            Debug.WriteLine($"Icon disk cache write warning ({cachePath}): {ex.Message}");
        }
    }

    private static void TryDeleteTempFile(string? tempPath)
    {
        if (string.IsNullOrEmpty(tempPath)) return;
        try
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Icon disk cache temp cleanup warning ({tempPath}): {ex.Message}");
        }
    }

    internal static string SanitizeKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return "";

        Span<char> buffer = stackalloc char[Math.Min(64, key.Length)];
        int idx = 0;
        foreach (char c in key)
        {
            if (idx >= buffer.Length) break;
            if (char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
                buffer[idx++] = c;
            else
                buffer[idx++] = '_';
        }
        return new string(buffer[..idx]);
    }
}
