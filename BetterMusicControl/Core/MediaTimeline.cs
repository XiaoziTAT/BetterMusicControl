namespace BetterMusicControl.Core;

public readonly record struct TimelineProjection(TimeSpan Position, TimeSpan Duration, bool HasSeekableDuration);

public static class MediaTimeline
{
    /// <summary>
    /// 2^32 in 100 ns ticks (429.4967296 s = 07:09.497). 32-bit QQ Music
    /// truncates SMTC EndTime (and potentially Position) to unsigned 32-bit
    /// 100 ns ticks, causing tracks longer than 07:09.5 to wrap around.
    /// </summary>
    public const long Uint32TickWrapTicks = 1L << 32;
    public static readonly TimeSpan Uint32TickWrap = TimeSpan.FromTicks(Uint32TickWrapTicks);

    public static bool IsWrappedDuration32(int observedSeconds, int fullSeconds, int toleranceSeconds = 2)
    {
        const double wrapSeconds = Uint32TickWrapTicks / (double)TimeSpan.TicksPerSecond;
        if (observedSeconds < 0 || fullSeconds < 429 || fullSeconds <= observedSeconds + 10)
        {
            return false;
        }

        var wrapped = fullSeconds % wrapSeconds;
        var diff = Math.Abs(wrapped - observedSeconds);
        diff = Math.Min(diff, wrapSeconds - diff);
        return diff <= toleranceSeconds;
    }

    /// <summary>
    /// Recovers a 32-bit wrapped SMTC duration using either a known catalogue
    /// duration or an observed playback position that already exceeds the
    /// wrapped EndTime. Leaves 30 s / 60 s VIP preview clips intact while
    /// playback remains inside the preview window.
    /// </summary>
    public static TimeSpan UnwrapDuration32(
        TimeSpan observedDuration,
        TimeSpan observedPosition,
        TimeSpan knownFullDuration)
    {
        if (observedDuration < TimeSpan.Zero || observedDuration >= Uint32TickWrap)
        {
            return observedDuration;
        }

        if (observedDuration == TimeSpan.Zero)
        {
            if (knownFullDuration >= Uint32TickWrap - TimeSpan.FromSeconds(2)
                && IsWrappedDuration32(0, (int)Math.Round(knownFullDuration.TotalSeconds)))
            {
                return knownFullDuration;
            }

            return TimeSpan.Zero;
        }

        var positionExceedsDuration = observedPosition > observedDuration + TimeSpan.FromSeconds(1);
        var observedSec = observedDuration.TotalSeconds;
        var looksLikeExactPreviewClip = Math.Abs(observedSec - 30.0) <= 1.5 || Math.Abs(observedSec - 60.0) <= 1.5;

        if (knownFullDuration >= Uint32TickWrap - TimeSpan.FromSeconds(2)
            && knownFullDuration > observedDuration + TimeSpan.FromSeconds(10)
            && (positionExceedsDuration || !looksLikeExactPreviewClip))
        {
            var wraps = (long)Math.Round((knownFullDuration.Ticks - observedDuration.Ticks) / (double)Uint32TickWrapTicks);
            if (wraps is >= 1 and <= 20)
            {
                var candidateTicks = observedDuration.Ticks + wraps * Uint32TickWrapTicks;
                if (Math.Abs(candidateTicks - knownFullDuration.Ticks) <= TimeSpan.FromSeconds(2.5).Ticks)
                {
                    return TimeSpan.FromTicks(candidateTicks);
                }
            }
        }

        if (positionExceedsDuration)
        {
            var wraps = (long)Math.Ceiling((observedPosition.Ticks - observedDuration.Ticks) / (double)Uint32TickWrapTicks);
            if (wraps is >= 1 and <= 20)
            {
                return TimeSpan.FromTicks(observedDuration.Ticks + wraps * Uint32TickWrapTicks);
            }
        }

        return observedDuration;
    }

