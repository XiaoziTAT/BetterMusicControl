using System.Numerics;
using BetterMusicControl.Core;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace BetterMusicControl.Services;

/// <summary>
/// Downloads Windows media thumbnails to a content-addressed cache, extracts
/// the cover accent color and builds a small blurred backdrop. All methods are
/// invoked by the single background refresh loop.
/// </summary>
internal sealed class ArtworkCache
{
    private const long MaxThumbnailBytes = 8L * 1024 * 1024;
    private const int MaxAccentCacheEntries = 2048;
    private const int MaxFailedBackdropEntries = 2048;
    private const long MaxPlaylistCoversCacheBytes = 64L * 1024 * 1024;
    private static readonly TimeSpan MaxPlaylistCoversCacheAge = TimeSpan.FromDays(30);

    private readonly Dictionary<string, Vector4> accentCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> failedBackdrops = new(StringComparer.OrdinalIgnoreCase);
    private readonly object accentGate = new();
    private int trimRequested;

    public ArtworkCache(string cacheDirectory)
    {
        CacheDirectory = cacheDirectory;
        Directory.CreateDirectory(cacheDirectory);
        // Defer initial directory scan/trim to the background refresh thread
        // instead of stalling the main game thread during plugin load.
        Interlocked.Exchange(ref trimRequested, 1);
    }

    public string CacheDirectory { get; }

    public async Task<string> GetCoverAsync(
        GlobalSystemMediaTransportControlsSessionMediaProperties properties,
        CancellationToken token,
        bool validateImage = false)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var thumbnail = properties.Thumbnail;
            if (thumbnail is null) return string.Empty;
            using var stream = await thumbnail.OpenReadAsync().AsTask(token).ConfigureAwait(false);
            if (stream.Size == 0 || stream.Size > MaxThumbnailBytes)
            {
                // Never cache a truncated image: a half PNG/JPEG would fail
                // every later decode while still looking like a valid cache hit.
                return string.Empty;
            }

