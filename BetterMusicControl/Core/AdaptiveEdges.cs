namespace BetterMusicControl.Core;

internal readonly record struct Edges(double TextSharpness, double IconSharpness,
    double OutlinePx, double ShadowAlpha, double DesiredSamples);

// Use the actual foreground and card luminance in [0,1] before card compositing.
// Opacity represents the uncertain scene behind the card. No screen sampling required.
internal static class AdaptiveEdges
{
    public static Edges Resolve(double textPx, double iconPx, double weight, double opacity,
        double foregroundLuma, double cardLuma, bool shadowEnabled, double shadowAlpha = .55)
    {
        var txt = AdaptiveCurves.Safe(textPx, 20, 6, 150);
        var icon = AdaptiveCurves.Safe(iconPx, 18, 4, 250);
        var ink = AdaptiveCurves.Safe(foregroundLuma, .05, 0, 1);
        var surface = AdaptiveCurves.Safe(cardLuma, .9, 0, 1);
        var alpha = AdaptiveCurves.Safe(opacity, .85, 0, 1);
        var w = AdaptiveCurves.Safe(weight, .60, 0, 1);
        var contrast = (Math.Max(ink, surface) + .05) / (Math.Min(ink, surface) + .05);
        var poor = 1 - AdaptiveCurves.Smooth(1.5, 6, contrast);
        var exposed = 1 - AdaptiveCurves.Smooth(.08, .92, alpha);
        var risk = 1 - (1 - exposed) * (1 - poor);
        var smallText = 1 - AdaptiveCurves.Smooth(12, 30, txt);
        var smallIcon = 1 - AdaptiveCurves.Smooth(12, 34, icon);
        var lightInk = AdaptiveCurves.Smooth(.1, .9, ink);
        var heavy = AdaptiveCurves.Smooth(.55, .85, w);
        var sharp = 1.16 + .112 * smallText - .045 * heavy - .040 * lightInk - .035 * risk;
        var iconSharp = 1.17 + .14 * smallIcon - .045 * lightInk - .025 * risk;
        var outline = risk * Math.Clamp(.075 * txt, .85, 2.05) * (1 - .2 * heavy);
        var shadow = shadowEnabled ? AdaptiveCurves.Safe(shadowAlpha, .55, 0, 1) * (.65 + .35 * risk) : 0;
        // Integer supersampling is a resource decision. Stabilize and clamp for long lines.
        return new(sharp, iconSharp, outline, shadow, 2 + 2 * (1 - AdaptiveCurves.Smooth(18, 40, txt)));
    }
}
