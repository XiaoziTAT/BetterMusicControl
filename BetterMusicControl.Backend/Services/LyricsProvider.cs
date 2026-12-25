using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BetterMusicControl.Services;

/// <summary>
/// Fetches time-synced lyrics from NetEase's public lyric endpoints. Requests
/// are coalesced per track and run in the background; a network failure simply
/// leaves the UI showing the track title and artist.
/// </summary>
internal sealed class LyricsProvider : IDisposable
{
    private static readonly TimeSpan HttpSpacing = TimeSpan.FromMilliseconds(300);
    private const int MaxHttpResponseBytes = 2 * 1024 * 1024;

    private readonly HttpClient http = CreateHttpClient();
    private readonly SemaphoreSlim httpGate = new(1, 1);
    private readonly CancellationTokenSource disposeCts = new();
    private DateTime lastHttpAtUtc = DateTime.MinValue;
    private int disposed;

    private const string SearchEndpoint =
        "https://music.163.com/api/search/get?s={0}&type=1&limit=8&offset=0";
    private const string CloudSearchEndpoint =
        "https://music.163.com/api/cloudsearch/pc?s={0}&type=1&limit=8&offset=0";

    private static readonly Regex[] CreditLinePatterns =
    [
        new(@"^\s*(作词|作詞|作曲|编曲|編曲|制作人|製作人|制作|製作|监制|監製|混音|母带|母帶|录音|錄音|和声|和聲|配唱|演唱|原唱|出品|发行|發行|企划|企劃|统筹|統籌|策划|策劃|营销|營銷|版权|版權|词|詞|曲|编|編)\s*[:：]", RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"^\s*(lyrics?|lyricist|words?|music|composer|arranger|arrangement|producer|produced|mixing|mixed|mastering|mastered|recording|recorded|vocals?|performed|written|engineer(?:ed|ing)?|studio|op|sp|isrc)\b[^:：\r\n]{0,24}[:：]", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"^\s*(lyrics?|words?|music|composer|arranger|arrangement|producer|produced|mixing|mixed|mastering|mastered|recording|recorded|performed|written)\s+by\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
    ];

    private static readonly string[] NonVocalTitleTokens =
    [
        "off vocal", "off-vocal", "offvocal", "instrumental", "karaoke",
        "backing track", "inst.", "inst版", "纯音乐", "純音樂", "伴奏", "消音", "去人声", "去人聲",
    ];

    private readonly object gate = new();
    private readonly Dictionary<string, LyricTrack> cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TimeSpan> durations = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> fullArtists = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> loading = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> failedAt = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> requestVersions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> loadingSongIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> loadedSongIds = new(StringComparer.OrdinalIgnoreCase);

    public void Request(string? title, string? artist)
    {
        if (Volatile.Read(ref disposed) != 0 || string.IsNullOrWhiteSpace(title))
        {
            return;
        }

        var key = Key(title, artist);
        var version = 0;
        lock (gate)
        {
            if (loadingSongIds.ContainsKey(key) || cache.ContainsKey(key) || loading.Contains(key))
            {
                return;
            }

            if (failedAt.TryGetValue(key, out var failed)
                && DateTime.UtcNow - failed < TimeSpan.FromSeconds(30))
            {
                return;
            }

            version = NextRequestVersion(key);
            loading.Add(key);
        }

        _ = Task.Run(() => FetchAsync(key, title, artist ?? string.Empty, version));
    }

    public void RequestBySongId(string songId, string? title, string? artist)
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(title)
            || string.IsNullOrWhiteSpace(songId)
            || !songId.All(char.IsDigit))
        {
            Request(title, artist);
            return;
        }

