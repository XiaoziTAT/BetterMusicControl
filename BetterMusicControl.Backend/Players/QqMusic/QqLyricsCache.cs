using static BetterMusicControl.Services.LyricsProvider;

namespace BetterMusicControl.Services;

// Accessed under LyricsProvider.gate. Keep verified QQ timelines in memory
// only. Search-only identities, misses and cross-platform lyrics stay local
// to the active request, so later metadata can resolve the recording anew.
internal sealed class QqLyricsCache
{
    private const int Capacity = 32;
    private readonly Dictionary<QqTrack, (QqResult Result, long Until)> entries = new();

    public QqResult Read(QqTrack track, long now)
    {
        if (!entries.TryGetValue(track, out var hit)) return QqResult.Empty;
        if (now >= hit.Until)
        {
            entries.Remove(track);
            return QqResult.Empty;
        }

        return hit.Result with { Diagnostics = hit.Result.Diagnostics! with { CacheHit = true, ElapsedMs = 0 } };
    }

    public void Store(QqTrack track, QqResult result, long now)
    {
        if (result.Diagnostics is null || result.Lyrics is not { LineCount: > 0 }
            || result.LyricOrigin != Core.MediaOrigin.QqMusic
            || (track.SongMid.Length > 0 ? track.SongMid != result.SongMid
                : track.SongId <= 0 || track.SongId != result.VerifiedSongId)) return;
        if (entries.Count >= Capacity && !entries.ContainsKey(track))
            entries.Remove(entries.MinBy(e => e.Value.Until).Key);
        entries[track] = (result, now + 600_000);
    }

    public void Remove(QqTrack track) => entries.Remove(track);

    public static long NextAttempt(int attempts, long now) => attempts switch
    {
        0 => now,
        1 => now + 5_000,
        2 => now + 30_000,
        _ => long.MaxValue,
    };
}
