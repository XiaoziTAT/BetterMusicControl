using System.Text.Json;

namespace BetterMusicControl.Core;

public sealed record PlaylistItem(string Id, string Title, string Artist)
{
    /// <summary>
    /// NetEase only exposes this value for tracks whose privilege metadata was
    /// returned. A null value means that the source did not provide a reliable
    /// availability flag and the track should still be tried.
    /// </summary>
    public bool? IsPlayable { get; init; }

    public string AvailabilityReason { get; init; } = string.Empty;
}

public static class PlaylistItemAvailability
{
    public static (bool? IsPlayable, string Reason) FromNetEaseTrack(JsonElement track)
    {
        if (track.ValueKind != JsonValueKind.Object
            || !track.TryGetProperty("privilege", out var privilege)
            || privilege.ValueKind != JsonValueKind.Object)
        {
            return (null, string.Empty);
        }

        var status = ReadInt(privilege, "st");
        if (status is >= 0 or null)
        {
            return (true, string.Empty);
        }

        var reason = status switch
        {
            -200 => "无版权或无音源",
            -110 => "歌曲暂不可用",
            _ => "网易云返回歌曲不可用",
        };
        return (false, reason);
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
