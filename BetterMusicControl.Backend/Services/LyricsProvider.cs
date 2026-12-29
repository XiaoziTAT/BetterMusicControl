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
    static LyricsProvider()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }
        catch
        {
        }
    }

    private static readonly TimeSpan HttpSpacing = TimeSpan.FromMilliseconds(300);
    private const int MaxHttpResponseBytes = 2 * 1024 * 1024;

    private readonly HttpClient http = CreateHttpClient();
    private readonly SemaphoreSlim httpGate = new(1, 1);
    private readonly CancellationTokenSource disposeCts = new();
    private DateTime lastHttpAtUtc = DateTime.MinValue;
    private int disposed;

    private const string SearchEndpoint =
        "https://music.163.com/api/search/get?s={0}&type=1&limit=10&offset=0";
    private const string CloudSearchEndpoint =
        "https://music.163.com/api/cloudsearch/pc?s={0}&type=1&limit=10&offset=0";
    private const string KugouLyricsSearchEndpoint =
        "https://lyrics.kugou.com/search?ver=1&man=yes&client=pc&keyword={0}&duration={1}";
    private const string KugouLyricsDownloadEndpoint =
        "https://lyrics.kugou.com/download?ver=1&client=pc&id={0}&accesskey={1}&fmt=lrc&charset=utf8";

    private static readonly Regex[] CreditLinePatterns =
    [
        new(@"^\s*(作词|作詞|作曲|编曲|編曲|制作人|製作人|制作|製作|监制|監製|总监制|總監製|出品人|混音|混音室|母带|母帶|母带工程|母帶工程|录音|錄音|录音室|錄音室|录音棚|錄音棚|人声录音|人聲錄音|人声编辑|人聲編輯|和声|和聲|和音|合音|配唱|演唱|原唱|出品|发行|發行|企划|企劃|统筹|統籌|策划|策劃|营销|營銷|版权|版權|粤语词|粵語詞|音乐总监|音樂總監|音响总监|音響總監|舞台总监|舞台總監|乐队总监|樂隊總監|音乐设计|音樂設計|乐谱|樂譜|弦乐|弦樂|键盘|鍵盤|长笛|長笛|吉他|贝斯|貝斯|打击乐|打擊樂|词|詞|曲|编|編)\s*[:：]", RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"^\s*(lyrics?|lyricist|words?|music|composer|arranger|arrangement|producer|produced|mixing|mixed|mastering|mastered|recording|recorded|vocals?|performed|written|engineer(?:ed|ing)?|studio|op|sp|isrc)\b[^:：\r\n]{0,24}[:：]", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"^\s*(lyrics?|words?|music|composer|arranger|arrangement|producer|produced|mixing|mixed|mastering|mastered|recording|recorded|performed|written)\s+by\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
    ];

    private static readonly string[] NonVocalTitleTokens =
    [
        "off vocal", "off-vocal", "offvocal", "instrumental", "karaoke",
        "backing track", "inst.", "inst版", "纯音乐", "純音樂", "伴奏", "消音", "去人声", "去人聲",
    ];

    private static readonly string[] LiveVersionTokens =
    [
        "live", "现场", "現場", "演唱会", "演唱會", "音乐会", "音樂會", "巡演", "unplugged", "不插电", "不插電",
    ];

    private static readonly string[] RemixVersionTokens =
    [
        "remix", "dj版", "dj ", " dj", "mashup", "bootleg", "sped up", "speed up", "slowed", "nightcore", "8d",
    ];

    private static readonly string[] CoverVersionTokens =
    [
        "cover", "翻唱", "翻自",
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
    private readonly Dictionary<string, string> loadedQueryFingerprints = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> loadingQueryFingerprints = new(StringComparer.OrdinalIgnoreCase);

    public void Request(
        string? title,
        string? artist,
        TimeSpan knownDuration = default,
        bool preferKugou = false,
        string? kugouFileHash = null,
        bool isConfirmedInstrumental = false)
    {
        if (Volatile.Read(ref disposed) != 0 || string.IsNullOrWhiteSpace(title))
        {
            return;
        }

        var key = Key(title, artist);
        var durationSec = knownDuration > TimeSpan.Zero ? (int)Math.Round(knownDuration.TotalSeconds) : 0;
        var cleanHash = (kugouFileHash ?? string.Empty).Trim().ToLowerInvariant();
        if (cleanHash.Length != 32 || !cleanHash.All(Uri.IsHexDigit))
        {
            cleanHash = string.Empty;
        }

        var fingerprint = $"{(preferKugou ? "kg" : "ne")}|{(isConfirmedInstrumental ? "1" : "0")}|{cleanHash}|{(durationSec > 0 ? (durationSec / 5).ToString(CultureInfo.InvariantCulture) : "0")}";

        var version = 0;
        lock (gate)
        {
            if (isConfirmedInstrumental)
            {
                _ = NextRequestVersion(key);
                loading.Remove(key);
                loadingQueryFingerprints.Remove(key);
                loadingSongIds.Remove(key);
                if (cache.Count >= 64)
                {
                    cache.Clear();
                    loadedSongIds.Clear();
                    loadedQueryFingerprints.Clear();
                }

                cache[key] = LyricTrack.Empty;
                loadedSongIds.Remove(key);
                loadedQueryFingerprints[key] = fingerprint;
                failedAt.Remove(key);
                if (knownDuration > TimeSpan.Zero)
                {
                    if (durations.Count >= 64)
                    {
                        durations.Clear();
                    }

                    durations[key] = knownDuration;
                }

                return;
            }

            if (loadingSongIds.ContainsKey(key))
            {
                return;
            }

            // Do not let a bare metadata lookup overwrite an already-loaded exact songId entry.
            if (!preferKugou
                && string.IsNullOrEmpty(cleanHash)
                && cache.ContainsKey(key)
                && loadedSongIds.ContainsKey(key))
            {
                return;
            }

            // Allow a single richer re-fetch when KuGou hash / duration / source
            // arrives after an initial bare metadata lookup.
            var alreadyLoadedSame = cache.ContainsKey(key)
                && loadedQueryFingerprints.TryGetValue(key, out var loadedFp)
                && string.Equals(loadedFp, fingerprint, StringComparison.Ordinal);
            if (alreadyLoadedSame)
            {
                return;
            }

            var alreadyLoadingSame = loading.Contains(key)
                && loadingQueryFingerprints.TryGetValue(key, out var pendingFp)
                && string.Equals(pendingFp, fingerprint, StringComparison.Ordinal);
            if (alreadyLoadingSame)
            {
                return;
            }

            // Do not keep refetching on minor duration jitter if we already cached
            // a valid result for the same source & hash.
            if (cache.ContainsKey(key)
                && loadedQueryFingerprints.TryGetValue(key, out var prevFp))
            {
                var prevPrefix = prevFp.Split('|');
                var nextPrefix = fingerprint.Split('|');
                if (prevPrefix.Length == 4 && nextPrefix.Length == 4
                    && prevPrefix[0] == nextPrefix[0]
                    && prevPrefix[2] == nextPrefix[2]
                    && prevPrefix[3] != "0")
                {
                    return;
                }
            }

            if (!loading.Contains(key)
                && failedAt.TryGetValue(key, out var failed)
                && DateTime.UtcNow - failed < TimeSpan.FromSeconds(30))
            {
                return;
            }

            version = NextRequestVersion(key);
            loading.Add(key);
            loadingQueryFingerprints[key] = fingerprint;
        }

        var durationMs = knownDuration > TimeSpan.Zero
            ? (int)Math.Clamp(knownDuration.TotalMilliseconds, 0, int.MaxValue)
            : 0;
        _ = Task.Run(() => FetchAsync(
            key,
            title,
            artist ?? string.Empty,
            durationMs,
            preferKugou,
            cleanHash,
            fingerprint,
            version));
    }

    public void RequestBySongId(string songId, string? title, string? artist)
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(title)
            || string.IsNullOrWhiteSpace(songId)
            || !songId.All(char.IsAsciiDigit))
        {
            Request(title, artist);
            return;
        }

        var key = Key(title, artist);
        var songFailKey = key + "\u001f" + songId;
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
                && failedAt.TryGetValue(songFailKey, out var failed)
                && DateTime.UtcNow - failed < TimeSpan.FromSeconds(30))
            {
                return;
            }

            loading.Remove(key);
            loadingQueryFingerprints.Remove(key);
            loadingSongIds[key] = songId;
            var version = NextRequestVersion(key);
            _ = Task.Run(() => FetchBySongIdAsync(key, songId, title, artist ?? string.Empty, version));
        }
    }

    private int NextRequestVersion(string key)
    {
        if (requestVersions.Count >= 256 && loading.Count == 0 && loadingSongIds.Count == 0)
        {
            requestVersions.Clear();
        }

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
        int knownDurationMs,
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
                    var parsed = PickSongs(json, title, artist, knownDurationMs);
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

    /// <summary>
    /// Queries KuGou's official lyrics search and download endpoints. When a
    /// verified KuGou audio hash is available it is passed directly so live
    /// versions, KuGou exclusives, and timing offsets align accurately while
    /// guarding against KuGou's empty instrumental placeholder IDs and UGC remixes.
    /// </summary>
    private async Task<(LyricTrack? Track, bool ConfirmedInstrumental)> SearchKugouLyricsAsync(
        string title,
        string artist,
        int knownDurationMs,
        string fileHash,
        CancellationToken token)
    {
        if (LooksNonVocal(title))
        {
            return (LyricTrack.Empty, true);
        }

        var keyword = string.IsNullOrWhiteSpace(artist) ? title.Trim() : $"{artist.Trim()} - {title.Trim()}";
        var searchDuration = knownDurationMs > 0 ? knownDurationMs : 0;
        var baseUrl = string.Format(
            CultureInfo.InvariantCulture,
            KugouLyricsSearchEndpoint,
            Uri.EscapeDataString(keyword),
            searchDuration.ToString(CultureInfo.InvariantCulture));
        var urls = !string.IsNullOrWhiteSpace(fileHash)
            ? new[] { baseUrl + "&hash=" + Uri.EscapeDataString(fileHash), baseUrl }
            : new[] { baseUrl };

        var normalizedTitle = Normalize(title);
        var normalizedRawTitle = Normalize(title, stripBrackets: false);
        var targetHasRemix = HasAnyToken(title, RemixVersionTokens);
        var targetHasCover = HasAnyToken(title, CoverVersionTokens);
        var targetHasLive = HasAnyToken(title, LiveVersionTokens);

        foreach (var searchUrl in urls)
        {
            token.ThrowIfCancellationRequested();
            var isHashQuery = searchUrl.Contains("&hash=", StringComparison.Ordinal);
            try
            {
                var json = await GetStringLimitedAsync(searchUrl, token).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("candidates", out var cands)
                    || cands.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                var scored = new List<(string Id, string AccessKey, string Song, string Singer, long DurationMs, int RankScore, bool IsOfficial, bool IsUgc, int Order, bool TitleMismatch)>();
                var order = 0;
                foreach (var c in cands.EnumerateArray())
                {
                    var id = c.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() ?? string.Empty : string.Empty;
                    var accessKey = c.TryGetProperty("accesskey", out var akEl) && akEl.ValueKind == JsonValueKind.String ? akEl.GetString() ?? string.Empty : string.Empty;
                    if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(accessKey))
                    {
                        continue;
                    }

                    var song = c.TryGetProperty("song", out var snEl) && snEl.ValueKind == JsonValueKind.String ? snEl.GetString() ?? string.Empty : string.Empty;
                    var singer = c.TryGetProperty("singer", out var sgEl) && sgEl.ValueKind == JsonValueKind.String ? sgEl.GetString() ?? string.Empty : string.Empty;
                    long candDur = 0;
                    if (c.TryGetProperty("duration", out var duEl) && duEl.ValueKind == JsonValueKind.Number)
                    {
                        if (!duEl.TryGetInt64(out candDur) && duEl.TryGetDouble(out var dDur) && double.IsFinite(dDur))
                        {
                            candDur = (long)Math.Clamp(dDur, 0, long.MaxValue);
                        }
                    }

                    var apiScore = 0;
                    if (c.TryGetProperty("score", out var scEl) && scEl.ValueKind == JsonValueKind.Number)
                    {
                        if (!scEl.TryGetInt32(out apiScore) && scEl.TryGetDouble(out var dScore) && double.IsFinite(dScore))
                        {
                            apiScore = (int)Math.Clamp(Math.Round(dScore), int.MinValue, int.MaxValue);
                        }
                    }

                    var productFrom = c.TryGetProperty("product_from", out var pfEl) && pfEl.ValueKind == JsonValueKind.String ? pfEl.GetString() ?? string.Empty : string.Empty;
                    var isOfficial = productFrom.Contains("官方", StringComparison.Ordinal);
                    var isUgc = productFrom.Equals("ugc", StringComparison.OrdinalIgnoreCase);

                    var rank = apiScore;
                    if (isOfficial)
                    {
                        rank += 45;
                    }
                    else if (isUgc)
                    {
                        rank -= 25;
                    }

                    var candNorm = Normalize(song);
                    var candRawNorm = Normalize(song, stripBrackets: false);
                    var songProvided = candNorm.Length > 0;
                    var titleMismatch = false;
                    if (songProvided)
                    {
                        if (!TitleMatchesStrict(normalizedTitle, candNorm))
                        {
                            // For hash queries, KuGou maps pure instrumental tracks to an
                            // unrelated placeholder KRC (e.g. id 19525574 with 0 sung lines).
                            // Keep order==0 only so we can confirm 0 sung lines below; drop others.
                            if (!(isHashQuery && order == 0))
                            {
                                order++;
                                continue;
                            }

                            titleMismatch = true;
                            rank -= 120;
                        }
                        else
                        {
                            rank += candNorm == normalizedTitle ? 80 : 35;
                            if (candRawNorm == normalizedRawTitle)
                            {
                                rank += 35;
                            }

                            rank += ComputeVersionAdjustment(title, song);
                        }
                    }
                    else if (isHashQuery && isOfficial)
                    {
                        rank += 60;
                    }

                    if (!string.IsNullOrWhiteSpace(artist) && !string.IsNullOrWhiteSpace(singer))
                    {
                        var singerList = singer
                            .Split(['、', ',', '，', '/', '&', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                        if (ArtistsMatch(artist, singerList))
                        {
                            rank += 40;
                        }
                        else if (!isHashQuery)
                        {
                            rank -= 50;
                        }
                    }

                    if (knownDurationMs > 5000 && candDur > 5000)
                    {
                        rank += ComputeDurationAdjustment(knownDurationMs, candDur);
                    }

                    scored.Add((id, accessKey, song, singer, candDur, rank, isOfficial, isUgc, order, titleMismatch));
                    order++;
                }

                // If an exact hash lookup's top candidate is KuGou's empty instrumental
                // placeholder (mismatched song title + 0 sung lines), treat as instrumental
                // immediately rather than picking a UGC vocal remix.
                if (isHashQuery && scored.Count > 0 && scored[0].Order == 0 && scored[0].TitleMismatch)
                {
                    var probeLrc = await DownloadKugouLrcAsync(scored[0].Id, scored[0].AccessKey, token).ConfigureAwait(false);
                    if (probeLrc is not null && ParseLrc(probeLrc).LineCount == 0)
                    {
                        return (LyricTrack.Empty, true);
                    }
                }

                foreach (var cand in scored.Where(c => !c.TitleMismatch && c.RankScore >= 60).OrderByDescending(c => c.RankScore).ThenBy(c => c.Order).Take(5))
                {
                    token.ThrowIfCancellationRequested();
                    var rawLrc = await DownloadKugouLrcAsync(cand.Id, cand.AccessKey, token).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(rawLrc))
                    {
                        continue;
                    }

                    if (IsInstrumentalLrcText(rawLrc))
                    {
                        if (cand.IsOfficial || isHashQuery)
                        {
                            return (LyricTrack.Empty, true);
                        }

                        continue;
                    }

                    // Validate LRC [ti:...] tag so UGC remixes/covers/unrelated tracks
                    // (e.g. "Fade (Marvin Divine Remix)" for instrumental "Fade") are rejected.
                    var lrcTitle = ExtractLrcHeaderTag(rawLrc, "ti");
                    if (!string.IsNullOrWhiteSpace(lrcTitle))
                    {
                        if (!targetHasRemix && HasAnyToken(lrcTitle, RemixVersionTokens))
                        {
                            continue;
                        }

                        if (!targetHasCover && HasAnyToken(lrcTitle, CoverVersionTokens))
                        {
                            continue;
                        }

                        if (!LooksNonVocal(title) && LooksNonVocal(lrcTitle))
                        {
                            continue;
                        }

                        if (targetHasLive && !HasAnyToken(lrcTitle, LiveVersionTokens) && knownDurationMs > 5000 && cand.DurationMs > 5000 && Math.Abs(knownDurationMs - cand.DurationMs) > 20_000)
                        {
                            continue;
                        }

                        var normLrcTitle = Normalize(lrcTitle);
                        if (normLrcTitle.Length > 0 && !TitleMatchesStrict(normalizedTitle, normLrcTitle) && !(isHashQuery && cand.IsOfficial))
                        {
                            continue;
                        }
                    }

                    var parsed = ParseLrc(rawLrc);
                    if (parsed.LineCount > 0)
                    {
                        return (parsed, false);
                    }

                    if (isHashQuery && cand.IsOfficial)
                    {
                        return (LyricTrack.Empty, true);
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

        return (null, false);
    }

    private async Task<string?> DownloadKugouLrcAsync(string id, string accessKey, CancellationToken token)
    {
        try
        {
            var url = string.Format(
                CultureInfo.InvariantCulture,
                KugouLyricsDownloadEndpoint,
                Uri.EscapeDataString(id),
                Uri.EscapeDataString(accessKey));
            var json = await GetStringLimitedAsync(url, token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("content", out var contentEl))
            {
                return null;
            }

            var b64 = contentEl.GetString();
            if (string.IsNullOrWhiteSpace(b64))
            {
                return null;
            }

            var rawBytes = Convert.FromBase64String(b64);
            return Encoding.UTF8.GetString(rawBytes).TrimStart('\uFEFF');
        }
        catch (Exception)
        {
            if (token.IsCancellationRequested)
            {
                throw;
            }

            return null;
        }
    }

    private static string ExtractLrcHeaderTag(string rawLrc, string tagName)
    {
        var prefix = "[" + tagName + ":";
        foreach (var rawLine in rawLrc.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var close = line.IndexOf(']');
                if (close > prefix.Length)
                {
                    return line[prefix.Length..close].Trim();
                }
            }

            // Stop scanning once timed lyrics begin.
            if (line.Length >= 4 && line[0] == '[' && char.IsDigit(line[1]))
            {
                break;
            }
        }

        return string.Empty;
    }

    private async Task FetchAsync(
        string key,
        string title,
        string artist,
        int knownDurationMs,
        bool preferKugou,
        string kugouFileHash,
        string fingerprint,
        int version)
    {
        LyricTrack? track = null;
        TimeSpan? metadataDuration = null;
        string? metadataFullArtist = null;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(22));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, disposeCts.Token);
            if (preferKugou)
            {
                var (kugouTrack, confirmedInstrumental) = await SearchKugouLyricsAsync(
                    title, artist, knownDurationMs, kugouFileHash, linked.Token).ConfigureAwait(false);
                if (confirmedInstrumental)
                {
                    track = LyricTrack.Empty;
                }
                else if (kugouTrack is { LineCount: > 0 })
                {
                    track = kugouTrack;
                }
            }

            if (track is null)
            {
                (track, metadataDuration, metadataFullArtist) = await SearchLyricsByMetadataAsync(
                    title, artist, knownDurationMs, linked.Token).ConfigureAwait(false);
            }
        }
        catch
        {
        }
        finally
        {
            lock (gate)
            {
                if (requestVersions.TryGetValue(key, out var latestVer) && latestVer == version)
                {
                    loading.Remove(key);
                    loadingQueryFingerprints.Remove(key);
                }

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
                            loadedQueryFingerprints.Clear();
                        }

                        cache[key] = track;
                        loadedSongIds.Remove(key);
                        loadedQueryFingerprints[key] = fingerprint;
                        failedAt.Remove(key);
                    }
                    else
                    {
                        if (failedAt.Count >= 64)
                        {
                            failedAt.Clear();
                        }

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
                var knownDurMs = metadataDuration is { } md && md > TimeSpan.Zero
                    ? (int)Math.Clamp(md.TotalMilliseconds, 0, int.MaxValue)
                    : 0;
                var fallback = await SearchLyricsByMetadataAsync(title, artist, knownDurMs, token).ConfigureAwait(false);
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
                if (requestVersions.TryGetValue(key, out var latestVer) && latestVer == version)
                {
                    loadingSongIds.Remove(key);
                }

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

                    var songFailKey = key + "\u001f" + songId;
                    if (track is not null)
                    {
                        if (cache.Count >= 64)
                        {
                            cache.Clear();
                            loadedSongIds.Clear();
                            loadedQueryFingerprints.Clear();
                        }

                        cache[key] = track;
                        loadedSongIds[key] = songId;
                        loadedQueryFingerprints.Remove(key);
                        failedAt.Remove(key);
                        failedAt.Remove(songFailKey);
                    }
                    else
                    {
                        if (failedAt.Count >= 64)
                        {
                            failedAt.Clear();
                        }

                        failedAt[songFailKey] = DateTime.UtcNow;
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

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (url.Contains("music.163.com", StringComparison.OrdinalIgnoreCase))
            {
                request.Headers.Referrer = new Uri("https://music.163.com/");
            }

            using var response = await http.SendAsync(
                request,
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

    internal static List<(long Id, int Score, bool ArtistMatch, int DurationMs, string ArtistsText)> PickSongs(
        string json,
        string title,
        string artist,
        int knownDurationMs = 0)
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
            var normalizedRawTitle = Normalize(title, stripBrackets: false);
            foreach (var song in songs.EnumerateArray())
            {
                if (!song.TryGetProperty("id", out var idElement)
                    || idElement.ValueKind != JsonValueKind.Number
                    || !idElement.TryGetInt64(out var id))
                {
                    continue;
                }

                var name = song.TryGetProperty("name", out var nameElement) && nameElement.ValueKind == JsonValueKind.String
                    ? nameElement.GetString() ?? string.Empty
                    : string.Empty;
                var artistNames = ReadArtistNames(song);

                long durationMs = 0;
                if (song.TryGetProperty("duration", out var legacyDuration) && legacyDuration.ValueKind == JsonValueKind.Number)
                {
                    if (!legacyDuration.TryGetInt64(out durationMs) && legacyDuration.TryGetDouble(out var dDur) && double.IsFinite(dDur))
                    {
                        durationMs = (long)Math.Clamp(dDur, 0, long.MaxValue);
                    }
                }
                else if (song.TryGetProperty("dt", out var cloudDuration) && cloudDuration.ValueKind == JsonValueKind.Number)
                {
                    if (!cloudDuration.TryGetInt64(out durationMs) && cloudDuration.TryGetDouble(out var dDur) && double.IsFinite(dDur))
                    {
                        durationMs = (long)Math.Clamp(dDur, 0, long.MaxValue);
                    }
                }

                var candidateTitle = Normalize(name);
                if (!TitleMatchesStrict(normalizedTitle, candidateTitle))
                {
                    // Reject unrelated songs as well as tiny 1-2 character substring
                    // collisions (e.g. a song named "夜" matching "向日葵朝着夜").
                    continue;
                }

                var score = Score(
                    normalizedTitle,
                    normalizedRawTitle,
                    title,
                    artist,
                    candidateTitle,
                    Normalize(name, stripBrackets: false),
                    name,
                    artistNames,
                    knownDurationMs,
                    durationMs);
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

    internal static bool TitleMatchesStrict(string normalizedTarget, string normalizedCandidate)
    {
        if (normalizedTarget.Length == 0 || normalizedCandidate.Length == 0)
        {
            return false;
        }

        if (normalizedTarget == normalizedCandidate)
        {
            return true;
        }

        if (!normalizedCandidate.Contains(normalizedTarget, StringComparison.Ordinal)
            && !normalizedTarget.Contains(normalizedCandidate, StringComparison.Ordinal))
        {
            return false;
        }

        var shorter = Math.Min(normalizedTarget.Length, normalizedCandidate.Length);
        var longer = Math.Max(normalizedTarget.Length, normalizedCandidate.Length);
        return shorter >= 4 || (shorter >= 3 && shorter * 2 >= longer);
    }

    private static int Score(
        string normalizedTitle,
        string normalizedRawTitle,
        string rawTitle,
        string artist,
        string candidateTitle,
        string candidateRawTitle,
        string rawCandidateName,
        IReadOnlyList<string> candidateArtists,
        int knownDurationMs,
        long candidateDurationMs)
    {
        var score = 0;
        if (normalizedTitle.Length > 0 && candidateTitle.Length > 0)
        {
            if (normalizedTitle == candidateTitle)
            {
                score += 100;
            }
            else if (candidateTitle.Contains(normalizedTitle, StringComparison.Ordinal)
                     || normalizedTitle.Contains(candidateTitle, StringComparison.Ordinal))
            {
                score += 50;
            }
        }

        if (normalizedRawTitle.Length > 0 && normalizedRawTitle == candidateRawTitle)
        {
            score += 40;
        }

        score += ComputeVersionAdjustment(rawTitle, rawCandidateName);

        if (knownDurationMs > 5000 && candidateDurationMs > 5000)
        {
            score += ComputeDurationAdjustment(knownDurationMs, candidateDurationMs);
        }

        if (ArtistsMatch(artist, candidateArtists))
        {
            score += 35;
        }

        return score;
    }

    private static int ComputeVersionAdjustment(string rawTarget, string rawCandidate)
    {
        var delta = 0;
        var targetLive = HasAnyToken(rawTarget, LiveVersionTokens);
        var candLive = HasAnyToken(rawCandidate, LiveVersionTokens);
        if (targetLive && candLive)
        {
            delta += 35;
        }
        else if (targetLive && !candLive)
        {
            delta -= 35;
        }
        else if (!targetLive && candLive)
        {
            delta -= 25;
        }

        var targetRemix = HasAnyToken(rawTarget, RemixVersionTokens);
        var candRemix = HasAnyToken(rawCandidate, RemixVersionTokens);
        if (targetRemix && candRemix)
        {
            delta += 25;
        }
        else if (targetRemix != candRemix)
        {
            delta -= 45;
        }

        var targetCover = HasAnyToken(rawTarget, CoverVersionTokens);
        var candCover = HasAnyToken(rawCandidate, CoverVersionTokens);
        if (!targetCover && candCover)
        {
            delta -= 55;
        }

        return delta;
    }

    private static int ComputeDurationAdjustment(long targetMs, long candidateMs)
    {
        var diffSeconds = Math.Abs(targetMs - candidateMs) / 1000.0;
        if (diffSeconds <= 3.0)
        {
            return 40;
        }

        if (diffSeconds <= 8.0)
        {
            return 25;
        }

        if (diffSeconds <= 18.0)
        {
            return 10;
        }

        if (diffSeconds > 35.0)
        {
            return -45;
        }

        return 0;
    }

    private static bool HasAnyToken(string? text, string[] tokens)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var lower = text.ToLowerInvariant();
        foreach (var token in tokens)
        {
            if (lower.Contains(token, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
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

        return IsInstrumentalLrcText(rawLrc);
    }

    private static bool IsInstrumentalLrcText(string rawLrc) =>
        !string.IsNullOrWhiteSpace(rawLrc)
        && (rawLrc.Contains("纯音乐，请欣赏", StringComparison.Ordinal)
            || rawLrc.Contains("纯音乐,请欣赏", StringComparison.Ordinal)
            || rawLrc.Contains("纯音乐，请鉴赏", StringComparison.Ordinal)
            || rawLrc.Contains("没有填词", StringComparison.Ordinal));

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
            while (position < line.Length)
            {
                var tagStart = position;
                while (tagStart < line.Length && char.IsWhiteSpace(line[tagStart]))
                {
                    tagStart++;
                }

                if (tagStart >= line.Length || line[tagStart] != '[')
                {
                    break;
                }

                var close = line.IndexOf(']', tagStart + 1);
                if (close < 0)
                {
                    break;
                }

                var tag = line.AsSpan(tagStart + 1, close - tagStart - 1).Trim();
                if (TryParseTimestamp(tag, out var timestamp))
                {
                    timestamps.Add(timestamp);
                    position = close + 1;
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
                    position = close + 1;
                }
                else if (timestamps.Count > 0)
                {
                    // Bracketed prefix after valid timestamp(s), e.g. "[00:12.34][Chorus] Hello":
                    // stop tag parsing without discarding the sung text.
                    break;
                }
                else
                {
                    position = close + 1;
                }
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

        entries = entries.OrderBy(static e => e.Time).ToList();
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
