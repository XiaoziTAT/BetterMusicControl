using System.Text.Json;
using BetterMusicControl.Core;

namespace BetterMusicControl.Services;

internal sealed partial class LyricsProvider
{
    // SongId stays the playback/queue key even when a lookup resolves another
    // catalogue ID. This record is also the key of the QQ-only cache.
    internal readonly record struct QqTrack(long SongId, string Title, string Artist, string Album, int Seconds)
    {
        public string SongMid { get; init; } = "";
        public int DurationMs => (int)Math.Clamp(Seconds * 1000L, 0, int.MaxValue);
    }

    internal sealed record QqResult(string Artist, string CoverUrl, int DurationMs, LyricTrack? Lyrics = null)
    {
        public MediaOrigin LyricOrigin { get; init; }
        public long VerifiedSongId { get; init; }
        public string SongMid { get; init; } = "";
        public string RecordingTitle { get; init; } = "";
        public string RecordingAlbum { get; init; } = "";
        public QqLyricDiagnostics? Diagnostics { get; init; }
        public static readonly QqResult Empty = new("", "", 0);

        public LyricLineState LineAt(TimeSpan position, TimeSpan duration) =>
            (Lyrics ?? LyricTrack.Empty).LineStateAt(position, duration);
    }

    private readonly QqLyricsCache qqCache = new();
    private QqTrack? activeQq;
    private QqResult qqResult = QqResult.Empty;
    private CancellationTokenSource? qqRequest;
    private CancellationTokenSource? qqCoverRequest;
    private long qqRetryAt, qqCoverRetryAt;
    private int qqAttempts, qqCoverAttempts;
    private string failedQqCover = "";

    public QqResult RequestQq(QqTrack track)
    {
        lock (gate)
        {
            if (disposed != 0 || string.IsNullOrWhiteSpace(track.Title))
            {
                StopQq();
                return QqResult.Empty;
            }

            if (!QqTrackIdentityResolver.ValidMid(track.SongMid)) track = track with { SongMid = "" };
            if (activeQq is { } current && current.Seconds > 0 && track.Seconds > 0
                && Math.Abs(current.Seconds - track.Seconds) <= 1
                && current == (track with { Seconds = current.Seconds }))
                track = current;

            var now = Environment.TickCount64;
            // Opening the playlist can supply the same MID we already
            // verified online. Preserve that timeline and its cover.
            if (activeQq is { SongMid.Length: 0 } prior && prior.SongId == track.SongId
                && prior.Title == track.Title && track.SongMid.Length > 0 && track.SongMid == qqResult.SongMid
                && qqResult is { Lyrics.LineCount: > 0, LyricOrigin: MediaOrigin.QqMusic }
                && QqTrackMatcher.MatchesDetail(track, qqResult.RecordingTitle, qqResult.Artist,
                    qqResult.RecordingAlbum, qqResult.DurationMs / 1000))
            {
                activeQq = track;
                qqCache.Store(track, qqResult, now);
            }

            if (activeQq != track)
            {
                StopQq();
                activeQq = track;
                qqResult = qqCache.Read(track, now);
            }

            if (qqResult.Lyrics is null && qqRequest is null && now >= qqRetryAt)
            {
                var request = CancellationTokenSource.CreateLinkedTokenSource(disposeCts.Token);
                request.CancelAfter(TimeSpan.FromSeconds(22));
                qqRequest = request;
                var attempt = ++qqAttempts;
                if (attempt > 1) qqResult = qqResult with { Diagnostics = new(QqLyricStatus.Loading, QqLyricRoute.None, attempt, 0, 0) };
                _ = Task.Run(() => FetchQqAsync(track, request, attempt));
            }

            if (qqCoverRequest is null && now >= qqCoverRetryAt
                && qqResult.Diagnostics?.Status != QqLyricStatus.Ambiguous
                && (qqResult.CoverUrl.Length == 0 || qqResult.CoverUrl == failedQqCover)
                && (qqRequest is null || qqResult.Lyrics is not null))
            {
                var artist = TrackMatching.DisplayArtist(track.Artist, qqResult.Artist, null, true);
                if (artist.Length > 0)
                {
                    var request = CancellationTokenSource.CreateLinkedTokenSource(disposeCts.Token);
                    request.CancelAfter(TimeSpan.FromSeconds(5));
                    qqCoverRequest = request;
                    qqCoverAttempts++;
                    _ = Task.Run(() => FetchQqCoverAsync(track with { Artist = artist }, request));
                }
            }
            return qqResult;
        }
    }

