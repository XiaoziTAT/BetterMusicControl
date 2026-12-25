using System.Drawing;
using System.Numerics;
using BetterMusicControl.Core;

namespace BetterMusicControl.Windows;

internal readonly record struct AdaptiveLayoutProposal(
    float UiScale,
    float PrimaryFontSize,
    float SecondaryFontSize,
    float PlaylistFontSize,
    float FontWeight,
    string Summary);

/// <summary>
/// Computes a single, stable typography/layout model for the game viewport, Windows DPI,
/// Dalamud global scale, theme, and the selected font face.
/// </summary>
internal static class AdaptiveLayoutEngine
{
    private static readonly Lazy<float> SystemDpiScale = new(QuerySystemDpiScale);

    public static AdaptiveLayoutProposal Compute(
        Vector2 viewportSize,
        float dalamudGlobalScale,
        OverlayThemeStyle themeStyle,
        OverlayFontSource fontSource,
        string? selectedFontName = null)
    {
        var vpW = MathF.Max(640f, viewportSize.X);
        var vpH = MathF.Max(480f, viewportSize.Y);
        var dpiScale = SystemDpiScale.Value;
        var globalScale = Math.Clamp(dalamudGlobalScale, 0.75f, 3.0f);

        var heightFactor = Math.Clamp(vpH / 1080f, 0.70f, 2.20f);
        var widthFactor = Math.Clamp(vpW / 1920f, 0.70f, 2.20f);
        var effectiveScreenFactor = MathF.Min(heightFactor, widthFactor * 1.15f);
        var screenScale = 1f + (effectiveScreenFactor - 1f) * 0.48f;

        // The isolated atlas uses UndoGlobalScale. Apply the user's Dalamud preference once,
        // here, instead of letting it multiply a font which was already scaled by UiScale.
        var dpiDelta = (Math.Clamp(dpiScale, 1.0f, 2.0f) - 1.0f) * 0.14f;
        var globalDelta = globalScale >= 1.0f
            ? MathF.Min(0.22f, MathF.Sqrt(globalScale - 1.0f) * 0.12f)
            : (globalScale - 1.0f) * 0.15f;
        var rawScale = screenScale + dpiDelta + globalDelta;
        var uiScale = Math.Clamp(MathF.Round(rawScale * 50f) / 50f, 0.80f, 1.56f);

        // Calculate target physical pixels first. OverlayFontManager multiplies its configured
        // logical sizes by UiScale, so storing these target pixels directly would double-count it.
        // CJK faces also have different cap-height/side-bearing metrics, so compensate with a
        // conservative face profile while leaving manual font sizes untouched.
        var fontVisualScale = GetFontVisualScale(fontSource, selectedFontName);
        var screenTextFactor = Math.Clamp(1f + (effectiveScreenFactor - 1f) * 0.32f, 0.88f, 1.28f);
        var dpiTextFactor = 1f + (Math.Clamp(dpiScale, 1.0f, 2.0f) - 1.0f) * 0.05f;
        var globalTextFactor = 1f + globalDelta;
        var lyricThemeBonus = themeStyle == OverlayThemeStyle.TransparentLyric ? 1.0f : 0f;

        var targetPrimaryPx = Math.Clamp(20.5f * screenTextFactor * dpiTextFactor * globalTextFactor + lyricThemeBonus, 17f, 29f);
        var targetSecondaryPx = Math.Clamp(targetPrimaryPx * 0.66f, 12f, 18f);
        var targetPlaylistPx = Math.Clamp(14.5f * screenTextFactor * dpiTextFactor * globalTextFactor, 12.5f, 21f);
        var fontWeight = GetAutoFontWeight(fontSource, selectedFontName, effectiveScreenFactor, globalScale, dpiScale);
        var effectiveScale = MathF.Max(0.01f, uiScale * fontVisualScale);
        var weightSizeCorrection = Math.Clamp(1f - (fontWeight - 0.55f) * 0.035f, 0.975f, 1.02f);
        targetPrimaryPx *= weightSizeCorrection;
        targetSecondaryPx *= weightSizeCorrection;
        targetPlaylistPx *= weightSizeCorrection;

        var primarySize = Math.Clamp(MathF.Round(targetPrimaryPx / effectiveScale * 10f) / 10f, 13f, 36f);
        var secondarySize = Math.Clamp(MathF.Round(targetSecondaryPx / effectiveScale * 10f) / 10f, 10f, 24f);
        var playlistSize = Math.Clamp(MathF.Round(targetPlaylistPx / effectiveScale * 10f) / 10f, 11f, 26f);

        var summary = $"自动适配 {vpW:F0}×{vpH:F0} · DPI {dpiScale * 100f:F0}% · 卫月 {globalScale * 100f:F0}%"
            + $" · 界面 {uiScale * 100f:F0}% · 字体修正 {fontVisualScale:F2}x"
            + $" · 实际字号 {targetPrimaryPx:F1}/{targetSecondaryPx:F1}/{targetPlaylistPx:F1}px"
            + $" · 字重 {fontWeight * 100f:F0}%";
        return new AdaptiveLayoutProposal(uiScale, primarySize, secondarySize, playlistSize, fontWeight, summary);
    }

