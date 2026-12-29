using System.Text;
using System.Text.Json;
using BetterMusicControl.Core;

namespace BetterMusicControl.Services;

/// <summary>
/// NetEase persists the current playing list (including the active playlist,
/// queue order, song IDs, titles and artists) under its per-user data folder.
/// Current clients write webdata\file\playingList as UTF-8 JSON; older clients
/// used webdata\file\queue. The default root is
/// %LOCALAPPDATA%\Netease\CloudMusic (Windows paths are case-insensitive), but
/// we also probe alternate product/cache roots and a bounded directory search
/// so a non-default install/data location still resolves.
/// </summary>
internal sealed class NetEaseQueueReader
{
    private static readonly string[] QueueFileNames = ["playingList", "queue"];
    private static readonly string[] QueueArrayKeys = ["curPlayingList", "list", "tracks", "songs", "items"];
    private static readonly string[] VendorFolderNames = ["Netease", "NetEase"];
    private static readonly object FileCacheGate = new();
    private static string cachedQueuePath = string.Empty;
    private static long cachedQueueTicks;
    private static long cachedQueueLength = -1;
    private static List<PlaylistItem>? cachedQueueItems;
    private static string cachedQueueName = string.Empty;
    private static string cachedQueuePlaylistId = string.Empty;

    public PlaylistSnapshot? TryRead(string? currentTitle, string? currentArtist) =>
        TryReadWithSource(currentTitle, currentArtist, out _);