    public void StopQq()
    {
        lock (gate)
        {
            var old = qqRequest;
            var cover = qqCoverRequest;
            qqRequest = qqCoverRequest = null;
            activeQq = null;
            qqResult = QqResult.Empty;
            qqRetryAt = qqCoverRetryAt = 0;
            qqAttempts = qqCoverAttempts = 0;
            failedQqCover = "";
            old?.Cancel();
            cover?.Cancel();
        }
    }

    public void ReportQqCoverFailure(string url)
    {
        lock (gate)
        {
            if (qqResult.CoverUrl != url || failedQqCover == url || !url.StartsWith("https://y.gtimg.cn/", StringComparison.Ordinal)) return;
            failedQqCover = url;
            qqCoverRetryAt = qqCoverAttempts = 0;
            if (activeQq is { } track) qqCache.Remove(track);
        }
    }

    private async Task FetchQqAsync(QqTrack track, CancellationTokenSource request, int attempt)
    {
        var trace = new QqLyricsDiagnostics(attempt);
        var token = request.Token;
        void PublishDetails(QqResult detail)
        {
            lock (gate)
            {
                if (qqRequest != request || token.IsCancellationRequested) return;
                qqResult = detail with
                {
                    CoverUrl = detail.CoverUrl.Length > 0 && detail.CoverUrl != failedQqCover
                        ? detail.CoverUrl : qqResult.CoverUrl,
                    Diagnostics = trace.Snapshot(QqLyricStatus.Loading),
                };
            }
        }

        LyricTrack? timeline = null;
        var origin = MediaOrigin.Unknown;
        try
        {
            (timeline, origin) = await ResolveQqLyricsAsync(track, trace, PublishDetails, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            // A malformed response should never fault a detached background task.
            trace.Fail(QqLyricStatus.ServiceError);
        }
        finally
        {
            lock (gate)
            {
                if (qqRequest == request)
                {
                    qqRequest = null;
                    if (token.IsCancellationRequested)
                    {
                        timeline = null;
                        origin = MediaOrigin.Unknown;
                    }
                    var status = token.IsCancellationRequested ? QqLyricStatus.Timeout
                        : timeline is null ? trace.Failure ?? QqLyricStatus.Unavailable
                        : timeline.LineCount == 0 ? QqLyricStatus.Instrumental : QqLyricStatus.Ready;
                    qqResult = qqResult with { Lyrics = timeline, LyricOrigin = origin, Diagnostics = trace.Snapshot(status) };
                    var now = Environment.TickCount64;
                    qqRetryAt = QqLyricsCache.NextAttempt(attempt, now);
                    qqCache.Store(track, qqResult, now);
                }
            }
            request.Dispose();
        }
    }

    private async Task FetchQqCoverAsync(QqTrack track, CancellationTokenSource request)
    {
        QqResult? alternate = null;
        try
        {
            alternate = await GetKugouAlbumAsync(track, request.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally
        {
            lock (gate)
            {
                if (qqCoverRequest == request)
                {
                    qqCoverRequest = null;
                    qqCoverRetryAt = QqLyricsCache.NextAttempt(qqCoverAttempts, Environment.TickCount64);
                    if (alternate is not null && !request.IsCancellationRequested
                        && (qqResult.CoverUrl.Length == 0 || qqResult.CoverUrl == failedQqCover))
                    {
                        qqResult = qqResult with
                        {
                            CoverUrl = alternate.CoverUrl,
                            DurationMs = qqResult.DurationMs > 0 ? qqResult.DurationMs : alternate.DurationMs,
                        };
                    }
                }
            }
            request.Dispose();
        }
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

}
