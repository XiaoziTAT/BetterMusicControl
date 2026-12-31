using BetterMusicControl.Core;
using static BetterMusicControl.Services.LyricsProvider;

namespace BetterMusicControl.Services;

// Title aliases apply only to QQ. An ordinary bracket (including a version tag)
// is part of the title until other evidence identifies the recording.
internal static class QqTrackMatcher
{
    private static readonly char[] ArtistSeparators = ['/', '&', ',', '、', ';', '，', '；', '＆', '／'];

    private static readonly string[] ContentAdvisoryTags = ["explicit", "clean"];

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
        if (original.Length > 0 && ContentAdvisoryTags.Any(tag => suffix.Equals(tag, StringComparison.OrdinalIgnoreCase)))
            return original;
        // A bilingual QQ title may use Japanese (with kanji) as its original
        // and put the Chinese translation in parentheses. Kana is a safer
        // signal for that form than excluding every CJK character from the
        // original title. Keep Han-only Chinese titles unchanged.
        if (suffix.Length is < 2 or > 32 || !HasAliasableOriginal(original)
            || !suffix.All(c => c is >= '\u3400' and <= '\u9fff' or ' ' or '·' or '，' or '、')
            || !suffix.Any(char.IsLetter) || VersionMarkers.Any(s => suffix.Contains(s, StringComparison.Ordinal)))
            return title;
        return original;
    }

    private static bool HasAliasableOriginal(string title) => title.Any(char.IsAsciiLetter)
        || title.Any(c => c is >= '\u3040' and <= '\u30ff' or >= '\uff65' and <= '\uff9f');

    // QQ Music reports 30 s or 60 s clip durations over SMTC when playing a
    // non-VIP preview of a longer catalogue recording.
    public static bool IsPreviewDuration(int observedSeconds, int fullSeconds) =>
        fullSeconds > observedSeconds + 10
        && (Math.Abs(observedSeconds - 30) <= 2 || Math.Abs(observedSeconds - 60) <= 2);

    // 32-bit QQ Music wraps SMTC EndTime modulo 2^32 100 ns ticks (429.497 s).
    public static bool IsWrappedDuration(int observedSeconds, int fullSeconds) =>
        MediaTimeline.IsWrappedDuration32(observedSeconds, fullSeconds);

    public static string PrimaryArtist(string? artist)
    {
        if (string.IsNullOrWhiteSpace(artist)) return string.Empty;
        foreach (var part in artist.Split(ArtistSeparators, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var primary = StripArtistAlias(part);
            if (primary.Length > 0) return primary;
        }
        return string.Empty;
    }

    public static string SearchArtist(string? artist)
    {
        if (string.IsNullOrWhiteSpace(artist)) return string.Empty;
        var parts = artist.Split(ArtistSeparators, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(StripArtistAlias)
            .Where(static p => p.Length > 0)
            .ToArray();
        return parts.Length > 0 ? string.Join(" / ", parts) : artist.Trim();
    }

    private static string StripArtistAlias(string token)
    {
        token = token.Trim();
        if (token.Length < 4 || token[^1] is not (')' or '）')) return token;
        var open = token.LastIndexOfAny(['(', '（']);
        if (open <= 0) return token;
        var primary = token[..open].TrimEnd();
        var inner = token[(open + 1)..^1].Trim();
        // Never strip featured collaborators like "(feat. X)".
        if (inner.Length == 0
            || inner.StartsWith("feat", StringComparison.OrdinalIgnoreCase)
            || inner.StartsWith("ft.", StringComparison.OrdinalIgnoreCase)
            || inner.StartsWith("ft ", StringComparison.OrdinalIgnoreCase))
            return token;
        return TrackMatching.Normalize(primary).Length >= 2 ? primary : token;
    }

    public static bool SameArtists(string? expected, string? actual, bool allowExtra = false)
    {
        if (TrackMatching.SameArtists(expected, actual, allowExtra)) return true;
        if (string.IsNullOrWhiteSpace(expected) || string.IsNullOrWhiteSpace(actual)) return false;

        static HashSet<string> Parts(string value) => value
            .Split(ArtistSeparators, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(static part => TrackMatching.Normalize(StripArtistAlias(part)))
            .Where(static s => s.Length > 0)
            .ToHashSet(StringComparer.Ordinal);

        var target = Parts(expected);
        var candidate = Parts(actual);
        return target.Count > 0 && (allowExtra ? target.IsSubsetOf(candidate) : target.SetEquals(candidate));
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
        var sameArtist = SameArtists(track.Artist, artist, allowExtra: true);
        var sameAlbum = TrackMatching.SameTitle(track.Album, album);
        var timed = track.Seconds > 0 && seconds > 0;
        var delta = Math.Abs((long)track.Seconds - seconds);
        var wrapped = track.Seconds >= 0 && seconds > 0 && IsWrappedDuration(track.Seconds, seconds);
        var preview = !wrapped && timed && IsPreviewDuration(track.Seconds, seconds);
        if ((timed && delta > 8 && !preview && !wrapped) || (track.Artist.Length > 0 && !sameArtist)) return false;
        // A partial credit needs another discriminator if the album also differs.
        if (sameArtist && !SameArtists(track.Artist, artist)
            && track.Album.Length > 0 && album.Length > 0 && !sameAlbum) return false;
        var allowAlias = sameArtist && ((timed && delta <= 2) || sameAlbum || ((preview || wrapped) && track.SongId > 0));
        return Title(track.Title, title, allowAlias);
    }

    // Rank already validated search results, never compensate for conflicting
    // metadata with popularity or the order suggested by the search service.
    public static int CandidateScore(QqTrack track, string title, string artist, string album, int seconds)
    {
        var sameAlbum = TrackMatching.SameTitle(track.Album, album);
        var sameArtist = SameArtists(track.Artist, artist);
        var delta = Math.Abs((long)track.Seconds - seconds);
        var wrapped = track.Seconds >= 0 && seconds > 0 && IsWrappedDuration(track.Seconds, seconds);
        var preview = !wrapped && track.Seconds > 0 && seconds > 0 && IsPreviewDuration(track.Seconds, seconds);
        if (track.Artist.Length == 0 || (track.Seconds <= 0 && !wrapped) || seconds <= 0
            || (delta > 2 && !preview && !wrapped) || (!sameAlbum && track.Album.Length > 0)
            || (!sameArtist && !sameAlbum) || !MatchesDetail(track, title, artist, album, seconds)) return 0;
        var exactTitle = TrackMatching.SameTitle(track.Title, title);
        var durationScore = delta <= 1 ? 20
            : delta <= 2 ? 16
            : wrapped ? 18
            : (exactTitle && sameArtist ? 16 : 12);
        return (exactTitle ? 35 : 32)
            + (sameArtist ? 30 : 23) + durationScore + (sameAlbum ? 10 : 0) + 5;
    }

    public static bool Unique(int best, int next) => best >= 86 && best - next >= 8;

    public static bool MatchesHeaders(QqTrack track, QqResult details, string title, string artist, bool verified)
    {
        var result = CheckHeaders(track, details, title, artist, verified);
        return result.TitleMatches && result.ArtistMatches;
    }

    public static (bool TitleMatches, bool ArtistMatches) CheckHeaders(
        QqTrack track, QqResult details, string title, string artist, bool verified)
    {
        var expected = details.Artist.Length > 0 ? details.Artist : track.Artist;
        if (!verified && (title.Length == 0 || artist.Length == 0 || expected.Length == 0)) return (false, false);
        var titleMatches = title.Length == 0 || Title(track.Title, title, verified && expected.Length > 0)
            || (verified && TrackMatching.SameTitle(details.RecordingTitle, title));
        var artistMatches = artist.Length == 0 || SameArtists(expected, artist)
            || (verified && SameArtists(track.Artist, artist))
            // A verified QQ recording ID plus a matching non-empty LRC title
            // is stronger evidence than an inconsistent singer credit.
            || (verified && title.Length > 0 && titleMatches);
        return (titleMatches, artistMatches);
    }
}
