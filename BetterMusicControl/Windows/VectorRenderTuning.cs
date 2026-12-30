using System.Numerics;
using BetterMusicControl.Core;

namespace BetterMusicControl.Windows;

internal readonly record struct ResolvedVectorTuning(
    float TextSharpness,
    float OutlineThicknessPx,
    bool AutoOutlineColor,
    Vector4 CustomOutlineColor,
    float ShadowOpacity,
    int Supersampling);

// Tune from final glyph and icon sizes. Quantize only at texture cache boundaries.
internal static class VectorRenderTuning
{
    // Shape coverage on the final pixel grid. A symmetric curve keeps 50%
    // coverage fixed, unlike gamma which also thickens every stroke.
    public static float ShapeCoverage(float coverage, float sharpness)
    {
        var amount = Math.Clamp(2f * (sharpness - 1f), -0.4f, 0.9f);
        return coverage + amount * coverage * (1f - coverage) * (2f * coverage - 1f);
    }

    private static readonly double[] Linear = Enumerable.Range(0, 256).Select(i =>
    {
        var s = i / 255d;
        return s <= .04045 ? s / 12.92 : Math.Pow((s + .055) / 1.055, 2.4);
    }).ToArray();

    private static double Luma(uint color) =>
        .2126 * Linear[color & 255] + .7152 * Linear[(color >> 8) & 255] + .0722 * Linear[(color >> 16) & 255];

    private static uint Pack(Vector4 c) => (uint)(c.X * 255) | ((uint)(c.Y * 255) << 8) | ((uint)(c.Z * 255) << 16);

    private static double Surface(Configuration config, bool dark, bool playlist) =>
        !playlist && (config.ThemeStyle is OverlayThemeStyle.Custom or OverlayThemeStyle.TransparentLyric or OverlayThemeStyle.NetEaseRed)
            ? Luma(Pack(config.CustomBackgroundColor)) : dark ? .024 : .89;

    private static float Bias(Configuration config) => config.Edges switch
    {
        EdgeMode.Soft => -.10f,
        EdgeMode.Crisp => .10f,
        _ => 0,
    };

    public static float Icon(Configuration config, bool dark, float pixels, Vector4 ink, bool playlist = false)
    {
        if (config.Edges == EdgeMode.Manual)
            return Math.Clamp(config.VectorTextSharpness + .06f, .90f, 1.50f);
        var edges = AdaptiveEdges.Resolve(20, pixels, 0, playlist ? 1 : config.BackgroundOpacity,
            Luma(Pack(ink)), Surface(config, dark, playlist), false);
        return Math.Clamp((float)edges.IconSharpness + Bias(config), .9f, 1.5f);
    }

    public static ResolvedVectorTuning Resolve(Configuration config, bool isDarkSurface,
        float fontSizePx, uint foreground, bool playlist = false)
    {
        var edges = AdaptiveEdges.Resolve(fontSizePx, 18, config.Display.FontWeight,
            playlist ? 1 : config.BackgroundOpacity, Luma(foreground), Surface(config, isDarkSurface, playlist),
            config.TextShadow, config.TextShadowOpacity);
        var samples = (int)Math.Round(edges.DesiredSamples);
        if (config.Edges == EdgeMode.Manual)
            return new(config.VectorTextSharpness, config.TextOutlineThickness, config.TextOutlineAutoColor,
                config.TextOutlineColor, config.TextShadow ? config.TextShadowOpacity : 0, Math.Min(3, samples));

        return new(Math.Clamp((float)edges.TextSharpness + Bias(config), .85f, 1.5f),
            (float)edges.OutlinePx, true, config.TextOutlineColor, (float)edges.ShadowAlpha, samples);
    }
}
