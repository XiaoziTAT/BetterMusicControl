using static BetterMusicControl.Core.PlayerSources;
using BetterMusicControl.Core;

namespace BetterMusicControl.Services;

internal readonly record struct ResolvedTrack(string SongId, string DisplayArtist, string NetEaseLyricId,
    string CoverKey, string NetEaseCover, string? KugouCover, bool IsNetEase,
    bool AwaitingDetail, LyricsProvider.QqResult? QqResult);

internal sealed class TrackResolver(NetEaseRecordingResolver netEase, KugouQueueReader kugouQueueReader, LyricsProvider lyrics)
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
        var externalTrackKey = sourceId + "\u001f" + title + "\u001f" + artist;
        LyricsProvider.QqResult? qqResult = null;
        if (isQqMusic)
        {
            var songId = qqNativeSnapshot is { SongId: > 0 } qq ? qq.SongId : 0;
            var lookupArtist = songId == 0 && artist.Length == 0 ? albumArtist?.Trim() ?? string.Empty : artist;
            var track = new LyricsProvider.QqTrack(
                songId, title.Trim(), lookupArtist, albumTitle?.Trim() ?? string.Empty,
                (int)Math.Clamp(Math.Round(duration.TotalSeconds), 0, int.MaxValue));
            qqResult = lyrics.RequestQq(track);
            externalTrackKey += $"\u001f{track.SongId}\u001f{track.Artist}\u001f{track.Album}";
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
        if (isNetEase)
        {
            externalTrackKey += $"\u001f{lyricSongId}\u001f{albumTitle}\u001f{trackedId}";
        }
        else
        {
            netEase.Reset();
        }

        var displayArtist = isNetEase
            ? TrackMatching.DisplayArtist(artist, recording?.Artist, albumArtist, recordingConfirmed: true)
            : ResolveDisplayArtist(sourceId, title, artist, albumArtist ?? string.Empty, qqResult, kugouSnapshot);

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
            : qqResult is { VerifiedSongId: > 0 } ? qqResult.VerifiedSongId.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : isQqMusic && qqNativeSnapshot is { SongId: > 0 } qqSong ? qqSong.SongId.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : kugouSnapshot is { MixSongId: > 0 } kgSong ? kgSong.MixSongId.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : string.Empty;
        return new(songIdForSnapshot, displayArtist, lyricSongId, externalTrackKey,
            recording?.CoverUrl ?? "", hasKugouTrackMeta ? kugouTrackMeta.AlbumCoverUrl : null,
            isNetEase, awaitingDetail, qqResult);
    }

    public string ResolveDisplayArtist(
        string sourceId,
        string title,
        string smtcArtist,
        string smtcAlbumArtist,
        LyricsProvider.QqResult? qqResult,
        KugouNativeSnapshot? kugouSnapshot)
    {
        if (IsQqMusicSource(sourceId))
        {
            return TrackMatching.DisplayArtist(smtcArtist, qqResult?.Artist, smtcAlbumArtist, recordingConfirmed: true);
        }

        var best = smtcArtist.Trim();
        if (IsEnrichedArtist(smtcAlbumArtist, best))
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
