using System.Text.Json;
using BetterMusicControl.Core;

namespace BetterMusicControl.Services;

internal sealed partial class LyricsProvider
{
    private const string QqMusicEndpoint = "https://u.y.qq.com/cgi-bin/musicu.fcg";

    private async Task<(QqResult? Detail, bool Conflict)> GetQqDetailAsync(
        QqTrack track, long expectedId, string expectedMid, QqLyricsDiagnostics trace, CancellationToken token)
    {
        object parameter = expectedMid.Length > 0
            ? new { song_mid = expectedMid } : new { song_id = expectedId };
        var query = JsonSerializer.Serialize(new
        {
            comm = new { ct = 24, cv = 0 },
            req_1 = new { module = "music.pf_song_detail_svr", method = "get_song_detail_yqq", param = parameter },
        });
        using var doc = await TryGetMusicJsonAsync(QqMusicEndpoint + "?data=" + Uri.EscapeDataString(query), token, trace)
            .ConfigureAwait(false);
        var root = doc?.RootElement ?? default;
        var result = Field(root, "req_1");
        if (!QqSuccess(root) || !QqSuccess(result))
        {
            trace.Fail(QqLyricStatus.ServiceError);
            return (null, false);
        }
        var song = Field(Field(result, "data"), "track_info");
        var singers = Field(song, "singer");
        var mid = Text(song, "mid");
        if (!long.TryParse(Field(song, "id").ToString(), out var id) || id <= 0) return (null, false);
        if ((expectedId > 0 && id != expectedId) || (expectedMid.Length > 0 && mid.Length > 0 && mid != expectedMid))
            return (null, true);
        if (singers.ValueKind != JsonValueKind.Array || (expectedMid.Length > 0 && mid.Length == 0)) return (null, false);

        var artist = string.Join(" / ", singers.EnumerateArray().Select(s => Text(s, "name")).Where(s => s.Length > 0));
        var artistWithTitle = string.Join(" / ", singers.EnumerateArray().Select(s =>
        {
            var titled = Text(s, "title");
            return titled.Length > 0 ? titled : Text(s, "name");
        }).Where(s => s.Length > 0));
        int.TryParse(Field(song, "interval").ToString(), out var seconds);
        var album = Field(song, "album");
        var albumName = Text(album, "name");
        var title = Text(song, "title");
        var name = Text(song, "name");
        if (title.Length == 0) title = name;
        if (seconds is < 0 or > 86400) return (null, true);

        var matchedTitle = title;
        var matchedArtist = artist;
        var matched = QqTrackMatcher.MatchesDetail(track, title, artist, albumName, seconds);
        if (!matched && artistWithTitle.Length > 0 && !string.Equals(artistWithTitle, artist, StringComparison.Ordinal)
            && QqTrackMatcher.MatchesDetail(track, title, artistWithTitle, albumName, seconds))
        {
            matched = true;
            matchedArtist = artistWithTitle;
        }
        if (!matched && name.Length > 0 && !string.Equals(name, title, StringComparison.Ordinal))
        {
            if (QqTrackMatcher.MatchesDetail(track, name, artist, albumName, seconds))
            {
                matched = true;
                matchedTitle = name;
            }
            else if (artistWithTitle.Length > 0 && !string.Equals(artistWithTitle, artist, StringComparison.Ordinal)
                && QqTrackMatcher.MatchesDetail(track, name, artistWithTitle, albumName, seconds))
            {
                matched = true;
                matchedTitle = name;
                matchedArtist = artistWithTitle;
            }
        }
        if (!matched) return (null, true);

        var albumMid = Text(album, "mid");
        var cover = albumMid.Length is > 0 and <= 40 && albumMid.All(char.IsAsciiLetterOrDigit)
            ? $"https://y.gtimg.cn/music/photo_new/T002R500x500M000{albumMid}.jpg" : "";
        return (new QqResult(matchedArtist, cover, seconds * 1000)
        {
            VerifiedSongId = id, RecordingTitle = matchedTitle, RecordingAlbum = albumName,
            SongMid = QqTrackIdentityResolver.ValidMid(mid) ? mid : ""
        }, false);
    }