    /// <summary>
    /// Single-pass non-sleeping check for whether NetEase's persisted
    /// playingList file is currently empty (used to poll completion of
    /// <c>playingList/clear</c> without the 120ms empty-retry delay).
    /// </summary>
    public bool IsQueueFileEmptyFast()
    {
        foreach (var path in GetCandidateFiles())
        {
            try
            {
                using var stream = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length <= 4)
                {
                    return true;
                }

                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                var text = reader.ReadToEnd().Trim();
                if (text is "" or "[]" or "{}")
                {
                    return true;
                }

                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Array)
                {
                    return root.GetArrayLength() == 0;
                }

                if (root.ValueKind == JsonValueKind.Object)
                {
                    foreach (var key in QueueArrayKeys)
                    {
                        if (root.TryGetProperty(key, out var arr) && arr.ValueKind == JsonValueKind.Array)
                        {
                            return arr.GetArrayLength() == 0;
                        }
                    }
                }

                return false;
            }
            catch
            {
                // Transient read/parse error on this candidate: try next candidate if any.
                continue;
            }
        }

        return false;
    }

    public PlaylistSnapshot? TryReadWithSource(
        string? currentTitle,
        string? currentArtist,
        out string activePlaylistId)
    {
        activePlaylistId = string.Empty;
        foreach (var path in GetCandidateFiles())
        {
            var snapshot = TryReadFile(path, currentTitle, currentArtist, out var playlistId, out var isConfirmedEmpty);
            if (snapshot is not null)
            {
                activePlaylistId = playlistId;
                return snapshot;
            }

            // If NetEase 3.x's authoritative playingList exists and cleanly parsed as empty,
            // do not fall through to a stale legacy NetEase 2.x queue file.
            if (isConfirmedEmpty
                && string.Equals(Path.GetFileName(path), "playingList", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }

        return null;
    }

    private static List<string> GetCandidateFiles()
    {
        var files = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var roots = new List<string>();

        void AddRoot(string? root)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                return;
            }

            try
            {
                var full = Path.GetFullPath(root.Trim());
                if (!roots.Contains(full, StringComparer.OrdinalIgnoreCase))
                {
                    roots.Add(full);
                }
            }
            catch
            {
                // Ignore a malformed environment override/path.
            }
        }

        // Optional escape hatch for unusual portable/custom installs.
        AddRoot(Environment.GetEnvironmentVariable("MEDIA_CONTROL_NETEASE_DIR"));

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roamingAppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var bases = new[] { localAppData, roamingAppData };
        var vendorDirs = new List<string>();
        foreach (var baseDirectory in bases)
        {
            if (string.IsNullOrWhiteSpace(baseDirectory))
            {
                continue;
            }

            foreach (var vendor in VendorFolderNames)
            {
                var vendorDir = Path.Combine(baseDirectory, vendor);
                if (!Directory.Exists(vendorDir))
                {
                    continue;
                }

                if (!vendorDirs.Contains(vendorDir, StringComparer.OrdinalIgnoreCase))
                {
                    vendorDirs.Add(vendorDir);
                }

                AddRoot(Path.Combine(vendorDir, "CloudMusic"));
                try
                {
                    foreach (var directory in Directory.EnumerateDirectories(
                                 vendorDir,
                                 "CloudMusic*",
                                 SearchOption.TopDirectoryOnly))
                    {
                        AddRoot(directory);
                    }
                }
                catch
                {
                    // Access denied or a directory disappearing mid-enumeration.
                }
            }
        }

        void AddFile(string path)
        {
            try
            {
                var full = Path.GetFullPath(path);
                if (File.Exists(full) && seen.Add(full))
                {
                    files.Add(full);
                }
            }
            catch
            {
                // Ignore invalid candidates.
            }
        }

        foreach (var root in roots)
        {
            foreach (var name in QueueFileNames)
            {
                AddFile(Path.Combine(root, "webdata", "file", name));
            }
        }

        if (files.Count == 0)
        {
            // Unusual data folder (e.g. vendor folder renamed): do a bounded
            // search for a webdata directory under the NetEase product folder.
            foreach (var vendorDir in vendorDirs)
            {
                try
                {
                    var options = new EnumerationOptions
                    {
                        IgnoreInaccessible = true,
                        RecurseSubdirectories = true,
                        MaxRecursionDepth = 5,
                        AttributesToSkip = 0,
                    };
                    foreach (var webdata in Directory.EnumerateDirectories(vendorDir, "webdata", options))
                    {
                        foreach (var name in QueueFileNames)
                        {
                            AddFile(Path.Combine(webdata, "file", name));
                        }
                    }
                }
                catch
                {
                    // Best-effort fallback only.
                }
            }
        }

        return files;
    }

    private static PlaylistSnapshot? TryReadFile(
        string path,
        string? currentTitle,
        string? currentArtist,
        out string activePlaylistId,
        out bool isConfirmedEmpty)
    {
        activePlaylistId = string.Empty;
        isConfirmedEmpty = false;
        try
        {
            var info = new FileInfo(path);
            if (info.Exists)
            {
                var initialTicks = info.LastWriteTimeUtc.Ticks;
                var initialLength = info.Length;
                lock (FileCacheGate)
                {
                    if (cachedQueueItems is not null
                        && cachedQueueLength == initialLength
                        && cachedQueueTicks == initialTicks
                        && string.Equals(cachedQueuePath, path, StringComparison.OrdinalIgnoreCase))
                    {
                        activePlaylistId = cachedQueuePlaylistId;
                        return new PlaylistSnapshot
                        {
                            Items = new List<PlaylistItem>(cachedQueueItems),
                            CurrentIndex = FindCurrentIndex(cachedQueueItems, currentTitle, currentArtist),
                            PlaylistName = cachedQueueName,
                        };
                    }
                }
            }
        }
        catch
        {
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                long attemptTicks = 0;
                long attemptLength = -1;
                try
                {
                    var info = new FileInfo(path);
                    if (info.Exists)
                    {
                        attemptTicks = info.LastWriteTimeUtc.Ticks;
                        attemptLength = info.Length;
                    }
                }
                catch
                {
                }

                using var stream = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                var streamLength = stream.Length;
                using var reader = new StreamReader(
                    stream,
                    Encoding.UTF8,
                    detectEncodingFromByteOrderMarks: true);
                var text = reader.ReadToEnd();
                using var document = JsonDocument.Parse(text);
                var root = document.RootElement;

                var entries = new List<JsonElement>();
                var explicitEmptyContainer = false;
                if (root.ValueKind == JsonValueKind.Array)
                {
                    entries.AddRange(root.EnumerateArray());
                    explicitEmptyContainer = entries.Count == 0;
                }
                else if (root.ValueKind == JsonValueKind.Object)
                {
                    var foundArray = false;
                    foreach (var key in QueueArrayKeys)
                    {
                        if (root.TryGetProperty(key, out var array)
                            && array.ValueKind == JsonValueKind.Array)
                        {
                            entries.AddRange(array.EnumerateArray());
                            foundArray = true;
                            explicitEmptyContainer = entries.Count == 0;
                            break;
                        }
                    }

                    if (!foundArray)
                    {
                        // Also accept a single {track:{...}} or a bare track.
                        entries.Add(root);
                    }
                }
                else
                {
                    return null;
                }

                if (explicitEmptyContainer)
                {
                    isConfirmedEmpty = true;
                    return null;
                }

                var items = new List<PlaylistItem>();
                var playlistName = string.Empty;
                var detectedPlaylistId = string.Empty;
                foreach (var entry in entries)
                {
                    if (entry.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    if (playlistName.Length == 0
                        && entry.TryGetProperty("text", out var textElement)
                        && textElement.ValueKind == JsonValueKind.String)
                    {
                        playlistName = textElement.GetString() ?? string.Empty;
                    }

                    if (detectedPlaylistId.Length == 0
                        && entry.TryGetProperty("href", out var hrefElement)
                        && hrefElement.ValueKind == JsonValueKind.String)
                    {
                        detectedPlaylistId = ExtractPlaylistIdFromHref(hrefElement.GetString());
                    }

                    var track = FindTrack(entry);
                    if (track is null)
                    {
                        continue;
                    }

                    var id = GetString(track.Value, "id");
                    if (id.Length == 0)
                    {
                        id = GetString(entry, "tid");
                    }

                    var name = GetString(track.Value, "name");
                    if (name.Length == 0)
                    {
                        name = GetString(track.Value, "title");
                    }

                    if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name))
                    {
                        continue;
                    }

                    var artists = ReadArtists(track.Value);
                    JsonElement? outerPrivilege = entry.TryGetProperty("privilege", out var entryPriv)
                        && entryPriv.ValueKind == JsonValueKind.Object
                        ? entryPriv
                        : null;
                    var availability = PlaylistItemAvailability.FromNetEaseTrack(track.Value, outerPrivilege);
                    items.Add(new PlaylistItem(id, name, string.Join(" / ", artists))
                    {
                        IsPlayable = availability.IsPlayable,
                        AvailabilityReason = availability.Reason,
                    });
                }

                if (items.Count == 0)
                {
                    if (attempt < 2)
                    {
                        Thread.Sleep(40);
                        continue;
                    }

                    return null;
                }

                activePlaylistId = detectedPlaylistId;
                if (streamLength > 0 && attemptLength == streamLength)
                {
                    lock (FileCacheGate)
                    {
                        var samePath = string.Equals(cachedQueuePath, path, StringComparison.OrdinalIgnoreCase);
                        if (!samePath || attemptTicks >= cachedQueueTicks)
                        {
                            cachedQueuePath = path;
                            cachedQueueTicks = attemptTicks;
                            cachedQueueLength = streamLength;
                            cachedQueueItems = new List<PlaylistItem>(items);
                            cachedQueueName = playlistName;
                            cachedQueuePlaylistId = detectedPlaylistId;
                        }
                    }
                }

                return new PlaylistSnapshot
                {
                    Items = items,
                    CurrentIndex = FindCurrentIndex(items, currentTitle, currentArtist),
                    PlaylistName = playlistName,
                };
            }
            catch (IOException)
            {
                Thread.Sleep(40);
            }
            catch (JsonException)
            {
                // The client may be writing the file; retry shortly.
                Thread.Sleep(40);
            }
            catch
            {
                return null;
            }
        }

        return null;
    }

    private static string ExtractPlaylistIdFromHref(string? href)
    {
        if (string.IsNullOrWhiteSpace(href))
        {
            return string.Empty;
        }

        var trimmed = href.Trim();
        // Standard NetEase 3.x format: "/playlist/12726911471" (optionally with trailing slash or query)
        const string pathMarker = "/playlist/";
        var pathIdx = trimmed.IndexOf(pathMarker, StringComparison.OrdinalIgnoreCase);
        if (pathIdx >= 0)
        {
            var start = pathIdx + pathMarker.Length;
            var end = start;
            while (end < trimmed.Length && char.IsAsciiDigit(trimmed[end]))
            {
                end++;
            }

            if (end > start)
            {
                return trimmed[start..end];
            }
        }

        // Alternate/web format: "/playlist?id=12726911471" or "/playlist?userid=999&id=12726911471"
        if (trimmed.Contains("playlist", StringComparison.OrdinalIgnoreCase))
        {
            var searchFrom = 0;
            while (searchFrom < trimmed.Length)
            {
                var qIdx = trimmed.IndexOf("id=", searchFrom, StringComparison.OrdinalIgnoreCase);
                if (qIdx < 0)
                {
                    break;
                }

                if (qIdx > 0 && trimmed[qIdx - 1] is '?' or '&')
                {
                    var start = qIdx + 3;
                    var end = start;
                    while (end < trimmed.Length && char.IsAsciiDigit(trimmed[end]))
                    {
                        end++;
                    }

                    if (end > start)
                    {
                        return trimmed[start..end];
                    }
                }

                searchFrom = qIdx + 3;
            }
        }

        return string.Empty;
    }

    private static JsonElement? FindTrack(JsonElement entry)
    {
        foreach (var key in new[] { "track", "song", "localTrack" })
        {
            if (entry.TryGetProperty(key, out var nested)
                && nested.ValueKind == JsonValueKind.Object)
            {
                return nested;
            }
        }

        // Bare track object (some older/custom wrappers).
        if (GetString(entry, "name").Length > 0 && GetString(entry, "id").Length > 0)
        {
            return entry;
        }

        return null;
    }

    private static List<string> ReadArtists(JsonElement track)
    {
        var result = new List<string>();
        foreach (var key in new[] { "artists", "ar" })
        {
            if (!track.TryGetProperty(key, out var artists)
                || artists.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var artist in artists.EnumerateArray())
            {
                var name = artist.ValueKind == JsonValueKind.String
                    ? artist.GetString() ?? string.Empty
                    : GetString(artist, "name");
                if (!string.IsNullOrWhiteSpace(name))
                {
                    result.Add(name);
                }
            }

            if (result.Count > 0)
            {
                break;
            }
        }

        if (result.Count == 0)
        {
            var single = GetString(track, "artist");
            if (single.Length == 0)
            {
                single = GetString(track, "singer");
            }

            if (!string.IsNullOrWhiteSpace(single))
            {
                result.Add(single);
            }
        }

        return result;
    }

    private static string GetString(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty(name, out var value))
        {
            return string.Empty;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? string.Empty,
            JsonValueKind.Number => value.GetRawText(),
            _ => string.Empty,
        };
    }

    private static int FindCurrentIndex(
        IReadOnlyList<PlaylistItem> items,
        string? currentTitle,
        string? currentArtist)
    {
        var title = Normalize(currentTitle);
        var artist = Normalize(currentArtist);
        if (title.Length == 0)
        {
            return -1;
        }

        var titleOnlyMatch = -1;
        var fuzzyTitleOnlyMatch = -1;
        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            var candidateTitle = Normalize(item.Title);
            var exact = candidateTitle == title;
            var fuzzy = !exact
                && title.Length >= 4
                && candidateTitle.Length >= 4
                && (candidateTitle.Contains(title, StringComparison.Ordinal)
                    || title.Contains(candidateTitle, StringComparison.Ordinal));
            if (!exact && !fuzzy)
            {
                continue;
            }

            if (exact && titleOnlyMatch < 0)
            {
                titleOnlyMatch = index;
            }
            else if (fuzzy && fuzzyTitleOnlyMatch < 0)
            {
                fuzzyTitleOnlyMatch = index;
            }

            var candidateArtist = Normalize(item.Artist);
            if (artist.Length > 0
                && candidateArtist.Length > 0
                && (candidateArtist.Contains(artist, StringComparison.Ordinal)
                    || artist.Contains(candidateArtist, StringComparison.Ordinal)))
            {
                return index;
            }
        }

        return titleOnlyMatch >= 0 ? titleOnlyMatch : fuzzyTitleOnlyMatch;
    }

    private static string Normalize(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            if (char.IsLetterOrDigit(character))
            {
                builder.Append(char.ToLowerInvariant(character));
            }
        }

        return builder.ToString();
    }
}
