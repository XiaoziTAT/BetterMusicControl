using System.Numerics;
using BetterMusicControl.Core;

namespace BetterMusicControl.Windows;

internal readonly record struct ResolvedVectorTuning(
    float TextSharpness,
    float OutlineThicknessPx,
    bool AutoOutlineColor,
    Vector4 CustomOutlineColor,
    float ShadowOpacity,
    float IconSharpness,
    int Supersampling,
    string Summary);

/// <summary>
/// Resolves optimal vector text & icon rendering parameters automatically from the
/// current theme surface, background opacity, viewport resolution (1080p / 2K / 4K),
/// and actual target pixel size when VectorRenderAutoTune is enabled.
/// </summary>
internal static class VectorRenderTuning
{
    // Shape coverage on the final pixel grid. A symmetric curve keeps 50%
    // coverage fixed, unlike gamma which also thickens every stroke.
    public static float ShapeCoverage(float coverage, float sharpness)
    {
        var amount = Math.Clamp(2f * (sharpness - 1f), -0.4f, 0.9f);
        return coverage + amount * coverage * (1f - coverage) * (2f * coverage - 1f);
    }

    public static bool IsDarkThemeSurface(Configuration config) => config.ThemeStyle switch
    {
        OverlayThemeStyle.Dark or OverlayThemeStyle.DeepSeekWhale or OverlayThemeStyle.GptDragon => true,
        OverlayThemeStyle.Light or OverlayThemeStyle.GeminiAnime or OverlayThemeStyle.ClaudeOjousama or OverlayThemeStyle.Jokebear => false,
        OverlayThemeStyle.Custom or OverlayThemeStyle.TransparentLyric or OverlayThemeStyle.NetEaseRed =>
            (config.CustomBackgroundColor.X * 0.2126f
             + config.CustomBackgroundColor.Y * 0.7152f
             + config.CustomBackgroundColor.Z * 0.0722f) < 0.52f,
        _ => false,
    };

    public static ResolvedVectorTuning Resolve(
        Configuration config,
        bool isDarkSurface,
        float fontSizePx,
        float viewportHeight,
        bool includeSummary = false)
    {
        if (!config.VectorRenderAutoTune)
        {
            var manualSharp = Math.Clamp(config.VectorTextSharpness, 0.85f, 1.50f);
            var manualOutline = Math.Clamp(config.TextOutlineThickness, 0f, 3f);
            var manualShadow = config.TextShadow ? Math.Clamp(config.TextShadowOpacity, 0.1f, 1f) : 0f;
            var manualIconSharp = Math.Clamp(manualSharp + 0.06f, 0.90f, 1.50f);
            var manualSupersampling = ChooseSupersampling(fontSizePx, viewportHeight, config.FontWeight, autoTune: false);
            return new ResolvedVectorTuning(
                manualSharp,
                manualOutline,
                config.TextOutlineAutoColor,
                config.TextOutlineColor,
                manualShadow,
                manualIconSharp,
                manualSupersampling,
                includeSummary ? $"手动模式 · 锐度 {manualSharp:F2} · 描边 {manualOutline:F2} px" : string.Empty);
        }

        var (resLabel, resSharpDelta, iconResDelta) = viewportHeight switch
        {
            >= 1800f => ("4K", -0.04f, -0.04f),
            >= 1300f => ("2K", 0.00f, 0.00f),
            _ => ("1080p", 0.04f, 0.05f),
        };

        var isTransparent = config.ThemeStyle == OverlayThemeStyle.TransparentLyric
            || config.BackgroundOpacity < 0.35f;
        var isTranslucent = !isTransparent && config.BackgroundOpacity < 0.68f;

        var baseSharp = isTransparent
            ? 1.16f
            : isDarkSurface
                ? 1.12f
                : 1.22f;

        var sizeDelta = fontSizePx <= 15f
            ? 0.05f
            : fontSizePx >= 26f
                ? -0.04f
                : 0f;

        var textSharpness = Math.Clamp(MathF.Round(baseSharp + resSharpDelta + sizeDelta, 2), 1.02f, 1.38f);

        float outlinePx;
        float shadowOpacity;
        string sceneLabel;
        if (isTransparent)
        {
            outlinePx = Math.Clamp(MathF.Round(fontSizePx * 0.075f, 2), 1.15f, 2.05f);
            shadowOpacity = MathF.Max(config.TextShadow ? config.TextShadowOpacity : 0f, 0.62f);
            sceneLabel = "透明歌词";
        }
        else if (isTranslucent)
        {
            outlinePx = Math.Clamp(MathF.Round(fontSizePx * 0.032f, 2), 0.40f, 0.75f);
            shadowOpacity = config.TextShadow ? config.TextShadowOpacity : 0.25f;
            sceneLabel = "半透卡片";
        }
        else
        {
            outlinePx = 0.00f;
            shadowOpacity = config.TextShadow ? config.TextShadowOpacity : 0f;
            sceneLabel = isDarkSurface ? "深色卡片" : "浅色卡片";
        }

        var iconBaseSharp = isDarkSurface || isTransparent ? 1.16f : 1.26f;
        var iconSharpness = Math.Clamp(MathF.Round(iconBaseSharp + iconResDelta, 2), 1.05f, 1.42f);
        var supersampling = ChooseSupersampling(fontSizePx, viewportHeight, config.FontWeight, autoTune: true);

        var summary = includeSummary ? $"{resLabel} · {sceneLabel} · 锐度 {textSharpness:F2} · 描边 {outlinePx:F2} px" : string.Empty;
        return new ResolvedVectorTuning(
            textSharpness,
            outlinePx,
            AutoOutlineColor: true,
            config.TextOutlineColor,
            shadowOpacity,
            iconSharpness,
            supersampling,
            summary);
    }

    /// <summary>
    /// Couples supersampling to the final physical font size and viewport density. Small CJK
    /// text and typical title sizes get 4x coverage, larger text 2x or 3x.
    /// Long lines are still reduced by OverlayVectorTextCache when their buffers would be huge.
    /// </summary>
    private static int ChooseSupersampling(float fontSizePx, float viewportHeight, float fontWeight, bool autoTune)
    {
        var size = MathF.Max(8f, fontSizePx);
        var weight = Math.Clamp(fontWeight, 0f, 1f);
        var result = size <= 24f ? 4 : size <= 36f ? 3 : 2;
        if (size <= 30f && (weight <= 0.32f || weight >= 0.70f))
        {
            result = Math.Min(4, result + 1);
        }

        if (viewportHeight >= 2160f && size >= 28f)
        {
            result = Math.Min(result, 3);
        }

        return autoTune ? Math.Clamp(result, 2, 4) : Math.Clamp(result, 2, 3);
    }
}