            using var input = stream.GetInputStreamAt(0);
            using var reader = new DataReader(input);
            var total = (int)stream.Size;
            var bytes = new byte[total];
            var offset = 0;
            while (offset < total)
            {
                var loaded = (int)await reader.LoadAsync((uint)(total - offset)).AsTask(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (loaded == 0)
                {
                    break;
                }

                if (offset == 0 && loaded == total)
                {
                    // Common single-read path: read directly into target buffer with zero duplicate LOH allocation.
                    reader.ReadBytes(bytes);
                    offset = total;
                    break;
                }

                var chunk = new byte[loaded];
                reader.ReadBytes(chunk);
                System.Buffer.BlockCopy(chunk, 0, bytes, offset, loaded);
                offset += loaded;
            }

            if (offset != total)
            {
                // Never cache a partial thumbnail: the next decode would fail
                // on every cache hit until the entry is evicted.
                return string.Empty;
            }

            var fileName = CoverCachePolicy.GetCoverFileName(bytes, stream.ContentType);
            var path = Path.Combine(CacheDirectory, fileName);
            if (File.Exists(path) && new FileInfo(path).Length == total
                && (!validateImage || CoverImageProcessor.CanDecode(path)))
            {
                Touch(path);
                return path;
            }

            var tempPath = Path.Combine(CacheDirectory, $".{Guid.NewGuid():N}.tmp");
            try
            {
                await File.WriteAllBytesAsync(tempPath, bytes, token).ConfigureAwait(false);
                if (validateImage && !CoverImageProcessor.CanDecode(tempPath)) return string.Empty;
                File.Move(tempPath, path, overwrite: true);
            }
            finally
            {
                TryDelete(tempPath);
            }

            Touch(path);
            Interlocked.Exchange(ref trimRequested, 1);

            return path;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Keep any already-valid cache entries. The UI falls back to an
            // accent placeholder and retries on the next refresh.
            return string.Empty;
        }
    }

    public string GetBlurredBackdrop(string coverPath)
    {
        if (string.IsNullOrWhiteSpace(coverPath) || !File.Exists(coverPath))
        {
            return string.Empty;
        }

        var backdropPath = CoverCachePolicy.GetBackdropPath(coverPath);
        try
        {
            if (File.Exists(backdropPath) && new FileInfo(backdropPath).Length > 0)
            {
                Touch(backdropPath);
                return backdropPath;
            }

            lock (accentGate)
            {
                if (failedBackdrops.Contains(coverPath))
                {
                    return string.Empty;
                }
            }

            if (CoverImageProcessor.BuildBlurredBackdrop(coverPath, backdropPath) != backdropPath)
            {
                RememberFailedBackdrop(coverPath);
                return string.Empty;
            }

            Touch(backdropPath);
            return backdropPath;
        }
        catch
        {
            RememberFailedBackdrop(coverPath);
            return string.Empty;
        }
    }

    private void RememberFailedBackdrop(string coverPath)
    {
        lock (accentGate)
        {
            if (failedBackdrops.Count >= MaxFailedBackdropEntries)
            {
                failedBackdrops.Clear();
            }

            failedBackdrops.Add(coverPath);
        }
    }

    public Vector4 GetAccent(string coverPath, Vector4 fallback)
    {
        if (string.IsNullOrWhiteSpace(coverPath) || !File.Exists(coverPath))
        {
            return fallback;
        }

        lock (accentGate)
        {
            if (accentCache.TryGetValue(coverPath, out var cached))
            {
                return cached;
            }
        }

        var accent = CoverImageProcessor.ExtractAccent(coverPath, fallback);
        lock (accentGate)
        {
            if (accentCache.Count >= MaxAccentCacheEntries)
            {
                accentCache.Clear();
            }

            accentCache[coverPath] = accent;
        }

        return accent;
    }

    public void TrimIfNeeded(string? activeCoverPath = null, string? previousCoverPath = null)
    {
        if (Interlocked.Exchange(ref trimRequested, 0) == 0)
        {
            return;
        }

        TrimCache(activeCoverPath, previousCoverPath);
    }

    public void TrimCache(string? protectedCoverPath = null, string? additionalProtectedCoverPath = null)
    {
        var protectedPaths = new List<string>();
        foreach (var coverPath in new[] { protectedCoverPath, additionalProtectedCoverPath })
        {
            if (string.IsNullOrWhiteSpace(coverPath))
            {
                continue;
            }

            protectedPaths.Add(coverPath);
            protectedPaths.Add(CoverCachePolicy.GetBackdropPath(coverPath));
        }

        CoverCachePolicy.TrimDirectory(
            CacheDirectory,
            CoverCachePolicy.MaxCacheBytes,
            DateTime.UtcNow,
            CoverCachePolicy.MaxCacheAge,
            protectedPaths,
            CoverCachePolicy.IsManagedCacheFile);

        var playlistCoversDirectory = Path.Combine(CacheDirectory, "playlist-covers");
        if (Directory.Exists(playlistCoversDirectory))
        {
            CoverCachePolicy.TrimDirectory(
                playlistCoversDirectory,
                MaxPlaylistCoversCacheBytes,
                DateTime.UtcNow,
                MaxPlaylistCoversCacheAge,
                protectedPaths,
                IsManagedPlaylistCoverFile);
        }
    }

    private static bool IsManagedPlaylistCoverFile(string fileName) =>
        !string.IsNullOrWhiteSpace(fileName)
        && (fileName.StartsWith("native_", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith("pl_", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase));

    private static void Touch(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Exists && DateTime.UtcNow - info.LastWriteTimeUtc > TimeSpan.FromMinutes(1))
            {
                info.LastWriteTimeUtc = DateTime.UtcNow;
            }
        }
        catch
        {
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }
}
