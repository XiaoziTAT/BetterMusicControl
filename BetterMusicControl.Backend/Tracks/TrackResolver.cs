using static BetterMusicControl.Core.PlayerSources;
using BetterMusicControl.Core;

namespace BetterMusicControl.Services;

internal readonly record struct ArtworkKey(string Source, string SongId, string Title, string Artist, string Album, string TrackedId);

internal readonly record struct ResolvedTrack(string SongId, string DisplayArtist, string NetEaseLyricId,
    ArtworkKey CoverKey, string NetEaseCover, string? KugouCover, bool IsNetEase,
    bool AwaitingDetail, LyricsProvider.QqResult? QqResult, TimeSpan QqKnownDuration = default);

internal sealed class TrackResolver(NetEaseRecordingResolver netEase, KugouQueueReader kugouQueueReader, LyricsProvider lyrics,
    Func<LyricsProvider.QqTrack, LyricsProvider.QqTrack> withQqIdentity)
{
    private string cachedDisplayArtistKey = string.Empty;
    private string cachedDisplayArtistValue = string.Empty;

    public ResolvedTrack Resolve(string sourceId, string title, string artist, string? albumTitle,
        string? albumArtist, TimeSpan duration, int revision, string trackedSongId,
        QqMusicNativeSnapshot? qqNativeSnapshot, KugouNativeSnapshot? kugouSnapshot)
    {
        var isNetEase = IsNetEaseSource(sourceId);
        var isQqMusic = IsQqMusicSource(sourceId);
        var isKugou = IsKugouSource(sourceId);
        LyricsProvider.QqResult? qqResult = null;
        var qqQueueArtist = string.Empty;
        var qqPlaybackId = string.Empty;
        var qqKnownDuration = TimeSpan.Zero;
        if (isQqMusic)
        {
            var songId = qqNativeSnapshot is { SongId: > 0 } qq ? qq.SongId : 0;
            var lookupArtist = (songId == 0 || songId > uint.MaxValue) && artist.Length == 0
                ? albumArtist?.Trim() ?? string.Empty
                : artist.Trim();
            var track = new LyricsProvider.QqTrack(
                songId, title.Trim(), lookupArtist, albumTitle?.Trim() ?? string.Empty,
                (int)Math.Clamp(Math.Round(duration.TotalSeconds), 0, int.MaxValue));
            qqPlaybackId = QqTrackIdentityResolver.PlaybackId(track);
            var queueTrack = withQqIdentity(track);
            var queueArtistChanged = !string.Equals(queueTrack.Artist.Trim(), track.Artist.Trim(), StringComparison.Ordinal);
            var queueArtistIsRicher = artist.Length > 0
                ? IsEnrichedArtist(queueTrack.Artist, artist)
                : queueArtistChanged && IsEnrichedArtist(queueTrack.Artist, string.Empty);
            if (queueTrack.SongMid.Length > 0 && queueArtistIsRicher)
            {
                qqQueueArtist = queueTrack.Artist.Trim();
            }

            qqResult = lyrics.RequestQq(queueTrack);
            if (queueTrack.SongMid.Length > 0 && queueTrack.Seconds > 0)
            {
                qqKnownDuration = TimeSpan.FromSeconds(queueTrack.Seconds);
            }
            else if (qqResult is { DurationMs: > 0 })
            {
                qqKnownDuration = TimeSpan.FromMilliseconds(qqResult.DurationMs);
            }
        }
        else
        {
            lyrics.StopQq();
        }

        var trackedId = isNetEase ? trackedSongId : string.Empty;
        var recording = isNetEase
            ? netEase.Resolve(title, artist, albumTitle?.Trim() ?? string.Empty,
                (int)Math.Clamp(duration.TotalMilliseconds, 0, int.MaxValue), revision, trackedId)
            : null;
        var lyricSongId = recording is not null && recording.Id.All(char.IsAsciiDigit) ? recording.Id : string.Empty;
        if (!isNetEase)
        {
            netEase.Reset();
        }

        var displayArtist = isNetEase
            ? TrackMatching.DisplayArtist(artist, recording?.Artist, albumArtist, recordingConfirmed: true)
            : ResolveDisplayArtist(sourceId, title, artist, albumArtist ?? string.Empty, qqResult, kugouSnapshot,
                qqQueueArtist);

        KugouTrackMetadata kugouTrackMeta = default;
        var hasKugouTrackMeta = isKugou
            && kugouQueueReader.TryReadTrackMetadata(kugouSnapshot?.MixSongId, title, displayArtist, out kugouTrackMeta);
        if (hasKugouTrackMeta && IsEnrichedArtist(kugouTrackMeta.Artist, displayArtist))
        {
            displayArtist = kugouTrackMeta.Artist;
        }

        var knownDurationForLyrics = kugouSnapshot is { DurationMilliseconds: > 0 } kgDur
            ? kgDur.Duration
            : hasKugouTrackMeta && kugouTrackMeta.DurationMilliseconds > 0
                ? TimeSpan.FromMilliseconds(kugouTrackMeta.DurationMilliseconds)
                : duration;

        var awaitingDetail = trackedId.Length > 0 && lyricSongId.Length == 0;
        if (lyricSongId.Length == 0 && !isQqMusic && !awaitingDetail)
        {
            lyrics.Request(
                title,
                artist,
                knownDuration: knownDurationForLyrics,
                preferKugou: isKugou,
                kugouFileHash: hasKugouTrackMeta ? kugouTrackMeta.FileHash : null,
                isConfirmedInstrumental: hasKugouTrackMeta && kugouTrackMeta.IsInstrumental);
        }

        var songIdForSnapshot = isNetEase ? lyricSongId
            : isQqMusic ? qqPlaybackId
            : kugouSnapshot is { MixSongId: > 0 } kgSong ? kgSong.MixSongId.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : string.Empty;
        var key = new ArtworkKey(sourceId, songIdForSnapshot, title,
            artist.Length == 0 ? albumArtist ?? "" : artist, albumTitle ?? "", trackedId);
        return new(songIdForSnapshot, displayArtist, lyricSongId, key,
            recording?.CoverUrl ?? "", hasKugouTrackMeta ? kugouTrackMeta.AlbumCoverUrl : null,
            isNetEase, awaitingDetail, qqResult, qqKnownDuration);
    }

    public string ResolveDisplayArtist(
        string sourceId,
        string title,
        string smtcArtist,
        string smtcAlbumArtist,
        LyricsProvider.QqResult? qqResult,
        KugouNativeSnapshot? kugouSnapshot,
        string verifiedQqQueueArtist = "")
    {
        if (IsQqMusicSource(sourceId))
        {
            return ResolveQqDisplayArtist(smtcArtist, verifiedQqQueueArtist, qqResult?.Artist);
        }

        var best = smtcArtist.Trim();
        if (!IsKugouSource(sourceId) && IsEnrichedArtist(smtcAlbumArtist, best))
        {
            best = smtcAlbumArtist.Trim();
        }

        if (IsKugouSource(sourceId) && kugouSnapshot is { } kugouRead)
        {
            if (kugouRead.MixSongId > 0)
            {
                var artistCacheKey = $"kg|{sourceId}|{kugouRead.MixSongId}|{title}|{smtcArtist}";
                string? queueArtist;
                if (string.Equals(artistCacheKey, cachedDisplayArtistKey, StringComparison.Ordinal))
                {
                    queueArtist = cachedDisplayArtistValue;
                }
                else
                {
                    queueArtist = string.Empty;
                    var queue = kugouQueueReader.TryRead(kugouRead.MixSongId, title, smtcArtist);
                    if (queue is not null
                        && queue.CurrentIndex >= 0
                        && queue.CurrentIndex < queue.Items.Count)
                    {
                        queueArtist = queue.Items[queue.CurrentIndex].Artist ?? string.Empty;
                    }

                    cachedDisplayArtistKey = artistCacheKey;
                    cachedDisplayArtistValue = queueArtist;
                }

                if (!string.IsNullOrWhiteSpace(queueArtist)
                    && (queueArtist.Trim().Length > best.Length || IsEnrichedArtist(queueArtist, best)))
                {
                    best = queueArtist.Trim();
                }
            }

            if (!string.IsNullOrWhiteSpace(kugouRead.Caption))
            {
                var caption = kugouRead.Caption.Trim();
                var sep = caption.IndexOf(" - ", StringComparison.Ordinal);
                if (sep > 0 && sep < caption.Length - 3)
                {
                    var captionArtist = caption[..sep].Trim();
                    var captionTitle = caption[(sep + 3)..].Trim();
                    if (string.Equals(captionTitle, title.Trim(), StringComparison.OrdinalIgnoreCase)
                        && IsEnrichedArtist(captionArtist, best))
                    {
                        best = captionArtist;
                    }
                }
            }
        }

        if (lyrics.TryGetFullArtist(title, smtcArtist, out var apiFullArtist)
            && IsEnrichedArtist(apiFullArtist, best))
        {
            best = apiFullArtist.Trim();
        }

        return best;
    }

    internal static string SelectSmtcTrackArtist(string? sourceId, string? smtcArtist, string? smtcAlbumArtist)
    {
        var trackArtist = smtcArtist?.Trim() ?? string.Empty;
        if (trackArtist.Length > 0)
        {
            return trackArtist;
        }

        if (IsNetEaseSource(sourceId) || IsQqMusicSource(sourceId) || IsKugouSource(sourceId))
        {
            return string.Empty;
        }

        return smtcAlbumArtist?.Trim() ?? string.Empty;
    }

    internal static string ResolveQqDisplayArtist(string? smtcArtist, string? verifiedQueueArtist, string? apiArtist)
    {
        if (!string.IsNullOrWhiteSpace(verifiedQueueArtist))
        {
            return verifiedQueueArtist.Trim();
        }

        return TrackMatching.DisplayArtist(smtcArtist, apiArtist, albumArtist: null, recordingConfirmed: true);
    }

    public static bool IsEnrichedArtist(string? candidate, string? current)
    {
        var cand = candidate?.Trim() ?? string.Empty;
        var curr = current?.Trim() ?? string.Empty;
        if (cand.Length == 0 || cand.Length <= curr.Length)
        {
            return false;
        }

        if (curr.Length == 0)
        {
            return true;
        }

        if (cand.Contains(curr, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var firstCurr = curr.Split(['/', '&', ',', '、', ';', '，'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();
        return !string.IsNullOrWhiteSpace(firstCurr)
            && firstCurr.Length >= 2
            && cand.Contains(firstCurr, StringComparison.OrdinalIgnoreCase);
    }
}
