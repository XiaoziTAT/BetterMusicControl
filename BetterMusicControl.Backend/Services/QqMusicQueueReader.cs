using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using BetterMusicControl.Core;

namespace BetterMusicControl.Services;

/// <summary>
/// QQ Music stores its ordered current queue in the local qmlist64.db "Cat"
/// table (Cat_nCatID 985, "播放队列"). The database is paged XXTEA-encrypted
/// with a product-wide key; this reader decodes a private temporary snapshot
/// and queries it with Windows' built-in SQLite, leaving the live file
/// untouched. Item titles and web ids come from the linked SongInfo table.
///
/// Decryption logic is adapted from TaskbarLyrics' QqMusicPlaylistDatabase
/// (MIT, Copyright (c) 2026 anync).
/// </summary>
internal sealed class QqMusicQueueReader
{
    private const int MaximumDatabaseBytes = 128 * 1024 * 1024;
    private const long IdentityRefreshThrottleMs = 1_500;
    private static ReadOnlySpan<uint> FormatKey => [0xD7C8C022u, 0x5063E79Cu, 0xF1862B12u, 0x7BD16B3Bu];
    private readonly string cacheDirectory;
    private readonly CancellationToken lifetime;
    private readonly Action? onIdentityIndexUpdated;
    private readonly object gate = new();
    private CachedQueue? cached;
    private IdentityIndex? identityIndex;
    private int identityRefreshInFlight;
    private long nextIdentityRefreshProbeTick;
    private CachedUserPlaylists? cachedUserPlaylists;
    private CachedSingleUser? cachedSingleUser;
    private readonly Dictionary<long, CachedPlaylistTracks> cachedPlaylistTracks = new();
    private string? cachedDbPath;
    private string? cachedAccountIniPath;
    private FileStamp cachedAccountIniStamp;
    private bool cachedAccountIniExists;
    private long? cachedAccountIniValue;
    private PlaylistSnapshot? cachedQueueSnapshot;
    private FileStamp cachedQueueSnapshotStamp;
    private int cachedQueueSnapshotIndex = int.MinValue;
    private UserPlaylistsSnapshot? cachedUserPlaylistsOutput;
    private FileStamp cachedUserPlaylistsOutputStamp;
    private long cachedUserPlaylistsOutputAccountId;

    private sealed record CachedPlaylistTracks(FileStamp Stamp, string Path, long AccountId, List<QueueItem> Items, List<PlaylistItem> SnapshotItems);

    public QqMusicQueueReader(string cacheDirectory, CancellationToken lifetime = default, Action? onIdentityIndexUpdated = null)
    {
        this.cacheDirectory = cacheDirectory;
        this.lifetime = lifetime;
        this.onIdentityIndexUpdated = onIdentityIndexUpdated;
        CleanupStaleTempFiles();
    }

    // Reuse immutable local SongInfo/queue snapshots without taking the playlist
    // I/O lock or opening the player's files during a media refresh. On a miss,
    // schedule a coalesced background refresh of SongInfo so SongMid becomes
    // available even without opening the playlist window.
    public LyricsProvider.QqTrack WithCachedIdentity(LyricsProvider.QqTrack input)
    {
        var index = Volatile.Read(ref identityIndex);
        if (index is not null)
        {
            if (Volatile.Read(ref index.LastLookup) is { } lastIndex && lastIndex.Input == input)
            {
                if (lastIndex.Output.SongMid.Length > 0)
                {
                    return lastIndex.Output;
                }
            }
            else
            {
                var fromIndex = ResolveFromIdentityIndex(index, input);
                Volatile.Write(ref index.LastLookup, new(input, fromIndex));
                if (fromIndex.SongMid.Length > 0)
                {
                    return fromIndex;
                }
            }
        }

        var output = input;
        var snapshot = Volatile.Read(ref cached);
        if (snapshot is not null)
        {
            if (Volatile.Read(ref snapshot.LastLookup) is { } last && last.Input == input)
            {
                output = last.Output;
            }
            else
            {
                output = ResolveCachedIdentity(snapshot, input);
                Volatile.Write(ref snapshot.LastLookup, new(input, output));
            }
        }

        if (output.SongMid.Length == 0)
        {
            ScheduleIdentityIndexRefresh(immediate: index is null);
        }

        return output;
    }

