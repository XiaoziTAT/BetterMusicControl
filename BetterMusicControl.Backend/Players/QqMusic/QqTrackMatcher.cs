using BetterMusicControl.Core;
using static BetterMusicControl.Services.LyricsProvider;

namespace BetterMusicControl.Services;

// Title aliases apply only to QQ. An ordinary bracket (including a version tag)
// is part of the title until other evidence identifies the recording.
internal static class QqTrackMatcher
{
    private static readonly string[] VersionMarkers =
    [
        "版", "伴奏", "纯音", "純音", "翻唱", "翻自", "翻奏", "现场", "現場", "混音", "录音", "錄音",
        "演唱", "合唱", "独唱", "獨唱", "对唱", "對唱", "作者", "原唱", "加速", "减速", "變速", "变速",
        "慢速", "慢放", "降调", "升调", "串烧", "重制", "重製", "重录", "改编", "改編", "不插电",
        "國語", "国语", "粤语", "粵語", "中文", "英语", "日语", "韩语", "配乐", "钢琴", "吉他", "消音",
        "片头", "片尾", "插曲", "主题曲", "合奏", "弹唱", "清唱", "原声", "男声", "女声", "剪辑", "翻译"
    ];

    public static string SearchTitle(string title)
    {
        title = title.Trim();
        if (title.Length < 5 || title[^1] is not (')' or '）')) return title;
        var open = title.LastIndexOfAny(['(', '（']);
        if (open <= 0) return title;
        var original = title[..open].TrimEnd();
        var suffix = title[(open + 1)..^1].Trim();
        if (suffix.Length is < 2 or > 32 || !original.Any(char.IsAsciiLetter)
            || original.Any(c => c is >= '\u3400' and <= '\u9fff')
            || !suffix.All(c => c is >= '\u3400' and <= '\u9fff' or ' ' or '·' or '，' or '、')
            || !suffix.Any(char.IsLetter) || VersionMarkers.Any(s => suffix.Contains(s, StringComparison.Ordinal)))
            return title;
        return original;
    }

    public static bool Title(string expected, string actual, bool allowAlias)
    {
        if (TrackMatching.SameTitle(expected, actual)) return true;
        if (!allowAlias) return false;
        // Do not collapse two different parenthesized titles into the same key.
        return TrackMatching.SameTitle(SearchTitle(expected), actual)
            || TrackMatching.SameTitle(expected, SearchTitle(actual));
    }

    public static bool MatchesDetail(QqTrack track, string title, string artist, string album, int seconds)
    {
        var sameArtist = TrackMatching.SameArtists(track.Artist, artist, allowExtra: true);
        var sameAlbum = TrackMatching.SameTitle(track.Album, album);
        var timed = track.Seconds > 0 && seconds > 0;
        var delta = Math.Abs((long)track.Seconds - seconds);
        if ((timed && delta > 8) || (track.Artist.Length > 0 && !sameArtist)) return false;
        // A partial credit needs another discriminator if the album also differs.
        if (sameArtist && !TrackMatching.SameArtists(track.Artist, artist)
            && track.Album.Length > 0 && album.Length > 0 && !sameAlbum) return false;
        return Title(track.Title, title, sameArtist && (timed ? delta <= 2 : sameAlbum));
    }

    // Rank already validated search results, never compensate for conflicting
    // metadata with popularity or the order suggested by the search service.
    public static int CandidateScore(QqTrack track, string title, string artist, string album, int seconds)
    {
        var sameAlbum = TrackMatching.SameTitle(track.Album, album);
        var sameArtist = TrackMatching.SameArtists(track.Artist, artist);
        var delta = Math.Abs((long)track.Seconds - seconds);
        if (track.Artist.Length == 0 || track.Seconds <= 0 || seconds <= 0 || delta > 2 || (!sameAlbum && track.Album.Length > 0)
            || (!sameArtist && !sameAlbum) || !MatchesDetail(track, title, artist, album, seconds)) return 0;
        return (TrackMatching.SameTitle(track.Title, title) ? 35 : 32)
            + (sameArtist ? 30 : 23) + (delta <= 1 ? 20 : 16) + (sameAlbum ? 10 : 0) + 5;
    }

    public static bool Unique(int best, int next) => best >= 86 && best - next >= 8;

    public static bool MatchesHeaders(QqTrack track, QqResult details, string title, string artist, bool verified)
    {
        var expected = details.Artist.Length > 0 ? details.Artist : track.Artist;
        if (!verified && (title.Length == 0 || artist.Length == 0 || expected.Length == 0)) return false;
        if (title.Length > 0 && !Title(track.Title, title, verified && expected.Length > 0)
            && !(verified && TrackMatching.SameTitle(details.RecordingTitle, title))) return false;
        return artist.Length == 0 || TrackMatching.SameArtists(expected, artist)
            || (verified && TrackMatching.SameArtists(track.Artist, artist));
    }
}
