using System.Text;

namespace BetterMusicControl.Services;

internal static class TrackMatching
{
    // Only the current recording can add credits. An album or a title search
    // may list contributors to an entirely different version.
    public static string DisplayArtist(string? trackArtist, string? verifiedArtist, string? albumArtist,
        bool recordingConfirmed = false)
    {
        if (string.IsNullOrWhiteSpace(trackArtist))
            return !string.IsNullOrWhiteSpace(verifiedArtist) ? verifiedArtist.Trim() : albumArtist?.Trim() ?? string.Empty;

        if (recordingConfirmed && !string.IsNullOrWhiteSpace(verifiedArtist)
            && SameArtists(trackArtist, verifiedArtist, allowExtra: true) && !SameArtists(trackArtist, verifiedArtist))
            return verifiedArtist.Trim();

        return trackArtist.Trim();
    }

    public static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var result = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (char.IsLetterOrDigit(c)) result.Append(char.ToLowerInvariant(c));
        }

        return result.ToString();
    }

    public static bool SameTitle(string? expected, string? actual) =>
        Normalize(expected) is { Length: > 0 } title && title == Normalize(actual);

    public static bool SameArtists(string? expected, string? actual, bool allowExtra = false)
    {
        if (string.IsNullOrWhiteSpace(expected) || string.IsNullOrWhiteSpace(actual)) return false;
        if (string.Equals(expected.Trim(), actual.Trim(), StringComparison.OrdinalIgnoreCase)) return true;

        static HashSet<string> Parts(string value) => value
            .Split(['/', '&', ',', '、', ';', '，', '；', '＆', '／'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(Normalize).Where(s => s.Length > 0).ToHashSet(StringComparer.Ordinal);

        var target = Parts(expected);
        var candidate = Parts(actual);
        return target.Count > 0 && (allowExtra ? target.IsSubsetOf(candidate) : target.SetEquals(candidate));
    }
}
