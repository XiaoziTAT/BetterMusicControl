namespace BetterMusicControl.Core;

public sealed record PlayerOption(string Key, string DisplayName)
{
    public static readonly PlayerOption[] All =
    [
        new("auto", "自动选择"),
        new("current", "Windows 当前媒体会话"),
        new("spotify", "Spotify"),
        new("qqmusic", "QQ 音乐"),
        new("netease", "网易云音乐"),
        new("kugou", "酷狗音乐"),
    ];

    public static bool IsKnown(string? key) =>
        All.Any(option => string.Equals(option.Key, key, StringComparison.OrdinalIgnoreCase));

    public static string GetDisplayName(string? key) =>
        All.FirstOrDefault(option => string.Equals(option.Key, key, StringComparison.OrdinalIgnoreCase))?.DisplayName
        ?? All[0].DisplayName;
}

public sealed record ThemeOption(string Key, string DisplayName)
{
    public static readonly ThemeOption[] All =
    [
        new("cover", "封面取色"),
        new("custom", "自定义颜色"),
        new("neutral", "深色中性"),
    ];

    public static bool IsKnown(string? key) =>
        All.Any(option => string.Equals(option.Key, key, StringComparison.OrdinalIgnoreCase));

    public static string GetDisplayName(string? key) =>
        All.FirstOrDefault(option => string.Equals(option.Key, key, StringComparison.OrdinalIgnoreCase))?.DisplayName
        ?? All[0].DisplayName;
}

public static class PlayerOptions
{
    public const string Auto = "auto";
    public const string Current = "current";

    public static string Normalize(string? key) =>
        PlayerOption.IsKnown(key) ? key!.ToLowerInvariant() : Auto;
}

public static class ThemeOptions
{
    public const string Cover = "cover";
    public const string Custom = "custom";
    public const string Neutral = "neutral";

    public static string Normalize(string? key) =>
        ThemeOption.IsKnown(key) ? key!.ToLowerInvariant() : Cover;
}

public readonly record struct SessionCandidate(string? SourceAppUserModelId, bool IsCurrent);

public static class MediaSessionSelection
{
    public static bool MatchesPreferredPlayer(string? source, string? preferredPlayer)
    {
        var text = (source ?? string.Empty).ToLowerInvariant();
        return (preferredPlayer ?? string.Empty).ToLowerInvariant() switch
        {
            "spotify" => text.Contains("spotify", StringComparison.Ordinal),
            "qqmusic" => text.Contains("qqmusic", StringComparison.Ordinal)
                         || text.Contains("tencent.qqmusic", StringComparison.Ordinal),
            "netease" => text.Contains("cloudmusic", StringComparison.Ordinal)
                         || text.Contains("netease", StringComparison.Ordinal)
                         || text.Contains("网易云", StringComparison.Ordinal),
            "kugou" => text.Contains("kugou", StringComparison.Ordinal),
            _ => false,
        };
    }

    public static string GetSourceDisplayName(string? source)
    {
        var text = (source ?? string.Empty).ToLowerInvariant();
        if (text.Contains("spotify", StringComparison.Ordinal))
        {
            return "Spotify";
        }

        if (text.Contains("qqmusic", StringComparison.Ordinal)
            || text.Contains("tencent.qqmusic", StringComparison.Ordinal))
        {
            return "QQ 音乐";
        }

        if (text.Contains("cloudmusic", StringComparison.Ordinal)
            || text.Contains("netease", StringComparison.Ordinal)
            || text.Contains("网易云", StringComparison.Ordinal))
        {
            return "网易云音乐";
        }

        if (text.Contains("kugou", StringComparison.Ordinal))
        {
            return "酷狗音乐";
        }

        return string.IsNullOrWhiteSpace(source) ? "当前媒体会话" : source;
    }

    public static bool IsKnownPlayer(string? source) =>
        MatchesPreferredPlayer(source, "spotify")
        || MatchesPreferredPlayer(source, "qqmusic")
        || MatchesPreferredPlayer(source, "netease")
        || MatchesPreferredPlayer(source, "kugou");

    /// <summary>
    /// Picks an index from a snapshot of the Windows session list.
    /// A specific preference falls back to the normal automatic order when
    /// that player is not currently present. Returns -1 for an empty list.
    /// </summary>
    public static int ChooseSessionIndex(IReadOnlyList<SessionCandidate> sessions, string? preferredPlayer)
    {
        if (sessions.Count == 0)
        {
            return -1;
        }

        var preference = PlayerOptions.Normalize(preferredPlayer);
        var currentIndex = FindIndex(sessions, static session => session.IsCurrent);

        if (preference == PlayerOptions.Current)
        {
            return currentIndex >= 0 ? currentIndex : 0;
        }

        if (preference is not (PlayerOptions.Auto or PlayerOptions.Current))
        {
            var preferredIndex = FindIndex(
                sessions,
                session => MatchesPreferredPlayer(session.SourceAppUserModelId, preference));
            if (preferredIndex >= 0)
            {
                return preferredIndex;
            }
        }

        if (currentIndex >= 0)
        {
            return currentIndex;
        }

        var knownIndex = FindIndex(sessions, session => IsKnownPlayer(session.SourceAppUserModelId));
        return knownIndex >= 0 ? knownIndex : 0;
    }

    private static int FindIndex(IReadOnlyList<SessionCandidate> sessions, Func<SessionCandidate, bool> predicate)
    {
        for (var i = 0; i < sessions.Count; i++)
        {
            if (predicate(sessions[i]))
            {
                return i;
            }
        }

        return -1;
    }
}


public static class PlayerSources
{
    public static bool IsNetEaseSource(string? sourceAppUserModelId) =>
        !string.IsNullOrEmpty(sourceAppUserModelId)
        && (sourceAppUserModelId.Contains("cloudmusic", StringComparison.OrdinalIgnoreCase)
            || sourceAppUserModelId.Contains("netease", StringComparison.OrdinalIgnoreCase)
            || sourceAppUserModelId.Contains("网易云", StringComparison.Ordinal));

    public static bool IsQqMusicSource(string? sourceAppUserModelId) =>
        !string.IsNullOrEmpty(sourceAppUserModelId)
        && (sourceAppUserModelId.Contains("qqmusic", StringComparison.OrdinalIgnoreCase)
            || sourceAppUserModelId.Contains("tencent.qqmusic", StringComparison.OrdinalIgnoreCase));

    public static bool IsKugouSource(string? sourceAppUserModelId) =>
        !string.IsNullOrEmpty(sourceAppUserModelId)
        && sourceAppUserModelId.Contains("kugou", StringComparison.OrdinalIgnoreCase);
}
