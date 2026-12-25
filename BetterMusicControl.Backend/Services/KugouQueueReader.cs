using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using BetterMusicControl.Core;

namespace BetterMusicControl.Services;

/// <summary>
/// KuGou persists the live ordered play queue in KGMusicV3.db's
/// PlayQueueAssistItem_* table. The database is paged AES/CTR-style encrypted;
/// this reader decodes only a temporary copy, then queries it with Windows'
/// built-in SQLite. The active song identity still comes from process memory,
/// which lets the queue highlight follow in-memory seeks and track changes.
///
/// Decoding format is adapted from TaskbarLyrics' KugouPlaylistDatabase
/// (MIT, Copyright (c) 2026 anync).
/// </summary>
internal sealed class KugouQueueReader
{
    private const int MaximumDatabaseBytes = 128 * 1024 * 1024;
    private static ReadOnlySpan<byte> SqliteHeader => "SQLite format 3\0"u8;
    private static ReadOnlySpan<byte> FormatHeader => [0, 64, 32, 32];
    private static ReadOnlySpan<byte> FormatKey =>
        [0x1D, 0x61, 0x31, 0x45, 0xB2, 0x47, 0xBF, 0x7F, 0x3D, 0x18, 0x96, 0x72, 0x14, 0x4F, 0xE4, 0xBF];

    private readonly string cacheDirectory;
    private readonly object gate = new();
    private CachedQueue? cached;
    private CachedUserPlaylists? cachedUserPlaylists;

    public KugouQueueReader(string cacheDirectory)
    {
        this.cacheDirectory = cacheDirectory;
        CleanupStaleTempFiles();
    }

    public PlaylistSnapshot? TryRead(uint? currentSongId, string? currentTitle, string? currentArtist)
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

                var info = new FileInfo(path);
                if (!info.Exists || info.Length is < 4096 or > MaximumDatabaseBytes)
                {
                    return null;
                }

                var stamp = new FileStamp(info.LastWriteTimeUtc, info.Length);
                var currentSongText = currentSongId is > 0
                    ? currentSongId.Value.ToString(CultureInfo.InvariantCulture)
                    : null;
                if (cached is not { } hit
                    || hit.Stamp != stamp
                    || !string.Equals(hit.Path, path, StringComparison.OrdinalIgnoreCase))
                {
                    var items = ReadQueueFile(path, info.Length, currentSongText);
                    if (items is null || items.Count == 0)
                    {
                        cached = null;
                        return null;
                    }

                    cached = new CachedQueue(stamp, path, items);
                }

                var queue = cached.Items;
                var index = FindIndex(queue, currentSongText, currentTitle, currentArtist);

