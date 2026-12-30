using BetterMusicControl.Core;
using System.Net;
using System.Text.Json;

namespace BetterMusicControl.Services;

internal sealed partial class LyricsProvider
{
    internal readonly record struct QqTrack(long SongId, string Title, string Artist, string Album, int Seconds)
    {
        public int DurationMs => (int)Math.Clamp(Seconds * 1000L, 0, int.MaxValue);
    }

    internal sealed record QqResult(string Artist, string CoverUrl, int DurationMs, LyricTrack? Lyrics = null)
    {
        public MediaOrigin LyricOrigin { get; init; }
        public long VerifiedSongId { get; init; }
        public static readonly QqResult Empty = new("", "", 0);

        public LyricLineState LineAt(TimeSpan position, TimeSpan duration) =>
            (Lyrics ?? LyricTrack.Empty).LineStateAt(position, duration);
    }

    // QQ IDs are unrelated to NetEase IDs. Keep a separate, single-current-track
    // result so a late reply cannot replace the next song's cover or lyrics.
    private QqTrack? activeQq;
    private QqResult qqResult = QqResult.Empty;
    private CancellationTokenSource? qqRequest;
    private long qqRetryAt;
    private string failedQqCover = string.Empty;

    public QqResult RequestQq(QqTrack track)
    {
        lock (gate)
        {
            if (disposed != 0 || string.IsNullOrWhiteSpace(track.Title))
            {
                StopQq();
                return QqResult.Empty;
            }

            // Some SMTC sessions round the same duration up or down by a second.
            if (activeQq is { } current && current.Seconds > 0 && track.Seconds > 0
                && Math.Abs(current.Seconds - track.Seconds) <= 1
                && current == (track with { Seconds = current.Seconds }))
            {
                track = track with { Seconds = current.Seconds };
            }

            if (activeQq != track)
            {
                StopQq();
                activeQq = track;
            }

            if (qqRequest is null && Environment.TickCount64 >= qqRetryAt)
            {
                var request = CancellationTokenSource.CreateLinkedTokenSource(disposeCts.Token);
                request.CancelAfter(TimeSpan.FromSeconds(24));
                qqRequest = request;
                var previous = qqResult;
                var skipCover = failedQqCover;
                _ = Task.Run(() => FetchQqAsync(track, previous, skipCover, request));
            }

            return qqResult;
        }
    }

    public void StopQq()
    {
        lock (gate)
        {
            var old = qqRequest;
            qqRequest = null;
            activeQq = null;
            qqResult = QqResult.Empty;
            qqRetryAt = 0;
            failedQqCover = string.Empty;
            old?.Cancel();
        }
    }

    public void ReportQqCoverFailure(string url)
    {
        lock (gate)
        {
            if (qqResult.CoverUrl != url || failedQqCover == url || !url.StartsWith("https://y.gtimg.cn/", StringComparison.Ordinal)) return;
            failedQqCover = url;
            qqRetryAt = 0;
        }
    }

    private async Task FetchQqAsync(QqTrack track, QqResult previous, string skipCover, CancellationTokenSource request)
    {
        var token = request.Token;
        var result = previous;
        void Publish(QqResult update)
        {
            result = update;
            lock (gate)
            {
                if (qqRequest == request && !token.IsCancellationRequested) qqResult = result;
            }
        }

        try
        {
            var (details, conflict) = track.SongId > 0 && (skipCover.Length == 0 || previous.Lyrics is null)
                ? await GetQqDetailAsync(track, token).ConfigureAwait(false) : (null, false);
            if (track.SongId == 0 && track.Artist.Length > 0 && track.Album.Length > 0 && track.Seconds > 0
                && (skipCover.Length == 0 || previous.Lyrics is null))
            {
                // Search suggestions alone cannot disambiguate a solo and a duet.
                // Only adopt a unique QQ detail with the same album and duration.
                (track, details) = await FindQqRecordingAsync(track, token).ConfigureAwait(false);
            }
            if (details is not null)
            {
                Publish(details with
                {
                    Lyrics = previous.Lyrics,
                    LyricOrigin = previous.LyricOrigin,
                    CoverUrl = details.CoverUrl.Length > 0 ? details.CoverUrl : previous.CoverUrl,
                });
            }

            var artist = TrackMatching.DisplayArtist(track.Artist, result.Artist, null, recordingConfirmed: true);
            var duration = track.DurationMs > 0 ? track.DurationMs : result.DurationMs;
            if (LooksNonVocal(track.Title))
            {
                Publish(result with { Lyrics = LyricTrack.Empty });
            }
            else if (track.SongId > 0 && !conflict && result.Lyrics is null)
            {
                var lrc = await GetQqLrcAsync(track with { Artist = track.Artist.Length == 0 ? artist : track.Artist },
                    details is not null, token).ConfigureAwait(false);
                if (lrc is not null) Publish(result with { Lyrics = lrc, LyricOrigin = MediaOrigin.QqMusic });
            }

            if (string.IsNullOrWhiteSpace(artist)) return;
            if (result.CoverUrl.Length == 0 || result.CoverUrl == skipCover)
            {
                var alternate = await GetKugouAlbumAsync(track with { Artist = artist }, token).ConfigureAwait(false);
                if (alternate is not null)
                {
                    Publish(result with
                    {
                        CoverUrl = alternate.CoverUrl,
                        DurationMs = result.DurationMs > 0 ? result.DurationMs : alternate.DurationMs,
                    });
                    if (duration == 0) duration = alternate.DurationMs;
                }
            }

            if (result.Lyrics is not null) return;
            var (kugou, instrumental) = await SearchKugouLyricsAsync(
                track.Title, artist, duration, "", token, strict: true).ConfigureAwait(false);
            if (instrumental || kugou is { LineCount: > 0 })
            {
                Publish(result with { Lyrics = instrumental ? LyricTrack.Empty : kugou, LyricOrigin = MediaOrigin.Kugou });
                return;
            }

            var fallback = await SearchLyricsByMetadataAsync(track.Title, artist, duration, token, strict: true)
                .ConfigureAwait(false);
            if (fallback.Track is { LineCount: > 0 }) Publish(result with { Lyrics = fallback.Track, LyricOrigin = MediaOrigin.NetEase });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            lock (gate)
            {
                if (qqRequest == request)
                {
                    qqRequest = null;
                    var complete = qqResult.Lyrics is not null && qqResult.CoverUrl.Length > 0
                        && qqResult.CoverUrl != failedQqCover;
                    qqRetryAt = complete ? long.MaxValue : Environment.TickCount64 + 30_000;
                    if (failedQqCover != skipCover) qqRetryAt = 0;
                }
            }

            request.Dispose();
        }
    }

