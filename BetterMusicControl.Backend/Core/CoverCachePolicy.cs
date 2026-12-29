using System.Security.Cryptography;
using System.Text;

namespace BetterMusicControl.Core;

public readonly record struct CacheTrimResult(int DeletedFiles, long DeletedBytes, int RemainingFiles, long RemainingBytes);

public static class CoverCachePolicy
{
    public const long MaxCacheBytes = 128L * 1024 * 1024;
    public static readonly TimeSpan MaxCacheAge = TimeSpan.FromDays(30);

    /// <summary>Returns a stable 128-bit content key for cover bytes.</summary>
    public static string GetCoverKey(ReadOnlySpan<byte> bytes)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(bytes, hash);
        return Convert.ToHexString(hash[..16]).ToLowerInvariant();
    }

    public static string GetImageExtension(string? contentType, ReadOnlySpan<byte> bytes)
    {
        var text = (contentType ?? string.Empty).ToLowerInvariant();
        if (text.Contains("png", StringComparison.Ordinal))
        {
            return ".png";
        }

        if (text.Contains("jpeg", StringComparison.Ordinal) || text.Contains("jpg", StringComparison.Ordinal))
        {
            return ".jpg";
        }

        if (text.Contains("webp", StringComparison.Ordinal))
        {
            return ".webp";
        }

        if (text.Contains("bmp", StringComparison.Ordinal))
        {
            return ".bmp";
        }

        if (bytes.Length >= 8
            && bytes[0] == 137
            && bytes[1] == 80
            && bytes[2] == 78
            && bytes[3] == 71
            && bytes[4] == 13
            && bytes[5] == 10
            && bytes[6] == 26
            && bytes[7] == 10)
        {
            return ".png";
        }

        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
        {
            return ".jpg";
        }

        if (bytes.Length >= 12
            && bytes[..4].SequenceEqual("RIFF"u8)
            && bytes.Slice(8, 4).SequenceEqual("WEBP"u8))
        {
            return ".webp";
        }

        return bytes.Length >= 2 && bytes[0] == (byte)'B' && bytes[1] == (byte)'M' ? ".bmp" : ".png";
    }

    public static string GetCoverFileName(ReadOnlySpan<byte> bytes, string? contentType = null)
    {
        return $"cover-{GetCoverKey(bytes)}{GetImageExtension(contentType, bytes)}";
    }

    public static string GetBackdropPath(string coverPath)
    {
        var directory = Path.GetDirectoryName(coverPath) ?? string.Empty;
        var stem = Path.GetFileNameWithoutExtension(coverPath);
        return Path.Combine(directory, stem + ".backdrop.png");
    }

    /// <summary>
    /// Deletes cache files older than <paramref name="maxAge"/>, then evicts
    /// least-recently-used files until the directory is at or below
    /// <paramref name="maxBytes"/>. Callers pass files that are currently on
    /// screen in <paramref name="protectedPaths"/>.
    /// </summary>
    public static CacheTrimResult TrimDirectory(
        string directory,
        long maxBytes,
        DateTime utcNow,
        TimeSpan maxAge,
        IReadOnlyCollection<string>? protectedPaths = null,
        Func<string, bool>? isManagedFile = null)
    {
        if (!Directory.Exists(directory))
        {
            return default;
        }

        var protectedFullPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (protectedPaths != null)
        {
            foreach (var path in protectedPaths)
            {
                if (!string.IsNullOrWhiteSpace(path))
                {
                    protectedFullPaths.Add(Path.GetFullPath(path));
                }
            }
        }

        var entries = new List<(string Path, long Length, DateTime LastUsedUtc)>();
        try
        {
            foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    if (isManagedFile != null && !isManagedFile(Path.GetFileName(path)))
                    {
                        continue;
                    }

                    var info = new FileInfo(path);
                    if (info.Length < 0)
                    {
                        continue;
                    }

                    // Never evict an active in-progress .tmp file written by concurrent downloads;
                    // only sweep stale orphaned .tmp files older than 5 minutes.
                    if (path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
                        && utcNow - info.LastWriteTimeUtc < TimeSpan.FromMinutes(5))
                    {
                        continue;
                    }

                    entries.Add((path, info.Length, info.LastWriteTimeUtc));
                }
                catch
                {
                    // A file that vanished concurrently is not an error.
                }
            }
        }
        catch
        {
            return default;
        }

        var deletedFiles = 0;
        var deletedBytes = 0L;

        foreach (var entry in entries
                     .Where(entry => utcNow - entry.LastUsedUtc > maxAge)
                     .OrderBy(entry => entry.LastUsedUtc)
                     .ToArray())
        {
            if (protectedFullPaths.Contains(Path.GetFullPath(entry.Path)))
            {
                continue;
            }

            if (TryDelete(entry.Path))
            {
                deletedFiles++;
                deletedBytes += entry.Length;
                entries.Remove(entry);
            }
        }

        var totalBytes = entries.Sum(entry => entry.Length);
        foreach (var entry in entries
                     .OrderBy(entry => entry.LastUsedUtc)
                     .ThenBy(entry => entry.Path, StringComparer.OrdinalIgnoreCase)
                     .ToArray())
        {
            if (totalBytes <= maxBytes)
            {
                break;
            }

            if (protectedFullPaths.Contains(Path.GetFullPath(entry.Path)))
            {
                continue;
            }

            if (TryDelete(entry.Path))
            {
                totalBytes -= entry.Length;
                deletedFiles++;
                deletedBytes += entry.Length;
                entries.Remove(entry);
            }
        }

        return new CacheTrimResult(deletedFiles, deletedBytes, entries.Count, totalBytes);
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return !File.Exists(path);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Recognizes files produced by this module's artwork cache.</summary>
    public static bool IsManagedCacheFile(string fileName)
    {
        if (fileName.StartsWith("cover-", StringComparison.OrdinalIgnoreCase))
        {
            if (fileName.EndsWith(".backdrop.png", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var extension = Path.GetExtension(fileName).ToLowerInvariant();
            return extension is ".png" or ".jpg" or ".webp" or ".bmp";
        }

        // Hidden temporary files written by ArtworkCache during atomic save.
        return fileName.StartsWith(".", StringComparison.Ordinal)
            && fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);
    }
}