        var key = Key(title, artist);
        lock (gate)
        {
            if (loadedSongIds.TryGetValue(key, out var loadedId) && loadedId == songId)
            {
                return;
            }

            if (loadingSongIds.TryGetValue(key, out var pendingId) && pendingId == songId)
            {
                return;
            }

            if (!loadingSongIds.ContainsKey(key)
                && failedAt.TryGetValue(key, out var failed)
                && DateTime.UtcNow - failed < TimeSpan.FromSeconds(30))
            {
                return;
            }

            loadingSongIds[key] = songId;
            var version = NextRequestVersion(key);
            _ = Task.Run(() => FetchBySongIdAsync(key, songId, title, artist ?? string.Empty, version));
        }
    }

    private int NextRequestVersion(string key)
    {
        requestVersions.TryGetValue(key, out var version);
        version++;
        requestVersions[key] = version;
        return version;
    }

    public readonly record struct LyricLineState(
        string Text,
        int LineIndex,
        TimeSpan StartTime,
        TimeSpan Duration,
        string NextText = "",
        int NextLineIndex = -1,
        TimeSpan NextStartTime = default,
        TimeSpan NextDuration = default);

    public string GetCurrentLine(string? title, string? artist, TimeSpan position) =>
        GetCurrentLineState(title, artist, position, TimeSpan.Zero).Text;

    public LyricLineState GetCurrentLineState(string? title, string? artist, TimeSpan position, TimeSpan trackDuration)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return new LyricLineState(string.Empty, -1, TimeSpan.Zero, TimeSpan.Zero);
        }

        var key = Key(title, artist);
        lock (gate)
        {
            return cache.TryGetValue(key, out var track)
                ? track.LineStateAt(position, trackDuration)
                : new LyricLineState(string.Empty, -1, TimeSpan.Zero, TimeSpan.Zero);
        }
    }

    public bool TryGetDuration(string? title, string? artist, out TimeSpan duration)
    {
        duration = default;
        if (string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        lock (gate)
        {
            return durations.TryGetValue(Key(title, artist), out duration)
                && duration > TimeSpan.Zero;
        }
    }

    public bool TryGetFullArtist(string? title, string? artist, out string fullArtist)
    {
        fullArtist = string.Empty;
        if (string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        lock (gate)
        {
            return fullArtists.TryGetValue(Key(title, artist), out fullArtist!)
                && !string.IsNullOrWhiteSpace(fullArtist);
        }
    }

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
            http.Dispose();
        }
        catch
        {
        }
    }

    private async Task<(LyricTrack? Track, TimeSpan? Duration, string? FullArtist)> SearchLyricsByMetadataAsync(
        string title,
        string artist,
        CancellationToken token)
    {
        LyricTrack? track = null;
        TimeSpan? metadataDuration = null;
        string? metadataFullArtist = null;
        var queries = new[]
        {
            title + " " + artist,
            title,
        };
        var candidates = new Dictionary<long, (int Score, bool ArtistMatch, int DurationMs, string ArtistsText)>();
        var anySearchAnswered = false;
        foreach (var rawQuery in queries)
        {
            var query = Uri.EscapeDataString(rawQuery.Trim());
            foreach (var template in new[] { SearchEndpoint, CloudSearchEndpoint })
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var searchUrl = string.Format(CultureInfo.InvariantCulture, template, query);
                    var json = await GetStringLimitedAsync(searchUrl, token).ConfigureAwait(false);
                    anySearchAnswered = true;
                    var parsed = PickSongs(json, title, artist);
                    if (parsed.Count == 0)
                    {
                        continue;
                    }

                    foreach (var (songId, score, artistMatch, durationMs, artistsText) in parsed.Take(10))
                    {
                        if (!candidates.TryGetValue(songId, out var existing)
                            || (artistMatch && !existing.ArtistMatch)
                            || (artistMatch == existing.ArtistMatch && score > existing.Score))
                        {
                            candidates[songId] = (score, artistMatch, durationMs, artistsText);
                        }
                    }

                    break;
                }
                catch (Exception)
                {
                    if (token.IsCancellationRequested)
                    {
                        throw;
                    }
                }
            }
        }

        // Try all artist-matched songs (from both search variants) before
        // title-only covers. NetEase often returns unrelated covers first
        // for a long "title + artist" query.
        var ordered = candidates
            .OrderByDescending(item => item.Value.ArtistMatch)
            .ThenByDescending(item => item.Value.Score)
            .ThenBy(item => item.Key)
            .ToList();
        var exactArtistEntry = ordered.FirstOrDefault(item =>
            item.Value.ArtistMatch && item.Value.Score >= 135 && !string.IsNullOrWhiteSpace(item.Value.ArtistsText));
        if (!string.IsNullOrWhiteSpace(exactArtistEntry.Value.ArtistsText))
        {
            metadataFullArtist = exactArtistEntry.Value.ArtistsText;
        }

        var durationEntry = ordered.FirstOrDefault(item => item.Value.ArtistMatch && item.Value.DurationMs > 0);
        if (durationEntry.Value.DurationMs <= 0)
        {
            durationEntry = ordered.FirstOrDefault(item => item.Value.DurationMs > 0);
        }

        if (durationEntry.Value.DurationMs > 0)
        {
            metadataDuration = TimeSpan.FromMilliseconds(durationEntry.Value.DurationMs);
        }

        var anyLyricAnswered = false;
        if (LooksNonVocal(title))
        {
            return (LyricTrack.Empty, metadataDuration, metadataFullArtist);
        }

        foreach (var (songId, meta) in ordered.Take(14))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var lyricUrl = $"https://music.163.com/api/song/lyric?id={songId}&lv=-1&kv=-1&tv=-1";
                var lyricJson = await GetStringLimitedAsync(lyricUrl, token).ConfigureAwait(false);
                using var document = JsonDocument.Parse(lyricJson);
                anyLyricAnswered = true;
                var rawLrc = document.RootElement.TryGetProperty("lrc", out var lrc)
                    && lrc.TryGetProperty("lyric", out var text)
                    ? text.GetString() ?? string.Empty
                    : string.Empty;

                if (IsInstrumentalLyricResponse(document.RootElement, rawLrc))
                {
                    // If an exact title+artist match is explicitly marked instrumental/pure music,
                    // stop immediately instead of grabbing fan-written lyrics from unrelated remixes.
                    if (meta.ArtistMatch && meta.Score >= 130)
                    {
                        track = LyricTrack.Empty;
                        break;
                    }

                    continue;
                }

                if (rawLrc.Length > 0)
                {
                    track = ParseLrc(rawLrc);
                    if (track.LineCount > 0)
                    {
                        if (meta.ArtistMatch && meta.Score >= 135 && !string.IsNullOrWhiteSpace(meta.ArtistsText))
                        {
                            metadataFullArtist = meta.ArtistsText;
                        }

                        break;
                    }
                }
            }
            catch (Exception)
            {
                if (token.IsCancellationRequested)
                {
                    throw;
                }
            }
        }

        if (track is null && ((ordered.Count == 0 && anySearchAnswered) || anyLyricAnswered))
        {
            track = LyricTrack.Empty;
        }

        return (track, metadataDuration, metadataFullArtist);
    }

    private async Task FetchAsync(string key, string title, string artist, int version)
    {
        LyricTrack? track = null;
        TimeSpan? metadataDuration = null;
        string? metadataFullArtist = null;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, disposeCts.Token);
            (track, metadataDuration, metadataFullArtist) = await SearchLyricsByMetadataAsync(title, artist, linked.Token).ConfigureAwait(false);
        }
        catch
        {
        }
        finally
        {
            lock (gate)
            {
                loading.Remove(key);
                if (Volatile.Read(ref disposed) == 0
                    && requestVersions.TryGetValue(key, out var currentVersion)
                    && currentVersion == version)
                {
                    if (metadataDuration is { } resolvedDuration)
                    {
                        if (durations.Count >= 64)
                        {
                            durations.Clear();
                        }

                        durations[key] = resolvedDuration;
                    }

                    if (!string.IsNullOrWhiteSpace(metadataFullArtist))
                    {
                        if (fullArtists.Count >= 64)
                        {
                            fullArtists.Clear();
                        }

                        fullArtists[key] = metadataFullArtist;
                    }

                    if (track != null)
                    {
                        if (cache.Count >= 64)
                        {
                            cache.Clear();
                            loadedSongIds.Clear();
                        }

                        cache[key] = track;
                        failedAt.Remove(key);
                    }
                    else
                    {
                        failedAt[key] = DateTime.UtcNow;
                    }
                }
            }
        }
    }

    private async Task FetchBySongIdAsync(
        string key,
        string songId,
        string title,
        string artist,
        int version)
    {
        LyricTrack? track = null;
        TimeSpan? metadataDuration = null;
        string? metadataFullArtist = null;
        var lyricEndpointAnswered = false;
        var confirmedInstrumental = LooksNonVocal(title);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, disposeCts.Token);
            var token = linked.Token;
            if (confirmedInstrumental)
            {
                track = LyricTrack.Empty;
                lyricEndpointAnswered = true;
            }
            else
            {
                try
                {
                    var lyricUrl = $"https://music.163.com/api/song/lyric?id={songId}&lv=-1&kv=-1&tv=-1";
                    var lyricJson = await GetStringLimitedAsync(lyricUrl, token).ConfigureAwait(false);
                    using var document = JsonDocument.Parse(lyricJson);
                    lyricEndpointAnswered = true;
                    var rawLrc = document.RootElement.TryGetProperty("lrc", out var lrc)
                        && lrc.TryGetProperty("lyric", out var text)
                        ? text.GetString() ?? string.Empty
                        : string.Empty;

                    if (IsInstrumentalLyricResponse(document.RootElement, rawLrc))
                    {
                        confirmedInstrumental = true;
                        track = LyricTrack.Empty;
                    }
                    else if (rawLrc.Length > 0)
                    {
                        track = ParseLrc(rawLrc);
                        if (track.LineCount == 0)
                        {
                            // Exact songId returned an LRC containing only credits/non-sung metadata.
                            confirmedInstrumental = true;
                        }
                    }
                }
                catch (Exception)
                {
                    if (token.IsCancellationRequested)
                    {
                        throw;
                    }
                }
            }

            try
            {
                var detailUrl = $"https://music.163.com/api/song/detail?ids=[{songId}]";
                var detailJson = await GetStringLimitedAsync(detailUrl, token).ConfigureAwait(false);
                using var detailDocument = JsonDocument.Parse(detailJson);
                if (detailDocument.RootElement.TryGetProperty("songs", out var songs)
                    && songs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var song in songs.EnumerateArray())
                    {
                        if (song.TryGetProperty("duration", out var durationElement)
                            && durationElement.ValueKind == JsonValueKind.Number
                            && durationElement.TryGetInt64(out var durationMs)
                            && durationMs > 0)
                        {
                            metadataDuration = TimeSpan.FromMilliseconds(durationMs);
                        }

                        var detailArtists = ReadArtistNames(song);
                        if (detailArtists.Count > 0)
                        {
                            metadataFullArtist = string.Join(" / ", detailArtists);
                        }

                        break;
                    }
                }
            }
            catch (Exception)
            {
                if (token.IsCancellationRequested)
                {
                    throw;
                }
            }

            // Only fall back to metadata search when this exact songId had no lyric
            // payload at all (e.g. Cloud Drive upload). Never search for a different
            // song's lyrics when NetEase explicitly marked this track instrumental.
            if (!confirmedInstrumental && track is not { LineCount: > 0 } && !token.IsCancellationRequested)
            {
                var fallback = await SearchLyricsByMetadataAsync(title, artist, token).ConfigureAwait(false);
                if (fallback.Track is { LineCount: > 0 })
                {
                    track = fallback.Track;
                }
                else if (track is null && (lyricEndpointAnswered || fallback.Track is not null))
                {
                    track = LyricTrack.Empty;
                }

                metadataDuration ??= fallback.Duration;
                if (string.IsNullOrWhiteSpace(metadataFullArtist))
                {
                    metadataFullArtist = fallback.FullArtist;
                }
            }
        }
        catch
        {
        }
        finally
        {
            lock (gate)
            {
                if (Volatile.Read(ref disposed) == 0
                    && requestVersions.TryGetValue(key, out var currentVersion)
                    && currentVersion == version)
                {
                    loadingSongIds.Remove(key);
                    if (metadataDuration is { } resolvedDuration)
                    {
                        if (durations.Count >= 64)
                        {
                            durations.Clear();
                        }

                        durations[key] = resolvedDuration;
                    }

                    if (!string.IsNullOrWhiteSpace(metadataFullArtist))
                    {
                        if (fullArtists.Count >= 64)
                        {
                            fullArtists.Clear();
                        }

                        fullArtists[key] = metadataFullArtist;
                    }

                    if (track is not null)
                    {
                        if (cache.Count >= 64)
                        {
                            cache.Clear();
                            loadedSongIds.Clear();
                        }

                        cache[key] = track;
                        loadedSongIds[key] = songId;
                        failedAt.Remove(key);
                    }
                    else
                    {
                        failedAt[key] = DateTime.UtcNow;
                    }
                }
            }
        }
    }

    private async Task<string> GetStringLimitedAsync(string url, CancellationToken token)
    {
        await httpGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var wait = HttpSpacing - (DateTime.UtcNow - lastHttpAtUtc);
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, token).ConfigureAwait(false);
            }

            using var response = await http.GetAsync(
                url,
                HttpCompletionOption.ResponseHeadersRead,
                token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is > MaxHttpResponseBytes)
            {
                throw new InvalidDataException("Lyrics response exceeded the size limit.");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            var total = 0;
            while (true)
            {
                var read = await stream.ReadAsync(chunk, token).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                total += read;
                if (total > MaxHttpResponseBytes)
                {
                    throw new InvalidDataException("Lyrics response exceeded the size limit.");
                }

                await buffer.WriteAsync(chunk.AsMemory(0, read), token).ConfigureAwait(false);
            }

            var text = DecodeResponseText(
                buffer.GetBuffer(),
                checked((int)buffer.Length),
                response.Content.Headers.ContentType?.CharSet);
            lastHttpAtUtc = DateTime.UtcNow;
            return text;
        }
        finally
        {
            httpGate.Release();
        }
    }

    private static string DecodeResponseText(byte[] bytes, int length, string? charset)
    {
        if (length <= 0)
        {
            return string.Empty;
        }

        Encoding encoding = Encoding.UTF8;
        if (!string.IsNullOrWhiteSpace(charset))
        {
            try
            {
                encoding = Encoding.GetEncoding(charset.Trim().Trim('"', '\''));
            }
            catch
            {
                // NetEase normally returns UTF-8. Ignore an unknown charset
                // instead of allowing one malformed header to drop lyrics.
            }
        }

        var text = encoding.GetString(bytes, 0, length);
        // A UTF-8 BOM before the first LRC timestamp would make that line fail
        // the '[' check and can look like a missing/garbled lyric line.
        return text.TrimStart('\uFEFF');
    }

    private static List<string> ReadArtistNames(JsonElement song)
    {
        var artistNames = new List<string>();
        var artistArray = song.TryGetProperty("artists", out var legacyArtists)
            ? legacyArtists
            : song.TryGetProperty("ar", out var cloudArtists) ? cloudArtists : default;
        if (artistArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in artistArray.EnumerateArray())
            {
                if (item.TryGetProperty("name", out var artistName))
                {
                    var nameText = artistName.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(nameText))
                    {
                        artistNames.Add(nameText);
                    }
                }
            }
        }

        return artistNames;
    }

    private static List<(long Id, int Score, bool ArtistMatch, int DurationMs, string ArtistsText)> PickSongs(string json, string title, string artist)
    {
        var resultItems = new List<(long Id, int Score, bool ArtistMatch, int DurationMs, string ArtistsText)>();
        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("result", out var resultElement)
                || !resultElement.TryGetProperty("songs", out var songs)
                || songs.ValueKind != JsonValueKind.Array)
            {
                return resultItems;
            }

            var normalizedTitle = Normalize(title);
            foreach (var song in songs.EnumerateArray())
            {
                if (!song.TryGetProperty("id", out var idElement))
                {
                    continue;
                }

                var id = idElement.GetInt64();
                var name = song.TryGetProperty("name", out var nameElement)
                    ? nameElement.GetString() ?? string.Empty
                    : string.Empty;
                var artistNames = ReadArtistNames(song);

                long durationMs = 0;
                if (song.TryGetProperty("duration", out var legacyDuration))
                {
                    durationMs = legacyDuration.ValueKind == JsonValueKind.Number ? legacyDuration.GetInt64() : 0;
                }
                else if (song.TryGetProperty("dt", out var cloudDuration))
                {
                    durationMs = cloudDuration.ValueKind == JsonValueKind.Number ? cloudDuration.GetInt64() : 0;
                }

                var candidateTitle = Normalize(name);
                var titleMatches = normalizedTitle.Length > 0
                    && candidateTitle.Length > 0
                    && (candidateTitle == normalizedTitle
                        || candidateTitle.Contains(normalizedTitle, StringComparison.Ordinal)
                        || normalizedTitle.Contains(candidateTitle, StringComparison.Ordinal));
                if (!titleMatches)
                {
                    // A same-artist unrelated song is not a lyric match. Without
                    // this guard the fallback query accepted e.g. "Bunny Jump"
                    // for "PONPONPON (gigaP arrange ver)" merely because both
                    // were by Hanser.
                    continue;
                }

                var score = Score(normalizedTitle, artist, candidateTitle, artistNames);
                if (!LooksNonVocal(title) && LooksNonVocal(name))
                {
                    // An instrumental/off-vocal version found by the same
                    // title+artist is only a last-resort candidate. Its LRC
                    // usually contains just "作词/作曲/编曲" metadata.
                    score -= 70;
                }

                if (score >= 30)
                {
                    resultItems.Add((
                        id,
                        score,
                        ArtistsMatch(artist, artistNames),
                        (int)Math.Clamp(durationMs, 0, int.MaxValue),
                        artistNames.Count > 0 ? string.Join(" / ", artistNames) : string.Empty));
                }
            }
        }
        catch
        {
        }

        return resultItems.OrderByDescending(item => item.Score).ThenBy(item => item.Id).ToList();
    }

    private static int Score(string title, string artist, string candidateTitle, IReadOnlyList<string> candidateArtists)
    {
        var score = 0;
        if (title.Length > 0 && candidateTitle.Length > 0)
        {
            if (title == candidateTitle)
            {
                score += 100;
            }
            else if (candidateTitle.Contains(title, StringComparison.Ordinal)
                     || title.Contains(candidateTitle, StringComparison.Ordinal))
            {
                score += 50;
            }
        }

        if (ArtistsMatch(artist, candidateArtists))
        {
            score += 35;
        }

        return score;
    }

    private static bool IsInstrumentalLyricResponse(JsonElement root, string rawLrc)
    {
        if (root.TryGetProperty("pureMusic", out var pureMusic) && pureMusic.ValueKind == JsonValueKind.True)
        {
            return true;
        }

        if (root.TryGetProperty("nolyric", out var noLyric) && noLyric.ValueKind == JsonValueKind.True)
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(rawLrc)
            && (rawLrc.Contains("纯音乐，请欣赏", StringComparison.Ordinal)
                || rawLrc.Contains("纯音乐,请欣赏", StringComparison.Ordinal)
                || rawLrc.Contains("纯音乐，请鉴赏", StringComparison.Ordinal)
                || rawLrc.Contains("没有填词", StringComparison.Ordinal)))
        {
            return true;
        }

        return false;
    }

    private static LyricTrack ParseLrc(string lrc)
    {
        var entries = new List<(TimeSpan Time, string Text)>();
        var offsetMs = 0.0;
        foreach (var rawLine in lrc.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var position = 0;
            var timestamps = new List<TimeSpan>();
            while (position < line.Length && line[position] == '[')
            {
                var close = line.IndexOf(']', position + 1);
                if (close < 0)
                {
                    break;
                }

                var tag = line.AsSpan(position + 1, close - position - 1).Trim();
                if (TryParseTimestamp(tag, out var timestamp))
                {
                    timestamps.Add(timestamp);
                }
                else if (tag.StartsWith("offset:", StringComparison.OrdinalIgnoreCase)
                         && double.TryParse(
                             tag[7..].Trim(),
                             NumberStyles.Float,
                             CultureInfo.InvariantCulture,
                             out var parsedOffsetMs)
                         && double.IsFinite(parsedOffsetMs)
                         && Math.Abs(parsedOffsetMs) <= 60_000)
                {
                    offsetMs = parsedOffsetMs;
                }

                position = close + 1;
            }

            if (timestamps.Count == 0)
            {
                continue;
            }

            var text = line[position..].Trim();
            if (text.Length == 0)
            {
                continue;
            }

            if (text.Contains("纯音乐，请欣赏", StringComparison.Ordinal)
                || text.Contains("纯音乐,请欣赏", StringComparison.Ordinal)
                || text.Contains("暂无歌词", StringComparison.Ordinal))
            {
                continue;
            }

            if (IsCreditLine(text))
            {
                // Metadata lines are not sung lyrics. Ignoring them also lets
                // the candidate loop reject an Off Vocal version whose LRC has
                // only 作词/作曲/编曲 + 纯音乐.
                continue;
            }

            foreach (var timestamp in timestamps)
            {
                entries.Add((timestamp, text));
            }
        }

        if (Math.Abs(offsetMs) > 0.5 && entries.Count > 0)
        {
            // Standard LRC [offset:±ms]: positive shifts timestamps earlier,
            // negative shifts timestamps later.
            var shift = TimeSpan.FromMilliseconds(offsetMs);
            for (var i = 0; i < entries.Count; i++)
            {
                var adjusted = entries[i].Time - shift;
                if (adjusted < TimeSpan.Zero)
                {
                    adjusted = TimeSpan.Zero;
                }

                entries[i] = (adjusted, entries[i].Text);
            }
        }

        entries.Sort(static (left, right) => left.Time.CompareTo(right.Time));
        return entries.Count == 0 ? LyricTrack.Empty : new LyricTrack(entries);
    }

    private static bool TryParseTimestamp(ReadOnlySpan<char> tag, out TimeSpan timestamp)
    {
        timestamp = default;
        var text = tag.ToString().Replace(',', '.');
        var parts = text.Split(':');
        if (parts.Length is < 2 or > 3
            || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var firstPart)
            || firstPart < 0)
        {
            return false;
        }

        // Three-part tags are the standard hours form, including tags without
        // fractional seconds such as [01:02:03]. Older versions treated the
        // latter as a non-standard mm:ss:ff form and displayed it 61 minutes
        // early. The normal LRC format already uses two parts for mm:ss.xx.
        if (parts.Length == 3 && parts[2].Contains('.', StringComparison.Ordinal))
        {
            if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var mins)
                || mins is < 0 or >= 60
                || !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var secs)
                || !double.IsFinite(secs)
                || secs < 0
                || secs > 60)
            {
                return false;
            }

            try
            {
                timestamp = TimeSpan.FromHours(firstPart) + TimeSpan.FromMinutes(mins) + TimeSpan.FromSeconds(secs);
                return true;
            }
            catch
            {
                return false;
            }
        }

        if (parts.Length == 3)
        {
            if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes)
                || minutes is < 0 or >= 60
                || !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var hourSeconds)
                || !double.IsFinite(hourSeconds)
                || hourSeconds < 0
                || hourSeconds > 60)
            {
                return false;
            }

            try
            {
                timestamp = TimeSpan.FromHours(firstPart)
                    + TimeSpan.FromMinutes(minutes)
                    + TimeSpan.FromSeconds(hourSeconds);
                return true;
            }
            catch
            {
                return false;
            }
        }

        var secondsText = parts[1];
        if (!double.TryParse(secondsText, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            || !double.IsFinite(seconds)
            || seconds < 0
            || seconds > 60)
        {
            return false;
        }

        try
        {
            timestamp = TimeSpan.FromMinutes(firstPart) + TimeSpan.FromSeconds(seconds);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool ArtistsMatch(string stateArtist, IReadOnlyList<string> candidateArtists)
    {
        if (string.IsNullOrWhiteSpace(stateArtist) || candidateArtists.Count == 0)
        {
            return false;
        }

        var stateForms = ArtistForms(stateArtist);
        if (stateForms.Count == 0)
        {
            return false;
        }

        foreach (var candidate in candidateArtists)
        {
            foreach (var candidateForm in ArtistForms(candidate))
            {
                foreach (var form in stateForms)
                {
                    if (form.Contains(candidateForm, StringComparison.Ordinal)
                        || candidateForm.Contains(form, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static List<string> ArtistForms(string artist)
    {
        var forms = new List<string>();
        foreach (var part in artist.Split(
                     ['/', '&', ',', '、', ';', '，'],
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var stripped = Normalize(part);
            var full = Normalize(part, stripBrackets: false);
            if (stripped.Length >= 2)
            {
                forms.Add(stripped);
            }

            if (full.Length >= 2)
            {
                forms.Add(full);
            }
        }

        return forms;
    }

    private static string Normalize(string? value, bool stripBrackets = true)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length);
        var bracketDepth = 0;
        foreach (var character in value)
        {
            if (stripBrackets && character is '(' or '（' or '[' or '【')
            {
                bracketDepth++;
                continue;
            }

            if (stripBrackets && character is ')' or '）' or ']' or '】')
            {
                if (bracketDepth > 0)
                {
                    bracketDepth--;
                }

                continue;
            }

            if (bracketDepth > 0)
            {
                continue;
            }

            if (char.IsLetterOrDigit(character))
            {
                builder.Append(char.ToLowerInvariant(character));
            }
        }

        return builder.ToString();
    }

    private static bool IsCreditLine(string text)
    {
        foreach (var pattern in CreditLinePatterns)
        {
            if (pattern.IsMatch(text))
            {
                return true;
            }
        }

        return false;
    }

    private static bool LooksNonVocal(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        var lower = title.ToLowerInvariant();
        foreach (var token in NonVocalTitleTokens)
        {
            if (lower.Contains(token, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string Key(string title, string? artist) =>
        title.Trim().ToLowerInvariant() + "\u001f" + (artist ?? string.Empty).Trim().ToLowerInvariant();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120 Safari/537.36");
        client.DefaultRequestHeaders.Referrer = new Uri("https://music.163.com/");
        return client;
    }

    private sealed class LyricTrack
    {
        public static readonly LyricTrack Empty = new([]);

        private readonly TimeSpan[] times;
        private readonly string[] lines;

        public LyricTrack(IReadOnlyList<(TimeSpan Time, string Text)> entries)
        {
            times = new TimeSpan[entries.Count];
            lines = new string[entries.Count];
            for (var i = 0; i < entries.Count; i++)
            {
                times[i] = entries[i].Time;
                lines[i] = entries[i].Text;
            }
        }

        public int LineCount => times.Length;

        public LyricLineState LineStateAt(TimeSpan position, TimeSpan trackDuration)
        {
            if (times.Length == 0)
            {
                return new LyricLineState(string.Empty, -1, TimeSpan.Zero, TimeSpan.Zero);
            }

            var low = 0;
            var high = times.Length - 1;
            var found = -1;
            while (low <= high)
            {
                var middle = (low + high) >>> 1;
                if (times[middle] <= position)
                {
                    found = middle;
                    low = middle + 1;
                }
                else
                {
                    high = middle - 1;
                }
            }

            TimeSpan ResolveDuration(int idx)
            {
                var s = times[idx];
                var n = idx + 1;
                while (n < times.Length && times[n] <= s)
                {
                    n++;
                }

                var e = n < times.Length
                    ? times[n]
                    : (trackDuration > s ? trackDuration : s + TimeSpan.FromSeconds(5));
                return e > s ? e - s : TimeSpan.Zero;
            }

            if (found < 0)
            {
                // Before the very first lyric line: still expose line 0 as Next so the UI
                // triggers the opening lyric on the exact 60/120+ FPS frame with zero poll lag.
                var firstIdx = 0;
                while (firstIdx + 1 < times.Length && times[firstIdx + 1] <= times[0])
                {
                    firstIdx++;
                }

                return new LyricLineState(
                    string.Empty,
                    -1,
                    TimeSpan.Zero,
                    TimeSpan.Zero,
                    lines[firstIdx],
                    firstIdx,
                    times[firstIdx],
                    ResolveDuration(firstIdx));
            }

            var start = times[found];
            var next = found + 1;
            while (next < times.Length && times[next] <= start)
            {
                next++;
            }

            // If multiple lines share the next timestamp, land on the last one (matching binary search).
            if (next < times.Length)
            {
                var nextStart = times[next];
                while (next + 1 < times.Length && times[next + 1] <= nextStart)
                {
                    next++;
                }
            }

            var duration = ResolveDuration(found);
            if (next < times.Length)
            {
                return new LyricLineState(
                    lines[found],
                    found,
                    start,
                    duration,
                    lines[next],
                    next,
                    times[next],
                    ResolveDuration(next));
            }

            return new LyricLineState(lines[found], found, start, duration);
        }
    }
}
