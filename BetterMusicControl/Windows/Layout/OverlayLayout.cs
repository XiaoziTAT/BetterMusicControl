using static BetterMusicControl.Windows.AnimationMath;

namespace BetterMusicControl.Windows;

internal static class OverlayLayout
{
    internal const float ModernCoverSize = 70f;
    internal const float ModernCoverLeft = 14f;
    internal const float ModernCoverTop = 8f;
    internal const float ModernTextX = 96f;

    internal static (float FirstSize, float SecondSize, float Gap, float TotalHeight) ComputeHeaderLayout(
        float firstRaw,
        float secondRaw,
        float availableHeight,
        float minGap,
        float maxGap,
        float scale)
    {
        var first = MathF.Max(1f, MathF.Round(firstRaw));
        var second = MathF.Max(1f, MathF.Round(secondRaw));
        var gap = Math.Clamp(MathF.Min(firstRaw, secondRaw) * 0.40f, minGap, maxGap);
        if (first + second + gap <= availableHeight)
        {
            return (first, second, gap, first + second + gap);
        }

        // Solve exact integer pixel sizes that fit while preserving airy title/artist spacing.
        gap = MathF.Max(4.5f * scale, minGap * 0.78f);
        var minFirst = MathF.Min(first, MathF.Max(1f, MathF.Round(12f * scale)));
        var minSecond = MathF.Min(second, MathF.Max(1f, MathF.Round(10f * scale)));
        while (first + second + gap > availableHeight + 0.001f
               && (first > minFirst || second > minSecond))
        {
            var firstRatio = first / MathF.Max(1f, firstRaw);
            var secondRatio = second / MathF.Max(1f, secondRaw);
            if (first > minFirst && (second <= minSecond || firstRatio >= secondRatio))
            {
                first -= 1f;
            }
            else if (second > minSecond)
            {
                second -= 1f;
            }
        }

        return (first, second, gap, first + second + gap);
    }

    internal static (float FirstSize, float SecondSize, float Gap, float TotalHeight) ComputeTwoLineLayout(
        float firstRaw,
        float secondRaw,
        float availableHeight,
        float minGap,
        float maxGap,
        float scale)
    {
        var desiredGap = Math.Clamp(MathF.Min(firstRaw, secondRaw) * 0.44f, minGap, maxGap);
        var needed = firstRaw + desiredGap + secondRaw;
        if (needed <= availableHeight)
        {
            var roundedFirst = MathF.Max(1f, MathF.Round(firstRaw));
            var roundedSecond = MathF.Max(1f, MathF.Round(secondRaw));
            return (roundedFirst, roundedSecond, desiredGap, roundedFirst + desiredGap + roundedSecond);
        }

        var compactGap = MathF.Max(5f * scale, minGap * 0.72f);
        var usableText = MathF.Max(14f * scale, availableHeight - compactGap);
        var fitScale = Math.Clamp(usableText / MathF.Max(1f, firstRaw + secondRaw), 0.45f, 1f);
        var first = MathF.Max(1f, MathF.Round(firstRaw * fitScale));
        var second = MathF.Max(1f, MathF.Round(secondRaw * fitScale));
        return (first, second, compactGap, first + compactGap + second);
    }

    internal static (float Alpha, float OffsetY, float Scale) ComputeStaggerSpring(
        float progress,
        bool entering,
        float start,
        float end,
        float liftPixels,
        float minScale,
        float overshoot,
        bool smoothNoOvershoot = false)
    {
        var raw = SubProgress(progress, start, end);
        var alpha = SmoothStep(raw);
        var motion = smoothNoOvershoot
            ? SmoothStep(raw)
            : (entering ? EaseOutBack(raw, overshoot) : EaseOutCubic(raw));
        var effectiveLift = smoothNoOvershoot ? liftPixels * 0.45f : liftPixels;
        var effectiveMinScale = smoothNoOvershoot ? MathF.Max(minScale, 0.92f) : minScale;
        return (alpha, (1f - motion) * effectiveLift, MathF.Max(0.2f, effectiveMinScale + (1f - effectiveMinScale) * motion));
    }

}
