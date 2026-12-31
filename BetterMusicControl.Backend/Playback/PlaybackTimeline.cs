using System.Diagnostics;
using BetterMusicControl.Core;
using static BetterMusicControl.Core.PlayerSources;
using Windows.Media;
using Windows.Media.Control;

namespace BetterMusicControl.Services;

internal sealed class PlaybackTimeline(LyricsProvider lyrics, NetEasePlaybackLogReader playbackLog)
{
    private readonly object timelineStateGate = new();
    private long timelineTrackKey;
    private bool hasObservedInitialTrack;
    private TimeSpan localPosition;
    private DateTime localLastUtc;
    private bool localWasPlaying;
    private long seekHoldUntilTicks;
    private long lastOverlaySeekUptimeMs;
    private long timelineMutationEpoch;
    private long localAtEndSinceTicks;
    private DateTimeOffset lastSmtcTimelineUpdatedTime;
    private DateTimeOffset staleSmtcTimelineUpdatedTime;
    private long staleSmtcTimelineUntilTicks;

    // Refresh can suspend on WinRT or artwork. A seek performed in the meantime wins.
    public long Epoch { get { lock (timelineStateGate) return timelineMutationEpoch; } }

    public long RecordMutation(
        TimeSpan position,
        bool isPlaying,
        long holdDurationMs,
        bool recordOverlaySeekUptime)
    {
        var nowTicks = Environment.TickCount64;
        lock (timelineStateGate)
        {
            timelineMutationEpoch++;
            localPosition = position;
            localLastUtc = DateTime.UtcNow;
            localWasPlaying = isPlaying;
            if (holdDurationMs > 0)
            {
                seekHoldUntilTicks = nowTicks + holdDurationMs;
            }

            if (recordOverlaySeekUptime)
            {
                lastOverlaySeekUptimeMs = nowTicks;
            }
        }

        return nowTicks;
    }

    public void SetPlaying(bool nextPlaying)
    {
        lock (timelineStateGate)
        {
            localWasPlaying = nextPlaying;
            localLastUtc = DateTime.UtcNow;
        }
    }

    public void Reset()
    {
        lock (timelineStateGate)
        {
            timelineMutationEpoch++;
            timelineTrackKey = 0;
            hasObservedInitialTrack = false;
            lastSmtcTimelineUpdatedTime = default;
            lastOverlaySeekUptimeMs = 0;
            localPosition = TimeSpan.Zero;
            localLastUtc = default;
            localWasPlaying = false;
            localAtEndSinceTicks = 0;
            seekHoldUntilTicks = 0;
            staleSmtcTimelineUntilTicks = 0;
        }
    }

    public (TimeSpan Position, bool Playing) ForPublication(TimelineProjection effectiveTimeline, bool isPlaying, long refreshTimelineEpoch)
    {
        var finalPosition = effectiveTimeline.Position;
        var finalIsPlaying = isPlaying;
        lock (timelineStateGate)
        {
            if (timelineMutationEpoch != refreshTimelineEpoch)
            {
                finalPosition = effectiveTimeline.Duration > TimeSpan.Zero
                    ? TimeSpan.FromTicks(Math.Clamp(localPosition.Ticks, 0L, effectiveTimeline.Duration.Ticks))
                    : localPosition;
                finalIsPlaying = localWasPlaying;
            }
        }
        return (finalPosition, finalIsPlaying);
    }

    public void ApplyNative(ref TimeSpan position, TimeSpan duration, ref bool isPlaying, bool hasLive, long refreshTimelineEpoch)
    {
        lock (timelineStateGate)
        {
            if (timelineMutationEpoch != refreshTimelineEpoch)
            {
                position = duration > TimeSpan.Zero
                    ? TimeSpan.FromTicks(Math.Clamp(localPosition.Ticks, 0L, duration.Ticks))
                    : localPosition;
                isPlaying = localWasPlaying;
            }
            else
            {
                if (hasLive
                    && Environment.TickCount64 < seekHoldUntilTicks
                    && Math.Abs((position - localPosition).TotalSeconds) > 2.0)
                {
                    position = TimeSpan.FromTicks(Math.Clamp(localPosition.Ticks, 0L, duration.Ticks));
                }

                localPosition = position;
                localLastUtc = DateTime.UtcNow;
                localWasPlaying = isPlaying;
            }
        }
    }

