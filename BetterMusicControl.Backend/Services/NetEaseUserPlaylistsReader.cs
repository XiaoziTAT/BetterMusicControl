using System.Collections.Concurrent;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BetterMusicControl.Core;

namespace BetterMusicControl.Services;

/// <summary>
/// Reads NetEase Cloud Music's user playlists (both created—including private
/// locked playlists and "Liked Music"—and subscribed) directly from the local
/// unencrypted SQLite database (<c>Library\webdb.dat</c>) using Windows'
/// built-in <c>winsqlite3.dll</c>. Zero third-party DLLs, zero login/cookies.
///
/// Also resolves the track list of any selected playlist (without interrupting
/// current playback) by combining local SQLite caches (<c>playlistTrackIds</c>
/// + <c>dbTrack</c>) with NetEase's public metadata endpoints, and downloads
/// tiny 64×64 playlist cover thumbnails asynchronously to disk.
/// </summary>
internal sealed class NetEaseUserPlaylistsReader : IDisposable
{
    private const int MaxHttpResponseBytes = 4 * 1024 * 1024;
    private const int MaxPlaylistCoverBytes = 512 * 1024;
    private const long CoverFailureCooldownMs = 5 * 60 * 1000;
    private const int SqliteOpenReadOnly = 0x00000001;
    private const int SqliteOpenUri = 0x00000040;
    private const int SqliteRow = 100;
    private const int SqliteDone = 101;

    private static readonly string[] VendorFolderNames = ["Netease", "NetEase"];

    private readonly string coverCacheDir;
    private readonly HttpClient httpClient;
    private readonly SemaphoreSlim downloadSlots = new(8, 8);
    private readonly ConcurrentDictionary<string, byte> inflightDownloads = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> failedCoversUntil = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CachedPlaylistDetail> detailCache = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource disposeCts = new();
    private readonly object cacheGate = new();

    private string cachedDbPath = string.Empty;
    private long cachedDbTicks;
    private long cachedDbLength;
    private long cachedWalTicks;
    private long cachedWalLength;
    private string cachedUid = string.Empty;
    private UserPlaylistsSnapshot? cachedSnapshot;
    private int disposed;

