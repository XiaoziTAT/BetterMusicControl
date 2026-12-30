using BetterMusicControl.Core;

namespace BetterMusicControl.Services;

internal static class QueuePlanning
{
    internal static List<string> BuildRotatedQqSongIds(string targetSongId, IReadOnlyList<string>? sourceIds)
    {
        const int maxCount = 1500;
        var result = new List<string>(Math.Min(sourceIds?.Count ?? 1, maxCount)) { targetSongId };
        if (sourceIds is null || sourceIds.Count <= 1)
        {
            return result;
        }

        var startIdx = -1;
        for (var i = 0; i < sourceIds.Count; i++)
        {
            if (string.Equals(sourceIds[i], targetSongId, StringComparison.Ordinal))
            {
                startIdx = i;
                break;
            }
        }

        var seen = new HashSet<string>(StringComparer.Ordinal) { targetSongId };
        if (startIdx >= 0)
        {
            for (var offset = 1; offset < sourceIds.Count && result.Count < maxCount; offset++)
            {
                var candidate = sourceIds[(startIdx + offset) % sourceIds.Count];
                if (!string.IsNullOrWhiteSpace(candidate) && seen.Add(candidate))
                {
                    result.Add(candidate);
                }
            }
        }
        else
        {
            foreach (var candidate in sourceIds)
            {
                if (result.Count >= maxCount)
                {
                    break;
                }

                if (!string.IsNullOrWhiteSpace(candidate) && seen.Add(candidate))
                {
                    result.Add(candidate);
                }
            }
        }

        return result;
    }

    internal static List<string> BuildRotatedNetEaseSongIds(string targetSongId, IReadOnlyList<string>? sourceIds)
    {
        const int maxCount = 500;
        var result = new List<string>(Math.Min(sourceIds?.Count ?? 1, maxCount)) { targetSongId };
        if (sourceIds is null || sourceIds.Count <= 1)
        {
            return result;
        }

        var startIdx = -1;
        for (var i = 0; i < sourceIds.Count; i++)
        {
            if (string.Equals(sourceIds[i], targetSongId, StringComparison.Ordinal))
            {
                startIdx = i;
                break;
            }
        }

        var seen = new HashSet<string>(StringComparer.Ordinal) { targetSongId };
        if (startIdx >= 0)
        {
            for (var offset = 1; offset < sourceIds.Count && result.Count < maxCount; offset++)
            {
                var candidate = sourceIds[(startIdx + offset) % sourceIds.Count];
                if (!string.IsNullOrWhiteSpace(candidate)
                    && candidate.All(char.IsAsciiDigit)
                    && seen.Add(candidate))
                {
                    result.Add(candidate);
                }
            }
        }
        else
        {
            foreach (var candidate in sourceIds)
            {
                if (result.Count >= maxCount)
                {
                    break;
                }

                if (!string.IsNullOrWhiteSpace(candidate)
                    && candidate.All(char.IsAsciiDigit)
                    && seen.Add(candidate))
                {
                    result.Add(candidate);
                }
            }
        }

        return result;
    }

    internal static bool QueueBelongsToPlaylist(IReadOnlyList<PlaylistItem> liveItems, IReadOnlyList<string> playlistIds)
    {
        if (liveItems.Count == 0 || playlistIds.Count == 0)
        {
            return false;
        }

        if (QueueIsSamePlaylist(liveItems, playlistIds))
        {
            return true;
        }

        // NetEase omits grey/no-copyright tracks from playingList (e.g. 758 playable
        // out of 773 playlist tracks) and caps our addToNext rebuild at 500 tracks.
        // Treat the live queue as belonging to this playlist if every live track is
        // in the playlist and the live queue covers the playlist's playable tracks.
        var playlistSet = new HashSet<string>(playlistIds, StringComparer.Ordinal);
        var minExpected = Math.Max(1, Math.Min(playlistIds.Count, 500) / 2);
        if (liveItems.Count < minExpected)
        {
            return false;
        }

        for (var i = 0; i < liveItems.Count; i++)
        {
            if (!playlistSet.Contains(liveItems[i].Id))
            {
                return false;
            }
        }

        return true;
    }


    internal static bool QueueIsSamePlaylist(IReadOnlyList<PlaylistItem> items, IReadOnlyList<string> expectedIds)
    {
        if (items.Count == 0 || items.Count != expectedIds.Count)
        {
            return false;
        }

        var count = items.Count;
        var firstId = items[0].Id;
        var checkedOffsets = 0;
        for (var rot = 0; rot < count && checkedOffsets < 6; rot++)
        {
            if (!string.Equals(expectedIds[rot], firstId, StringComparison.Ordinal))
            {
                continue;
            }

            checkedOffsets++;
            var match = true;
            for (var i = 1; i < count; i++)
            {
                if (!string.Equals(items[i].Id, expectedIds[(rot + i) % count], StringComparison.Ordinal))
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                return true;
            }
        }

        return false;
    }

    internal static int ComputeShortestStepDelta(int currentIndex, int targetIndex, int count, bool allowWrap)
    {
        var direct = targetIndex - currentIndex;
        if (!allowWrap || count <= 1)
        {
            return direct;
        }

        var wrapForward = (targetIndex - currentIndex + count) % count;
        var wrapBackward = -((currentIndex - targetIndex + count) % count);
        return Math.Abs(wrapForward) <= Math.Abs(wrapBackward) ? wrapForward : wrapBackward;
    }


    internal static bool KugouQueueMatchesTargets(PlaylistSnapshot? liveQueue, IReadOnlyList<KugouPlayTarget> targets)
    {
        if (liveQueue is null || liveQueue.Items.Count == 0 || liveQueue.Items.Count != targets.Count)
        {
            return false;
        }

        for (var i = 0; i < targets.Count; i++)
        {
            var queueItem = liveQueue.Items[i];
            var target = targets[i];
            if (target.MixSongId > 0)
            {
                var prefix = "kg:" + target.MixSongId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":";
                if (queueItem.Id.StartsWith(prefix, StringComparison.Ordinal))
                {
                    continue;
                }
            }

            if (!string.Equals(queueItem.Title.Trim(), target.Title.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

}