    public TimelineProjection Resolve(
        long playbackSequence,
        string sourceId,
        string title,
        string artist,
        string songId,
        bool isPlaying,
        TimelineProjection smtc,
        DateTimeOffset smtcLastUpdatedTime,
        NetEasePlaybackLogReader.LogEvents externalEvents,
        long refreshTimelineEpoch,
        bool smtcTimelinePreResume,
        LyricsProvider.QqResult? qqResult)
    {
        var duration = smtc.Duration;
        if (duration <= TimeSpan.Zero && qqResult is not null)
        {
            duration = TimeSpan.FromMilliseconds(qqResult.DurationMs);
        }
        else if (duration <= TimeSpan.Zero && lyrics.TryGetDuration(title, artist, out var metadataDuration, songId))
        {
            duration = metadataDuration;
        }

        var isFirstObservedTrack = !hasObservedInitialTrack;
        if (!string.IsNullOrWhiteSpace(title))
        {
            hasObservedInitialTrack = true;
        }

        var isNetEase = IsNetEaseSource(sourceId);
        var key = playbackSequence;
        var now = DateTime.UtcNow;

        TimeSpan AdvanceFromAnchor(TimeSpan basePosition, DateTime anchorUtc)
        {
            if (!isPlaying)
            {
                return basePosition;
            }

            var elapsed = now - anchorUtc;
            return elapsed > TimeSpan.Zero && elapsed < TimeSpan.FromHours(6)
                ? basePosition + elapsed
                : basePosition;
        }

        lock (timelineStateGate)
        {
            // An off-gate seek/track-switch mutated localPosition/localWasPlaying while this
            // refresh was awaiting WinRT properties: do not clobber the optimistic timeline.
            if (timelineMutationEpoch != refreshTimelineEpoch)
            {
                var preserved = duration > TimeSpan.Zero
                    ? TimeSpan.FromTicks(Math.Clamp(localPosition.Ticks, 0L, duration.Ticks))
                    : localPosition < TimeSpan.Zero ? TimeSpan.Zero : localPosition;
                return new TimelineProjection(preserved, duration, duration > TimeSpan.Zero);
            }

            if (key != timelineTrackKey)
            {
                timelineTrackKey = key;
                localAtEndSinceTicks = 0;
                staleSmtcTimelineUntilTicks = 0;
                var smtcTimelineLooksStale = !isFirstObservedTrack
                    && !isNetEase
                    && smtc.Position > TimeSpan.FromSeconds(3)
                    && smtcLastUpdatedTime.Year >= 2020
                    && (smtcLastUpdatedTime == lastSmtcTimelineUpdatedTime
                        || (DateTimeOffset.UtcNow - smtcLastUpdatedTime) > TimeSpan.FromSeconds(2.5));
                if (isNetEase && externalEvents.Start is { } startOnNewTrack
                    && (string.IsNullOrEmpty(songId) || string.Equals(startOnNewTrack.SongId, songId, StringComparison.Ordinal)))
                {
                    localPosition = AdvanceFromAnchor(TimeSpan.Zero, startOnNewTrack.EventUtc);
                    seekHoldUntilTicks = Environment.TickCount64 + 1500;
                }
                else if (isNetEase && externalEvents.Seek is { } seekOnNewTrack)
                {
                    localPosition = AdvanceFromAnchor(seekOnNewTrack.Position, seekOnNewTrack.EventUtc);
                    seekHoldUntilTicks = Environment.TickCount64 + 1500;
                }
                else if (smtcTimelineLooksStale)
                {
                    // Player published the new track's title before resetting SMTC's
                    // timeline. Start cleanly at 0:00 and ignore only this stale
                    // LastUpdatedTime snapshot until SMTC publishes the new track's timeline.
                    localPosition = TimeSpan.Zero;
                    seekHoldUntilTicks = 0;
                    staleSmtcTimelineUpdatedTime = smtcLastUpdatedTime;
                    staleSmtcTimelineUntilTicks = Environment.TickCount64 + 1800;
                }
                else if (smtc.Position > TimeSpan.Zero)
                {
                    localPosition = smtc.Position;
                    seekHoldUntilTicks = 0;
                }
                else if (isNetEase
                         && playbackLog.TryGetTrackedPosition(
                             songId,
                             isPlaying,
                             minEventUptimeMs: 0,
                             out var seededPos,
                             out var seededDur,
                             allowUnknownSongId: isFirstObservedTrack))
                {
                    localPosition = seededPos;
                    if (duration <= TimeSpan.Zero && seededDur > TimeSpan.Zero)
                    {
                        duration = seededDur;
                    }

                    seekHoldUntilTicks = 0;
                }
                else
                {
                    localPosition = TimeSpan.Zero;
                    seekHoldUntilTicks = 0;
                }

                localLastUtc = now;
                localWasPlaying = isPlaying;
            }
            else if (isNetEase && externalEvents.Start is { } restartSameTrack
                     && (string.IsNullOrEmpty(songId) || string.Equals(restartSameTrack.SongId, songId, StringComparison.Ordinal)))
            {
                // Single-track loop (or replaying the current track) logs a reload from 0:00.
                localPosition = AdvanceFromAnchor(TimeSpan.Zero, restartSameTrack.EventUtc);
                localLastUtc = now;
                localWasPlaying = isPlaying;
                seekHoldUntilTicks = Environment.TickCount64 + 1500;
            }
            else if (isNetEase && externalEvents.Seek is { } seekSameTrack)
            {
                // User dragged NetEase's own progress bar directly in the player UI.
                localPosition = AdvanceFromAnchor(seekSameTrack.Position, seekSameTrack.EventUtc);
                localLastUtc = now;
                localWasPlaying = isPlaying;
                seekHoldUntilTicks = Environment.TickCount64 + 1500;
            }
            else if (localLastUtc != default)
            {
                if (localWasPlaying)
                {
                    var elapsed = now - localLastUtc;
                    if (elapsed > TimeSpan.Zero && elapsed < TimeSpan.FromHours(6))
                    {
                        localPosition += elapsed;
                    }
                }

                localLastUtc = now;
                localWasPlaying = isPlaying;
            }

            var nowTicksForTimeline = Environment.TickCount64;
            var seekHoldActive = nowTicksForTimeline < seekHoldUntilTicks;
            var smtcExplicitZeroUpdate = !isNetEase
                && !IsKugouSource(sourceId)
                && smtc.Position == TimeSpan.Zero
                && smtc.HasSeekableDuration
                && smtcLastUpdatedTime.Year >= 2020
                && smtcLastUpdatedTime != lastSmtcTimelineUpdatedTime;
            var useSmtcPosition = !smtcTimelinePreResume && (smtc.Position > TimeSpan.Zero || smtcExplicitZeroUpdate);
            if (staleSmtcTimelineUntilTicks > 0)
            {
                if (nowTicksForTimeline >= staleSmtcTimelineUntilTicks
                    || smtcLastUpdatedTime != staleSmtcTimelineUpdatedTime
                    || smtc.Position <= TimeSpan.FromSeconds(3))
                {
                    staleSmtcTimelineUntilTicks = 0;
                }
                else
                {
                    useSmtcPosition = false;
                }
            }

            if (smtcLastUpdatedTime.Year >= 2020)
            {
                lastSmtcTimelineUpdatedTime = smtcLastUpdatedTime;
            }

            var smtcPosition = IsQqMusicSource(sourceId)
                ? MediaTimeline.UnwrapPosition32(smtc.Position, localPosition, duration)
                : smtc.Position;

            if (useSmtcPosition
                && seekHoldActive
                && Math.Abs((smtcPosition - localPosition).TotalSeconds) > 2.0)
            {
                // NetEase's SMTC can keep reporting the pre-seek position for a
                // short while. During the post-seek hold trust our local anchor
                // (the seek command already set it to the user's target).
                useSmtcPosition = false;
            }

            var usedFallbackWrapCheck = false;
            if (useSmtcPosition)
            {
                // A real timeline position is always authoritative.
                localPosition = smtcPosition;
                localAtEndSinceTicks = 0;
            }
            else if (isNetEase)
            {
                // Continuously anchor to NetEase's exact audio_player.cpp timeline
                // (which accounts for the ~600ms pause fade-out and exact ms resume
                // timestamps), while respecting any just-issued overlay seek until
                // NetEase echoes setPlayingPosition in its log.
                var minTrackerEventUptimeMs = seekHoldActive && lastOverlaySeekUptimeMs > 0
                    ? lastOverlaySeekUptimeMs - 200
                    : 0;
                if (playbackLog.TryGetTrackedPosition(
                        songId,
                        isPlaying,
                        minTrackerEventUptimeMs,
                        out var trackedPos,
                        out var trackedDur,
                        allowUnknownSongId: isFirstObservedTrack))
                {
                    localPosition = trackedPos;
                    localAtEndSinceTicks = 0;
                    if (duration <= TimeSpan.Zero && trackedDur > TimeSpan.Zero)
                    {
                        duration = trackedDur;
                    }
                }
                else
                {
                    usedFallbackWrapCheck = true;
                }
            }
            else
            {
                usedFallbackWrapCheck = true;
            }

            if (usedFallbackWrapCheck
                && isPlaying
                && duration > TimeSpan.FromSeconds(3)
                && localPosition >= duration)
            {
                // Some players keep the same title when a track repeats and reset
                // their timeline to zero. Wait briefly past full duration (1.5s)
                // instead of wrapping early during the final second of the song.
                if (localAtEndSinceTicks == 0)
                {
                    localAtEndSinceTicks = nowTicksForTimeline;
                }
                else if (nowTicksForTimeline - localAtEndSinceTicks >= 1500)
                {
                    localPosition = TimeSpan.Zero;
                    localAtEndSinceTicks = 0;
                }
            }
            else if (!usedFallbackWrapCheck || !isPlaying || localPosition < duration)
            {
                localAtEndSinceTicks = 0;
            }

            if (duration > TimeSpan.Zero && localPosition > duration)
            {
                localPosition = duration;
            }

            if (localPosition < TimeSpan.Zero)
            {
                localPosition = TimeSpan.Zero;
            }

            // NetEase reports a usable duration for most tracks but leaves
            // Position at zero and IsPlaybackPositionEnabled false for some
            // releases. Use the locally advanced clock in that case, and fill the
            // duration from the public metadata lookup when SMTC has none.
            var position = useSmtcPosition ? smtcPosition : localPosition;
            if (duration > TimeSpan.Zero && position > duration)
            {
                position = duration;
            }

            if (duration < TimeSpan.Zero)
            {
                duration = TimeSpan.Zero;
            }

            return new TimelineProjection(position, duration, duration > TimeSpan.Zero);
        }
    }
}
