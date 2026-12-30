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

internal sealed class GeminiSkin(GeminiSkinAssets assets) : IOverlaySkin
{
    public void DrawCard(ImDrawListPtr draw, Vector2 pos, Vector2 size, float radius,
        float bgOpacity, float borderOpacity, float scale, float hoverEased, float frameNowTimeF, float eqActivityAnim)
    {
        GeminiSkinAssets.DrawStarlightCardSurface(
            draw,
            pos,
            size,
            radius,
            bgOpacity,
            borderOpacity,
            scale,
            hoverEased,
            frameNowTimeF,
            isPlaylist: false);
    }

    public void DrawOrnaments(ImDrawListPtr draw, Vector2 cardPos, Vector2 cardSize, Vector2 vinylCenter,
        float vinylDiameter, float scale, float surfaceAlpha, bool isMini, bool mirrored, bool playing,
        float frameNowTimeF, float eqActivityAnim, float miniExpandProgress, float modernHoverProgress)
    {
        var time = frameNowTimeF;
        // 1. Sleek Y2K "✦ GEMINI" pill badge straddling the top border of the expanded card
        if (surfaceAlpha > 0.02f)
        {
            var badgeX = mirrored
                ? cardPos.X + cardSize.X - 114f * scale
                : cardPos.X + 114f * scale;
            GeminiSkinAssets.DrawTopBadgePill(
                draw,
                new Vector2(badgeX, cardPos.Y),
                scale,
                surfaceAlpha,
                time,
                playing,
                "GEMINI");
        }

        // 2. Full-body Q-version Gemini chibi breaking out of the outer edge (opposite the vinyl)
        var chibiReveal = isMini ? SmoothStep(SubProgress(miniExpandProgress, 0.35f, 1.0f)) : 1f;
        if (chibiReveal > 0.01f)
        {
            var popScale = isMini ? (0.86f + 0.14f * EaseOutCubic(chibiReveal)) : 1f;
            var chibiH = Math.Clamp(cardSize.Y + 24f * scale, 134f * scale, 178f * scale) * popScale;
            var bobY = -MathF.Abs(MathF.Sin(time * 3.0f)) * 2.8f * scale * eqActivityAnim;
            var sway = MathF.Sin(time * 1.5f) * 0.022f * eqActivityAnim;
            var slideOffset = isMini ? (1f - EaseOutCubic(chibiReveal)) * 12f * scale : 0f;

            var chibiX = mirrored
                ? cardPos.X - 8f * scale - slideOffset
                : cardPos.X + cardSize.X + 8f * scale + slideOffset;
            var chibiY = cardPos.Y + cardSize.Y - chibiH * 0.47f + 4f * scale + bobY;

            assets.TryDrawChibiFull(
                draw,
                new Vector2(chibiX, chibiY),
                chibiH,
                chibiReveal,
                flipHorizontal: mirrored,
                tiltRadians: mirrored ? -sway : sway);

            // Subtle twinkling floating starlight accents near her hair/ears
            var twinkleA = 0.65f + 0.35f * MathF.Sin(time * 3.4f);
            var starDir = mirrored ? -1f : 1f;
            GeminiSkinAssets.DrawFourPointStar(
                draw,
                new Vector2(chibiX + starDir * 36f * scale, cardPos.Y - 6f * scale + bobY * 0.6f),
                (5.2f + twinkleA * 1.6f) * scale,
                ImGui.GetColorU32(new Vector4(1f, 0.99f, 1f, 0.96f * chibiReveal)),
                ImGui.GetColorU32(new Vector4(GeminiSkinAssets.StarGold.X, GeminiSkinAssets.StarGold.Y, GeminiSkinAssets.StarGold.Z, 0.95f * chibiReveal)),
                1.0f * scale);
            GeminiSkinAssets.DrawFourPointStar(
                draw,
                new Vector2(chibiX + starDir * 44f * scale, cardPos.Y + 12f * scale - bobY * 0.4f),
                (3.4f + (1f - twinkleA) * 1.2f) * scale,
                ImGui.GetColorU32(new Vector4(GeminiSkinAssets.LilacPink.X, GeminiSkinAssets.LilacPink.Y, GeminiSkinAssets.LilacPink.Z, 0.92f * chibiReveal)),
                null,
                0f);
        }

        // 3. Mini Mode collapsed peeking chibi perched adorably right on top of the spinning vinyl
        if (isMini)
        {
            var peekAlpha = 1f - SmoothStep(SubProgress(miniExpandProgress, 0.0f, 0.42f));
            if (peekAlpha > 0.01f)
            {
                var peekScale = 0.88f + 0.12f * peekAlpha;
                var peekW = Math.Clamp(vinylDiameter * 0.78f, 48f * scale, 128f * scale) * peekScale;
                var bob = -MathF.Abs(MathF.Sin(time * 2.8f)) * 1.8f * scale * eqActivityAnim;
                var sway = MathF.Sin(time * 1.4f) * 0.025f * eqActivityAnim;
                var peekBottom = new Vector2(
                    vinylCenter.X,
                    vinylCenter.Y - vinylDiameter * 0.42f + 2f * scale + bob);
                assets.TryDrawChibiPeek(draw, peekBottom, peekW, peekAlpha, flipHorizontal: false, tiltRadians: sway);
            }
        }
    }
}
