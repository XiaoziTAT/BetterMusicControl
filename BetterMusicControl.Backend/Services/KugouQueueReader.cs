using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BetterMusicControl.Core;

namespace BetterMusicControl.Services;

internal readonly record struct KugouTrackMetadata(
    uint MixSongId,
    string Title,
    string Artist,
    string FileHash,
    string AlbumCoverUrl,
    int DurationMilliseconds,
    bool IsInstrumental);

internal readonly record struct KugouPlayTarget(
    uint MixSongId,
    string FileHash,
    string LocalFilePath,
    string Title,
    string Artist);

internal readonly record struct KugouRestoredTrackState(
    string Title,
    string Artist,
    int PositionMilliseconds,
    int DurationMilliseconds,
    uint MixSongId,
    string FileHash,
    string AlbumCoverUrl);

/// <summary>
/// KuGou persists the live ordered play queue in KGMusicV3.db's
/// PlayQueueAssistItem_* table and user playlists in playlistV3.db's
/// CloudListTable / GeneralListTable. Both databases use paged AES-CBC
/// encryption; this reader decodes only a temporary copy, then queries it
/// with Windows' built-in SQLite. Cache invalidation hashes the live file
/// header (containing SQLite's encrypted page-1 change counter) so in-place
/// commits while KuGou holds the handle open are detected immediately.
///
/// Decoding format is adapted from TaskbarLyrics' KugouPlaylistDatabase
/// (MIT, Copyright (c) 2026 anync).
/// </summary>
internal sealed class KugouQueueReader
{
    private const int MaximumDatabaseBytes = 128 * 1024 * 1024;
    private const int HeaderFingerprintBytes = 256;
    private static ReadOnlySpan<byte> SqliteHeader => "SQLite format 3\0"u8;
    private static ReadOnlySpan<byte> FormatHeader => [0, 64, 32, 32];
    private static ReadOnlySpan<byte> FormatKey =>
        [0x1D, 0x61, 0x31, 0x45, 0xB2, 0x47, 0xBF, 0x7F, 0x3D, 0x18, 0x96, 0x72, 0x14, 0x4F, 0xE4, 0xBF];

    private static readonly List<QueueItem> EmptyQueueItems = [];

    private readonly string cacheDirectory;
    private readonly object gate = new();
    private CachedMainDb? cachedMainDb;
    private string? lastSelectedQueueMixSongId;
    private CachedUserPlaylists? cachedUserPlaylists;
    private readonly Dictionary<string, CachedPlaylistTracks> cachedPlaylistTracks = new(StringComparer.Ordinal);
    private PendingQueueReplacement? pendingQueueReplace;

    public KugouQueueReader(string cacheDirectory)
    {
        this.cacheDirectory = cacheDirectory;
        CleanupStaleTempFiles();
    }

    /// <summary>
    /// KuGou updates its in-memory play queue immediately on WM_COPYDATA
    /// (dwData=0x14), but debounces flushing PlayQueueAssistItem_* to
    /// KGMusicV3.db on disk by ~1.5-2.5 seconds. Recording the replaced track
    /// list against the current DB stamp keeps GetPlaylist() immediately
    /// consistent until the DB flush lands (at which point the stamp changes
    /// and live DB reading resumes automatically).
    /// </summary>
    public void NotifyPendingQueueReplace(IReadOnlyList<KugouPlayTarget> targets, int startIndex = 0)
    {
        if (targets is null || targets.Count == 0)
        {
            return;
        }

        lock (gate)
        {
            try
            {
                var path = LocateDatabase();
                if (path is null || !TryReadDatabaseStamp(path, out var stamp))
                {
                    return;
                }

                var clampedIndex = Math.Clamp(startIndex, 0, targets.Count - 1);
                var webTracks = new List<KugouPlayTarget>(targets.Count);
                var mappedStart = 0;
                for (var i = 0; i < targets.Count; i++)
                {
                    var t = targets[i];
                    if (t.MixSongId == 0 && string.IsNullOrWhiteSpace(t.FileHash))
                    {
                        continue;
                    }

                    if (i == clampedIndex)
                    {
                        mappedStart = webTracks.Count;
                    }

                    webTracks.Add(t);
                }

                if (webTracks.Count == 0)
                {
                    return;
                }

                var (sliceStart, sliceCount, _) = KugouNativeWindow.ComputeWebQueueSlice(webTracks.Count, mappedStart);
                var pendingItems = new List<QueueItem>(sliceCount);
                for (var i = 0; i < sliceCount; i++)
                {
                    var t = webTracks[sliceStart + i];
                    var mixStr = t.MixSongId.ToString(CultureInfo.InvariantCulture);
                    pendingItems.Add(new QueueItem(
                        $"kg:{mixStr}:{i}",
                        0,
                        i.ToString(CultureInfo.InvariantCulture),
                        mixStr,
                        t.Title,
                        t.Artist,
                        t.FileHash,
                        t.LocalFilePath,
                        0,
                        false));
                }

                if (pendingItems.Count > 0)
                {
                    pendingQueueReplace = new PendingQueueReplacement(
                        stamp,
                        path,
                        pendingItems,
                        Environment.TickCount64 + 4500);
                }
            }
            catch
            {
            }
        }
    }

    public PlaylistSnapshot? TryRead(uint? currentSongId, string? currentTitle, string? currentArtist)
    {
        lock (gate)
        {
            try
            {
                var main = EnsureMainDbLoadedLocked();
                var currentSongText = currentSongId is > 0
                    ? currentSongId.Value.ToString(CultureInfo.InvariantCulture)
                    : null;
                if (!string.IsNullOrEmpty(currentSongText))
                {
                    lastSelectedQueueMixSongId = currentSongText;
                }

                var activeQueue = main?.SelectQueueItems(currentSongText, currentTitle, currentArtist, lastSelectedQueueMixSongId) ?? EmptyQueueItems;

                if (pendingQueueReplace is { } pending)
                {
                    var expired = Environment.TickCount64 >= pending.ExpiresAtTick;
                    var dbStampAdvanced = main is not null
                        && activeQueue.Count > 0
                        && main.Stamp != pending.BaselineStamp;
                    var dbFlushedToPending = activeQueue.Count > 0
                        && (QueueItemsMatch(activeQueue, pending.Items) || dbStampAdvanced);
                    var pendingIndex = FindIndex(pending.Items, currentSongText, currentTitle, currentArtist);
                    var switchedExternallyInPlayer = activeQueue.Count > 0
                        && pendingIndex < 0
                        && (!string.IsNullOrWhiteSpace(currentSongText) || !string.IsNullOrWhiteSpace(currentTitle))
                        && FindIndex(activeQueue, currentSongText, currentTitle, currentArtist) >= 0;

                    if (!expired && !dbFlushedToPending && !switchedExternallyInPlayer)
                    {
                        return new PlaylistSnapshot
                        {
                            PlaylistName = "酷狗音乐播放队列",
                            Items = pending.Items.Select(item =>
                                new PlaylistItem(item.Id, item.Title, item.Artist)).ToList(),
                            CurrentIndex = pendingIndex,
                        };
                    }

                    pendingQueueReplace = null;
                }

                if (activeQueue.Count == 0)
                {
                    return null;
                }

                var index = FindIndex(activeQueue, currentSongText, currentTitle, currentArtist);

                return new PlaylistSnapshot
                {
                    PlaylistName = "酷狗音乐播放队列",
                    Items = activeQueue.Select(item =>
                        new PlaylistItem(item.Id, item.Title, item.Artist)).ToList(),
                    CurrentIndex = index,
                };
            }
            catch
            {
                cachedMainDb = null;
                return null;
            }
        }
    }