    private sealed record CachedPlaylistDetail(PlaylistSnapshot Snapshot, long CachedAtTicks);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_open_v2(byte[] filename, out IntPtr db, int flags, IntPtr vfs);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_close(IntPtr db);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_busy_timeout(IntPtr db, int ms);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int nByte, out IntPtr stmt, out IntPtr tail);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_step(IntPtr stmt);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_finalize(IntPtr stmt);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sqlite3_column_text(IntPtr stmt, int col);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_column_bytes(IntPtr stmt, int col);

    public NetEaseUserPlaylistsReader(string cacheDirectory)
    {
        coverCacheDir = Path.Combine(cacheDirectory, "playlist-covers");
        try
        {
            Directory.CreateDirectory(coverCacheDir);
        }
        catch
        {
        }

        httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(10),
        };
        httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
        httpClient.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://music.163.com/");
    }

    public UserPlaylistsSnapshot? TryRead()
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            return null;
        }

        var (dbPath, uid) = LocateDatabaseAndUid();
        if (string.IsNullOrEmpty(dbPath))
        {
            return null;
        }

        long ticks;
        long length;
        long walTicks = 0;
        long walLength = 0;
        try
        {
            var info = new FileInfo(dbPath);
            if (!info.Exists || info.Length < 4096)
            {
                return null;
            }

            ticks = info.LastWriteTimeUtc.Ticks;
            length = info.Length;

            var walInfo = new FileInfo(dbPath + "-wal");
            if (walInfo.Exists)
            {
                walTicks = walInfo.LastWriteTimeUtc.Ticks;
                walLength = walInfo.Length;
            }
        }
        catch
        {
            return null;
        }

        UserPlaylistsSnapshot? baseSnapshot = null;
        lock (cacheGate)
        {
            if (cachedSnapshot is not null
                && string.Equals(cachedDbPath, dbPath, StringComparison.OrdinalIgnoreCase)
                && string.Equals(cachedUid, uid, StringComparison.Ordinal)
                && cachedDbTicks == ticks
                && cachedDbLength == length
                && cachedWalTicks == walTicks
                && cachedWalLength == walLength)
            {
                baseSnapshot = cachedSnapshot;
            }
        }

        if (baseSnapshot is null)
        {
            baseSnapshot = ReadFromSqlite(dbPath, uid);
            if (baseSnapshot is null)
            {
                return null;
            }

            lock (cacheGate)
            {
                cachedDbPath = dbPath;
                cachedUid = uid;
                cachedDbTicks = ticks;
                cachedDbLength = length;
                cachedWalTicks = walTicks;
                cachedWalLength = walLength;
                cachedSnapshot = baseSnapshot;
            }
        }

        return AttachLocalCoversAndQueueDownloads(baseSnapshot);
    }

    public async Task<PlaylistSnapshot?> GetPlaylistTracksAsync(
        string playlistId,
        string fallbackName,
        string? currentTitle,
        string? currentArtist)
    {
        if (Volatile.Read(ref disposed) != 0
            || string.IsNullOrWhiteSpace(playlistId)
            || playlistId.Any(c => !char.IsAsciiDigit(c)))
        {
            return null;
        }

        var now = Environment.TickCount64;
        if (detailCache.TryGetValue(playlistId, out var cached)
            && now - cached.CachedAtTicks < 180_000
            && cached.Snapshot.Items.Count > 0)
        {
            return CloneWithCurrentIndex(cached.Snapshot, currentTitle, currentArtist);
        }

        var items = new List<PlaylistItem>();
        var resolvedName = fallbackName ?? string.Empty;
        var token = disposeCts.Token;

        // 1. Try public NetEase playlist detail API first (covers public created + all subscribed playlists).
        List<string>? apiTrackIds = null;
        var trackMap = new Dictionary<string, PlaylistItem>(StringComparer.Ordinal);
        try
        {
            var url = $"https://music.163.com/api/v6/playlist/detail?id={playlistId}";
            using var resp = await httpClient.GetAsync(url, token).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                var body = await ReadContentLimitedAsync(resp.Content, MaxHttpResponseBytes, token).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                if (ReadInt(root, "code") == 200
                    && root.TryGetProperty("playlist", out var plObj)
                    && plObj.ValueKind == JsonValueKind.Object)
                {
                    var nameFromApi = ReadString(plObj, "name");
                    if (!string.IsNullOrWhiteSpace(nameFromApi))
                    {
                        resolvedName = nameFromApi.Trim();
                    }

                    if (plObj.TryGetProperty("tracks", out var tracksArr) && tracksArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var tr in tracksArr.EnumerateArray())
                        {
                            var parsed = ParseTrackElement(tr);
                            if (parsed is not null)
                            {
                                trackMap[parsed.Id] = parsed;
                            }
                        }
                    }

                    if (plObj.TryGetProperty("trackIds", out var idsArr) && idsArr.ValueKind == JsonValueKind.Array)
                    {
                        apiTrackIds = new List<string>(idsArr.GetArrayLength());
                        foreach (var idObj in idsArr.EnumerateArray())
                        {
                            var tid = ReadIdString(idObj, "id");
                            if (!string.IsNullOrEmpty(tid) && tid.All(char.IsAsciiDigit))
                            {
                                apiTrackIds.Add(tid);
                            }
                        }
                    }
                }
            }
        }
        catch
        {
        }

        // 2. If API didn't return trackIds (e.g., private locked playlist -> 401), read local webdb.dat playlistTrackIds.
        var orderedIds = (apiTrackIds is { Count: > 0 }) ? apiTrackIds : TryGetTrackIds(playlistId);
        if (orderedIds is { Count: > 0 })
        {
            // Fill any missing track metadata from local dbTrack table first (fast & offline).
            var missing = orderedIds.Where(id => !trackMap.ContainsKey(id)).Distinct(StringComparer.Ordinal).ToList();
            if (missing.Count > 0)
            {
                FillTracksFromLocalDb(missing, trackMap);
            }

            // Fill any remaining missing tracks via NetEase public song/detail batch endpoint (works even for songs in private playlists!).
            var stillMissing = orderedIds.Where(id => !trackMap.ContainsKey(id)).Distinct(StringComparer.Ordinal).Take(400).ToList();
            if (stillMissing.Count > 0)
            {
                await FillTracksFromSongDetailApiAsync(stillMissing, trackMap, token).ConfigureAwait(false);
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in orderedIds)
            {
                if (seen.Add(id) && trackMap.TryGetValue(id, out var item))
                {
                    items.Add(item);
                }
            }
        }
        else if (trackMap.Count > 0)
        {
            items.AddRange(trackMap.Values);
        }

        if (items.Count == 0)
        {
            return null;
        }

        var snapshot = new PlaylistSnapshot
        {
            PlaylistName = resolvedName,
            Items = items,
            CurrentIndex = FindCurrentIndex(items, currentTitle, currentArtist),
        };
        TrimDetailCacheIfNeeded();
        detailCache[playlistId] = new CachedPlaylistDetail(snapshot, Environment.TickCount64);
        return snapshot;
    }

    private void TrimDetailCacheIfNeeded()
    {
        if (detailCache.Count < 24)
        {
            return;
        }

        var now = Environment.TickCount64;
        string? oldestKey = null;
        var oldestTicks = long.MaxValue;
        foreach (var pair in detailCache)
        {
            if (now - pair.Value.CachedAtTicks >= 180_000)
            {
                detailCache.TryRemove(pair.Key, out _);
                continue;
            }

            if (pair.Value.CachedAtTicks < oldestTicks)
            {
                oldestTicks = pair.Value.CachedAtTicks;
                oldestKey = pair.Key;
            }
        }

        if (detailCache.Count >= 24 && oldestKey is not null)
        {
            detailCache.TryRemove(oldestKey, out _);
        }
    }

    public List<string>? TryGetTrackIds(string playlistId)
    {
        if (Volatile.Read(ref disposed) != 0
            || string.IsNullOrEmpty(playlistId)
            || playlistId.Any(c => !char.IsAsciiDigit(c)))
        {
            return null;
        }

        var (dbPath, _) = LocateDatabaseAndUid();
        if (string.IsNullOrEmpty(dbPath))
        {
            return null;
        }

        try
        {
            var raw = QuerySingleText(
                dbPath,
                $"SELECT jsonStr FROM playlistTrackIds WHERE id = '{playlistId}' LIMIT 1;");
            if (string.IsNullOrWhiteSpace(raw))
            {
                raw = QuerySingleText(
                    dbPath,
                    $"SELECT jsonStr FROM playlistTrackIds WHERE id LIKE '%{playlistId}%' AND id NOT GLOB '*[0-9]{playlistId}*' AND id NOT GLOB '*{playlistId}[0-9]*' LIMIT 1;");
            }

            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(raw);
            if (!doc.RootElement.TryGetProperty("trackIds", out var arr) || arr.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var ids = new List<string>(arr.GetArrayLength());
            foreach (var item in arr.EnumerateArray())
            {
                var idText = ReadIdString(item, "id");
                if (!string.IsNullOrWhiteSpace(idText) && idText.All(char.IsAsciiDigit))
                {
                    ids.Add(idText);
                }
            }

            return ids.Count > 0 ? ids : null;
        }
        catch
        {
            return null;
        }
    }

    private void FillTracksFromLocalDb(List<string> trackIds, Dictionary<string, PlaylistItem> target)
    {
        var (dbPath, _) = LocateDatabaseAndUid();
        if (string.IsNullOrEmpty(dbPath) || trackIds.Count == 0)
        {
            return;
        }

        const int batchSize = 200;
        for (var offset = 0; offset < trackIds.Count; offset += batchSize)
        {
            var chunk = trackIds.Skip(offset).Take(batchSize).Where(id => id.All(char.IsAsciiDigit)).ToList();
            if (chunk.Count == 0)
            {
                continue;
            }

            var inClause = string.Join(",", chunk.Select(id => $"'{id}'"));
            var sql = $"SELECT jsonStr FROM dbTrack WHERE id IN ({inClause});";
            var rows = QueryColumnTexts(dbPath, sql);
            if (rows is null)
            {
                continue;
            }

            foreach (var raw in rows)
            {
                try
                {
                    using var doc = JsonDocument.Parse(raw);
                    var parsed = ParseTrackElement(doc.RootElement);
                    if (parsed is not null)
                    {
                        target[parsed.Id] = parsed;
                    }
                }
                catch
                {
                }
            }
        }
    }

    private async Task FillTracksFromSongDetailApiAsync(
        List<string> trackIds,
        Dictionary<string, PlaylistItem> target,
        CancellationToken token)
    {
        const int batchSize = 80;
        for (var offset = 0; offset < trackIds.Count; offset += batchSize)
        {
            if (token.IsCancellationRequested)
            {
                return;
            }

            var chunk = trackIds.Skip(offset).Take(batchSize).ToList();
            if (chunk.Count == 0)
            {
                continue;
            }

            try
            {
                var cParam = "[" + string.Join(",", chunk.Select(id => "{\"id\":" + id + "}")) + "]";
                var url = "https://music.163.com/api/v3/song/detail?c=" + Uri.EscapeDataString(cParam);
                using var resp = await httpClient.GetAsync(url, token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    continue;
                }

                var body = await ReadContentLimitedAsync(resp.Content, MaxHttpResponseBytes, token).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("songs", out var songsArr) && songsArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var s in songsArr.EnumerateArray())
                    {
                        var parsed = ParseTrackElement(s);
                        if (parsed is not null)
                        {
                            target[parsed.Id] = parsed;
                        }
                    }
                }
            }
            catch
            {
            }
        }
    }

    private static PlaylistItem? ParseTrackElement(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var id = ReadIdString(el, "id");
        var name = ReadString(el, "name").Trim();
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(name))
        {
            return null;
        }

        var artistNames = new List<string>();
        JsonElement artistsArr = default;
        var hasArtists = (el.TryGetProperty("ar", out artistsArr) && artistsArr.ValueKind == JsonValueKind.Array)
            || (el.TryGetProperty("artists", out artistsArr) && artistsArr.ValueKind == JsonValueKind.Array);
        if (hasArtists)
        {
            foreach (var ar in artistsArr.EnumerateArray())
            {
                var aName = ReadString(ar, "name").Trim();
                if (!string.IsNullOrEmpty(aName))
                {
                    artistNames.Add(aName);
                }
            }
        }

        var availability = PlaylistItemAvailability.FromNetEaseTrack(el);
        return new PlaylistItem(id, name, string.Join(" / ", artistNames))
        {
            IsPlayable = availability.IsPlayable,
            AvailabilityReason = availability.Reason,
        };
    }

    private static PlaylistSnapshot CloneWithCurrentIndex(
        PlaylistSnapshot source,
        string? currentTitle,
        string? currentArtist) => new()
        {
            PlaylistName = source.PlaylistName,
            Items = source.Items,
            CurrentIndex = FindCurrentIndex(source.Items, currentTitle, currentArtist),
        };

    private static int FindCurrentIndex(List<PlaylistItem> items, string? currentTitle, string? currentArtist)
    {
        if (string.IsNullOrWhiteSpace(currentTitle))
        {
            return -1;
        }

        var titleNorm = currentTitle.Trim();
        var artistNorm = currentArtist?.Trim() ?? string.Empty;
        var titleOnlyMatch = -1;
        for (var i = 0; i < items.Count; i++)
        {
            if (!string.Equals(items[i].Title, titleNorm, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (titleOnlyMatch < 0)
            {
                titleOnlyMatch = i;
            }

            if (artistNorm.Length == 0
                || (!string.IsNullOrWhiteSpace(items[i].Artist)
                    && (items[i].Artist.Contains(artistNorm, StringComparison.OrdinalIgnoreCase)
                        || artistNorm.Contains(items[i].Artist.Trim(), StringComparison.OrdinalIgnoreCase))))
            {
                return i;
            }
        }

        return titleOnlyMatch;
    }

    private UserPlaylistsSnapshot? ReadFromSqlite(string dbPath, string uid)
    {
        try
        {
            string? raw = null;
            if (!string.IsNullOrEmpty(uid) && uid.All(char.IsAsciiDigit))
            {
                raw = QuerySingleText(
                    dbPath,
                    $"SELECT jsonStr FROM requestCache WHERE id LIKE '%/eapi/user/playlist%' AND id LIKE '%{uid}%' AND id NOT GLOB '*[0-9]{uid}*' AND id NOT GLOB '*{uid}[0-9]*' ORDER BY rowid DESC LIMIT 1;");
            }

            if (string.IsNullOrWhiteSpace(raw))
            {
                raw = QuerySingleText(
                    dbPath,
                    "SELECT jsonStr FROM requestCache WHERE id LIKE '%/eapi/user/playlist%' ORDER BY rowid DESC LIMIT 1;");
            }

            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            using var outerDoc = JsonDocument.Parse(raw);
            var root = outerDoc.RootElement;

            if (string.IsNullOrEmpty(uid) && root.TryGetProperty("id", out var keyProp) && keyProp.ValueKind == JsonValueKind.String)
            {
                uid = ExtractUidFromCacheKey(keyProp.GetString());
            }

            if (!root.TryGetProperty("cache", out var cacheProp))
            {
                return null;
            }

            JsonDocument? innerDoc = null;
            try
            {
                JsonElement cacheRoot;
                if (cacheProp.ValueKind == JsonValueKind.String)
                {
                    var innerText = cacheProp.GetString();
                    if (string.IsNullOrWhiteSpace(innerText))
                    {
                        return null;
                    }

                    innerDoc = JsonDocument.Parse(innerText);
                    cacheRoot = innerDoc.RootElement;
                }
                else
                {
                    cacheRoot = cacheProp;
                }

                if (!TryGetPlaylistArray(cacheRoot, out var playlistArray))
                {
                    return null;
                }

                var created = new List<UserPlaylistEntry>();
                var subscribed = new List<UserPlaylistEntry>();
                var seen = new HashSet<string>(StringComparer.Ordinal);

                foreach (var entry in playlistArray.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var id = ReadIdString(entry, "id");
                    var name = ReadString(entry, "name");
                    if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name) || !seen.Add(id))
                    {
                        continue;
                    }

                    var ownerId = ReadIdString(entry, "userId");
                    var trackCount = ReadInt(entry, "trackCount");
                    var privacy = ReadInt(entry, "privacy");
                    var specialType = ReadInt(entry, "specialType");
                    var subscribedFlag = ReadBool(entry, "subscribed");
                    var coverUrl = ReadString(entry, "coverImgUrl");

                    var isLiked = specialType == 5;
                    var isCreated = !string.IsNullOrEmpty(uid)
                        ? string.Equals(ownerId, uid, StringComparison.Ordinal)
                        : !subscribedFlag;

                    var item = new UserPlaylistEntry(
                        Id: id,
                        Name: name.Trim(),
                        CoverUrl: coverUrl,
                        LocalCoverPath: string.Empty,
                        TrackCount: Math.Max(0, trackCount),
                        IsCreated: isCreated,
                        IsPrivate: privacy == 10,
                        IsLiked: isLiked);

                    if (isCreated)
                    {
                        created.Add(item);
                    }
                    else
                    {
                        subscribed.Add(item);
                    }
                }

                if (created.Count == 0 && subscribed.Count == 0)
                {
                    return null;
                }

                return new UserPlaylistsSnapshot
                {
                    Created = created,
                    Subscribed = subscribed,
                };
            }
            finally
            {
                innerDoc?.Dispose();
            }
        }
        catch
        {
            return null;
        }
    }

    private UserPlaylistsSnapshot AttachLocalCoversAndQueueDownloads(UserPlaylistsSnapshot source)
    {
        var created = new List<UserPlaylistEntry>(source.Created.Count);
        foreach (var item in source.Created)
        {
            created.Add(ResolveCover(item));
        }

        var subscribed = new List<UserPlaylistEntry>(source.Subscribed.Count);
        foreach (var item in source.Subscribed)
        {
            subscribed.Add(ResolveCover(item));
        }

        return new UserPlaylistsSnapshot
        {
            Created = created,
            Subscribed = subscribed,
        };
    }

    private UserPlaylistEntry ResolveCover(UserPlaylistEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.CoverUrl))
        {
            return entry;
        }

        var thumbUrl = BuildThumbnailUrl(entry.CoverUrl);
        var localPath = GetCoverCachePath(thumbUrl);
        if (!IsSupportedImageFile(localPath))
        {
            TryDelete(localPath);
            if (failedCoversUntil.TryGetValue(localPath, out var retryAt) && Environment.TickCount64 < retryAt)
            {
                return entry;
            }

            QueueCoverDownload(thumbUrl, localPath);
        }

        // Always publish the deterministic cache path so the UI automatically picks
        // up the texture as soon as its background download finishes atomically.
        return entry with { LocalCoverPath = localPath };
    }

    private void QueueCoverDownload(string url, string destinationPath)
    {
        if (Volatile.Read(ref disposed) != 0 || !inflightDownloads.TryAdd(destinationPath, 0))
        {
            return;
        }

        var token = disposeCts.Token;
        _ = Task.Run(async () =>
        {
            var acquired = false;
            var succeeded = false;
            try
            {
                await downloadSlots.WaitAsync(token).ConfigureAwait(false);
                acquired = true;
                if (IsSupportedImageFile(destinationPath))
                {
                    succeeded = true;
                    return;
                }

                using var response = await httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    return;
                }

                var bytes = await ReadBytesLimitedAsync(response.Content, MaxPlaylistCoverBytes, token).ConfigureAwait(false);
                if (bytes is null || bytes.Length < 64 || !LooksLikeImage(bytes))
                {
                    return;
                }

                Directory.CreateDirectory(coverCacheDir);
                var tmp = destinationPath + ".tmp";
                try
                {
                    await File.WriteAllBytesAsync(tmp, bytes, token).ConfigureAwait(false);
                    File.Move(tmp, destinationPath, overwrite: true);
                    succeeded = true;
                }
                catch
                {
                    try
                    {
                        if (File.Exists(tmp))
                        {
                            File.Delete(tmp);
                        }
                    }
                    catch
                    {
                    }

                    throw;
                }
            }
            catch
            {
            }
            finally
            {
                if (acquired)
                {
                    try
                    {
                        downloadSlots.Release();
                    }
                    catch
                    {
                    }
                }

                if (succeeded)
                {
                    failedCoversUntil.TryRemove(destinationPath, out _);
                }
                else if (Volatile.Read(ref disposed) == 0)
                {
                    if (failedCoversUntil.Count > 512)
                    {
                        failedCoversUntil.Clear();
                    }

                    failedCoversUntil[destinationPath] = Environment.TickCount64 + CoverFailureCooldownMs;
                }

                inflightDownloads.TryRemove(destinationPath, out _);
            }
        }, token);
    }

    private string GetCoverCachePath(string url)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)))[..16];
        return Path.Combine(coverCacheDir, $"pl_{hash}.jpg");
    }

    private static async Task<string> ReadContentLimitedAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken token)
    {
        var bytes = await ReadBytesLimitedAsync(content, maxBytes, token).ConfigureAwait(false)
            ?? throw new InvalidDataException("NetEase response exceeded the size limit.");
        return Encoding.UTF8.GetString(bytes);
    }

    private static async Task<byte[]?> ReadBytesLimitedAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken token)
    {
        var contentLength = content.Headers.ContentLength;
        if (contentLength.HasValue && contentLength.Value > maxBytes)
        {
            return null;
        }

        await using var stream = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, token).ConfigureAwait(false);
            if (read == 0)
            {
                return buffer.ToArray();
            }

            if (buffer.Length + read > maxBytes)
            {
                return null;
            }

            await buffer.WriteAsync(chunk.AsMemory(0, read), token).ConfigureAwait(false);
        }
    }

    private static bool IsSupportedImageFile(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            using var stream = File.OpenRead(path);
            Span<byte> prefix = stackalloc byte[12];
            var read = stream.Read(prefix);
            return read >= 3 && LooksLikeImage(prefix[..read]);
        }
        catch
        {
            return false;
        }
    }

    private static bool LooksLikeImage(ReadOnlySpan<byte> bytes) =>
        (bytes.Length >= 8
            && bytes[0] == 137 && bytes[1] == 80 && bytes[2] == 78 && bytes[3] == 71
            && bytes[4] == 13 && bytes[5] == 10 && bytes[6] == 26 && bytes[7] == 10)
        || (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
        || (bytes.Length >= 12
            && bytes[..4].SequenceEqual("RIFF"u8)
            && bytes.Slice(8, 4).SequenceEqual("WEBP"u8))
        || (bytes.Length >= 2 && bytes[0] == (byte)'B' && bytes[1] == (byte)'M')
        || (bytes.Length >= 6
            && (bytes[..6].SequenceEqual("GIF87a"u8) || bytes[..6].SequenceEqual("GIF89a"u8)));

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

    private static string BuildThumbnailUrl(string coverUrl)
    {
        var trimmed = coverUrl.Trim();
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = "https://" + trimmed[7..];
        }

        if (trimmed.Contains("param=", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        return trimmed.Contains('?') ? trimmed + "&param=128y128" : trimmed + "?param=128y128";
    }

    private static bool TryGetPlaylistArray(JsonElement root, out JsonElement array)
    {
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty("playlist", out array) && array.ValueKind == JsonValueKind.Array)
            {
                return true;
            }

            if (root.TryGetProperty("body", out var body)
                && body.ValueKind == JsonValueKind.Object
                && body.TryGetProperty("playlist", out array)
                && array.ValueKind == JsonValueKind.Array)
            {
                return true;
            }

            if (root.TryGetProperty("data", out var data)
                && data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty("playlist", out array)
                && array.ValueKind == JsonValueKind.Array)
            {
                return true;
            }
        }

        array = default;
        return false;
    }

    private static string ExtractUidFromCacheKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return string.Empty;
        }

        try
        {
            var idx = key.IndexOf("\"uid\":\"", StringComparison.Ordinal);
            if (idx < 0)
            {
                return string.Empty;
            }

            idx += 7;
            var end = key.IndexOf('"', idx);
            if (end <= idx)
            {
                return string.Empty;
            }

            var candidate = key[idx..end];
            return candidate.All(char.IsAsciiDigit) ? candidate : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static (string DbPath, string Uid) LocateDatabaseAndUid()
    {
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
            }
        }

        AddRoot(Environment.GetEnvironmentVariable("MEDIA_CONTROL_NETEASE_DIR"));

        var bases = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        };

        foreach (var baseDir in bases)
        {
            if (string.IsNullOrWhiteSpace(baseDir))
            {
                continue;
            }

            foreach (var vendor in VendorFolderNames)
            {
                var vendorDir = Path.Combine(baseDir, vendor);
                if (!Directory.Exists(vendorDir))
                {
                    continue;
                }

                AddRoot(Path.Combine(vendorDir, "CloudMusic"));
                try
                {
                    foreach (var dir in Directory.EnumerateDirectories(vendorDir, "CloudMusic*", SearchOption.TopDirectoryOnly))
                    {
                        AddRoot(dir);
                    }
                }
                catch
                {
                }
            }
        }

        foreach (var root in roots)
        {
            var dbPath = Path.Combine(root, "Library", "webdb.dat");
            if (!File.Exists(dbPath))
            {
                continue;
            }

            var uid = string.Empty;
            var infoPath = Path.Combine(root, "info");
            if (File.Exists(infoPath))
            {
                try
                {
                    var text = File.ReadAllText(infoPath, Encoding.UTF8).Trim();
                    if (text.Length > 0 && text.All(char.IsAsciiDigit))
                    {
                        uid = text;
                    }
                }
                catch
                {
                }
            }

            return (dbPath, uid);
        }

        return (string.Empty, string.Empty);
    }

    private static string? QuerySingleText(string dbPath, string sql)
    {
        var rows = QueryColumnTexts(dbPath, sql);
        return rows is { Count: > 0 } ? rows[0] : null;
    }

    private static List<string>? QueryColumnTexts(string dbPath, string sql)
    {
        // Prefer standard read-only mode with a short busy timeout so live WAL
        // transactions in webdb.dat-wal are visible and properly read-locked;
        // fall back to an immutable URI only if the folder is read-only.
        var rc = sqlite3_open_v2(ToUtf8Z(dbPath), out var db, SqliteOpenReadOnly, IntPtr.Zero);
        if (rc != 0 || db == IntPtr.Zero)
        {
            if (db != IntPtr.Zero)
            {
                sqlite3_close(db);
                db = IntPtr.Zero;
            }

            var uri = WindowsSqlite.BuildImmutableSqliteUri(dbPath);
            rc = sqlite3_open_v2(ToUtf8Z(uri), out db, SqliteOpenReadOnly | SqliteOpenUri, IntPtr.Zero);
            if (rc != 0 || db == IntPtr.Zero)
            {
                if (db != IntPtr.Zero)
                {
                    sqlite3_close(db);
                }

                return null;
            }
        }

        try
        {
            sqlite3_busy_timeout(db, 80);
            var sqlBytes = ToUtf8Z(sql);
            rc = sqlite3_prepare_v2(db, sqlBytes, sqlBytes.Length - 1, out var stmt, out _);
            if (rc != 0 || stmt == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                var results = new List<string>();
                int stepRc;
                while ((stepRc = sqlite3_step(stmt)) == SqliteRow)
                {
                    var ptr = sqlite3_column_text(stmt, 0);
                    var len = sqlite3_column_bytes(stmt, 0);
                    if (ptr == IntPtr.Zero || len <= 0)
                    {
                        continue;
                    }

                    var buf = new byte[len];
                    Marshal.Copy(ptr, buf, 0, len);
                    results.Add(Encoding.UTF8.GetString(buf));
                }

                return stepRc == SqliteDone ? results : null;
            }
            finally
            {
                sqlite3_finalize(stmt);
            }
        }
        finally
        {
            sqlite3_close(db);
        }
    }

    private static byte[] ToUtf8Z(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        var nulled = new byte[bytes.Length + 1];
        Buffer.BlockCopy(bytes, 0, nulled, 0, bytes.Length);
        return nulled;
    }

    private static string ReadString(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static string ReadIdString(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var value))
        {
            return string.Empty;
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            return value.GetString() ?? string.Empty;
        }

        if (value.ValueKind == JsonValueKind.Number)
        {
            return value.GetRawText();
        }

        return string.Empty;
    }

    private static int ReadInt(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var value))
        {
            return 0;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var i))
        {
            return i;
        }

        return 0;
    }

    private static bool ReadBool(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var value) && value.ValueKind == JsonValueKind.True;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        try
        {
            disposeCts.Cancel();
        }
        catch
        {
        }

        try
        {
            httpClient.Dispose();
        }
        catch
        {
        }

        // Intentionally avoid disposing disposeCts/downloadSlots synchronously while
        // in-flight cover download workers may still hold or release them; cancelling
        // disposeCts lets workers exit promptly and GC reclaims the lightweight handles.
    }
}