    /// <summary>
    /// Maintains playback-position continuity if a 32-bit player wraps SMTC
    /// Position modulo 2^32 100 ns ticks after passing 07:09.5, without
    /// hiding genuine user seeks back to the beginning of the track.
    /// </summary>
    public static TimeSpan UnwrapPosition32(
        TimeSpan observedPosition,
        TimeSpan expectedPosition,
        TimeSpan duration)
    {
        if (duration <= Uint32TickWrap
            || observedPosition < TimeSpan.Zero
            || observedPosition >= Uint32TickWrap
            || expectedPosition < Uint32TickWrap - TimeSpan.FromSeconds(3))
        {
            return observedPosition;
        }

        var wraps = (long)Math.Round((expectedPosition.Ticks - observedPosition.Ticks) / (double)Uint32TickWrapTicks);
        if (wraps is < 1 or > 20)
        {
            return observedPosition;
        }

        var candidateTicks = observedPosition.Ticks + wraps * Uint32TickWrapTicks;
        if (candidateTicks <= duration.Ticks + TimeSpan.FromSeconds(2).Ticks
            && Math.Abs(candidateTicks - expectedPosition.Ticks) <= TimeSpan.FromSeconds(4).Ticks)
        {
            return TimeSpan.FromTicks(Math.Min(candidateTicks, duration.Ticks));
        }

        return observedPosition;
    }

    /// <summary>
    /// Converts the raw absolute timeline position to a relative position in
    /// [0, duration]. Some players report StartTime &gt; 0 (for example ads or
    /// chapters), so using Position / (EndTime - StartTime) directly is wrong.
    /// </summary>
    public static TimelineProjection Project(TimeSpan startTime, TimeSpan endTime, TimeSpan position)
    {
        if (endTime <= startTime)
        {
            return new TimelineProjection(TimeSpan.Zero, TimeSpan.Zero, false);
        }

        // Int128 avoids overflow for pathological spans such as
        // [TimeSpan.MinValue, TimeSpan.MaxValue]; real media timelines are tiny.
        var durationTicks = (Int128)endTime.Ticks - startTime.Ticks;
        var relativeTicks = (Int128)position.Ticks - startTime.Ticks;
        if (relativeTicks < 0)
        {
            relativeTicks = 0;
        }
        else if (relativeTicks > durationTicks)
        {
            relativeTicks = durationTicks;
        }

        var duration = durationTicks > long.MaxValue
            ? TimeSpan.MaxValue
            : TimeSpan.FromTicks((long)durationTicks);
        var relative = relativeTicks > long.MaxValue
            ? TimeSpan.MaxValue
            : TimeSpan.FromTicks((long)relativeTicks);

        return new TimelineProjection(relative, duration, duration > TimeSpan.Zero);
    }

    /// <summary>
    /// Converts a relative seek request (the slider's time inside the track)
    /// into the absolute ticks expected by TryChangePlaybackPositionAsync.
    /// </summary>
    public static bool TryResolveSeekPosition(
        TimeSpan startTime,
        TimeSpan endTime,
        TimeSpan requestedRelativePosition,
        out long absoluteTicks)
    {
        absoluteTicks = 0;
        if (endTime <= startTime)
        {
            return false;
        }

        TimeSpan duration;
        try
        {
            duration = endTime - startTime;
        }
        catch (OverflowException)
        {
            return false;
        }
        if (requestedRelativePosition < TimeSpan.Zero)
        {
            requestedRelativePosition = TimeSpan.Zero;
        }
        else if (requestedRelativePosition > duration)
        {
            requestedRelativePosition = duration;
        }

        try
        {
            absoluteTicks = checked(startTime.Ticks + requestedRelativePosition.Ticks);
            return absoluteTicks >= 0;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    public static string FormatTime(TimeSpan time)
    {
        if (time < TimeSpan.Zero)
        {
            time = TimeSpan.Zero;
        }

        return $"{(long)time.TotalMinutes}:{time.Seconds:D2}";
    }
}
