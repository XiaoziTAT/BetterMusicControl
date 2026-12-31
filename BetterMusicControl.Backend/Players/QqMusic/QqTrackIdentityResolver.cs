using BetterMusicControl.Core;
using static BetterMusicControl.Services.LyricsProvider;

namespace BetterMusicControl.Services;

// Queue IDs belong to transport. Only a validated song MID or a checked
// catalogue response may identify a recording without explicit LRC headers.
internal static class QqTrackIdentityResolver
{
    public static bool ValidMid(string? value) => value is { Length: 14 }
        && value.All(char.IsAsciiLetterOrDigit) && value.Any(char.IsAsciiLetter);

    // Only parse the name in the existing queue metadata. Never open a media URL,
    // forward the URL or retain the raw public-info string in the cache.
    public static string ReadMid(string location, string fields)
    {
        string mid = "";
        if (Uri.TryCreate(location, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            && uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Host.StartsWith("stream", StringComparison.Ordinal)
            && uri.Host.EndsWith(".qqmusic.qq.com", StringComparison.Ordinal)
            && uri.Host.IndexOf('.') is > 6 and <= 10 && uri.Host[6..uri.Host.IndexOf('.')].All(char.IsAsciiDigit)
            && uri.AbsolutePath.LastIndexOf('/') == 0
            && Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() is ".wma" or ".mp3" or ".m4a" or ".flac")
        {
            var name = Path.GetFileNameWithoutExtension(uri.AbsolutePath);
            if (ValidMid(name)) mid = name;
        }

        foreach (var part in fields.AsSpan().Split('&'))
        {
            var field = fields.AsSpan()[part];
            if (!field.StartsWith("0=", StringComparison.Ordinal) || field.Length != 16) continue;
            var candidate = field[2..].ToString();
            if (!ValidMid(candidate)) continue;
            if (mid.Length > 0 && mid != candidate) return "";
            mid = candidate;
        }

        return mid;
    }

    public static bool MatchesQueue(QqTrack input, QqTrack row)
    {
        if ((input.SongId > 0 && input.SongId != row.SongId) || !ValidMid(row.SongMid)
            || (input.Album.Length > 0 && row.Album.Length > 0 && !TrackMatching.SameTitle(input.Album, row.Album))
            || !QqTrackMatcher.MatchesDetail(input, row.Title, row.Artist, row.Album, row.Seconds)) return false;
        if (input.SongId == 0)
            return QqTrackMatcher.CandidateScore(input, row.Title, row.Artist, row.Album, row.Seconds) >= 86;
        return input.Artist.Length > 0 || TrackMatching.SameTitle(input.Album, row.Album)
            || (input.Seconds >= 0 && row.Seconds > 0
                && ((input.Seconds > 0 && Math.Abs(input.Seconds - row.Seconds) <= 2)
                    || QqTrackMatcher.IsPreviewDuration(input.Seconds, row.Seconds)
                    || QqTrackMatcher.IsWrappedDuration(input.Seconds, row.Seconds)));
    }

    public static string PlaybackId(QqTrack track) => track.SongId > 0
        ? track.SongId.ToString(System.Globalization.CultureInfo.InvariantCulture) : "";
}