    /// <summary>
    /// Resolves rich KuGou track metadata (full multi-artist string, audio file
    /// hash for exact KuGou lyrics lookup, pure-instrumental flag, and album
    /// cover URL) from KGMusicV3.db's play queue and CompletionSongInfos.
    /// </summary>
    public bool TryReadTrackMetadata(
        uint? currentSongId,
        string? currentTitle,
        string? currentArtist,
        out KugouTrackMetadata metadata)
    {
        metadata = default;
        lock (gate)
        {
            try
            {
                var main = EnsureMainDbLoadedLocked();
                if (main is null)
                {
                    return false;
                }

                var currentSongText = currentSongId is > 0
                    ? currentSongId.Value.ToString(CultureInfo.InvariantCulture)
                    : null;
                if (!string.IsNullOrEmpty(currentSongText))
                {
                    lastSelectedQueueMixSongId = currentSongText;
                }

                var activeQueue = main.SelectQueueItems(currentSongText, currentTitle, currentArtist, lastSelectedQueueMixSongId);
                QueueItem? matchedQueue = null;
                if (activeQueue.Count > 0)
                {
                    var idx = FindIndex(activeQueue, currentSongText, currentTitle, currentArtist);
                    if (idx >= 0 && idx < activeQueue.Count)
                    {
                        matchedQueue = activeQueue[idx];
                    }
                }

                CompletionEntry? comp = null;
                if (currentSongId is > 0 && main.CompletionByMixSongId.TryGetValue(currentSongId.Value, out var byId))
                {
                    comp = byId;
                }
                else if (matchedQueue is not null
                         && uint.TryParse(matchedQueue.MixSongId, NumberStyles.None, CultureInfo.InvariantCulture, out var qMix)
                         && qMix > 0
                         && main.CompletionByMixSongId.TryGetValue(qMix, out var byQueueId))
                {
                    comp = byQueueId;
                }
                else if (!string.IsNullOrWhiteSpace(currentTitle))
                {
                    comp = FindCompletionByTitleArtist(main.Completions, currentTitle, currentArtist);
                }

                if (matchedQueue is null && comp is null)
                {
                    return false;
                }

                uint resolvedMixId = currentSongId ?? 0;
                if (resolvedMixId == 0 && matchedQueue is not null)
                {
                    uint.TryParse(matchedQueue.MixSongId, NumberStyles.None, CultureInfo.InvariantCulture, out resolvedMixId);
                }

                if (resolvedMixId == 0 && comp is not null)
                {
                    resolvedMixId = comp.MixSongId;
                }

                var title = !string.IsNullOrWhiteSpace(matchedQueue?.Title)
                    ? matchedQueue.Title
                    : comp?.Title ?? currentTitle ?? string.Empty;
                var artist = ChooseRicherArtist(matchedQueue?.Artist, comp?.Artist, currentArtist);
                var fileHash = !string.IsNullOrWhiteSpace(matchedQueue?.FileHash)
                    ? matchedQueue.FileHash
                    : comp?.FileHash ?? string.Empty;
                var coverUrl = FormatKugouCoverUrl(comp?.AlbumCoverUrl, 400);
                var durationMs = matchedQueue?.DurationMs > 0
                    ? matchedQueue.DurationMs
                    : comp?.DurationMs ?? 0;
                var isInstrumental = (matchedQueue?.IsInstrumental ?? false) || (comp?.IsInstrumental ?? false);

                metadata = new KugouTrackMetadata(
                    resolvedMixId,
                    title,
                    artist,
                    fileHash,
                    coverUrl,
                    durationMs,
                    isInstrumental);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Reads KuGou's last persisted track from KuGou.ini ([PlaybackState]) and
    /// enriches it with KGMusicV3.db so a freshly cold-launched paused KuGou
    /// client connects immediately even before Windows SMTC or the active audio
    /// engine song pointer is initialized.
    /// </summary>
    public bool TryReadRestoredTrackState(out KugouRestoredTrackState state)
    {
        state = default;
        lock (gate)
        {
            try
            {
                var dir = LocateKugouDataDirectory();
                if (dir is null)
                {
                    return false;
                }

                var ini = ReadPlaybackStateIni(Path.Combine(dir, "KuGou.ini"));
                var main = EnsureMainDbLoadedLocked();

                var title = string.Empty;
                var artist = string.Empty;
                if (!string.IsNullOrWhiteSpace(ini.LastPlayingTitleName))
                {
                    SplitKugouTitleName(ini.LastPlayingTitleName, out title, out artist);
                }

                QueueItem? matched = null;
                if (main is not null && main.QueueTables.Count > 0)
                {
                    // Prefer globally unique LastPlayingSongHash before table-local SongRowId.
                    if (!string.IsNullOrWhiteSpace(ini.LastPlayingSongHash))
                    {
                        foreach (var table in main.QueueTables)
                        {
                            matched = table.FirstOrDefault(item =>
                                string.Equals(item.FileHash, ini.LastPlayingSongHash, StringComparison.OrdinalIgnoreCase));
                            if (matched is not null)
                            {
                                break;
                            }
                        }
                    }

                    if (matched is null && ini.LastPlayingSongItem > 0)
                    {
                        foreach (var table in main.QueueTables)
                        {
                            var rowCandidate = table.FirstOrDefault(item => item.SongRowId == ini.LastPlayingSongItem);
                            if (rowCandidate is null)
                            {
                                continue;
                            }

                            var hashMatches = string.IsNullOrWhiteSpace(ini.LastPlayingSongHash)
                                || string.IsNullOrWhiteSpace(rowCandidate.FileHash)
                                || string.Equals(rowCandidate.FileHash, ini.LastPlayingSongHash, StringComparison.OrdinalIgnoreCase);
                            var titleMatches = string.IsNullOrWhiteSpace(title)
                                || string.Equals(rowCandidate.Title.Trim(), title.Trim(), StringComparison.OrdinalIgnoreCase);
                            if (hashMatches && titleMatches)
                            {
                                matched = rowCandidate;
                                break;
                            }
                        }
                    }

                    if (matched is null && !string.IsNullOrWhiteSpace(title))
                    {
                        foreach (var table in main.QueueTables)
                        {
                            var idx = FindIndex(table, null, title, artist);
                            if (idx >= 0)
                            {
                                matched = table[idx];
                                break;
                            }
                        }
                    }

                    // Only fall back to the first queue item when KuGou.ini had no track title at all;
                    // never splice an unrelated song's metadata onto KuGou.ini's title.
                    if (matched is null && string.IsNullOrWhiteSpace(title))
                    {
                        var fallbackQueue = main.SelectQueueItems(null, null, null, lastSelectedQueueMixSongId);
                        if (fallbackQueue.Count > 0)
                        {
                            matched = fallbackQueue[0];
                        }
                    }
                }

                if (matched is null && string.IsNullOrWhiteSpace(title))
                {
                    return false;
                }

                if (matched is not null)
                {
                    if (string.IsNullOrWhiteSpace(title))
                    {
                        title = matched.Title;
                    }

                    artist = ChooseRicherArtist(matched.Artist, artist, null);
                }

                uint mixSongId = 0;
                if (matched is not null)
                {
                    uint.TryParse(matched.MixSongId, NumberStyles.None, CultureInfo.InvariantCulture, out mixSongId);
                }

                CompletionEntry? comp = null;
                if (main is not null)
                {
                    if (mixSongId > 0 && main.CompletionByMixSongId.TryGetValue(mixSongId, out var byId))
                    {
                        comp = byId;
                    }
                    else if (!string.IsNullOrWhiteSpace(title))
                    {
                        comp = FindCompletionByTitleArtist(main.Completions, title, artist);
                    }
                }

                var durationMs = matched?.DurationMs > 0 ? matched.DurationMs : comp?.DurationMs ?? 0;
                var positionMs = ini.LastPlayingSongPosMs > 0 ? ini.LastPlayingSongPosMs : 0;
                if (durationMs > 0 && positionMs > durationMs)
                {
                    positionMs = durationMs;
                }

                var fileHash = !string.IsNullOrWhiteSpace(matched?.FileHash)
                    ? matched.FileHash
                    : !string.IsNullOrWhiteSpace(comp?.FileHash)
                        ? comp.FileHash
                        : ini.LastPlayingSongHash ?? string.Empty;
                var coverUrl = FormatKugouCoverUrl(comp?.AlbumCoverUrl, 400);

                state = new KugouRestoredTrackState(
                    title,
                    artist,
                    positionMs,
                    durationMs,
                    mixSongId,
                    fileHash,
                    coverUrl);
                return !string.IsNullOrWhiteSpace(state.Title);
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Reads the current account's KuGou playlists from playlistV3.db's
    /// CloudListTable AND GeneralListTable (local lists such as "默认列表").
    /// Track counts are read directly from each playlist's item table so newly
    /// added or local-imported songs are reflected immediately.
    /// </summary>
    public UserPlaylistsSnapshot? TryReadUserPlaylists()
    {
        lock (gate)
        {
            try
            {
                var path = LocatePlaylistDatabase();
                if (path is null)
                {
                    cachedUserPlaylists = null;
                    return null;
                }

                if (!TryReadDatabaseStamp(path, out var stamp))
                {
                    return null;
                }

                var accountId = TryReadCurrentAccountId(path) ?? 0L;
                var main = EnsureMainDbLoadedLocked();
                var mainStamp = main?.Stamp ?? default;

                var playlistDbChanged = cachedUserPlaylists is not { } hit
                    || hit.Stamp != stamp
                    || hit.AccountId != accountId
                    || !string.Equals(hit.Path, path, StringComparison.OrdinalIgnoreCase);
                var needsCoverRefresh = !playlistDbChanged
                    && cachedUserPlaylists is { } existingHit
                    && existingHit.MainStamp != mainStamp
                    && (existingHit.Snapshot.Created.Any(static e => string.IsNullOrEmpty(e.CoverUrl))
                        || existingHit.Snapshot.Subscribed.Any(static e => string.IsNullOrEmpty(e.CoverUrl)));

                if (playlistDbChanged || needsCoverRefresh)
                {
                    var lists = ReadUserPlaylistsFile(path, stamp.Length, accountId, main);
                    if (lists is null)
                    {
                        cachedUserPlaylists = null;
                        return null;
                    }

                    cachedUserPlaylists = new CachedUserPlaylists(stamp, mainStamp, path, accountId, lists);
                    // Only clear cached playlist track snapshots when playlistV3.db or account actually changed.
                    if (playlistDbChanged)
                    {
                        cachedPlaylistTracks.Clear();
                    }
                }

                var currentCached = cachedUserPlaylists;
                if (currentCached is null)
                {
                    return null;
                }

                return new UserPlaylistsSnapshot
                {
                    Created = currentCached.Snapshot.Created.ToList(),
                    Subscribed = currentCached.Snapshot.Subscribed.ToList(),
                };
            }
            catch
            {
                cachedUserPlaylists = null;
                return null;
            }
        }
    }

    /// <summary>
    /// Resolves the playable target metadata (MixSongID, audio hash, and local
    /// file path) for one KuGou song inside either a saved playlist ("kgpl:..." /
    /// "kggl:...") or the live play queue (empty/null playlistId).
    /// </summary>
    public bool TryReadSongPlayTarget(string? playlistId, string songId, out KugouPlayTarget target)
    {
        target = default;
        if (string.IsNullOrWhiteSpace(songId))
        {
            return false;
        }

        lock (gate)
        {
            try
            {
                QueueItem? matched = null;
                if (string.IsNullOrWhiteSpace(playlistId))
                {
                    var main = EnsureMainDbLoadedLocked();
                    var mainQueue = main?.SelectQueueItems(null, null, null, lastSelectedQueueMixSongId);
                    if (pendingQueueReplace is { } pending
                        && Environment.TickCount64 < pending.ExpiresAtTick
                        && (main is null || (main.Stamp == pending.BaselineStamp && (mainQueue is null || !QueueItemsMatch(mainQueue, pending.Items)))))
                    {
                        matched = pending.Items.FirstOrDefault(item => string.Equals(item.Id, songId, StringComparison.Ordinal));
                    }

                    if (matched is null && main is not null)
                    {
                        if (mainQueue is not null)
                        {
                            matched = mainQueue.FirstOrDefault(item => string.Equals(item.Id, songId, StringComparison.Ordinal));
                        }

                        if (matched is null)
                        {
                            foreach (var table in main.QueueTables)
                            {
                                matched = table.FirstOrDefault(item => string.Equals(item.Id, songId, StringComparison.Ordinal));
                                if (matched is not null)
                                {
                                    break;
                                }
                            }
                        }
                    }
                }
                else
                {
                    var items = LoadPlaylistItemsLocked(playlistId);
                    matched = items?.FirstOrDefault(item => string.Equals(item.Id, songId, StringComparison.Ordinal));
                }

                if (matched is null)
                {
                    return false;
                }

                uint.TryParse(matched.MixSongId, NumberStyles.None, CultureInfo.InvariantCulture, out var mixId);
                target = new KugouPlayTarget(
                    mixId,
                    matched.FileHash,
                    matched.LocalFilePath,
                    matched.Title,
                    matched.Artist);
                return mixId > 0
                    || !string.IsNullOrWhiteSpace(matched.FileHash)
                    || !string.IsNullOrWhiteSpace(matched.LocalFilePath);
            }
            catch
            {
                return false;
            }
        }
    }

    public bool TryReadPlaylistPlayTargets(
        string? playlistId,
        out List<KugouPlayTarget> targets,
        out List<string> itemIds)
    {
        targets = [];
        itemIds = [];
        lock (gate)
        {
            try
            {
                List<QueueItem>? items;
                if (string.IsNullOrWhiteSpace(playlistId))
                {
                    var main = EnsureMainDbLoadedLocked();
                    var mainQueue = main?.SelectQueueItems(null, null, null, lastSelectedQueueMixSongId);
                    if (pendingQueueReplace is { } pending
                        && Environment.TickCount64 < pending.ExpiresAtTick
                        && (main is null || (main.Stamp == pending.BaselineStamp && (mainQueue is null || !QueueItemsMatch(mainQueue, pending.Items)))))
                    {
                        items = pending.Items;
                    }
                    else
                    {
                        items = mainQueue;
                    }
                }
                else
                {
                    items = LoadPlaylistItemsLocked(playlistId);
                }
                if (items is null || items.Count == 0)
                {
                    return false;
                }

                targets = new List<KugouPlayTarget>(items.Count);
                itemIds = new List<string>(items.Count);
                foreach (var item in items)
                {
                    uint.TryParse(item.MixSongId, NumberStyles.None, CultureInfo.InvariantCulture, out var mixId);
                    targets.Add(new KugouPlayTarget(
                        mixId,
                        item.FileHash,
                        item.LocalFilePath,
                        item.Title,
                        item.Artist));
                    itemIds.Add(item.Id);
                }

                return targets.Count > 0;
            }
            catch
            {
                targets = [];
                itemIds = [];
                return false;
            }
        }
    }

    public bool TryReadFirstPlaylistPlayTarget(string playlistId, out KugouPlayTarget target)
    {
        target = default;
        if (string.IsNullOrWhiteSpace(playlistId))
        {
            return false;
        }

        lock (gate)
        {
            try
            {
                var items = LoadPlaylistItemsLocked(playlistId);
                if (items is null || items.Count == 0)
                {
                    return false;
                }

                foreach (var item in items)
                {
                    uint.TryParse(item.MixSongId, NumberStyles.None, CultureInfo.InvariantCulture, out var mixId);
                    if (mixId > 0
                        || !string.IsNullOrWhiteSpace(item.FileHash)
                        || (!string.IsNullOrWhiteSpace(item.LocalFilePath) && File.Exists(item.LocalFilePath)))
                    {
                        target = new KugouPlayTarget(
                            mixId,
                            item.FileHash,
                            item.LocalFilePath,
                            item.Title,
                            item.Artist);
                        return true;
                    }
                }

                return false;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Reads the ordered tracks of one KuGou playlist. Supports both cloud
    /// playlists ("kgpl:{CloudListID}" -> CloudList_{id}) and local general
    /// playlists ("kggl:{PlayListID}" -> GeneralList_{id}), including local
    /// imported songs whose MixSongID is 0.
    /// </summary>
    public PlaylistSnapshot? TryReadUserPlaylistTracks(
        string playlistId,
        string? fallbackName,
        uint? currentSongId,
        string? currentTitle,
        string? currentArtist)
    {
        lock (gate)
        {
            try
            {
                var items = LoadPlaylistItemsLocked(playlistId);
                if (items is null)
                {
                    return null;
                }

                return new PlaylistSnapshot
                {
                    PlaylistName = string.IsNullOrWhiteSpace(fallbackName) ? "酷狗音乐歌单" : fallbackName,
                    Items = items.Select(item => new PlaylistItem(item.Id, item.Title, item.Artist)).ToList(),
                    CurrentIndex = FindIndex(
                        items,
                        currentSongId is > 0 ? currentSongId.Value.ToString(CultureInfo.InvariantCulture) : null,
                        currentTitle,
                        currentArtist),
                };
            }
            catch
            {
                return null;
            }
        }
    }

    private List<QueueItem>? LoadPlaylistItemsLocked(string playlistId)
    {
        bool isGeneralList;
        long playlistRowId;
        if (playlistId.StartsWith("kgpl:", StringComparison.Ordinal))
        {
            isGeneralList = false;
            if (!long.TryParse(
                    playlistId.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out playlistRowId)
                || playlistRowId <= 0)
            {
                return null;
            }
        }
        else if (playlistId.StartsWith("kggl:", StringComparison.Ordinal))
        {
            isGeneralList = true;
            if (!long.TryParse(
                    playlistId.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out playlistRowId)
                || playlistRowId < 0)
            {
                return null;
            }
        }
        else
        {
            return null;
        }

        var path = LocatePlaylistDatabase();
        if (path is null || !TryReadDatabaseStamp(path, out var stamp))
        {
            return null;
        }

        var accountId = TryReadCurrentAccountId(path) ?? 0L;
        if (!isGeneralList && accountId <= 0)
        {
            return null;
        }

        var cacheKey = playlistId + "|" + accountId.ToString(CultureInfo.InvariantCulture);
        if (cachedPlaylistTracks.TryGetValue(cacheKey, out var cachedTracks)
            && cachedTracks.Stamp == stamp
            && string.Equals(cachedTracks.Path, path, StringComparison.OrdinalIgnoreCase))
        {
            return cachedTracks.Items;
        }

        var items = WithDecodedDatabase(path, stamp.Length, "kugou-playlist-", temp =>
        {
            string table;
            if (isGeneralList)
            {
                var owned = WindowsSqlite.ReadRows(
                    temp,
                    $"SELECT 1 FROM GeneralListTable WHERE PlayListID = {playlistRowId.ToString(CultureInfo.InvariantCulture)} LIMIT 1");
                if (owned.Count == 0)
                {
                    return null;
                }

                table = "GeneralList_" + playlistRowId.ToString(CultureInfo.InvariantCulture);
            }
            else
            {
                var owned = WindowsSqlite.ReadRows(
                    temp,
                    $"SELECT 1 FROM CloudListTable WHERE CloudListID = {playlistRowId.ToString(CultureInfo.InvariantCulture)} " +
                    $"AND UserID = {accountId.ToString(CultureInfo.InvariantCulture)} LIMIT 1");
                if (owned.Count == 0)
                {
                    return null;
                }

                table = "CloudList_" + playlistRowId.ToString(CultureInfo.InvariantCulture);
            }

            var exists = WindowsSqlite.ReadRows(
                temp,
                "SELECT 1 FROM sqlite_master WHERE type='table' AND name='" + table + "' LIMIT 1");
            if (exists.Count == 0)
            {
                return new List<QueueItem>();
            }

            var rows = WindowsSqlite.ReadRows(temp, BuildSongQuerySql(temp, table));
            return ReadSongRows(rows, "kgup:");
        });

        if (items is null)
        {
            cachedPlaylistTracks.Remove(cacheKey);
            return null;
        }

        if (cachedPlaylistTracks.Count >= 32)
        {
            cachedPlaylistTracks.Clear();
        }

        cachedPlaylistTracks[cacheKey] = new CachedPlaylistTracks(stamp, path, items);
        return items;
    }

    private CachedMainDb? EnsureMainDbLoadedLocked()
    {
        var path = LocateDatabase();
        if (path is null || !TryReadDatabaseStamp(path, out var stamp))
        {
            cachedMainDb = null;
            return null;
        }

        if (cachedMainDb is { } hit
            && hit.Stamp == stamp
            && string.Equals(hit.Path, path, StringComparison.OrdinalIgnoreCase))
        {
            return hit;
        }

        var loaded = ReadMainDatabase(path, stamp.Length);
        if (loaded is null)
        {
            cachedMainDb = null;
            return null;
        }

        cachedMainDb = new CachedMainDb(
            stamp,
            path,
            loaded.QueueTables,
            loaded.Completions,
            loaded.CompletionByMixSongId,
            loaded.CoverByHash);
        return cachedMainDb;
    }

    private static string? LocateKugouDataDirectory()
    {
        var overrideDirectory = Environment.GetEnvironmentVariable("MEDIA_CONTROL_KUGOU_DIR");
        if (!string.IsNullOrWhiteSpace(overrideDirectory) && Directory.Exists(overrideDirectory))
        {
            return overrideDirectory;
        }

        var path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "KuGou8");
        return Directory.Exists(path) ? path : null;
    }

    private static string? LocateDatabase()
    {
        var dir = LocateKugouDataDirectory();
        if (dir is null)
        {
            return null;
        }

        var path = Path.Combine(dir, "KGMusicV3.db");
        return File.Exists(path) ? path : null;
    }

    private static string? LocatePlaylistDatabase()
    {
        var dir = LocateKugouDataDirectory();
        if (dir is null)
        {
            return null;
        }

        var path = Path.Combine(dir, "playlistV3.db");
        return File.Exists(path) ? path : null;
    }

    /// <summary>
    /// Computes a fast live fingerprint from the database length and first 256
    /// bytes (which include SQLite's page-1 encrypted change counter and schema
    /// cookie), plus any companion -wal file header. Unlike FileInfo timestamps
    /// alone, this immediately detects commits made while KuGou keeps the file
    /// handle open on Windows NTFS.
    /// </summary>
    private static bool TryReadDatabaseStamp(string path, out DatabaseStamp stamp)
    {
        stamp = default;
        try
        {
            using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = stream.Length;
            if (length is < 4096 or > MaximumDatabaseBytes)
            {
                return false;
            }

            Span<byte> head = stackalloc byte[HeaderFingerprintBytes];
            var read = stream.Read(head);
            var headerHash = ComputeFnv1a64(head[..read]);
            var lastWriteUtc = File.GetLastWriteTimeUtc(path);

            stamp = new DatabaseStamp(length, headerHash, lastWriteUtc);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static ulong ComputeFnv1a64(ReadOnlySpan<byte> bytes)
    {
        const ulong offsetBasis = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        var hash = offsetBasis;
        foreach (var b in bytes)
        {
            hash ^= b;
            hash *= prime;
        }

        return hash;
    }

    /// <summary>
    /// KuGou 20.1.x records the active account as [Collect] LastUserId in
    /// KuGou.ini next to playlistV3.db. Both UTF-16LE (the shipped format) and
    /// UTF-8 files are accepted.
    /// </summary>
    private static long? TryReadCurrentAccountId(string playlistDatabasePath)
    {
        try
        {
            var directory = Path.GetDirectoryName(playlistDatabasePath);
            if (string.IsNullOrWhiteSpace(directory))
            {
                return null;
            }

            var configPath = Path.Combine(directory, "KuGou.ini");
            if (!File.Exists(configPath))
            {
                return null;
            }

            if (!TryReadSharedBytes(configPath, 2 * 1024 * 1024, out var bytes))
            {
                return null;
            }

            foreach (var encoding in new[] { Encoding.Unicode, Encoding.UTF8 })
            {
                var account = ParseCollectAccount(bytes, encoding);
                if (account is not null)
                {
                    return account;
                }
            }
        }
        catch
        {
        }

        return null;
    }

    private static PlaybackStateIni ReadPlaybackStateIni(string configPath)
    {
        if (!File.Exists(configPath) || !TryReadSharedBytes(configPath, 2 * 1024 * 1024, out var bytes))
        {
            return default;
        }

        foreach (var encoding in new[] { Encoding.Unicode, Encoding.UTF8 })
        {
            var parsed = ParsePlaybackStateIni(bytes, encoding);
            if (!string.IsNullOrWhiteSpace(parsed.LastPlayingTitleName)
                || parsed.LastPlayingSongItem > 0
                || !string.IsNullOrWhiteSpace(parsed.LastPlayingSongHash))
            {
                return parsed;
            }
        }

        return default;
    }

    private static PlaybackStateIni ParsePlaybackStateIni(byte[] bytes, Encoding encoding)
    {
        try
        {
            using var reader = new StreamReader(
                new MemoryStream(bytes, writable: false), encoding, detectEncodingFromByteOrderMarks: true);
            var inPlayback = false;
            string? titleName = null;
            string? hash = null;
            int posMs = 0;
            long songItem = 0;
            while (reader.ReadLine() is { } raw)
            {
                var line = raw.Trim();
                if (line.StartsWith('['))
                {
                    inPlayback = line.Equals("[PlaybackState]", StringComparison.OrdinalIgnoreCase);
                    continue;
                }

                if (!inPlayback)
                {
                    continue;
                }

                var sep = line.IndexOf('=');
                if (sep <= 0)
                {
                    continue;
                }

                var key = line[..sep].Trim();
                var val = line[(sep + 1)..].Trim();
                if (key.Equals("LastPlayingTitleName", StringComparison.OrdinalIgnoreCase))
                {
                    titleName = val;
                }
                else if (key.Equals("LastPlayingSongHash", StringComparison.OrdinalIgnoreCase))
                {
                    hash = val;
                }
                else if (key.Equals("LastPlayingSongPos", StringComparison.OrdinalIgnoreCase))
                {
                    int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out posMs);
                }
                else if (key.Equals("LastPlayingSongItem", StringComparison.OrdinalIgnoreCase))
                {
                    long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out songItem);
                }
            }

            return new PlaybackStateIni(titleName, hash, posMs, songItem);
        }
        catch
        {
            return default;
        }
    }

    private static bool TryReadSharedBytes(string path, int maxBytes, out byte[] bytes)
    {
        bytes = [];
        try
        {
            using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length <= 0 || stream.Length > maxBytes)
            {
                return false;
            }

            bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static long? ParseCollectAccount(byte[] bytes, Encoding encoding)
    {
        try
        {
            using var reader = new StreamReader(
                new MemoryStream(bytes, writable: false), encoding, detectEncodingFromByteOrderMarks: true);
            var inCollect = false;
            while (reader.ReadLine() is { } raw)
            {
                var line = raw.Trim();
                if (line.StartsWith('['))
                {
                    inCollect = line.Equals("[Collect]", StringComparison.OrdinalIgnoreCase);
                    continue;
                }

                if (!inCollect)
                {
                    continue;
                }

                var separator = line.IndexOf('=');
                if (separator < 0
                    || !line[..separator].Trim().Equals("LastUserId", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (long.TryParse(
                        line[(separator + 1)..].Trim(),
                        NumberStyles.None,
                        CultureInfo.InvariantCulture,
                        out var account)
                    && account > 0)
                {
                    return account;
                }
            }
        }
        catch
        {
        }

        return null;
    }

    private MainDbLoadResult? ReadMainDatabase(string path, long length)
    {
        return WithDecodedDatabase(path, length, "kugou-queue-", temp =>
        {
            var queueTables = new List<List<QueueItem>>();
            var tableRows = WindowsSqlite.ReadRows(
                temp,
                "SELECT name FROM sqlite_master WHERE type='table' AND name GLOB 'PlayQueueAssistItem_*' ORDER BY name");
            foreach (var tableRow in tableRows)
            {
                if (tableRow.Length == 0)
                {
                    continue;
                }

                var table = tableRow[0];
                if (!IsQueueTableName(table))
                {
                    continue;
                }

                var rows = WindowsSqlite.ReadRows(temp, BuildSongQuerySql(temp, table));
                var items = ReadSongRows(rows, "kg:");
                if (items.Count > 0)
                {
                    queueTables.Add(items);
                }
            }

            var completions = new List<CompletionEntry>();
            var completionByMixId = new Dictionary<uint, CompletionEntry>();
            var coverByHash = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            var hasCompletion = WindowsSqlite.ReadRows(
                temp,
                "SELECT 1 FROM sqlite_master WHERE type='table' AND name='CompletionSongInfos' LIMIT 1");
            if (hasCompletion.Count > 0)
            {
                var compCols = ReadTableColumns(temp, "CompletionSongInfos");
                var compSql =
                    $"SELECT {(compCols.Contains("MixSongID") ? "CAST(COALESCE(MixSongID, 0) AS TEXT)" : "'0'")}, " +
                    $"{(compCols.Contains("Hash") ? "COALESCE(Hash, '')" : "''")}, " +
                    $"{(compCols.Contains("SongName") ? "COALESCE(SongName, '')" : "''")}, " +
                    $"{(compCols.Contains("TitleName") ? "COALESCE(TitleName, '')" : "''")}, " +
                    $"{(compCols.Contains("AuthorName") ? "COALESCE(AuthorName, '')" : "''")}, " +
                    $"{(compCols.Contains("SingerInfo") ? "COALESCE(SingerInfo, '')" : "''")}, " +
                    $"{(compCols.Contains("AlbumCover") ? "COALESCE(AlbumCover, '')" : "''")}, " +
                    $"{(compCols.Contains("Duration") ? "CAST(COALESCE(Duration, 0) AS TEXT)" : "'0'")}, " +
                    $"{(compCols.Contains("Language") ? "COALESCE(Language, '')" : "''")} " +
                    "FROM CompletionSongInfos";
                var compRows = WindowsSqlite.ReadRows(temp, compSql);
                foreach (var row in compRows)
                {
                    if (row.Length < 9)
                    {
                        continue;
                    }

                    uint.TryParse(row[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var mixId);
                    var hash = NormalizeHash(row[1]);
                    var songName = row[2].Trim();
                    var titleName = row[3].Trim();
                    var authorName = row[4].Trim();
                    var singerJson = row[5].Trim();
                    var cover = row[6].Trim();
                    int.TryParse(row[7].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var durationMs);
                    var language = row[8].Trim();
                    var isInstrumental = language.Contains("纯音乐", StringComparison.Ordinal)
                        || language.Contains("純音樂", StringComparison.Ordinal);

                    var artist = ParseSingersInfoJson(singerJson);
                    if (string.IsNullOrWhiteSpace(artist))
                    {
                        artist = NormalizeArtistSeparators(authorName);
                    }

                    var rawTitle = songName;
                    if (string.IsNullOrWhiteSpace(rawTitle) && !string.IsNullOrWhiteSpace(titleName))
                    {
                        SplitKugouTitleName(titleName, out rawTitle, out var titleArtist);
                        if (string.IsNullOrWhiteSpace(artist))
                        {
                            artist = titleArtist;
                        }
                    }
                    else if (string.IsNullOrWhiteSpace(artist) && rawTitle.Contains(" - ", StringComparison.Ordinal))
                    {
                        SplitKugouTitleName(rawTitle, out rawTitle, out artist);
                    }

                    var entry = new CompletionEntry(
                        mixId,
                        hash,
                        rawTitle,
                        artist,
                        cover,
                        Math.Max(0, durationMs),
                        isInstrumental);
                    completions.Add(entry);
                    if (mixId > 0 && !completionByMixId.ContainsKey(mixId))
                    {
                        completionByMixId[mixId] = entry;
                    }

                    if (hash.Length > 0 && !string.IsNullOrWhiteSpace(cover) && !coverByHash.ContainsKey(hash))
                    {
                        coverByHash[hash] = cover;
                    }
                }
            }

            return new MainDbLoadResult(queueTables, completions, completionByMixId, coverByHash);
        });
    }

    private UserPlaylistsSnapshot? ReadUserPlaylistsFile(
        string path,
        long length,
        long accountId,
        CachedMainDb? mainDb)
    {
        return WithDecodedDatabase(path, length, "kugou-users-", temp =>
        {
            var existingTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var tRow in WindowsSqlite.ReadRows(temp, "SELECT name FROM sqlite_master WHERE type='table'"))
            {
                if (tRow.Length > 0 && !string.IsNullOrWhiteSpace(tRow[0]))
                {
                    existingTables.Add(tRow[0]);
                }
            }

            var created = new List<UserPlaylistEntry>();
            var subscribed = new List<UserPlaylistEntry>();

            if (accountId > 0 && existingTables.Contains("CloudListTable"))
            {
                var rows = WindowsSqlite.ReadRows(temp, BuildUserPlaylistsSql(accountId));
                foreach (var row in rows)
                {
                    if (row.Length < 7
                        || !long.TryParse(row[0].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var cloudListId)
                        || cloudListId <= 0)
                    {
                        continue;
                    }

                    var name = row[1].Trim();
                    if (name.Length == 0)
                    {
                        continue;
                    }

                    int.TryParse(row[3].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var storedCount);
                    long.TryParse(row[4].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var userId);
                    long.TryParse(row[5].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var ownerUserId);

                    var itemTable = "CloudList_" + cloudListId.ToString(CultureInfo.InvariantCulture);
                    var trackCount = CountValidSongsInTable(temp, existingTables, itemTable, storedCount);
                    var coverUrl = ResolvePlaylistCoverUrl(row[2].Trim(), temp, existingTables, itemTable, mainDb);

                    var liked = name is "我喜欢" or "我喜歡";
                    var entry = new UserPlaylistEntry(
                        "kgpl:" + cloudListId.ToString(CultureInfo.InvariantCulture),
                        name,
                        coverUrl,
                        string.Empty,
                        Math.Max(0, trackCount),
                        ownerUserId == 0 || ownerUserId == userId,
                        row[6].Trim() is not ("" or "0") && !liked,
                        liked);
                    (ownerUserId == 0 || ownerUserId == userId ? created : subscribed).Add(
                        NativePlaylistCoverCache.Resolve(entry, cacheDirectory));
                }
            }

            if (existingTables.Contains("GeneralListTable"))
            {
                var generalRows = WindowsSqlite.ReadRows(
                    temp,
                    "SELECT CAST(PlayListID AS TEXT), COALESCE(PlaylistName, ''), COALESCE(PlaylistPicUrl, '') " +
                    "FROM GeneralListTable WHERE COALESCE(trim(PlaylistName), '') <> '' ORDER BY SortID, PlayListID");
                foreach (var row in generalRows)
                {
                    if (row.Length < 3
                        || !long.TryParse(row[0].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var playListId)
                        || playListId < 0)
                    {
                        continue;
                    }

                    var name = row[1].Trim();
                    if (name.Length == 0)
                    {
                        continue;
                    }

                    var itemTable = "GeneralList_" + playListId.ToString(CultureInfo.InvariantCulture);
                    var trackCount = CountValidSongsInTable(temp, existingTables, itemTable, 0);
                    var coverUrl = ResolvePlaylistCoverUrl(row[2].Trim(), temp, existingTables, itemTable, mainDb);
                    var entry = new UserPlaylistEntry(
                        "kggl:" + playListId.ToString(CultureInfo.InvariantCulture),
                        name,
                        coverUrl,
                        string.Empty,
                        Math.Max(0, trackCount),
                        true,
                        false,
                        false);
                    created.Add(NativePlaylistCoverCache.Resolve(entry, cacheDirectory));
                }
            }

            return new UserPlaylistsSnapshot { Created = created, Subscribed = subscribed };
        });
    }

    private static int CountValidSongsInTable(
        string sqlitePath,
        HashSet<string> existingTables,
        string tableName,
        int fallbackStoredCount)
    {
        if (!existingTables.Contains(tableName))
        {
            return Math.Max(0, fallbackStoredCount);
        }

        try
        {
            var quoted = "\"" + tableName.Replace("\"", "\"\"") + "\"";
            var cols = ReadTableColumns(sqlitePath, tableName);
            var hasSongName = cols.Contains("SongName");
            var hasTitleName = cols.Contains("TitleName");
            var whereClause = (hasSongName, hasTitleName) switch
            {
                (true, true) => "WHERE COALESCE(NULLIF(trim(SongName), ''), NULLIF(trim(TitleName), '')) <> ''",
                (true, false) => "WHERE COALESCE(trim(SongName), '') <> ''",
                (false, true) => "WHERE COALESCE(trim(TitleName), '') <> ''",
                _ => string.Empty,
            };
            var rows = WindowsSqlite.ReadRows(
                sqlitePath,
                $"SELECT COUNT(*) FROM {quoted} {whereClause}");
            if (rows.Count > 0 && rows[0].Length > 0
                && int.TryParse(rows[0][0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var actual))
            {
                return Math.Max(0, actual);
            }
        }
        catch
        {
        }

        return Math.Max(0, fallbackStoredCount);
    }

    private static string ResolvePlaylistCoverUrl(
        string explicitIconUrl,
        string sqlitePath,
        HashSet<string> existingTables,
        string itemTable,
        CachedMainDb? mainDb)
    {
        if (!string.IsNullOrWhiteSpace(explicitIconUrl))
        {
            return FormatKugouCoverUrl(explicitIconUrl, 240);
        }

        if (mainDb is null || !existingTables.Contains(itemTable))
        {
            return string.Empty;
        }

        try
        {
            var quoted = "\"" + itemTable.Replace("\"", "\"\"") + "\"";
            var cols = ReadTableColumns(sqlitePath, itemTable);
            var mixExpr = cols.Contains("MixSongID") ? "CAST(COALESCE(MixSongID, 0) AS TEXT)" : "'0'";
            var lastHashExpr = cols.Contains("LastPlayedMusicHash") ? "COALESCE(LastPlayedMusicHash, '')" : "''";
            var fileHashExpr = cols.Contains("MusicFileHash") ? "COALESCE(MusicFileHash, '')" : "''";
            var orderExpr = cols.Contains("SortID") ? "ORDER BY SortID, rowid" : "ORDER BY rowid";
            var rows = WindowsSqlite.ReadRows(
                sqlitePath,
                $"SELECT {mixExpr}, {lastHashExpr}, {fileHashExpr} FROM {quoted} {orderExpr} LIMIT 12");
            foreach (var row in rows)
            {
                if (row.Length < 3)
                {
                    continue;
                }

                if (uint.TryParse(row[0].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var mixId)
                    && mixId > 0
                    && mainDb.CompletionByMixSongId.TryGetValue(mixId, out var comp)
                    && !string.IsNullOrWhiteSpace(comp.AlbumCoverUrl))
                {
                    return FormatKugouCoverUrl(comp.AlbumCoverUrl, 240);
                }

                var lastHash = NormalizeHash(row[1]);
                if (lastHash.Length > 0 && mainDb.CoverByHash.TryGetValue(lastHash, out var coverByLast))
                {
                    return FormatKugouCoverUrl(coverByLast, 240);
                }

                var fileHash = NormalizeHash(row[2]);
                if (fileHash.Length > 0 && mainDb.CoverByHash.TryGetValue(fileHash, out var coverByFile))
                {
                    return FormatKugouCoverUrl(coverByFile, 240);
                }
            }
        }
        catch
        {
        }

        return string.Empty;
    }

    private void CleanupStaleTempFiles()
    {
        try
        {
            if (!Directory.Exists(cacheDirectory))
            {
                return;
            }

            foreach (var file in Directory.EnumerateFiles(cacheDirectory, "kugou-*.sqlite"))
            {
                try
                {
                    File.Delete(file);
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
    }

    private T? WithDecodedDatabase<T>(string path, long length, string prefix, Func<string, T?> query)
        where T : class
    {
        byte[] bytes;
        try
        {
            using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var actualLength = stream.Length;
            if (actualLength is < 4096 or > MaximumDatabaseBytes)
            {
                return null;
            }

            bytes = new byte[actualLength];
            stream.ReadExactly(bytes);
        }
        catch
        {
            return null;
        }

        try
        {
            if (!TryDecode(bytes))
            {
                return null;
            }

            Directory.CreateDirectory(cacheDirectory);
            var temp = Path.Combine(cacheDirectory, prefix + Guid.NewGuid().ToString("N") + ".sqlite");
            try
            {
                File.WriteAllBytes(temp, bytes);
                return query(temp);
            }
            finally
            {
                try
                {
                    File.Delete(temp);
                }
                catch
                {
                }
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static HashSet<string> ReadTableColumns(string sqlitePath, string tableName)
    {
        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var quoted = "\"" + tableName.Replace("\"", "\"\"") + "\"";
            var rows = WindowsSqlite.ReadRows(sqlitePath, $"PRAGMA table_info({quoted})");
            foreach (var row in rows)
            {
                if (row.Length >= 2 && !string.IsNullOrWhiteSpace(row[1]))
                {
                    cols.Add(row[1].Trim());
                }
            }
        }
        catch
        {
        }

        return cols;
    }

    private static string BuildSongQuerySql(string sqlitePath, string tableName)
    {
        var quoted = "\"" + tableName.Replace("\"", "\"\"") + "\"";
        var cols = ReadTableColumns(sqlitePath, tableName);
        var songIdExpr = cols.Contains("SongID") ? "CAST(COALESCE(SongID, rowid) AS TEXT)" : "CAST(rowid AS TEXT)";
        var sortIdExpr = cols.Contains("SortID") ? "CAST(COALESCE(SortID, rowid) AS TEXT)" : "CAST(rowid AS TEXT)";
        var mixIdExpr = cols.Contains("MixSongID") ? "CAST(COALESCE(MixSongID, 0) AS TEXT)" : "'0'";
        var songNameExpr = cols.Contains("SongName") ? "COALESCE(SongName, '')" : "''";
        var titleNameExpr = cols.Contains("TitleName") ? "COALESCE(TitleName, '')" : "''";
        var singerExpr = cols.Contains("Singer") ? "COALESCE(Singer, '')" : "''";
        var singersInfoExpr = cols.Contains("SingersInfo") ? "COALESCE(SingersInfo, '')" : "''";
        var fileArtistExpr = cols.Contains("MusicFileArtist") ? "COALESCE(MusicFileArtist, '')" : "''";
        var lastHashExpr = cols.Contains("LastPlayedMusicHash") ? "COALESCE(LastPlayedMusicHash, '')" : "''";
        var fileHashExpr = cols.Contains("MusicFileHash") ? "COALESCE(MusicFileHash, '')" : "''";
        var durationExpr = cols.Contains("MusicFileDuration") ? "CAST(COALESCE(MusicFileDuration, 0) AS TEXT)" : "'0'";
        var languageExpr = cols.Contains("Language") ? "COALESCE(Language, '')" : "''";
        var filePathExpr = cols.Contains("MusicFilePath") ? "COALESCE(MusicFilePath, '')" : "''";
        var whereExpr = cols.Contains("SongName") && cols.Contains("TitleName")
            ? "COALESCE(NULLIF(trim(SongName), ''), NULLIF(trim(TitleName), '')) <> ''"
            : cols.Contains("SongName")
                ? "trim(COALESCE(SongName, '')) <> ''"
                : cols.Contains("TitleName")
                    ? "trim(COALESCE(TitleName, '')) <> ''"
                    : "1=1";
        var orderExpr = cols.Contains("SortID") ? "ORDER BY SortID, rowid" : "ORDER BY rowid";
        return $"SELECT {songIdExpr}, {sortIdExpr}, {mixIdExpr}, " +
               $"{songNameExpr}, {titleNameExpr}, {singerExpr}, " +
               $"{singersInfoExpr}, {fileArtistExpr}, " +
               $"{lastHashExpr}, {fileHashExpr}, " +
               $"{durationExpr}, {languageExpr}, {filePathExpr} " +
               $"FROM {quoted} WHERE {whereExpr} {orderExpr}";
    }

    private static List<QueueItem> ReadSongRows(IReadOnlyList<string[]> rows, string idPrefix)
    {
        var items = new List<QueueItem>(rows.Count);
        foreach (var row in rows)
        {
            if (row.Length < 13)
            {
                continue;
            }

            long.TryParse(row[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var songRowId);
            var sortId = row[1].Trim();
            var mixSongIdRaw = row[2].Trim();
            var hasPositiveMix = uint.TryParse(mixSongIdRaw, NumberStyles.None, CultureInfo.InvariantCulture, out var mixVal) && mixVal > 0;
            var mixSongId = hasPositiveMix ? mixVal.ToString(CultureInfo.InvariantCulture) : "0";

            var songName = row[3].Trim();
            var titleName = row[4].Trim();
            var singer = row[5].Trim();
            var singersInfo = row[6].Trim();
            var fileArtist = row[7].Trim();
            var lastPlayedHash = NormalizeHash(row[8]);
            var fileHash = NormalizeHash(row[9]);
            int.TryParse(row[10].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var durationMs);
            var language = row[11].Trim();
            var rawFilePath = row[12].Trim();
            var localFilePath = Path.IsPathRooted(rawFilePath) ? rawFilePath : string.Empty;
            var isInstrumental = language.Contains("纯音乐", StringComparison.Ordinal)
                || language.Contains("純音樂", StringComparison.Ordinal);

            var title = songName;
            var parsedArtist = string.Empty;
            if (title.Length == 0 && titleName.Length > 0)
            {
                SplitKugouTitleName(titleName, out title, out parsedArtist);
            }
            else if (titleName.Contains(" - ", StringComparison.Ordinal))
            {
                SplitKugouTitleName(titleName, out _, out parsedArtist);
            }

            if (title.Length == 0)
            {
                continue;
            }

            // Build the richest multi-artist label: SingersInfo JSON -> TitleName
            // artist prefix -> Singer column -> MusicFileArtist (ignoring "未知歌手").
            var artist = ParseSingersInfoJson(singersInfo);
            if (string.IsNullOrWhiteSpace(artist) || parsedArtist.Length > artist.Length)
            {
                var normalizedParsed = NormalizeArtistSeparators(parsedArtist);
                if (!string.IsNullOrWhiteSpace(normalizedParsed) && normalizedParsed.Length > artist.Length)
                {
                    artist = normalizedParsed;
                }
            }

            if (string.IsNullOrWhiteSpace(artist))
            {
                artist = NormalizeArtistSeparators(singer);
            }

            if (string.IsNullOrWhiteSpace(artist)
                && !string.IsNullOrWhiteSpace(fileArtist)
                && !string.Equals(fileArtist, "未知歌手", StringComparison.Ordinal))
            {
                artist = NormalizeArtistSeparators(fileArtist);
            }

            var itemId = hasPositiveMix
                ? idPrefix + mixSongId + ":" + sortId
                : idPrefix + "local:" + songRowId.ToString(CultureInfo.InvariantCulture) + ":" + sortId;

            items.Add(new QueueItem(
                itemId,
                songRowId,
                sortId,
                mixSongId,
                title,
                artist,
                lastPlayedHash.Length > 0 ? lastPlayedHash : fileHash,
                localFilePath,
                Math.Max(0, durationMs),
                isInstrumental));
        }

        return items;
    }

    internal static void SplitKugouTitleName(string titleName, out string title, out string artist)
    {
        var trimmed = (titleName ?? string.Empty).Trim();
        var sep = trimmed.IndexOf(" - ", StringComparison.Ordinal);
        if (sep > 0 && sep < trimmed.Length - 3)
        {
            artist = trimmed[..sep].Trim();
            title = trimmed[(sep + 3)..].Trim();
            if (title.Length > 0)
            {
                return;
            }
        }

        title = trimmed;
        artist = string.Empty;
    }

    internal static string ParseSingersInfoJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || !json.TrimStart().StartsWith('{'))
        {
            return string.Empty;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("singer_list", out var list)
                || list.ValueKind != JsonValueKind.Array)
            {
                return string.Empty;
            }

            var names = new List<string>();
            foreach (var item in list.EnumerateArray())
            {
                if (item.TryGetProperty("name", out var nameProp))
                {
                    var name = nameProp.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(name) && !names.Contains(name, StringComparer.OrdinalIgnoreCase))
                    {
                        names.Add(name);
                    }
                }
            }

            return names.Count > 0 ? string.Join(" / ", names) : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string NormalizeArtistSeparators(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var parts = raw.Split(['、', ',', '，', '/', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length > 1 ? string.Join(" / ", parts) : raw.Trim();
    }

    private static string ChooseRicherArtist(string? a, string? b, string? c)
    {
        var best = string.Empty;
        foreach (var candidate in new[] { a, b, c })
        {
            var trimmed = candidate?.Trim() ?? string.Empty;
            if (trimmed.Length > best.Length)
            {
                best = trimmed;
            }
        }

        return best;
    }

    private static string NormalizeHash(string? raw)
    {
        var trimmed = raw?.Trim() ?? string.Empty;
        if (trimmed.Length != 32 || trimmed.All(ch => ch == '0'))
        {
            return string.Empty;
        }

        return trimmed.All(Uri.IsHexDigit) ? trimmed.ToLowerInvariant() : string.Empty;
    }

    internal static string FormatKugouCoverUrl(string? rawUrl, int size)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return string.Empty;
        }

        var formatted = rawUrl.Trim().Replace("{size}", size.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase);
        if (formatted.StartsWith("http://imge.kugou.com/", StringComparison.OrdinalIgnoreCase))
        {
            formatted = "https://" + formatted["http://".Length..];
        }

        return formatted;
    }

    private static CompletionEntry? FindCompletionByTitleArtist(
        IReadOnlyList<CompletionEntry> entries,
        string title,
        string? artist)
    {
        var normTitle = title.Trim();
        var normArtist = artist?.Trim() ?? string.Empty;
        CompletionEntry? titleOnly = null;
        foreach (var entry in entries)
        {
            if (!string.Equals(entry.Title.Trim(), normTitle, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            titleOnly ??= entry;
            if (normArtist.Length > 0
                && !string.IsNullOrWhiteSpace(entry.Artist)
                && (entry.Artist.Contains(normArtist, StringComparison.OrdinalIgnoreCase)
                    || normArtist.Contains(entry.Artist, StringComparison.OrdinalIgnoreCase)))
            {
                return entry;
            }
        }

        return titleOnly;
    }

    private static int FindIndex(
        IReadOnlyList<QueueItem> items,
        string? currentId,
        string? currentTitle,
        string? currentArtist)
    {
        if (!string.IsNullOrWhiteSpace(currentId) && currentId != "0")
        {
            for (var i = 0; i < items.Count; i++)
            {
                if (string.Equals(items[i].MixSongId, currentId, StringComparison.Ordinal))
                {
                    return i;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(currentTitle))
        {
            var normalizedTitle = currentTitle.Trim();
            var normalizedArtist = currentArtist?.Trim() ?? string.Empty;
            var titleOnly = -1;
            for (var i = 0; i < items.Count; i++)
            {
                if (!string.Equals(items[i].Title.Trim(), normalizedTitle, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (titleOnly < 0)
                {
                    titleOnly = i;
                }

                if (normalizedArtist.Length > 0
                    && !string.IsNullOrWhiteSpace(items[i].Artist)
                    && (items[i].Artist.Contains(normalizedArtist, StringComparison.OrdinalIgnoreCase)
                        || normalizedArtist.Contains(items[i].Artist.Trim(), StringComparison.OrdinalIgnoreCase)))
                {
                    return i;
                }
            }

            if (titleOnly >= 0)
            {
                return titleOnly;
            }
        }

        return -1;
    }

    private static bool QueueItemsMatch(IReadOnlyList<QueueItem> left, IReadOnlyList<QueueItem> right)
    {
        if (left.Count != right.Count || left.Count == 0)
        {
            return false;
        }

        for (var i = 0; i < left.Count; i++)
        {
            var a = left[i];
            var b = right[i];
            if (!string.IsNullOrEmpty(a.MixSongId)
                && a.MixSongId != "0"
                && string.Equals(a.MixSongId, b.MixSongId, StringComparison.Ordinal))
            {
                continue;
            }

            if (!string.Equals(a.Title.Trim(), b.Title.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsQueueTableName(string name) =>
        name.StartsWith("PlayQueueAssistItem_", StringComparison.Ordinal)
        && name["PlayQueueAssistItem_".Length..].All(character => char.IsAsciiDigit(character) || character == '_');

    private static bool TryDecode(byte[] bytes)
    {
        var data = bytes.AsSpan();
        if (data.StartsWith(SqliteHeader))
        {
            return true;
        }

        if (data.Length < 512 || !data.Slice(20, 4).SequenceEqual(FormatHeader))
        {
            return false;
        }

        var pageSize = (int)BinaryPrimitives.ReadUInt16BigEndian(data[16..]);
        if (pageSize == 1)
        {
            pageSize = 65_536;
        }

        if (pageSize < 512 || (pageSize & (pageSize - 1)) != 0 || data.Length % pageSize != 0)
        {
            return false;
        }

        Span<byte> storedHeader = stackalloc byte[8];
        data.Slice(16, 8).CopyTo(storedHeader);
        data.Slice(8, 8).CopyTo(data[16..]);
        var decoded = new byte[pageSize];
        using var aes = Aes.Create();
        for (var offset = 0; offset < data.Length; offset += pageSize)
        {
            var page = data.Slice(offset, pageSize);
            var pageNumber = (uint)(offset / pageSize + 1);
            var start = offset == 0 ? SqliteHeader.Length : 0;
            DecodePage(aes, pageNumber, page[start..], decoded.AsSpan(start));
            if (start != 0)
            {
                if (!decoded.AsSpan(start, 8).SequenceEqual(storedHeader))
                {
                    return false;
                }

                SqliteHeader.CopyTo(decoded);
            }

            decoded.CopyTo(page);
        }

        return true;
    }

    private static void DecodePage(Aes aes, uint pageNumber, ReadOnlySpan<byte> source, Span<byte> destination)
    {
        Span<byte> seed = stackalloc byte[24];
        FormatKey.CopyTo(seed);
        BinaryPrimitives.WriteUInt32LittleEndian(seed[16..], pageNumber);
        BinaryPrimitives.WriteUInt32LittleEndian(seed[20..], 0x546C4173);
        Span<byte> key = stackalloc byte[16];
        MD5.HashData(seed, key);
        aes.SetKey(key);

        var state = pageNumber + 1;
        for (var offset = 0; offset < 16; offset += 4)
        {
            state = unchecked(0x9EF4 * state - 0x7FFFFF07 * (state / 0xCE26));
            if ((state & 0x80000000) != 0)
            {
                state = unchecked(state + 0x7FFFFF07);
            }

            BinaryPrimitives.WriteUInt32LittleEndian(seed[offset..], state);
        }

        Span<byte> iv = stackalloc byte[16];
        MD5.HashData(seed[..16], iv);
        aes.DecryptCbc(source, iv, destination, PaddingMode.None);
    }

    private static string BuildUserPlaylistsSql(long accountId) => $"""
        SELECT CAST(CloudListID AS TEXT), CloudListName, COALESCE(IconUrl, ''),
               CAST(COALESCE(ListFileCount, 0) AS TEXT), CAST(COALESCE(UserID, 0) AS TEXT),
               CAST(COALESCE(OwnerUserID, 0) AS TEXT), CAST(COALESCE(IsPrivate, 0) AS TEXT)
        FROM CloudListTable
        WHERE UserID = {accountId.ToString(CultureInfo.InvariantCulture)}
          AND COALESCE(trim(CloudListName), '') <> ''
        ORDER BY SortID, CloudListID
        """;

    private sealed record QueueItem(
        string Id,
        long SongRowId,
        string SortId,
        string MixSongId,
        string Title,
        string Artist,
        string FileHash,
        string LocalFilePath,
        int DurationMs,
        bool IsInstrumental);

    private sealed record CompletionEntry(
        uint MixSongId,
        string FileHash,
        string Title,
        string Artist,
        string AlbumCoverUrl,
        int DurationMs,
        bool IsInstrumental);

    private sealed record MainDbLoadResult(
        List<List<QueueItem>> QueueTables,
        List<CompletionEntry> Completions,
        Dictionary<uint, CompletionEntry> CompletionByMixSongId,
        Dictionary<string, string> CoverByHash);

    private sealed record CachedMainDb(
        DatabaseStamp Stamp,
        string Path,
        IReadOnlyList<List<QueueItem>> QueueTables,
        List<CompletionEntry> Completions,
        Dictionary<uint, CompletionEntry> CompletionByMixSongId,
        Dictionary<string, string> CoverByHash)
    {
        public List<QueueItem> SelectQueueItems(
            string? currentMixSongId,
            string? currentTitle = null,
            string? currentArtist = null,
            string? fallbackMixSongId = null)
        {
            if (QueueTables.Count == 0)
            {
                return EmptyQueueItems;
            }

            if (QueueTables.Count == 1)
            {
                return QueueTables[0];
            }

            if (!string.IsNullOrWhiteSpace(currentMixSongId) && currentMixSongId != "0")
            {
                foreach (var table in QueueTables)
                {
                    if (table.Any(item => string.Equals(item.MixSongId, currentMixSongId, StringComparison.Ordinal)))
                    {
                        return table;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(currentTitle))
            {
                foreach (var table in QueueTables)
                {
                    if (FindIndex(table, null, currentTitle, currentArtist) >= 0)
                    {
                        return table;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(fallbackMixSongId) && fallbackMixSongId != "0")
            {
                foreach (var table in QueueTables)
                {
                    if (table.Any(item => string.Equals(item.MixSongId, fallbackMixSongId, StringComparison.Ordinal)))
                    {
                        return table;
                    }
                }
            }

            return QueueTables[0];
        }
    }

    private sealed record CachedUserPlaylists(
        DatabaseStamp Stamp,
        DatabaseStamp MainStamp,
        string Path,
        long AccountId,
        UserPlaylistsSnapshot Snapshot);

    private sealed record CachedPlaylistTracks(
        DatabaseStamp Stamp,
        string Path,
        List<QueueItem> Items);

    private sealed record PendingQueueReplacement(
        DatabaseStamp BaselineStamp,
        string Path,
        List<QueueItem> Items,
        long ExpiresAtTick);

    private readonly record struct PlaybackStateIni(
        string? LastPlayingTitleName,
        string? LastPlayingSongHash,
        int LastPlayingSongPosMs,
        long LastPlayingSongItem);

    private readonly record struct DatabaseStamp(
        long Length,
        ulong HeaderHash,
        DateTime ModifiedUtc);
}