    private async Task<JsonDocument?> TryGetMusicJsonAsync(string url, CancellationToken token)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            return JsonDocument.Parse(await GetStringLimitedAsync(url, timeout.Token).ConfigureAwait(false));
        }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is HttpRequestException or OperationCanceledException or JsonException or IOException or InvalidDataException)
        {
            return null;
        }
    }

    private async Task<(QqTrack, QqResult?)> FindQqRecordingAsync(QqTrack track, CancellationToken token)
    {
        var keyword = Uri.EscapeDataString(track.Title);
        using var doc = await TryGetMusicJsonAsync(
            $"https://c.y.qq.com/splcloud/fcgi-bin/smartbox_new.fcg?key={keyword}&format=json", token).ConfigureAwait(false);
        var songs = Field(Field(Field(doc?.RootElement ?? default, "data"), "song"), "itemlist");
        if (songs.ValueKind != JsonValueKind.Array) return (track, null);
        var seen = new HashSet<long>();
        (QqTrack Track, QqResult? Detail) match = (track, null);
        foreach (var song in songs.EnumerateArray())
        {
            if (!TrackMatching.SameTitle(track.Title, Text(song, "name"))
                || !TrackMatching.SameArtists(track.Artist, Text(song, "singer"), allowExtra: true)
                || !long.TryParse(Field(song, "id").ToString(), out var id) || id <= 0 || !seen.Add(id)) continue;
            if (seen.Count > 3) return (track, null);
            var candidate = track with { SongId = id };
            var (detail, _) = await GetQqDetailAsync(candidate, token, requireAlbum: true).ConfigureAwait(false);
            if (detail is null) continue;
            if (match.Detail is not null) return (track, null);
            match = (candidate, detail);
        }
        return match;
    }

    // A missing response can still be recovered via LRC headers. An explicit
    // mismatch means the native ID may still refer to the preceding track.
    private async Task<(QqResult? Details, bool Conflict)> GetQqDetailAsync(QqTrack track, CancellationToken token, bool requireAlbum = false)
    {
        var query = JsonSerializer.Serialize(new
        {
            comm = new { ct = 24, cv = 0 },
            req_1 = new { module = "music.pf_song_detail_svr", method = "get_song_detail_yqq", param = new { song_id = track.SongId } },
        });
        using var doc = await TryGetMusicJsonAsync("https://u.y.qq.com/cgi-bin/musicu.fcg?data=" + Uri.EscapeDataString(query), token)
            .ConfigureAwait(false);
        var song = Field(Field(Field(doc?.RootElement ?? default, "req_1"), "data"), "track_info");
        var singers = Field(song, "singer");
        if (!long.TryParse(Field(song, "id").ToString(), out var id) || singers.ValueKind != JsonValueKind.Array)
        {
            return (null, false);
        }

        var artist = string.Join(" / ", singers.EnumerateArray().Select(s => Text(s, "name")).Where(s => s.Length > 0));
        int.TryParse(Field(song, "interval").ToString(), out var seconds);
        var ms = (int)Math.Clamp(seconds * 1000L, 0, int.MaxValue);
        var sameAlbum = TrackMatching.SameTitle(track.Album, Text(Field(song, "album"), "name"));
        var sameLength = seconds > 0 && track.Seconds > 0 && Math.Abs(track.Seconds - seconds) <= 1;
        var titleMatches = TrackMatching.SameTitle(track.Title, Text(song, "title"))
            || (sameAlbum && sameLength && TrackMatching.SameTitle(track.Title, Text(song, "name")));
        if (id != track.SongId || !titleMatches || (requireAlbum && (!sameAlbum || !sameLength))
            || (!string.IsNullOrWhiteSpace(track.Artist) && !TrackMatching.SameArtists(track.Artist, artist, allowExtra: true))
            || !DurationMatches(track.DurationMs, ms))
        {
            return (null, true);
        }

        // The same QQ song ID can move from a single to a full album.
        var mid = Text(Field(song, "album"), "mid");
        var cover = mid.Length is > 0 and <= 40 && mid.All(char.IsAsciiLetterOrDigit)
            ? $"https://y.gtimg.cn/music/photo_new/T002R500x500M000{mid}.jpg" : "";
        return (new QqResult(artist, cover, ms) { VerifiedSongId = track.SongId }, false);
    }

    private async Task<LyricTrack?> GetQqLrcAsync(QqTrack track, bool verified, CancellationToken token)
    {
        var url = $"https://c.y.qq.com/lyric/fcgi-bin/fcg_query_lyric_new.fcg?format=json&nobase64=1&musicid={track.SongId}&inCharset=utf8&outCharset=utf-8";
        using var doc = await TryGetMusicJsonAsync(url, token).ConfigureAwait(false);
        var root = doc?.RootElement ?? default;
        if (Field(root, "code").ToString() != "0" || Field(root, "retcode").ToString() is not ("" or "0")) return null;
        var lrc = WebUtility.HtmlDecode(Text(root, "lyric")).TrimStart('\uFEFF');
        if (lrc.Length == 0 || !MatchesHeaders(lrc, track.Title, track.Artist, requireBoth: !verified)) return null;
        if (IsInstrumentalLrcText(lrc)) return LyricTrack.Empty;
        var parsed = LyricParser.Parse(lrc, track.Title);
        return parsed.LineCount > 0 ? parsed : null;
    }

    private async Task<QqResult?> GetKugouAlbumAsync(QqTrack track, CancellationToken token)
    {
        var keyword = Uri.EscapeDataString(track.Artist + " " + track.Title);
        using var doc = await TryGetMusicJsonAsync(
            $"https://songsearch.kugou.com/song_search_v2?keyword={keyword}&page=1&pagesize=5&platform=WebFilter&filter=2&iscorrection=1&privilege_filter=0", token)
            .ConfigureAwait(false);
        var songs = Field(Field(doc?.RootElement ?? default, "data"), "lists");
        if (songs.ValueKind != JsonValueKind.Array) return null;
        foreach (var song in songs.EnumerateArray())
        {
            if (!int.TryParse(Field(song, "Duration").ToString(), out var seconds) || seconds is <= 0 or > 86400) continue;
            if (!MatchesRecording(track.Title, track.Artist, track.DurationMs,
                Text(song, "SongName"), Text(song, "SingerName"), seconds * 1000)) continue;
            if (track.Album.Length > 0 && !TrackMatching.SameTitle(track.Album, Text(song, "AlbumName"))) continue;
            var image = Text(song, "Image").Replace("{size}", "400");
            if (Uri.TryCreate(image, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
                && uri.Host.EndsWith(".kugou.com", StringComparison.OrdinalIgnoreCase) && uri.IsDefaultPort && uri.UserInfo.Length == 0)
            {
                return new QqResult(track.Artist, "https://" + uri.Host + uri.PathAndQuery, seconds * 1000);
            }
        }
        return null;
    }

    private static JsonElement Field(JsonElement source, string property) =>
        source.ValueKind == JsonValueKind.Object && source.TryGetProperty(property, out var value) ? value : default;

    private static string Text(JsonElement source, string property) =>
        Field(source, property) is { ValueKind: JsonValueKind.String } value ? value.GetString()!.Trim() : "";

    private static bool DurationMatches(int expectedMs, long actualMs) =>
        expectedMs <= 5000 || actualMs <= 5000 || Math.Abs(expectedMs - actualMs) <= 8000;

    private static bool MatchesRecording(string title, string artist, int durationMs, string song, string singer, long actualMs) =>
        TrackMatching.SameTitle(title, song) && TrackMatching.SameArtists(artist, singer) && DurationMatches(durationMs, actualMs);

    private static bool MatchesHeaders(string lrc, string title, string artist, bool requireBoth = false)
    {
        var ti = ExtractLrcHeaderTag(lrc, "ti");
        var ar = ExtractLrcHeaderTag(lrc, "ar");
        if (requireBoth && (ti.Length == 0 || ar.Length == 0 || string.IsNullOrWhiteSpace(artist))) return false;
        return (ti.Length == 0 || TrackMatching.SameTitle(title, ti))
            && (ar.Length == 0 || string.IsNullOrWhiteSpace(artist) || TrackMatching.SameArtists(artist, ar, allowExtra: !requireBoth));
    }
}
