using System.Drawing;
using System.Numerics;
using BetterMusicControl.Core;

namespace BetterMusicControl.Windows;

internal readonly record struct AdaptiveLayoutProposal(
    float UiScale,
    float PrimaryFontSize,
    float SecondaryFontSize,
    float PlaylistFontSize,
    string Summary);

/// <summary>
/// Computes harmonious UI scale and typography sizes (main lyric/title, secondary artist,
/// and playlist list text) based on game viewport dimensions, Windows display DPI,
/// Dalamud's global font scale preference, and active theme style.
/// </summary>
internal static class AdaptiveLayoutEngine
{
    private static readonly Lazy<float> SystemDpiScale = new(QuerySystemDpiScale);

    public static AdaptiveLayoutProposal Compute(
        Vector2 viewportSize,
        float dalamudGlobalScale,
        OverlayThemeStyle themeStyle)
    {
        var vpW = MathF.Max(640f, viewportSize.X);
        var vpH = MathF.Max(480f, viewportSize.Y);
        var dpiScale = SystemDpiScale.Value;
        var globalScale = Math.Clamp(dalamudGlobalScale, 0.75f, 3.0f);

        // Resolution-based base UI scale (1080p -> 1.00, 1440p/2K -> ~1.18, 2160p/4K -> ~1.44;
        // also respects narrow windowed widths so the card never crowds small screens).
        var heightFactor = Math.Clamp(vpH / 1080f, 0.70f, 2.20f);
        var widthFactor = Math.Clamp(vpW / 1920f, 0.70f, 2.20f);
        var effectiveScreenFactor = MathF.Min(heightFactor, widthFactor * 1.15f);
        var screenScale = 1f + (effectiveScreenFactor - 1f) * 0.48f;

        // Subtle Windows DPI influence (e.g. high-PPI 14" laptop at 150% DPI vs 27" desktop at 100%).
        var dpiDelta = (Math.Clamp(dpiScale, 1.0f, 2.0f) - 1.0f) * 0.14f;

        // Gentle response to Dalamud's global font scale preference: reflects user's preferred
        // reading size while smoothly saturating so even 200%-300% stays balanced on-screen.
        var globalDelta = globalScale >= 1.0f
            ? MathF.Min(0.24f, MathF.Sqrt(globalScale - 1.0f) * 0.18f)
            : (globalScale - 1.0f) * 0.35f;

        var rawScale = screenScale + dpiDelta + globalDelta;
        var uiScale = Math.Clamp(MathF.Round(rawScale * 50f) / 50f, 0.80f, 1.56f);

        // Harmonious typography ladder: keeps primary, secondary, and playlist sizes cleanly
        // proportioned and readable without overflowing card height or crowding playlist rows.
        var textPrefBoost = (globalScale >= 1.0f
            ? MathF.Min(3.0f, MathF.Sqrt(globalScale - 1.0f) * 2.2f)
            : (globalScale - 1.0f) * 4.0f)
            + (effectiveScreenFactor - 1.0f) * 2.0f;

        var lyricThemeBonus = themeStyle == OverlayThemeStyle.TransparentLyric ? 1.5f : 0f;

        var primarySize = Math.Clamp(MathF.Round(20.5f + textPrefBoost + lyricThemeBonus), 17f, 28f);
        var secondarySize = Math.Clamp(MathF.Round(primarySize * 0.66f), 12f, 18f);
        var playlistSize = Math.Clamp(MathF.Round(14.5f + textPrefBoost * 0.85f), 13f, 21f);

        var summary = $"已自动适配（{(int)MathF.Round(vpW)}×{(int)MathF.Round(vpH)} · DPI {dpiScale * 100f:F0}% · 卫月缩放 {globalScale * 100f:F0}%）："
            + $"界面 {uiScale * 100f:F0}% · 主字 {primarySize:F0}px · 副字 {secondarySize:F0}px · 歌单 {playlistSize:F0}px";

        return new AdaptiveLayoutProposal(uiScale, primarySize, secondarySize, playlistSize, summary);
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