    private static float GetAutoFontWeight(
        OverlayFontSource source,
        string? selectedFontName,
        float effectiveScreenFactor,
        float globalScale,
        float dpiScale)
    {
        var baseWeight = source switch
        {
            OverlayFontSource.NotoSansCjkMedium => 0.68f,
            OverlayFontSource.NotoSansCjkRegular => 0.60f,
            OverlayFontSource.GameAxis => 0.48f,
            _ => 0.63f,
        };

        var name = selectedFontName ?? string.Empty;
        if (name.Contains("light", StringComparison.OrdinalIgnoreCase)
            || name.Contains("thin", StringComparison.OrdinalIgnoreCase)
            || name.Contains("细", StringComparison.Ordinal))
        {
            baseWeight += 0.08f;
        }

        var densityCorrection = Math.Clamp((1.0f - effectiveScreenFactor) * 0.06f, -0.02f, 0.05f);
        var dpiCorrection = (Math.Clamp(dpiScale, 1.0f, 2.0f) - 1.0f) * -0.02f;
        var globalCorrection = globalScale < 1.0f ? (1.0f - globalScale) * 0.04f : 0f;
        return Math.Clamp(baseWeight + densityCorrection + dpiCorrection + globalCorrection, 0.35f, 0.88f);
    }

    /// <summary>
    /// Empirical visual correction for faces with different CJK em-box metrics. It is only
    /// consumed by automatic sizing, so a manually entered font size remains unchanged.
    /// </summary>
    public static float GetFontVisualScale(OverlayFontSource source, string? selectedFontName = null)
    {
        if (source == OverlayFontSource.NotoSansCjkMedium)
        {
            return 1.06f;
        }

        if (source == OverlayFontSource.NotoSansCjkRegular)
        {
            return 1.04f;
        }

        if (source == OverlayFontSource.GameAxis)
        {
            return 0.98f;
        }

        var name = selectedFontName ?? string.Empty;
        if (name.Contains("noto", StringComparison.OrdinalIgnoreCase)
            || name.Contains("sourcehan", StringComparison.OrdinalIgnoreCase)
            || name.Contains("source han", StringComparison.OrdinalIgnoreCase)
            || name.Contains("思源", StringComparison.OrdinalIgnoreCase))
        {
            return 1.06f;
        }

        if (name.Contains("msyh", StringComparison.OrdinalIgnoreCase)
            || name.Contains("yahei", StringComparison.OrdinalIgnoreCase)
            || name.Contains("segoe", StringComparison.OrdinalIgnoreCase))
        {
            return 1.00f;
        }

        return 1.02f;
    }

    private static float QuerySystemDpiScale()
    {
        try
        {
            using var bmp = new Bitmap(1, 1);
            using var g = Graphics.FromImage(bmp);
            if (g.DpiY > 48f && g.DpiY < 480f)
            {
                return Math.Clamp(g.DpiY / 96f, 1.0f, 2.5f);
            }
        }
        catch
        {
        }

        return 1.0f;
    }
}
