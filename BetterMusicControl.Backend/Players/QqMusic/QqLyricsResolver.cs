using BetterMusicControl.Core;

namespace BetterMusicControl.Services;

internal sealed partial class LyricsProvider
{
    private async Task<(LyricTrack? Track, MediaOrigin Origin)> ResolveQqLyricsAsync(
        QqTrack track, QqLyricsDiagnostics trace, Action<QqResult> publishDetails, CancellationToken token)
    {
        var hasMid = track.SongMid.Length > 0;
        var hint = !hasMid && track.SongId is > 0 and <= uint.MaxValue ? track.SongId : 0;
        QqResult? detail = null;
        var conflict = false;
        if (hasMid)
        {
            // The MID came from the validated QQ queue row. Avoid an extra
            // catalogue request before asking the lyric endpoints.
            detail = new QqResult(track.Artist, "", track.DurationMs)
            {
                SongMid = track.SongMid, RecordingTitle = track.Title, RecordingAlbum = track.Album
            };
        }
        else if (hint > 0)
        {
            (detail, conflict) = await GetQqDetailAsync(track, hint, "", trace, token).ConfigureAwait(false);
            if (conflict) trace.Fail(QqLyricStatus.IdentityConflict);
        }

        if (detail is not null) publishDetails(detail);
        if (LooksNonVocal(track.Title)) return (LyricTrack.Empty, MediaOrigin.QqMusic);
        if (detail is not null || (!conflict && hint > 0))
        {
            var lrc = await GetQqLrcAsync(track, detail ?? QqResult.Empty, trace, token).ConfigureAwait(false);
            if (lrc is not null) return (lrc, MediaOrigin.QqMusic);
        }

        if (detail is null)
        {
            detail = await FindQqRecordingAsync(track, conflict ? hint : 0, trace, token).ConfigureAwait(false);
            if (detail is not null)
            {
                publishDetails(detail);
                var lrc = await GetQqLrcAsync(track, detail, trace, token).ConfigureAwait(false);
                if (lrc is not null) return (lrc, MediaOrigin.QqMusic);
            }
            else
            {
                trace.Fail(QqLyricStatus.MissingIdentity);
                // Metadata from a different service cannot resolve two equally
                // plausible recordings of the current QQ track.
                if (trace.Failure == QqLyricStatus.Ambiguous) return (null, MediaOrigin.Unknown);
            }
        }

        var artist = TrackMatching.DisplayArtist(track.Artist, detail?.Artist, null, recordingConfirmed: true);
        var duration = detail is { DurationMs: > 0 } && (track.DurationMs <= 0
            || QqTrackMatcher.IsPreviewDuration(track.Seconds, detail.DurationMs / 1000)
            || QqTrackMatcher.IsWrappedDuration(track.Seconds, detail.DurationMs / 1000))
            ? detail.DurationMs : track.DurationMs;
        if (artist.Length == 0 || duration <= 0) return (null, MediaOrigin.Unknown);
        // Only drop a translation after QQ has corroborated the title, artist
        // and recording. Never relax the shared providers' matching rules.
        var title = detail is not null ? QqTrackMatcher.SearchTitle(track.Title) : track.Title;
        var fallbackArtist = QqTrackMatcher.SearchArtist(artist);
        return await ResolveQqFallbackAsync(title, fallbackArtist, duration, trace, token).ConfigureAwait(false);
    }

    private async Task<(LyricTrack? Track, MediaOrigin Origin)> ResolveQqFallbackAsync(
        string title, string artist, int duration, QqLyricsDiagnostics trace, CancellationToken token)
    {
        // Each fallback is bounded. A KuGou instrumental placeholder is not
        // sufficient evidence to suppress a QQ vocal track or future retries.
        bool AcceptHeaders(string lrc)
        {
            var ti = ExtractLrcHeaderTag(lrc, "ti");
            var ar = ExtractLrcHeaderTag(lrc, "ar");
            return (ti.Length == 0 || QqTrackMatcher.Title(title, ti, allowAlias: true))
                && (ar.Length == 0 || QqTrackMatcher.SameArtists(artist, ar));
        }

        using var kg = CancellationTokenSource.CreateLinkedTokenSource(token);
        kg.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            var (kugou, _) = await SearchKugouLyricsAsync(title, artist, duration, "", kg.Token, strict: true, acceptHeaders: AcceptHeaders)
                .ConfigureAwait(false);
            if (kugou is { LineCount: > 0 })
            {
                trace.Route = QqLyricRoute.Kugou;
                return (kugou, MediaOrigin.Kugou);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { trace.Fail(QqLyricStatus.Timeout); }

        using var ne = CancellationTokenSource.CreateLinkedTokenSource(token);
        ne.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var fallback = await SearchLyricsByMetadataAsync(title, artist, duration, ne.Token, strict: true, acceptHeaders: AcceptHeaders)
                .ConfigureAwait(false);
            if (fallback.Track is { LineCount: > 0 })
            {
                trace.Route = QqLyricRoute.NetEase;
                return (fallback.Track, MediaOrigin.NetEase);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { trace.Fail(QqLyricStatus.Timeout); }
        return (null, MediaOrigin.Unknown);
    }
}