    internal bool RefreshIdentityIndexSynchronously()
    {
        if (lifetime.IsCancellationRequested)
        {
            return false;
        }

        try
        {
            var path = LocateDatabase();
            if (path is null || !TryReadFileStamp(path, out var stamp))
            {
                return false;
            }

            var current = Volatile.Read(ref identityIndex);
            if (current is not null
                && current.Stamp == stamp
                && string.Equals(current.Path, path, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            IdentityIndex? loaded;
            lock (gate)
            {
                if (lifetime.IsCancellationRequested)
                {
                    return false;
                }

                current = Volatile.Read(ref identityIndex);
                if (current is not null
                    && current.Stamp == stamp
                    && string.Equals(current.Path, path, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                loaded = ReadIdentityIndexFile(path, stamp);
                if (loaded is not null)
                {
                    Volatile.Write(ref identityIndex, loaded);
                }
            }

            return loaded is not null;
        }
        catch
        {
            return false;
        }
    }

    private void ScheduleIdentityIndexRefresh(bool immediate)
    {
        if (lifetime.IsCancellationRequested)
        {
            return;
        }

        var now = Environment.TickCount64;
        if (!immediate && now < Volatile.Read(ref nextIdentityRefreshProbeTick))
        {
            return;
        }

        if (Interlocked.CompareExchange(ref identityRefreshInFlight, 1, 0) != 0)
        {
            return;
        }

        Volatile.Write(ref nextIdentityRefreshProbeTick, now + IdentityRefreshThrottleMs);
        _ = Task.Run(() =>
        {
            try
            {
                if (RefreshIdentityIndexSynchronously() && !lifetime.IsCancellationRequested)
                {
                    onIdentityIndexUpdated?.Invoke();
                }
            }
            catch
            {
            }
            finally
            {
                Volatile.Write(ref nextIdentityRefreshProbeTick, Environment.TickCount64 + IdentityRefreshThrottleMs);
                Interlocked.Exchange(ref identityRefreshInFlight, 0);
            }
        });
    }

    private static LyricsProvider.QqTrack ResolveFromIdentityIndex(IdentityIndex index, LyricsProvider.QqTrack input)
    {
        if (input.SongId > 0)
        {
            return index.BySongId.TryGetValue(input.SongId, out var rows)
                ? ResolveMatchedIdentity(rows, input)
                : input;
        }

        return ResolveMatchedIdentity(index.AllTracks, input);
    }

    private static LyricsProvider.QqTrack ResolveCachedIdentity(CachedQueue snapshot, LyricsProvider.QqTrack input) =>
        ResolveMatchedIdentity(
            snapshot.Items.Where(static item => item.Recording.HasValue).Select(static item => item.Recording!.Value),
            input);

    internal static LyricsProvider.QqTrack ResolveMatchedIdentity(IEnumerable<LyricsProvider.QqTrack> rows, LyricsProvider.QqTrack input)
    {
        LyricsProvider.QqTrack? match = null;
        foreach (var row in rows)
        {
            if (!QqTrackIdentityResolver.MatchesQueue(input, row)) continue;
            if (match is { } previous && previous.SongMid != row.SongMid) return input;
            match = row;
        }

        return match is { } found ? input with
        {
            SongMid = found.SongMid,
            Artist = found.Artist.Length > 0 ? found.Artist : input.Artist,
            Album = input.Album.Length == 0 ? found.Album : input.Album,
            Seconds = found.Seconds > 0 && (input.Seconds == 0
                || QqTrackMatcher.IsPreviewDuration(input.Seconds, found.Seconds)
                || QqTrackMatcher.IsWrappedDuration(input.Seconds, found.Seconds))
                ? found.Seconds : input.Seconds,
        } : input;
    }

    public PlaylistSnapshot? TryRead(long? currentSongId, string? currentTitle, string? currentArtist)
    {
        lock (gate)
        {
            try
            {
                var path = LocateDatabase();
                if (path is null)
                {
                    cached = null;
                    return null;
                }

                if (!TryReadFileStamp(path, out var stamp))
                {
                    return null;
                }

                if (cached is not { } hit || hit.Stamp != stamp || !string.Equals(hit.Path, path, StringComparison.OrdinalIgnoreCase))
                {
                    var items = ReadQueueFile(path, stamp.Length);
                    if (items is null)
                    {
                        cached = null;
                        cachedQueueSnapshot = null;
                        return null;
                    }

                    // Negative-cache empty queues for this exact file stamp so repeated polls
                    // don't re-decrypt and write/delete a temp SQLite snapshot on every call.
                    cached = new CachedQueue(stamp, path, items);
                    cachedQueueSnapshot = null;
                }

                var queue = cached.Items;
                if (queue.Count == 0)
                {
                    return null;
                }
                var index = FindIndex(
                    queue,
                    currentSongId is > 0 ? currentSongId.Value.ToString(CultureInfo.InvariantCulture) : null,
                    currentTitle,
                    currentArtist);

                if (cachedQueueSnapshot is not null
                    && cachedQueueSnapshotStamp == stamp
                    && cachedQueueSnapshotIndex == index)
                {
                    return cachedQueueSnapshot;
                }

                var snapshot = new PlaylistSnapshot
                {
                    PlaylistName = "QQ 音乐播放队列",
                    Items = queue.Select(item => new PlaylistItem(item.Id, item.Title, item.Artist)).ToList(),
                    CurrentIndex = index,
                };
                cachedQueueSnapshot = snapshot;
                cachedQueueSnapshotStamp = stamp;
                cachedQueueSnapshotIndex = index;
                return snapshot;
            }
            catch
            {
                cached = null;
                return null;
            }
        }
    }

    /// <summary>
    /// Lightweight zero-clone lookup of the current track's artist from the cached queue.
    /// </summary>
    public string? TryFindArtist(long? currentSongId, string? currentTitle, string? currentArtist)
    {
        lock (gate)
        {
            try
            {
                var path = LocateDatabase();
                if (path is null || !TryReadFileStamp(path, out var stamp))
                {
                    return null;
                }

                if (cached is not { } hit || hit.Stamp != stamp || !string.Equals(hit.Path, path, StringComparison.OrdinalIgnoreCase))
                {
                    var items = ReadQueueFile(path, stamp.Length);
                    if (items is null)
                    {
                        cached = null;
                        return null;
                    }

                    // Negative-cache empty queues for this exact file stamp so repeated polls
                    // don't re-decrypt and write/delete a temp SQLite snapshot on every call.
                    cached = new CachedQueue(stamp, path, items);
                }

                var queue = cached.Items;
                if (queue.Count == 0)
                {
                    return null;
                }
                var index = FindIndex(
                    queue,
                    currentSongId is > 0 ? currentSongId.Value.ToString(CultureInfo.InvariantCulture) : null,
                    currentTitle,
                    currentArtist);
                return index >= 0 && index < queue.Count ? queue[index].Artist : null;
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>
    /// Reads the account's own ("创建的歌单") and subscribed ("收藏的歌单")
    /// QQ Music categories. System categories have Cat_nUser 0 and are skipped.
    /// </summary>
    public UserPlaylistsSnapshot? TryReadUserPlaylists()
    {
        lock (gate)
        {
            try
            {
                var path = LocateDatabase();
                if (path is null)
                {
                    cachedUserPlaylists = null;
                    return null;
                }

                if (!TryReadFileStamp(path, out var stamp))
                {
                    return null;
                }

                var accountId = ResolveAccountId(path, stamp);
                if (accountId is null)
                {
                    cachedUserPlaylists = null;
                    // Return an explicit empty snapshot when the user is logged
                    // out or multi-account disambiguation failed, so the UI
                    // clears stale playlists from a previous account instead of
                    // treating it as a transient I/O error.
                    return new UserPlaylistsSnapshot();
                }

                if (cachedUserPlaylists is not { } hit
                    || hit.Stamp != stamp
                    || hit.AccountId != accountId.Value
                    || !string.Equals(hit.Path, path, StringComparison.OrdinalIgnoreCase))
                {
                    var lists = ReadUserPlaylistsFile(path, stamp.Length, accountId.Value);
                    if (lists is null)
                    {
                        cachedUserPlaylists = null;
                        cachedUserPlaylistsOutput = null;
                        return null;
                    }

                    cachedUserPlaylists = new CachedUserPlaylists(stamp, path, accountId.Value, lists);
                    cachedUserPlaylistsOutput = null;
                }

                if (cachedUserPlaylistsOutput is not null
                    && cachedUserPlaylistsOutputStamp == stamp
                    && cachedUserPlaylistsOutputAccountId == accountId.Value)
                {
                    return cachedUserPlaylistsOutput;
                }

                var result = new UserPlaylistsSnapshot
                {
                    Created = cachedUserPlaylists.Snapshot.Created.ToList(),
                    Subscribed = cachedUserPlaylists.Snapshot.Subscribed.ToList(),
                };
                cachedUserPlaylistsOutput = result;
                cachedUserPlaylistsOutputStamp = stamp;
                cachedUserPlaylistsOutputAccountId = accountId.Value;
                return result;
            }
            catch
            {
                cachedUserPlaylists = null;
                return null;
            }
        }
    }

    /// <summary>
    /// Reads the ordered tracks of one QQ Music user playlist.
    /// playlistId has the form "qqpl:{Cat_nID}".
    /// </summary>
    public PlaylistSnapshot? TryReadUserPlaylistTracks(
        string playlistId,
        string? fallbackName,
        long? currentSongId,
        string? currentTitle,
        string? currentArtist)
    {
        if (!playlistId.StartsWith("qqpl:", StringComparison.Ordinal)
            || !long.TryParse(
                playlistId.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out var catRowId)
            || catRowId <= 0)
        {
            return null;
        }

        lock (gate)
        {
            try
            {
                var path = LocateDatabase();
                if (path is null)
                {
                    return null;
                }

                if (!TryReadFileStamp(path, out var stamp))
                {
                    return null;
                }

                var accountId = ResolveAccountId(path, stamp);
                if (accountId is null)
                {
                    return null;
                }

                List<QueueItem>? items = null;
                List<PlaylistItem>? snapshotItems = null;
                if (cachedPlaylistTracks.TryGetValue(catRowId, out var cachedTracks)
                    && cachedTracks.Stamp == stamp
                    && cachedTracks.AccountId == accountId.Value
                    && string.Equals(cachedTracks.Path, path, StringComparison.OrdinalIgnoreCase))
                {
                    items = cachedTracks.Items;
                    snapshotItems = cachedTracks.SnapshotItems;
                }
                else
                {
                    items = WithDecodedDatabase(path, stamp.Length, "qq-playlist-", temp =>
                    {
                        var catRows = WindowsSqlite.ReadRows(
                            temp,
                            "SELECT COALESCE(Cat_textSongs, '') FROM Cat " +
                            $"WHERE Cat_nCatID = {catRowId.ToString(CultureInfo.InvariantCulture)} " +
                            $"AND Cat_nUser = {accountId.Value.ToString(CultureInfo.InvariantCulture)} LIMIT 1");
                        if (catRows.Count == 0 || catRows[0].Length == 0)
                        {
                            return null;
                        }

                        var localIds = ParseCommaSeparatedIds(catRows[0][0]);
                        return ResolveOrderedSongs(temp, localIds);
                    });

                    if (items is null)
                    {
                        cachedPlaylistTracks.Remove(catRowId);
                        return null;
                    }

                    if (cachedPlaylistTracks.Count >= 32)
                    {
                        cachedPlaylistTracks.Clear();
                    }

                    snapshotItems = items.Select(item => new PlaylistItem(item.Id, item.Title, item.Artist)).ToList();
                    cachedPlaylistTracks[catRowId] = new CachedPlaylistTracks(stamp, path, accountId.Value, items, snapshotItems);
                }

                if (items.Count == 0)
                {
                    return new PlaylistSnapshot
                    {
                        PlaylistName = string.IsNullOrWhiteSpace(fallbackName) ? "QQ 音乐歌单" : fallbackName,
                        Items = [],
                        CurrentIndex = -1,
                    };
                }

                return new PlaylistSnapshot
                {
                    PlaylistName = string.IsNullOrWhiteSpace(fallbackName) ? "QQ 音乐歌单" : fallbackName,
                    Items = snapshotItems,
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

    /// <summary>
    /// Finds the QQ user playlist whose ordered web song ids exactly match an
    /// array supplied by the UI. Used to issue /catplay for the right list
    /// before stepping to a clicked track.
    /// </summary>
    public long? TryFindUserPlaylistIdByTracks(IReadOnlyList<string> orderedSongIds)
    {
        if (orderedSongIds.Count < 2 || orderedSongIds.Any(id => id.Length == 0 || !id.All(char.IsAsciiDigit)))
        {
            return null;
        }

        lock (gate)
        {
            try
            {
                var path = LocateDatabase();
                if (path is null)
                {
                    return null;
                }

                if (!TryReadFileStamp(path, out var stamp))
                {
                    return null;
                }

                var accountId = ResolveAccountId(path, stamp);
                if (accountId is null)
                {
                    return null;
                }

                var found = WithDecodedDatabase(path, stamp.Length, "qq-match-", temp =>
                {
                    var catRows = WindowsSqlite.ReadRows(
                        temp,
                        "SELECT CAST(Cat_nCatID AS TEXT), COALESCE(Cat_textSongs, '') " +
                        "FROM Cat " +
                        $"WHERE Cat_nUser = {accountId.Value.ToString(CultureInfo.InvariantCulture)} " +
                        "AND Cat_nType IN (0, 1) ORDER BY Cat_nCatID");
                    var candidates = new List<(long CategoryId, List<long> LocalIds)>();
                    var uniqueLocalIds = new HashSet<long>();
                    foreach (var row in catRows)
                    {
                        if (row.Length < 2
                            || !long.TryParse(row[0].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var categoryId)
                            || categoryId <= 0)
                        {
                            continue;
                        }

                        var localIds = ParseCommaSeparatedIds(row[1]);
                        if (localIds.Count < orderedSongIds.Count)
                        {
                            continue;
                        }

                        candidates.Add((categoryId, localIds));
                        foreach (var lid in localIds)
                        {
                            uniqueLocalIds.Add(lid);
                        }
                    }

                    if (candidates.Count == 0)
                    {
                        return null;
                    }

                    var localToWeb = LoadWebIdMap(temp, uniqueLocalIds);
                    long? match = null;
                    foreach (var (categoryId, localIds) in candidates)
                    {
                        var sequence = new List<string>(localIds.Count);
                        foreach (var lid in localIds)
                        {
                            if (localToWeb.TryGetValue(lid, out var webId))
                            {
                                sequence.Add(webId);
                            }
                        }

                        if (sequence.Count != orderedSongIds.Count)
                        {
                            continue;
                        }

                        var equal = true;
                        for (var i = 0; i < sequence.Count; i++)
                        {
                            if (!string.Equals(sequence[i], orderedSongIds[i], StringComparison.Ordinal))
                            {
                                equal = false;
                                break;
                            }
                        }

                        if (!equal)
                        {
                            continue;
                        }

                        if (match is not null)
                        {
                            return null;
                        }

                        match = categoryId;
                    }

                    return match is null ? null : new PlaylistMatch(match.Value);
                });
                return found?.CategoryId;
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>
    /// QQ Music v21 writes the live account UIN to QQMusicServiceConfig.ini
    /// next to qmlist64.db. If that file is absent, accept the database's only
    /// user id (cached per file stamp so we do not re-decrypt every 2.5 s); if
    /// the config file exists with Uin=0 (logged out) or several accounts
    /// coexist, fail closed rather than mixing playlists from another account.
    /// </summary>
    private long? ResolveAccountId(string databasePath, FileStamp stamp)
    {
        var iniResult = TryReadCurrentAccountId(databasePath);
        if (iniResult.FileExists)
        {
            return iniResult.AccountId;
        }

        if (cachedSingleUser is { } hit
            && hit.Stamp == stamp
            && string.Equals(hit.Path, databasePath, StringComparison.OrdinalIgnoreCase))
        {
            return hit.AccountId;
        }

        var single = TryReadSingleCatUser(databasePath, stamp.Length);
        cachedSingleUser = new CachedSingleUser(stamp, databasePath, single);
        return single;
    }

    private (bool FileExists, long? AccountId) TryReadCurrentAccountId(string databasePath)
    {
        try
        {
            var directory = Path.GetDirectoryName(databasePath);
            if (string.IsNullOrWhiteSpace(directory))
            {
                return (false, null);
            }

            var configPath = Path.Combine(directory, "QQMusicServiceConfig.ini");
            if (!TryReadFileStamp(configPath, out var iniStamp))
            {
                cachedAccountIniPath = configPath;
                cachedAccountIniExists = false;
                cachedAccountIniValue = null;
                return (false, null);
            }

            if (cachedAccountIniExists
                && cachedAccountIniStamp == iniStamp
                && string.Equals(cachedAccountIniPath, configPath, StringComparison.OrdinalIgnoreCase))
            {
                return (true, cachedAccountIniValue);
            }

            byte[] bytes;
            using (var stream = new FileStream(
                       configPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (stream.Length is <= 0 or > 64 * 1024)
                {
                    cachedAccountIniPath = configPath;
                    cachedAccountIniStamp = iniStamp;
                    cachedAccountIniExists = true;
                    cachedAccountIniValue = null;
                    return (true, null);
                }

                bytes = new byte[(int)stream.Length];
                stream.ReadExactly(bytes);
            }

            long? parsed = null;
            foreach (var encoding in new[] { Encoding.UTF8, Encoding.Unicode })
            {
                var value = ParseAccountIni(bytes, encoding);
                if (value is not null)
                {
                    parsed = value;
                    break;
                }
            }

            cachedAccountIniPath = configPath;
            cachedAccountIniStamp = iniStamp;
            cachedAccountIniExists = true;
            cachedAccountIniValue = parsed;
            return (true, parsed);
        }
        catch
        {
            return (false, null);
        }
    }

    private static long? ParseAccountIni(byte[] bytes, Encoding encoding)
    {
        try
        {
            using var reader = new StreamReader(
                new MemoryStream(bytes, writable: false), encoding, detectEncodingFromByteOrderMarks: true);
            var inAccount = false;
            while (reader.ReadLine() is { } raw)
            {
                var line = raw.Trim();
                if (line.StartsWith('['))
                {
                    inAccount = line.Equals("[Account]", StringComparison.OrdinalIgnoreCase);
                    continue;
                }

                if (!inAccount)
                {
                    continue;
                }

                var separator = line.IndexOf('=');
                if (separator < 0
                    || !line[..separator].Trim().Equals("Uin", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (long.TryParse(
                        line[(separator + 1)..].Trim(),
                        NumberStyles.None,
                        CultureInfo.InvariantCulture,
                        out var uin)
                    && uin > 0)
                {
                    return uin;
                }
            }
        }
        catch
        {
        }

        return null;
    }

    private long? TryReadSingleCatUser(string path, long length)
    {
        var found = WithDecodedDatabase(path, length, "qq-account-", temp =>
        {
            var rows = WindowsSqlite.ReadRows(
                temp,
                "SELECT DISTINCT CAST(Cat_nUser AS TEXT) FROM Cat " +
                "WHERE Cat_nUser <> 0 AND Cat_nType IN (0, 1) LIMIT 2");
            return rows.Count == 1
                   && long.TryParse(rows[0][0].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                   && id > 0
                ? new AccountMatch(id)
                : null;
        });
        return found?.AccountId;
    }

    private string? LocateDatabase()
    {
        if (cachedDbPath is not null && File.Exists(cachedDbPath))
        {
            return cachedDbPath;
        }

        var overrideDirectory = Environment.GetEnvironmentVariable("MEDIA_CONTROL_QQMUSIC_DIR");
        if (!string.IsNullOrWhiteSpace(overrideDirectory))
        {
            var overridePath = Path.Combine(overrideDirectory, "qmlist64.db");
            if (File.Exists(overridePath))
            {
                cachedDbPath = overridePath;
                return overridePath;
            }
        }

        var path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Tencent",
            "QQMusic",
            "qmlist64.db");
        if (File.Exists(path))
        {
            cachedDbPath = path;
            return path;
        }

        cachedDbPath = null;
        return null;
    }

    private IdentityIndex? ReadIdentityIndexFile(string path, FileStamp stamp)
    {
        return WithDecodedDatabase(path, stamp.Length, "qq-ident-", temp =>
        {
            List<string[]> rows;
            try
            {
                rows = WindowsSqlite.ReadRows(
                    temp,
                    "SELECT CAST(nWebID AS TEXT), COALESCE(wcsTitle, ''), COALESCE(wcsAuthor, ''), " +
                    "COALESCE(wcsAlbum, ''), CAST(nDuration AS TEXT), substr(wcsUrl, 1, 512), substr(wcsPublicInfo, 1, 2048) " +
                    "FROM SongInfo WHERE nWebID > 0");
            }
            catch (InvalidDataException)
            {
                // Older qmlist schemas without optional metadata columns still
                // produce an empty stamped index so we do not loop decoding.
                return new IdentityIndex(stamp, path, new Dictionary<long, List<LyricsProvider.QqTrack>>(), []);
            }

            var bySongId = new Dictionary<long, List<LyricsProvider.QqTrack>>();
            var allTracks = new List<LyricsProvider.QqTrack>(rows.Count);
            foreach (var row in rows)
            {
                if (row.Length < 7
                    || !long.TryParse(row[0].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var playbackId)
                    || playbackId <= 0)
                {
                    continue;
                }

                var title = row[1].Trim();
                if (title.Length == 0)
                {
                    continue;
                }

                var mid = QqTrackIdentityResolver.ReadMid(row[5], row[6]);
                if (mid.Length == 0)
                {
                    continue;
                }

                int.TryParse(row[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds);
                var track = new LyricsProvider.QqTrack(
                    playbackId,
                    title,
                    row[2].Trim(),
                    row[3].Trim(),
                    seconds is > 0 and <= 86400 ? seconds : 0)
                {
                    SongMid = mid,
                };
                if (!bySongId.TryGetValue(playbackId, out var bucket))
                {
                    bucket = new List<LyricsProvider.QqTrack>(1);
                    bySongId[playbackId] = bucket;
                }

                if (!bucket.Contains(track))
                {
                    bucket.Add(track);
                }

                allTracks.Add(track);
            }

            return new IdentityIndex(stamp, path, bySongId, allTracks);
        });
    }

    private List<QueueItem>? ReadQueueFile(string path, long length)
    {
        return WithDecodedDatabase(path, length, "qq-queue-", temp =>
        {
            // Prefer the system queue row (Cat_nUser = 0, Cat_nCatID = 985) so a
            // user-created playlist literally named "播放队列" cannot pollute it.
            var catRows = WindowsSqlite.ReadRows(temp, QueueCatSongsSqlBySystemId);
            if (catRows.Count == 0)
            {
                catRows = WindowsSqlite.ReadRows(temp, QueueCatSongsSqlBySystemName);
            }

            if (catRows.Count == 0)
            {
                catRows = WindowsSqlite.ReadRows(temp, QueueCatSongsSqlFallback);
            }

            if (catRows.Count == 0 || catRows[0].Length == 0)
            {
                return new List<QueueItem>();
            }

            var localIds = ParseCommaSeparatedIds(catRows[0][0]);
            return ResolveOrderedSongs(temp, localIds, includeIdentity: true);
        });
    }

    private UserPlaylistsSnapshot? ReadUserPlaylistsFile(string path, long length, long accountId)
    {
        return WithDecodedDatabase(path, length, "qq-users-", temp =>
        {
            var rows = WindowsSqlite.ReadRows(temp, BuildUserPlaylistsSql(accountId));
            var created = new List<UserPlaylistEntry>();
            var subscribed = new List<UserPlaylistEntry>();
            foreach (var row in rows)
            {
                if (row.Length < 5
                    || !long.TryParse(row[0].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var catRowId)
                    || catRowId <= 0)
                {
                    continue;
                }

                var name = row[1].Trim();
                if (name.Length == 0
                    || !int.TryParse(row[2].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var catType)
                    || catType is not (0 or 1))
                {
                    continue;
                }

                var trackCount = CountCommaSeparatedIds(row[4]);
                var liked = name is "我喜欢" or "我喜歡" or "我喜欢的音乐" or "我喜歡的音樂";
                var entry = new UserPlaylistEntry(
                    "qqpl:" + catRowId.ToString(CultureInfo.InvariantCulture),
                    name,
                    row[3].Trim(),
                    string.Empty,
                    trackCount,
                    catType == 0,
                    IsPrivate: false,
                    liked);
                (catType == 0 ? created : subscribed).Add(
                    NativePlaylistCoverCache.Resolve(entry, cacheDirectory));
            }

            return new UserPlaylistsSnapshot { Created = created, Subscribed = subscribed };
        });
    }

    private void CleanupStaleTempFiles()
    {
        try
        {
            if (!Directory.Exists(cacheDirectory))
            {
                return;
            }

            foreach (var file in Directory.EnumerateFiles(cacheDirectory, "qq-*.sqlite"))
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

    private static List<long> ParseCommaSeparatedIds(string raw)
    {
        var ids = new List<long>();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return ids;
        }

        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (long.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                && value > 0)
            {
                ids.Add(value);
            }
        }

        return ids;
    }

    private static int CountCommaSeparatedIds(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return 0;
        }

        var count = 0;
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (long.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                && value > 0)
            {
                count++;
            }
        }

        return count;
    }

    private static List<QueueItem> ResolveOrderedSongs(string databasePath, IReadOnlyList<long> orderedLocalIds, bool includeIdentity = false)
    {
        var items = new List<QueueItem>();
        if (orderedLocalIds.Count == 0)
        {
            return items;
        }

        var distinct = orderedLocalIds.Distinct().ToList();
        var map = new Dictionary<long, QueueItem>(distinct.Count);
        const int batchSize = 500;
        for (var offset = 0; offset < distinct.Count; offset += batchSize)
        {
            var count = Math.Min(batchSize, distinct.Count - offset);
            var inList = string.Join(
                ",",
                distinct.Skip(offset).Take(count).Select(id => id.ToString(CultureInfo.InvariantCulture)));
            const string columns = "SELECT CAST(dwSigID AS TEXT), CAST(nWebID AS TEXT), COALESCE(wcsTitle, ''), COALESCE(wcsAuthor, '')";
            var filter = $" FROM SongInfo WHERE dwSigID IN ({inList}) AND nWebID > 0";
            List<string[]> rows;
            try
            {
                var extra = includeIdentity
                    ? ", COALESCE(wcsAlbum,''), CAST(nDuration AS TEXT), substr(wcsUrl,1,512), substr(wcsPublicInfo,1,2048)"
                    : "";
                rows = WindowsSqlite.ReadRows(databasePath, columns + extra + filter);
            }
            catch (InvalidDataException) when (includeIdentity)
            {
                // Earlier queue schemas do not have all optional metadata fields.
                includeIdentity = false;
                rows = WindowsSqlite.ReadRows(databasePath, columns + filter);
            }
            foreach (var row in rows)
            {
                if (row.Length < 4
                    || !long.TryParse(row[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sigId))
                {
                    continue;
                }

                var webId = row[1].Trim();
                var title = row[2].Trim();
                if (webId.Length == 0 || webId.Any(character => !char.IsDigit(character)) || title.Length == 0)
                {
                    continue;
                }

                var item = new QueueItem(webId, title, row[3].Trim());
                if (row.Length >= 8 && long.TryParse(webId, out var playbackId))
                {
                    var mid = QqTrackIdentityResolver.ReadMid(row[6], row[7]);
                    if (mid.Length > 0)
                    {
                        int.TryParse(row[5], out var seconds);
                        item = item with { Recording = new LyricsProvider.QqTrack(playbackId, title, item.Artist,
                            row[4].Trim(), seconds is > 0 and <= 86400 ? seconds : 0) { SongMid = mid } };
                    }
                }
                map[sigId] = item;
            }
        }

        foreach (var localId in orderedLocalIds)
        {
            if (map.TryGetValue(localId, out var item))
            {
                items.Add(item);
            }
        }

        return items;
    }

    private static Dictionary<long, string> LoadWebIdMap(string databasePath, IReadOnlyCollection<long> distinctLocalIds)
    {
        var map = new Dictionary<long, string>(distinctLocalIds.Count);
        if (distinctLocalIds.Count == 0)
        {
            return map;
        }

        var list = distinctLocalIds.ToList();
        const int batchSize = 500;
        for (var offset = 0; offset < list.Count; offset += batchSize)
        {
            var count = Math.Min(batchSize, list.Count - offset);
            var inList = string.Join(
                ",",
                list.Skip(offset).Take(count).Select(id => id.ToString(CultureInfo.InvariantCulture)));
            var rows = WindowsSqlite.ReadRows(
                databasePath,
                $"SELECT CAST(dwSigID AS TEXT), CAST(nWebID AS TEXT) FROM SongInfo WHERE dwSigID IN ({inList}) AND nWebID > 0");
            foreach (var row in rows)
            {
                if (row.Length < 2
                    || !long.TryParse(row[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sigId))
                {
                    continue;
                }

                var webId = row[1].Trim();
                if (webId.Length > 0 && webId.All(char.IsDigit))
                {
                    map[sigId] = webId;
                }
            }
        }

        return map;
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

        bytes = new byte[(int)actualLength];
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

    private static int FindIndex(
        IReadOnlyList<QueueItem> items,
        string? currentId,
        string? currentTitle,
        string? currentArtist)
    {
        if (!string.IsNullOrWhiteSpace(currentId))
        {
            for (var i = 0; i < items.Count; i++)
            {
                if (string.Equals(items[i].Id, currentId, StringComparison.Ordinal))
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

    private static bool TryDecode(byte[] snapshot)
    {
        if (snapshot.AsSpan().StartsWith("SQLite format 3\0"u8))
        {
            return true;
        }

        for (var pageSize = 512; pageSize <= 65_536 && pageSize <= snapshot.Length; pageSize *= 2)
        {
            if (snapshot.Length % pageSize != 0)
            {
                continue;
            }

            var firstPage = snapshot.AsSpan(0, pageSize).ToArray();
            try
            {
                DecodePage(firstPage);
                if (!firstPage.AsSpan().StartsWith("SQLite format 3\0"u8))
                {
                    continue;
                }

                var headerPageSize = BinaryPrimitives.ReadUInt16BigEndian(firstPage.AsSpan(16));
                if ((headerPageSize == 1 ? 65_536 : headerPageSize) != pageSize)
                {
                    continue;
                }

                firstPage.CopyTo(snapshot, 0);
                for (var offset = pageSize; offset < snapshot.Length; offset += pageSize)
                {
                    DecodePage(snapshot.AsSpan(offset, pageSize));
                }

                return true;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(firstPage);
            }
        }

        return false;
    }

    private static void DecodePage(Span<byte> page)
    {
        var words = MemoryMarshal.Cast<byte, uint>(page);
        var key = FormatKey;
        const uint roundDelta = 0x9E3779B9;
        var sum = unchecked((uint)(6 + 52 / words.Length) * roundDelta);
        var next = words[0];
        while (sum != 0)
        {
            var selector = (int)((sum >> 2) & 3);
            for (var index = words.Length - 1; index >= 0; index--)
            {
                var previous = words[index == 0 ? words.Length - 1 : index - 1];
                var mix = unchecked(((previous >> 5 ^ next << 2) + (next >> 3 ^ previous << 4)) ^
                    ((sum ^ next) + (key[(index & 3) ^ selector] ^ previous)));
                next = words[index] = unchecked(words[index] - mix);
            }

            sum = unchecked(sum - roundDelta);
        }
    }

    private const string QueueCatSongsSqlBySystemId =
        "SELECT COALESCE(Cat_textSongs, '') FROM Cat WHERE Cat_nCatID = 985 AND Cat_nUser = 0 LIMIT 1";

    private const string QueueCatSongsSqlBySystemName =
        "SELECT COALESCE(Cat_textSongs, '') FROM Cat WHERE Cat_strCatName = '播放队列' AND Cat_nUser = 0 LIMIT 1";

    private const string QueueCatSongsSqlFallback =
        "SELECT COALESCE(Cat_textSongs, '') FROM Cat WHERE Cat_nCatID = 985 OR Cat_strCatName = '播放队列' ORDER BY Cat_nUser ASC LIMIT 1";

    private static string BuildUserPlaylistsSql(long accountId) => $"""
        SELECT CAST(Cat_nCatID AS TEXT), Cat_strCatName, CAST(COALESCE(Cat_nType, 0) AS TEXT),
               COALESCE(Cat_strAlbumPicUrl, ''), COALESCE(Cat_textSongs, '')
        FROM Cat
        WHERE Cat_nUser = {accountId.ToString(CultureInfo.InvariantCulture)} AND Cat_nType IN (0, 1)
        ORDER BY Cat_nIndex, Cat_nID
        """;

    private sealed record QueueItem(string Id, string Title, string Artist)
    {
        public LyricsProvider.QqTrack? Recording { get; init; }
    }

    private sealed record IdentityLookup(LyricsProvider.QqTrack Input, LyricsProvider.QqTrack Output);

    private sealed record CachedQueue(FileStamp Stamp, string Path, List<QueueItem> Items)
    {
        public IdentityLookup? LastLookup;
    }

    private sealed record IdentityIndex(
        FileStamp Stamp,
        string Path,
        Dictionary<long, List<LyricsProvider.QqTrack>> BySongId,
        List<LyricsProvider.QqTrack> AllTracks)
    {
        public IdentityLookup? LastLookup;
    }

    private sealed record CachedUserPlaylists(FileStamp Stamp, string Path, long AccountId, UserPlaylistsSnapshot Snapshot);

    private sealed record CachedSingleUser(FileStamp Stamp, string Path, long? AccountId);

    private sealed record PlaylistMatch(long CategoryId);

    private sealed record AccountMatch(long AccountId);

    private static bool TryReadFileStamp(string path, out FileStamp stamp)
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

            Span<byte> head = stackalloc byte[256];
            var read = stream.Read(head);
            var headerHash = ComputeFnv1a64(head[..read]);
            var modifiedUtc = File.GetLastWriteTimeUtc(path);

            stamp = new FileStamp(modifiedUtc, length, headerHash);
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

    private readonly record struct FileStamp(
        DateTime ModifiedUtc,
        long Length,
        ulong HeaderHash);
}
