namespace BetterMusicControl.Core;

public sealed record PlaylistItem(string Id, string Title, string Artist);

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
