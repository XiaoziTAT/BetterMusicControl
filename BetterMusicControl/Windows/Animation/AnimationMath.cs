namespace BetterMusicControl.Windows;

internal static class AnimationMath
{
    internal static float EaseInOutCubic(float t)
    {
        var c = Math.Clamp(t, 0f, 1f);
        return c < 0.5f
            ? 4f * c * c * c
            : 1f - MathF.Pow(-2f * c + 2f, 3f) * 0.5f;
    }

    internal static float EaseOutCubic(float t)
    {
        var c = Math.Clamp(t, 0f, 1f);
        var inv = 1f - c;
        return 1f - inv * inv * inv;
    }

    internal static float EaseOutQuart(float t)
    {
        var c = Math.Clamp(t, 0f, 1f);
        var inv = 1f - c;
        return 1f - inv * inv * inv * inv;
    }

    internal static float EaseOutBack(float t, float overshoot = 1.45f)
    {
        var c = Math.Clamp(t, 0f, 1f);
        var u = c - 1f;
        return 1f + (overshoot + 1f) * u * u * u + overshoot * u * u;
    }

    internal static float SmoothStep(float t)
    {
        var c = Math.Clamp(t, 0f, 1f);
        return c * c * (3f - 2f * c);
    }

    internal static float SubProgress(float progress, float start, float end) =>
        end <= start
            ? (progress >= end ? 1f : 0f)
            : Math.Clamp((progress - start) / (end - start), 0f, 1f);

    internal static float ExpApproach(float current, float target, float speed, float dt) =>
        MathF.Abs(target - current) < 0.0005f
            ? target
            : current + (target - current) * (1f - MathF.Exp(-speed * dt));

    internal static float EaseInCubic(float t)
    {
        var c = Math.Clamp(t, 0f, 1f);
        return c * c * c;
    }

}
