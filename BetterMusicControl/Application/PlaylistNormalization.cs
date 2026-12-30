using BetterMusicControl.Core;

namespace BetterMusicControl;

internal static class PlaylistNormalization
{
    internal static bool PlaylistSnapshotsEqual(PlaylistSnapshot? left, PlaylistSnapshot? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left is null || right is null)
        {
            return false;
        }

        if (left.CurrentIndex != right.CurrentIndex
            || !string.Equals(left.PlaylistName, right.PlaylistName, StringComparison.Ordinal)
            || left.Items.Count != right.Items.Count)
        {
            return false;
        }

        for (var i = 0; i < left.Items.Count; i++)
        {
            var a = left.Items[i];
            var b = right.Items[i];
            if (!string.Equals(a.Id, b.Id, StringComparison.Ordinal)
                || !string.Equals(a.Title, b.Title, StringComparison.Ordinal)
                || !string.Equals(a.Artist, b.Artist, StringComparison.Ordinal)
                || a.IsPlayable != b.IsPlayable
                || a.AvailabilityReason != b.AvailabilityReason)
            {
                return false;
            }
        }

        return true;
    }

    internal static void NormalizePlaylist(PlaylistSnapshot? snapshot)
    {
        if (snapshot is null)
        {
            return;
        }

        snapshot.Items ??= [];
        for (var i = snapshot.Items.Count - 1; i >= 0; i--)
        {
            var item = snapshot.Items[i];
            if (item is null)
            {
                snapshot.Items.RemoveAt(i);
                if (snapshot.CurrentIndex > i)
                {
                    snapshot.CurrentIndex--;
                }
                else if (snapshot.CurrentIndex == i)
                {
                    snapshot.CurrentIndex = -1;
                }

                continue;
            }

            if (item.Id is null || item.Title is null || item.Artist is null || item.AvailabilityReason is null)
            {
                snapshot.Items[i] = new PlaylistItem(
                    item.Id ?? string.Empty,
                    item.Title ?? string.Empty,
                    item.Artist ?? string.Empty)
                {
                    IsPlayable = item.IsPlayable,
                    AvailabilityReason = item.AvailabilityReason ?? string.Empty,
                };
            }
        }

        snapshot.PlaylistName ??= string.Empty;
        snapshot.CurrentIndex = snapshot.Items.Count == 0
            ? -1
            : Math.Clamp(snapshot.CurrentIndex, -1, snapshot.Items.Count - 1);
    }

    internal static void NormalizeUserPlaylists(UserPlaylistsSnapshot? snapshot)
    {
        if (snapshot is null)
        {
            return;
        }

        snapshot.Created = NormalizeUserPlaylistList(snapshot.Created);
        snapshot.Subscribed = NormalizeUserPlaylistList(snapshot.Subscribed);
    }

    internal static List<UserPlaylistEntry> NormalizeUserPlaylistList(List<UserPlaylistEntry>? entries)
    {
        if (entries is null)
        {
            return [];
        }

        for (var i = entries.Count - 1; i >= 0; i--)
        {
            var entry = entries[i];
            if (entry is null)
            {
                entries.RemoveAt(i);
                continue;
            }

            if (entry.Id is null || entry.Name is null || entry.CoverUrl is null || entry.LocalCoverPath is null)
            {
                entries[i] = entry with
                {
                    Id = entry.Id ?? string.Empty,
                    Name = entry.Name ?? string.Empty,
                    CoverUrl = entry.CoverUrl ?? string.Empty,
                    LocalCoverPath = entry.LocalCoverPath ?? string.Empty,
                };
            }
        }

        return entries;
    }
}
