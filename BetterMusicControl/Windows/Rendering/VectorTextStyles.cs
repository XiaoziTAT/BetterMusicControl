namespace BetterMusicControl.Windows;

internal static class VectorTextStyles
{
    // Playlist text uses a solid surface and no outline. Overlay text respects the theme outline.
    public static VectorTextSpec Create(Configuration config, bool isDark, float frameViewportHeight,
        string fontPath, string text, float fontSize, uint color, bool bold, bool playlist = false)
    {
        // Dear ImGui packs uint color in ABGR order (R in low byte).
        var r = color & 0xFFu;
        var g = (color >> 8) & 0xFFu;
        var b = (color >> 16) & 0xFFu;
        var fillRgb = (r << 16) | (g << 8) | b;

        var tuning = VectorRenderTuning.Resolve(
            config,
            isDark,
            fontSize,
            frameViewportHeight);

        uint outlineRgba;
        if (playlist) outlineRgba = 0;
        else if (tuning.AutoOutlineColor)
        {
            var lum = (r * 0.2126f + g * 0.7152f + b * 0.0722f) / 255f;
            outlineRgba = lum >= 0.48f ? 0xE8080A10u : 0xE0FCFDFDu;
        }
        else
        {
            var oc = tuning.CustomOutlineColor;
            var or = (uint)Math.Clamp((int)MathF.Round(oc.X * 255f), 0, 255);
            var og = (uint)Math.Clamp((int)MathF.Round(oc.Y * 255f), 0, 255);
            var ob = (uint)Math.Clamp((int)MathF.Round(oc.Z * 255f), 0, 255);
            var oa = (uint)Math.Clamp((int)MathF.Round(oc.W * 255f), 0, 255);
            outlineRgba = (oa << 24) | (or << 16) | (og << 8) | ob;
        }

        return new VectorTextSpec(
            text,
            config.FontSource,
            fontPath,
            (int)MathF.Max(1f, MathF.Round(fontSize)),
            bold,
            fillRgb,
            playlist ? 0 : (int)MathF.Round(tuning.OutlineThicknessPx * 100f),
            outlineRgba,
            playlist ? (config.TextShadow ? (int)MathF.Round(Math.Clamp(config.TextShadowOpacity, 0.1f, 1f) * 100f) : 0)
                : (int)MathF.Round(tuning.ShadowOpacity * 100f),
            (int)MathF.Round(tuning.TextSharpness * 100f),
            (int)MathF.Round(config.FontWeight * 100f),
            tuning.Supersampling);
    }

}
