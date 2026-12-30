using System.Text.Json;

namespace BetterMusicControl.Core;

public sealed record PlaylistItem(string Id, string Title, string Artist)
{
    // Local matching hints only. Avoid sending every album URL to the UI.
    internal string AlbumName { get; init; } = string.Empty;
    internal string CoverUrl { get; init; } = string.Empty;
    internal int DurationMs { get; init; }

    /// <summary>
    /// NetEase only exposes this value for tracks whose privilege metadata was
    /// returned. A null value means that the source did not provide a reliable
    /// availability flag and the track should still be tried.
    /// </summary>
    public bool? IsPlayable { get; init; }

    public string AvailabilityReason { get; init; } = string.Empty;
}

internal static class PlaylistMatching
{
    public static bool TrackMatches(MediaSnapshot current, PlaylistItem item)
    {
        if (!current.HasSession) return false;
        // History entries have synthetic IDs and cannot be compared with provider IDs.
        if (current.SongId.Length > 0 && !string.IsNullOrEmpty(item.Id) && item.Id.All(char.IsAsciiDigit))
            return current.SongId == item.Id;

        return !string.IsNullOrWhiteSpace(current.Title)
            && string.Equals(current.Title.Trim(), item.Title.Trim(), StringComparison.OrdinalIgnoreCase)
            && (string.IsNullOrWhiteSpace(item.Artist) || string.IsNullOrWhiteSpace(current.Artist)
                || TrackMatching.SameArtists(current.Artist, item.Artist));
    }

    public static int FindCurrentIndex(MediaSnapshot current, List<PlaylistItem> items)
    {
        int found = -1;
        for (var i = 0; i < items.Count; i++)
        {
            if (!TrackMatches(current, items[i])) continue;
            if (found >= 0 && current.SongId.Length == 0) return -1;
            found = i;
            if (current.SongId.Length > 0 && items[i].Id == current.SongId) break;
        }
        return found;
    }
}

public static class PlaylistItemAvailability
{
    public static (bool? IsPlayable, string Reason) FromNetEaseTrack(JsonElement track, JsonElement? fallbackPrivilege = null)
    {
        JsonElement privilege = default;
        var hasPrivilege = track.ValueKind == JsonValueKind.Object
            && track.TryGetProperty("privilege", out privilege)
            && privilege.ValueKind == JsonValueKind.Object;
        if (!hasPrivilege
            && fallbackPrivilege is { ValueKind: JsonValueKind.Object } outerPriv)
        {
            privilege = outerPriv;
            hasPrivilege = true;
        }

        if (!hasPrivilege)
        {
            return (null, string.Empty);
        }

        var status = ReadInt(privilege, "status") ?? ReadInt(privilege, "st");
        if (status is < 0)
        {
            var reason = status switch
            {
                -200 => "无版权或无音源",
                -110 => "歌曲暂不可用",
                _ => "网易云返回歌曲不可用",
            };
            return (false, reason);
        }

        // Note: unauthenticated public NetEase API calls (api/v6/playlist/detail,
        // api/v3/song/detail) return pl=0/dl=0/fl=0 with st=0 and fee=1/4 for
        // VIP/paid-album tracks even when the desktop client is logged in as VIP/SVIP.
        // Only treat status < 0 as definitively unavailable so VIP/paid/cloud tracks
        // remain clickable and let the logged-in desktop client resolve entitlement.
        return (true, string.Empty);
    }

    private static int? ReadInt(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
        {
            return number;
        }

        if (value.ValueKind == JsonValueKind.String
            && int.TryParse(value.GetString(), out number))
        {
            return number;
        }

        return null;
    }
}

public sealed class PlaylistSnapshot
{
    public List<PlaylistItem> Items { get; set; } = [];
    public int CurrentIndex { get; set; } = -1;
    public string PlaylistName { get; set; } = string.Empty;
}

public sealed record UserPlaylistEntry(
    string Id,
    string Name,
    string CoverUrl,
    string LocalCoverPath,
    int TrackCount,
    bool IsCreated,
    bool IsPrivate,
    bool IsLiked);

public sealed class UserPlaylistsSnapshot
{
    public List<UserPlaylistEntry> Created { get; set; } = [];
    public List<UserPlaylistEntry> Subscribed { get; set; } = [];
}
