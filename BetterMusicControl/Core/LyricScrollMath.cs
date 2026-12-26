namespace BetterMusicControl.Core;

internal readonly record struct LyricScrollResult(
    float OffsetPx,
    float EffectiveSpeedPxPerSec,
    float LeadHoldSeconds,
    float TailHoldSeconds,
    float ScrollDurationSeconds,
    bool IsAdaptive);

/// <summary>
/// Computes comfortable, timeline-aware horizontal scrolling offsets for overflowing
/// lyrics. Factors in actual rendered text width, visible lane width, font size,
/// user baseline speed preference, and the current LRC line's available display time,
/// while capping scroll speed within human-eye comfortable reading bounds and applying
/// a smooth ease-in / constant-cruise / ease-out velocity profile.
/// </summary>
internal static class LyricScrollMath
{
    public const float ClassicLeadDelaySeconds = 1.25f;

    public static LyricScrollResult Compute(
        float textWidthPx,
        float laneWidthPx,
        float fontSizePx,
        float elapsedSeconds,
        float availableDurationSeconds,
        float baseSpeedPxPerSec,
        float marqueeGapPx,
        bool autoAdaptive,
        bool isTimedLyric)
    {
        if (!float.IsFinite(textWidthPx)
            || !float.IsFinite(laneWidthPx)
            || laneWidthPx <= 1f)
        {
            return new LyricScrollResult(0f, 0f, 0f, 0f, 0f, IsAdaptive: false);
        }

        var overflow = textWidthPx - laneWidthPx;
        if (overflow <= 0.5f)
        {
            return new LyricScrollResult(0f, 0f, 0f, 0f, 0f, IsAdaptive: false);
        }

        var safeElapsed = float.IsFinite(elapsedSeconds) ? MathF.Max(0f, elapsedSeconds) : 0f;
        var safeBaseSpeed = float.IsFinite(baseSpeedPxPerSec) ? Math.Clamp(baseSpeedPxPerSec, 10f, 100f) : 32f;
        var safeGap = float.IsFinite(marqueeGapPx) ? MathF.Max(0f, marqueeGapPx) : 42f;

        if (!autoAdaptive || !isTimedLyric)
        {
            var cycle = MathF.Max(1f, textWidthPx + safeGap);
            var classicOffset = safeElapsed > ClassicLeadDelaySeconds
                ? (safeElapsed - ClassicLeadDelaySeconds) * safeBaseSpeed % cycle
                : 0f;
            return new LyricScrollResult(
                classicOffset,
                safeBaseSpeed,
                ClassicLeadDelaySeconds,
                0f,
                cycle / safeBaseSpeed,
                IsAdaptive: false);
        }

        var safeFont = float.IsFinite(fontSizePx) ? Math.Clamp(fontSizePx, 10f, 64f) : 21f;
        var safeAvailDuration = float.IsFinite(availableDurationSeconds) ? availableDurationSeconds : 0f;
        var fontScale = Math.Clamp(safeFont / 21f, 0.75f, 2.2f);

        // Human-eye readable speed is governed by characters/sec (px/s relative to fontSize),
        // not raw pixels/sec. Respect user's MarqueeSpeed slider as baseline & gentle preference.
        var minSpeed = MathF.Max(18f * fontScale, safeBaseSpeed * fontScale);
        var prefFactor = Math.Clamp(1.0f + (safeBaseSpeed - 32f) / 160f, 0.78f, 1.28f);
        var maxComfortSpeed = Math.Clamp(safeFont * 6.8f * prefFactor, minSpeed, safeFont * 8.8f);

        var duration = safeAvailDuration > 0.5f
            ? Math.Clamp(safeAvailDuration, 1.0f, 20.0f)
            : EstimateFallbackDuration(overflow, safeFont);

        // Relaxed lead/tail pauses when time is generous; smoothly tighten when the lyric
        // is long or the window is narrow so more of the line's timeline goes to smooth reading.
        var relaxedLead = Math.Clamp(duration * 0.18f, 0.34f, 0.85f);
        var relaxedTail = Math.Clamp(duration * 0.16f, 0.28f, 0.75f);
        var minLead = Math.Clamp(duration * 0.09f, 0.22f, 0.36f);
        var minTail = Math.Clamp(duration * 0.08f, 0.18f, 0.32f);

        var relaxedWindow = MathF.Max(0.45f, duration - relaxedLead - relaxedTail);
        var relaxedNeededSpeed = overflow / relaxedWindow;
        var tightness = Math.Clamp(
            (relaxedNeededSpeed - minSpeed) / MathF.Max(1f, maxComfortSpeed - minSpeed),
            0f,
            1f);

        var leadHold = Lerp(relaxedLead, minLead, tightness);
        var tailHold = Lerp(relaxedTail, minTail, tightness);
        var scrollBudget = MathF.Max(0.40f, duration - leadHold - tailHold);

        var requiredSpeed = overflow / scrollBudget;
        var effectiveSpeed = Math.Clamp(requiredSpeed, minSpeed, maxComfortSpeed);
        var scrollDuration = overflow / MathF.Max(1f, effectiveSpeed);

        float offset;
        if (safeElapsed <= leadHold)
        {
            offset = 0f;
        }
        else
        {
            var t = safeElapsed - leadHold;
            if (t >= scrollDuration)
            {
                // Dock cleanly at the end of the line so the reader can finish the final words
                // without a jarring wrap-around jump back to the start of the same lyric.
                offset = overflow;
            }
            else
            {
                // C1-smooth trapezoidal velocity profile: brief ease-in, steady constant-velocity
                // reading cruise in the middle, brief ease-out to a gentle stop.
                var ramp = MathF.Min(0.24f, scrollDuration * 0.14f);
                if (ramp <= 0.01f)
                {
                    offset = Math.Clamp(t / scrollDuration * overflow, 0f, overflow);
                }
                else
                {
                    var vPeak = overflow / MathF.Max(0.01f, scrollDuration - ramp);
                    if (t < ramp)
                    {
                        offset = 0.5f * (vPeak / ramp) * t * t;
                    }
                    else if (t <= scrollDuration - ramp)
                    {
                        offset = 0.5f * vPeak * ramp + vPeak * (t - ramp);
                    }
                    else
                    {
                        var u = scrollDuration - t;
                        offset = overflow - 0.5f * (vPeak / ramp) * u * u;
                    }

                    offset = Math.Clamp(offset, 0f, overflow);
                }
            }
        }

        return new LyricScrollResult(
            offset,
            effectiveSpeed,
            leadHold,
            tailHold,
            scrollDuration,
            IsAdaptive: true);
    }

    private static float EstimateFallbackDuration(float overflowPx, float fontSizePx)
    {
        // When LRC duration is unavailable, assume a comfortable ~3.8 chars/s target pace.
        var chars = overflowPx / MathF.Max(10f, fontSizePx);
        return Math.Clamp(1.6f + chars / 3.8f, 2.5f, 8.0f);
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;
}