                return new PlaylistSnapshot
                {
                    PlaylistName = "酷狗音乐播放队列",
                    Items = queue.Select(item =>
                        new PlaylistItem(item.Id, item.Title, item.Artist)).ToList(),
                    CurrentIndex = index,
                };
            }
            catch
            {
                cached = null;
                return null;
            }
        }
    }

    /// <summary>
    /// Reads the current account's KuGou playlists from playlistV3.db's
    /// CloudListTable. OwnerUserID equal to UserID is treated as a created
    /// playlist; other owners are subscribed lists.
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

                var info = new FileInfo(path);
                if (!info.Exists || info.Length is < 4096 or > MaximumDatabaseBytes)
                {
                    return null;
                }

                var stamp = new FileStamp(info.LastWriteTimeUtc, info.Length);
                var accountId = TryReadCurrentAccountId(path);
                if (accountId is null)
                {
                    cachedUserPlaylists = null;
                    return new UserPlaylistsSnapshot();
                }

                if (cachedUserPlaylists is not { } hit
                    || hit.Stamp != stamp
                    || hit.AccountId != accountId.Value
                    || !string.Equals(hit.Path, path, StringComparison.OrdinalIgnoreCase))
                {
                    var lists = ReadUserPlaylistsFile(path, info.Length, accountId.Value);
                    if (lists is null)
                    {
                        cachedUserPlaylists = null;
                        return null;
                    }

                    cachedUserPlaylists = new CachedUserPlaylists(stamp, path, accountId.Value, lists);
                }

                return new UserPlaylistsSnapshot
                {
                    Created = cachedUserPlaylists.Snapshot.Created.ToList(),
                    Subscribed = cachedUserPlaylists.Snapshot.Subscribed.ToList(),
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
    /// Reads the ordered tracks of one KuGou playlist. playlistId has the form
    /// "kgpl:{CloudListID}", and tracks are read from CloudList_{CloudListID}.
    /// </summary>
    public PlaylistSnapshot? TryReadUserPlaylistTracks(
        string playlistId,
        string? fallbackName,
        uint? currentSongId,
        string? currentTitle,
        string? currentArtist)
    {
        if (!playlistId.StartsWith("kgpl:", StringComparison.Ordinal)
            || !long.TryParse(
                playlistId.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out var playlistRowId)
            || playlistRowId <= 0)
        {
            return null;
        }

        lock (gate)
        {
            try
            {
                var path = LocatePlaylistDatabase();
                if (path is null)
                {
                    return null;
                }

                var info = new FileInfo(path);
                if (!info.Exists || info.Length is < 4096 or > MaximumDatabaseBytes)
                {
                    return null;
                }

                var accountId = TryReadCurrentAccountId(path);
                if (accountId is null)
                {
                    return null;
                }

                return WithDecodedDatabase(path, info.Length, "kugou-playlist-", temp =>
                {
                    var owned = WindowsSqlite.ReadRows(
                        temp,
                        $"SELECT 1 FROM CloudListTable WHERE CloudListID = {playlistRowId.ToString(CultureInfo.InvariantCulture)} " +
                        $"AND UserID = {accountId.Value.ToString(CultureInfo.InvariantCulture)} LIMIT 1");
                    if (owned.Count == 0)
                    {
                        return null;
                    }

                    var table = "CloudList_" + playlistRowId.ToString(CultureInfo.InvariantCulture);
                    var exists = WindowsSqlite.ReadRows(
                        temp,
                        "SELECT 1 FROM sqlite_master WHERE type='table' AND name='" + table + "' LIMIT 1");
                    if (exists.Count == 0)
                    {
                        return new PlaylistSnapshot
                        {
                            PlaylistName = string.IsNullOrWhiteSpace(fallbackName) ? "酷狗音乐歌单" : fallbackName,
                            Items = [],
                            CurrentIndex = -1,
                        };
                    }

                    var rows = WindowsSqlite.ReadRows(
                        temp,
                        $"SELECT CAST(SortID AS TEXT), CAST(MixSongID AS TEXT), " +
                        "COALESCE(NULLIF(trim(SongName), ''), TitleName), COALESCE(Singer, '') " +
                        $"FROM \"{table}\" WHERE MixSongID > 0 ORDER BY SortID, rowid");
                    var items = ReadSongRows(rows, "kgup:");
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
                });
            }
            catch
            {
                return null;
            }
        }
    }

    private static string? LocateDatabase()
    {
        var overrideDirectory = Environment.GetEnvironmentVariable("MEDIA_CONTROL_KUGOU_DIR");
        if (!string.IsNullOrWhiteSpace(overrideDirectory))
        {
            var overridePath = Path.Combine(overrideDirectory, "KGMusicV3.db");
            if (File.Exists(overridePath))
            {
                return overridePath;
            }
        }

        var path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "KuGou8",
            "KGMusicV3.db");
        return File.Exists(path) ? path : null;
    }

    private static string? LocatePlaylistDatabase()
    {
        var overrideDirectory = Environment.GetEnvironmentVariable("MEDIA_CONTROL_KUGOU_DIR");
        if (!string.IsNullOrWhiteSpace(overrideDirectory))
        {
            var overridePath = Path.Combine(overrideDirectory, "playlistV3.db");
            if (File.Exists(overridePath))
            {
                return overridePath;
            }
        }

        var path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "KuGou8",
            "playlistV3.db");
        return File.Exists(path) ? path : null;
    }

    /// <summary>
    /// KuGou 20.1.x records the active account as [Collect] LastUserId in
    /// KuGou.ini next to playlistV3.db. Both UTF-16LE (the shipped format) and
    /// UTF-8 files are accepted; without a readable account the playlist list
    /// fails closed instead of showing another account's cached lists.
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

            byte[] bytes;
            using (var stream = new FileStream(
                       configPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (stream.Length is <= 0 or > 2 * 1024 * 1024)
                {
                    return null;
                }

                bytes = new byte[(int)stream.Length];
                stream.ReadExactly(bytes);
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

    private List<QueueItem>? ReadQueueFile(string path, long length, string? currentMixSongId)
    {
        return WithDecodedDatabase(path, length, "kugou-queue-", temp =>
        {
            var tableRows = WindowsSqlite.ReadRows(
                temp,
                "SELECT name FROM sqlite_master WHERE type='table' AND name GLOB 'PlayQueueAssistItem_*' ORDER BY name");
            if (tableRows.Count == 0)
            {
                return null;
            }

            List<QueueItem>? firstNonEmpty = null;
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

                var quoted = "\"" + table.Replace("\"", "\"\"") + "\"";
                var rows = WindowsSqlite.ReadRows(
                    temp,
                    $"SELECT CAST(SortID AS TEXT), CAST(MixSongID AS TEXT), " +
                    "COALESCE(NULLIF(trim(SongName), ''), TitleName), COALESCE(Singer, '') " +
                    $"FROM {quoted} WHERE MixSongID > 0 ORDER BY SortID, rowid");
                var items = ReadSongRows(rows, "kg:");
                if (items.Count == 0)
                {
                    continue;
                }

                firstNonEmpty ??= items;
                if (!string.IsNullOrWhiteSpace(currentMixSongId)
                    && items.Any(item => string.Equals(item.MixSongId, currentMixSongId, StringComparison.Ordinal)))
                {
                    return items;
                }
            }

            return firstNonEmpty;
        });
    }

    private UserPlaylistsSnapshot? ReadUserPlaylistsFile(string path, long length, long accountId)
    {
        return WithDecodedDatabase(path, length, "kugou-users-", temp =>
        {
            var rows = WindowsSqlite.ReadRows(temp, BuildUserPlaylistsSql(accountId));
            var created = new List<UserPlaylistEntry>();
            var subscribed = new List<UserPlaylistEntry>();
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

                int.TryParse(row[3].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var trackCount);
                long.TryParse(row[4].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var userId);
                long.TryParse(row[5].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var ownerUserId);
                var liked = name is "我喜欢" or "我喜歡";
                var entry = new UserPlaylistEntry(
                    "kgpl:" + cloudListId.ToString(CultureInfo.InvariantCulture),
                    name,
                    row[2].Trim(),
                    string.Empty,
                    Math.Max(0, trackCount),
                    ownerUserId == 0 || ownerUserId == userId,
                    row[6].Trim() is not ("" or "0") && !liked,
                    liked);
                (ownerUserId == 0 || ownerUserId == userId ? created : subscribed).Add(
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
            if (stream.Length != length || length > MaximumDatabaseBytes)
            {
                return null;
            }

            bytes = new byte[length];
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

    private static List<QueueItem> ReadSongRows(IReadOnlyList<string[]> rows, string idPrefix)
    {
        var items = new List<QueueItem>(rows.Count);
        foreach (var row in rows)
        {
            if (row.Length < 4)
            {
                continue;
            }

            var sortId = row[0].Trim();
            var mixSongId = row[1].Trim();
            var title = row[2].Trim();
            if (title.Length == 0
                || mixSongId.Length == 0
                || mixSongId.Any(character => !char.IsDigit(character)))
            {
                continue;
            }

            items.Add(new QueueItem(
                idPrefix + mixSongId + ":" + sortId,
                sortId,
                mixSongId,
                title,
                row[3].Trim()));
        }

        return items;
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

    private sealed record QueueItem(string Id, string SortId, string MixSongId, string Title, string Artist);

    private sealed record CachedQueue(FileStamp Stamp, string Path, List<QueueItem> Items);

    private sealed record CachedUserPlaylists(FileStamp Stamp, string Path, long AccountId, UserPlaylistsSnapshot Snapshot);

    private readonly record struct FileStamp(DateTime ModifiedUtc, long Length);
}