    private async Task<QqResult?> FindQqRecordingAsync(QqTrack track, long rejectedId, QqLyricsDiagnostics trace,
        CancellationToken token)
    {
        if (track.Artist.Length == 0 || track.Seconds <= 0) return null;
        trace.LookupAttempted = true;
        var searchTitle = QqTrackMatcher.SearchTitle(track.Title);
        var seen = new HashSet<(long Id, string Mid)>();
        var verifiedIds = new HashSet<long>();
        QqResult? best = null;
        var bestScore = 0;
        var nextScore = 0;
        var unresolved = false;
        var tooMany = false;

        var primaryOk = await SearchSmartboxAsync(searchTitle).ConfigureAwait(false);
        if (tooMany) return null;
        if (primaryOk && seen.Count == 0 && !unresolved)
        {
            // QQ smartbox is prefix-oriented and can return empty for accented
            // Latin titles (e.g. "NO BATIDÃO"). Fall back once to the lead
            // artist name while keeping identical detail and score validation.
            var leadArtist = QqTrackMatcher.PrimaryArtist(track.Artist);
            if (leadArtist.Length >= 2 && !string.Equals(leadArtist, searchTitle, StringComparison.OrdinalIgnoreCase))
            {
                await SearchSmartboxAsync(leadArtist).ConfigureAwait(false);
                if (tooMany) return null;
            }
        }

        if (!unresolved && QqTrackMatcher.Unique(bestScore, nextScore)) return best;
        if (nextScore > 0 || (unresolved && seen.Count > 1)) trace.Fail(QqLyricStatus.Ambiguous);
        else if (unresolved) trace.Fail(QqLyricStatus.Unavailable);
        return null;

        async Task<bool> SearchSmartboxAsync(string rawKeyword)
        {
            var keyword = Uri.EscapeDataString(rawKeyword);
            using var doc = await TryGetMusicJsonAsync(
                $"https://c.y.qq.com/splcloud/fcgi-bin/smartbox_new.fcg?key={keyword}&format=json", token, trace).ConfigureAwait(false);
            var root = doc?.RootElement ?? default;
            var songs = Field(Field(Field(root, "data"), "song"), "itemlist");
            if (!QqSuccess(root) || songs.ValueKind != JsonValueKind.Array)
            {
                trace.Fail(QqLyricStatus.ServiceError);
                return false;
            }
            trace.SearchItems += songs.GetArrayLength();
            foreach (var song in songs.EnumerateArray())
            {
                if (!QqTrackMatcher.Title(track.Title, Text(song, "name"), true)) continue;
                trace.TitleMatches++;
                if (!QqTrackMatcher.SameArtists(track.Artist, Text(song, "singer"), allowExtra: true)) continue;
                trace.ArtistMatches++;
                var mid = Text(song, "mid");
                if (!QqTrackIdentityResolver.ValidMid(mid)) mid = "";
                long.TryParse(Field(song, "id").ToString(), out var id);
                // A suggestion's numeric field can be a transport ID. If a song
                // MID is present, verify it directly and take the catalogue ID
                // only from the matching detail response.
                if (mid.Length > 0)
                {
                    if (mid == track.SongMid) continue;
                    id = 0;
                }
                else if (id <= 0 || id == rejectedId) continue;
                if (!seen.Add((id, mid))) continue;
                trace.Candidates = seen.Count;
                trace.DetailChecks++;
                if (seen.Count > 3)
                {
                    tooMany = true;
                    trace.Fail(QqLyricStatus.Ambiguous);
                    return false;
                }
                var (detail, conflict) = await GetQqDetailAsync(track, id, mid, trace, token).ConfigureAwait(false);
                if (detail is null)
                {
                    unresolved |= !conflict;
                    continue;
                }
                trace.VerifiedDetails++;
                if (detail.VerifiedSongId == rejectedId
                    || (track.SongMid.Length > 0 && detail.SongMid == track.SongMid)
                    || !verifiedIds.Add(detail.VerifiedSongId)) continue;
                var score = QqTrackMatcher.CandidateScore(track, detail.RecordingTitle,
                    detail.Artist, detail.RecordingAlbum, detail.DurationMs / 1000);
                if (score > bestScore)
                {
                    nextScore = bestScore;
                    bestScore = score;
                    best = detail;
                }
                else nextScore = Math.Max(nextScore, score);
            }
            return true;
        }
    }
}
