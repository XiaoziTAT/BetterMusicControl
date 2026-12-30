namespace BetterMusicControl.Core;

// Manual speed, track titles and artist names retain the original repeating marquee.
internal static class LyricScrollMath
{
    public const float ClassicLeadDelaySeconds = 1.25f;

    public static float Offset(float width, float lane, float elapsed, float speed, float gap,
        float? fixedOffset, bool adaptive)
    {
        if (!float.IsFinite(width) || !float.IsFinite(lane) || lane <= 1 || width <= lane + .5f)
            return 0;
        var cycle = width + (float.IsFinite(gap) ? Math.Max(0, gap) : 42);
        if (fixedOffset is { } x)
            return float.IsFinite(x) ? Math.Clamp(x, 0, adaptive ? width - lane : cycle) : 0;
        if (!float.IsFinite(elapsed) || elapsed <= ClassicLeadDelaySeconds) return 0;
        var velocity = float.IsFinite(speed) ? Math.Clamp(speed, 10, 100) : 32;
        return (elapsed - ClassicLeadDelaySeconds) * velocity % cycle;
    }
}
