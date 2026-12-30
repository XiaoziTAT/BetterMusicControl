using Dalamud.Plugin.Services;
using static BetterMusicControl.Windows.OverlayLayout;
using static BetterMusicControl.Windows.DrawingPrimitives;
using static BetterMusicControl.Windows.AnimationMath;
using static BetterMusicControl.Windows.OverlayPalette;
using System.Numerics;
using BetterMusicControl.Core;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;

namespace BetterMusicControl.Windows;

internal sealed class CardSurface(Configuration config, OverlayPalette palette, OverlayFrameClock clock,
    ITextureProvider textures)
{
    private const float ModernBackdropFadeSeconds = 0.40f;
    private string cachedModernBackdropPath = string.Empty;
    private bool cachedModernBackdropExists;
    private ISharedImmediateTexture? cachedModernBackdropTexture;
    private string prevModernBackdropPath = string.Empty;
    private ISharedImmediateTexture? prevModernBackdropTexture;
    private float modernBackdropCrossfade = 1f;
    private Vector4 modernSurfaceTint = new(0.07f, 0.76f, 0.43f, 1f);

    public Vector4 Tint => modernSurfaceTint;

    public void Reset()
    {
        modernBackdropCrossfade = 1f;
        prevModernBackdropPath = string.Empty;
        prevModernBackdropTexture = null;
    }

    public void ClearTextures()
    {
        cachedModernBackdropTexture = null;
        prevModernBackdropTexture = null;
        cachedModernBackdropPath = string.Empty;
        prevModernBackdropPath = string.Empty;
        cachedModernBackdropExists = false;
    }

    private void DrawBackdrop(ImDrawListPtr draw, ISharedImmediateTexture? textureHandle, Vector2 min, Vector2 max, float alpha, float radius)
    {
        if (alpha <= 0.001f || textureHandle is null || max.X <= min.X || max.Y <= min.Y)
        {
            return;
        }

        try
        {
            var texture = textureHandle.GetWrapOrDefault();
            if (texture != null)
            {
                draw.AddImageRounded(
                    texture.Handle,
                    min,
                    max,
                    Vector2.Zero,
                    Vector2.One,
                    ImGui.GetColorU32(new Vector4(1f, 1f, 1f, Math.Clamp(alpha, 0f, 1f))),
                    radius);
            }
        }
        catch
        {
        }
    }

    public void DrawSurface(IOverlaySkin? skin, Vector2 pos, Vector2 size, MediaSnapshot state, float scale, float deltaTime, float hoverEased)
    {
        var radius = config.CornerRadius * scale;
        var draw = ImGui.GetWindowDrawList();
        var end = pos + size;
        var accent = palette.AccentColor;

        var nextBackdrop = config.ShowCoverBackdrop ? (state.BlurredCoverPath ?? string.Empty) : string.Empty;
        if (!string.Equals(nextBackdrop, cachedModernBackdropPath, StringComparison.Ordinal))
        {
            if (cachedModernBackdropExists && cachedModernBackdropTexture is not null)
            {
                prevModernBackdropPath = cachedModernBackdropPath;
                prevModernBackdropTexture = cachedModernBackdropTexture;
                modernBackdropCrossfade = 0f;
            }

            cachedModernBackdropPath = nextBackdrop;
            cachedModernBackdropExists = nextBackdrop.Length > 0 && File.Exists(nextBackdrop);
            cachedModernBackdropTexture = cachedModernBackdropExists
                ? textures.GetFromFile(nextBackdrop)
                : null;
        }

        if (modernBackdropCrossfade < 1f)
        {
            modernBackdropCrossfade = Math.Clamp(
                modernBackdropCrossfade + deltaTime / ModernBackdropFadeSeconds,
                0f,
                1f);
            if (modernBackdropCrossfade >= 1f)
            {
                prevModernBackdropPath = string.Empty;
                prevModernBackdropTexture = null;
            }
        }

        var targetTint = state.HasSession && state.CoverAccent.W > 0.05f
            ? state.CoverAccent
            : accent;
        modernSurfaceTint = Vector4.Lerp(modernSurfaceTint, targetTint, 1f - MathF.Exp(-deltaTime * 4.5f));

        var backdropEased = SmoothStep(modernBackdropCrossfade);
        var hasBackdrop = config.ShowCoverBackdrop && (cachedModernBackdropExists || prevModernBackdropTexture is not null);
        var backdropStrength = config.ShowCoverBackdrop
            ? config.CoverBackdropOpacity * Math.Clamp(config.BackgroundOpacity + 0.15f, 0f, 1f)
            : 0f;
        if (backdropStrength > 0.005f)
        {
            if (prevModernBackdropTexture is not null && backdropEased < 0.999f)
            {
                DrawBackdrop(draw, prevModernBackdropTexture, pos, end, backdropStrength * (1f - backdropEased), radius);
            }

            if (cachedModernBackdropTexture is not null)
            {
                DrawBackdrop(draw, cachedModernBackdropTexture, pos, end, backdropStrength * backdropEased, radius);
            }
        }

        var bgOpacity = config.BackgroundOpacity;
        var borderOpacity = config.BorderOpacity;

        if (skin is not null)
        {
            skin.DrawCard(draw, pos, size, radius, bgOpacity, borderOpacity, scale, hoverEased, clock.Time, clock.Activity);
            return;
        }

        var darkSurface = palette.IsDark;

        if (bgOpacity > 0.004f)
        {
            float r, g, b;
            if (palette.IsCustomTheme)
            {
                var custom = config.CustomBackgroundColor;
                var tintMix = config.ShowCoverBackdrop ? 0.05f : 0f;
                r = Math.Clamp(custom.X * (1f - tintMix) + modernSurfaceTint.X * tintMix, 0f, 1f);
                g = Math.Clamp(custom.Y * (1f - tintMix) + modernSurfaceTint.Y * tintMix, 0f, 1f);
                b = Math.Clamp(custom.Z * (1f - tintMix) + modernSurfaceTint.Z * tintMix, 0f, 1f);
            }
            else if (darkSurface)
            {
                r = Math.Clamp(0.085f + modernSurfaceTint.X * 0.055f, 0f, 1f);
                g = Math.Clamp(0.095f + modernSurfaceTint.Y * 0.055f, 0f, 1f);
                b = Math.Clamp(0.125f + modernSurfaceTint.Z * 0.065f, 0f, 1f);
            }
            else
            {
                r = Math.Clamp(0.968f + (modernSurfaceTint.X - 0.5f) * 0.024f, 0f, 1f);
                g = Math.Clamp(0.974f + (modernSurfaceTint.Y - 0.5f) * 0.024f, 0f, 1f);
                b = Math.Clamp(0.985f + (modernSurfaceTint.Z - 0.5f) * 0.024f, 0f, 1f);
            }

            var hoverDrop = hasBackdrop ? hoverEased * 0.03f : 0f;
            var fillAlpha = Math.Clamp(bgOpacity - hoverDrop, 0f, 1f);
            draw.AddRectFilled(pos, end, ImGui.GetColorU32(new Vector4(r, g, b, fillAlpha)), radius);
        }

        if (borderOpacity > 0.004f)
        {
            var sheenInset = radius * (0.80f - hoverEased * 0.22f);
            if (darkSurface)
            {
                draw.AddLine(
                    new Vector2(pos.X + sheenInset, pos.Y + 1.2f * scale),
                    new Vector2(end.X - sheenInset, pos.Y + 1.2f * scale),
                    ImGui.GetColorU32(new Vector4(1f, 1f, 1f, (0.16f + hoverEased * 0.12f) * borderOpacity)),
                    (1.1f + hoverEased * 0.25f) * scale);

                draw.AddRect(
                    pos + new Vector2(0.5f * scale),
                    end - new Vector2(0.5f * scale),
                    ImGui.GetColorU32(new Vector4(0.88f, 0.93f, 1f, (0.12f + hoverEased * 0.09f) * borderOpacity)),
                    radius,
                    ImDrawFlags.None,
                    1.1f * scale);
            }
            else
            {
                draw.AddLine(
                    new Vector2(pos.X + sheenInset, pos.Y + 1.25f * scale),
                    new Vector2(end.X - sheenInset, pos.Y + 1.25f * scale),
                    ImGui.GetColorU32(new Vector4(1f, 1f, 1f, (0.72f + hoverEased * 0.20f) * borderOpacity)),
                    (1.2f + hoverEased * 0.3f) * scale);

                var borderR = 0.16f + (modernSurfaceTint.X - 0.16f) * hoverEased * 0.25f;
                var borderG = 0.20f + (modernSurfaceTint.Y - 0.20f) * hoverEased * 0.25f;
                var borderB = 0.27f + (modernSurfaceTint.Z - 0.27f) * hoverEased * 0.25f;
                draw.AddRect(
                    pos + new Vector2(0.5f * scale),
                    end - new Vector2(0.5f * scale),
                    ImGui.GetColorU32(new Vector4(borderR, borderG, borderB, (0.11f + hoverEased * 0.07f) * borderOpacity)),
                    radius,
                    ImDrawFlags.None,
                    1.1f * scale);
            }
        }
    }
}
