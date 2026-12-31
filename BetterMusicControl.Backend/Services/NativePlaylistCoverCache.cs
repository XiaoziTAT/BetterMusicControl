using System.Collections.Concurrent;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using BetterMusicControl.Core;

namespace BetterMusicControl.Services;

/// <summary>
/// Small asynchronous cover cache for QQ Music / KuGou user playlists. The
/// callers publish a deterministic local path immediately; the UI checks for
/// the file again on later frames, so downloaded covers appear without
/// blocking the playlist sidebar on network I/O.
/// </summary>
internal static class NativePlaylistCoverCache
{
    private const int MaximumCoverBytes = 2 * 1024 * 1024;
    private const long FailureCooldownMs = 5 * 60 * 1000;
    private static readonly object LifecycleGate = new();
    private static readonly SemaphoreSlim DownloadSlots = new(6, 6);
    private static readonly ConcurrentDictionary<string, byte> Inflight = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, long> FailedUntil = new(StringComparer.OrdinalIgnoreCase);
    private static HttpClient? httpClient = CreateHttpClient();
    private static CancellationTokenSource? shutdownCts = new();
    private static volatile bool isShutDown;

    public static void Reset()
    {
        lock (LifecycleGate)
        {
            isShutDown = false;
            httpClient ??= CreateHttpClient();
            if (shutdownCts is null || shutdownCts.IsCancellationRequested)
            {
                shutdownCts = new CancellationTokenSource();
            }
        }
    }

    public static void Shutdown()
    {
        HttpClient? clientToDispose;
        CancellationTokenSource? ctsToCancel;
        lock (LifecycleGate)
        {
            isShutDown = true;
            clientToDispose = httpClient;
            httpClient = null;
            ctsToCancel = shutdownCts;
            shutdownCts = null;
        }

        try
        {
            ctsToCancel?.Cancel();
        }
        catch
        {
        }

        try
        {
            ctsToCancel?.Dispose();
        }
        catch
        {
        }

        try
        {
            clientToDispose?.Dispose();
        }
        catch
        {
        }

        FailedUntil.Clear();
    }

    public static UserPlaylistEntry Resolve(UserPlaylistEntry entry, string cacheDirectory)
    {
        var path = ResolveUrl(entry.CoverUrl, cacheDirectory);
        return string.IsNullOrEmpty(path) ? entry : entry with { LocalCoverPath = path };
    }

    public static string ResolveUrl(string? rawUrl, string cacheDirectory)
    {
        if (isShutDown
            || string.IsNullOrWhiteSpace(rawUrl)
            || !Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri)
            || !IsAllowedCoverUri(uri))
        {
            return string.Empty;
        }

        string directory;
        string path;
        try
        {
            directory = Path.Combine(cacheDirectory, "playlist-covers");
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uri.AbsoluteUri)))[..20];
            path = Path.Combine(directory, "native_" + hash + ".img");
        }
        catch
        {
            return string.Empty;
        }

        if (!File.Exists(path))
        {
            var now = Environment.TickCount64;
            if (FailedUntil.TryGetValue(path, out var retryAt) && now < retryAt)
            {
                return string.Empty;
            }

            if (Inflight.TryAdd(path, 0))
            {
                _ = Task.Run(() => DownloadAsync(uri, directory, path));
            }
        }

        return path;
    }

    internal static bool IsAllowedCoverUri(string? rawUrl) =>
        !string.IsNullOrWhiteSpace(rawUrl)
        && Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri)
        && IsAllowedCoverUri(uri);

    private static bool IsAllowedCoverUri(Uri uri)
    {
        if (!uri.IsAbsoluteUri
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || !uri.IsDefaultPort
            || uri.UserInfo.Length > 0)
        {
            return false;
        }

        var host = uri.Host;
        return IsHostOrSubdomain(host, "kugou.com")
            || IsHostOrSubdomain(host, "music.126.net")
            || IsHostOrSubdomain(host, "qpic.y.qq.com")
            || IsHostOrSubdomain(host, "imgcache.qq.com")
            || string.Equals(host, "y.gtimg.cn", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsHostOrSubdomain(string host, string domain) =>
        string.Equals(host, domain, StringComparison.OrdinalIgnoreCase)
        || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);

    private static async Task DownloadAsync(Uri uri, string directory, string destination)
    {
        var succeeded = false;
        var slotTaken = false;
        var shutdownToken = CancellationToken.None;
        try
        {
            HttpClient? client;
            lock (LifecycleGate)
            {
                if (isShutDown || httpClient is null || shutdownCts is null)
                {
                    return;
                }

                client = httpClient;
                shutdownToken = shutdownCts.Token;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await DownloadSlots.WaitAsync(timeout.Token).ConfigureAwait(false);
            slotTaken = true;

            using var response = await SendWithAllowedRedirectsAsync(client, uri, timeout.Token).ConfigureAwait(false);
            if (response is null
                || !response.IsSuccessStatusCode
                || response.Content.Headers.ContentLength is > MaximumCoverBytes)
            {
                return;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            var total = 0;
            while (true)
            {
                var read = await stream.ReadAsync(chunk, timeout.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                total += read;
                if (total > MaximumCoverBytes)
                {
                    return;
                }

                await buffer.WriteAsync(chunk.AsMemory(0, read), timeout.Token).ConfigureAwait(false);
            }

            var bytes = buffer.ToArray();
            if (bytes.Length < 64 || !LooksLikeImage(bytes))
            {
                return;
            }

            Directory.CreateDirectory(directory);
            var temporary = destination + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(temporary, bytes, timeout.Token).ConfigureAwait(false);
                File.Move(temporary, destination, overwrite: true);
                succeeded = true;
            }
            catch
            {
                try
                {
                    if (File.Exists(temporary))
                    {
                        File.Delete(temporary);
                    }
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
        finally
        {
            if (slotTaken)
            {
                DownloadSlots.Release();
            }

            if (succeeded)
            {
                FailedUntil.TryRemove(destination, out _);
            }
            else if (!isShutDown && !shutdownToken.IsCancellationRequested)
            {
                if (FailedUntil.Count > 512)
                {
                    FailedUntil.Clear();
                }

                FailedUntil[destination] = Environment.TickCount64 + FailureCooldownMs;
            }

            Inflight.TryRemove(destination, out _);
        }
    }

    private static bool LooksLikeImage(ReadOnlySpan<byte> bytes) =>
        (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
        || (bytes.Length >= 8 && bytes[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
        || (bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes.Slice(8, 4).SequenceEqual("WEBP"u8))
        || (bytes.Length >= 6 && (bytes[..6].SequenceEqual("GIF89a"u8) || bytes[..6].SequenceEqual("GIF87a"u8)));

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(8),
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
        return client;
    }

    internal static async Task<HttpResponseMessage?> SendWithAllowedRedirectsAsync(
        HttpClient client,
        Uri initialUri,
        CancellationToken token)
    {
        var current = initialUri;
        for (var redirect = 0; redirect <= 3; redirect++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            if ((int)response.StatusCode is < 300 or > 399)
            {
                return response;
            }

            var location = response.Headers.Location;
            response.Dispose();
            if (redirect == 3 || location is null)
            {
                return null;
            }

            var next = location.IsAbsoluteUri ? location : new Uri(current, location);
            if (!IsAllowedCoverUri(next))
            {
                return null;
            }

            current = next;
        }

        return null;
    }
}
