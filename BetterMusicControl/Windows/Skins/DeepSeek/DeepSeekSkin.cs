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

internal sealed class DeepSeekSkin(DeepSeekSkinAssets assets) : IOverlaySkin
{
    public void DrawCard(ImDrawListPtr draw, Vector2 pos, Vector2 size, float radius,
        float bgOpacity, float borderOpacity, float scale, float hoverEased, float frameNowTimeF, float eqActivityAnim)
    {
        DeepSeekSkinAssets.DrawOceanAquariumCard(
            draw,
            pos,
            size,
            radius,
            bgOpacity,
            borderOpacity,
            scale,
            hoverEased,
            frameNowTimeF,
            eqActivityAnim,
            isPlaylist: false);
    }

    public void DrawOrnaments(ImDrawListPtr draw, Vector2 cardPos, Vector2 cardSize, Vector2 vinylCenter,
        float vinylDiameter, float scale, float surfaceAlpha, bool isMini, bool mirrored, bool playing,
        float frameNowTimeF, float eqActivityAnim, float miniExpandProgress, float modernHoverProgress)
    {
        var time = frameNowTimeF;
        // 1. Sleek frosted ocean-glass "DEEPSEEK" pill badge straddling the top roof opposite the lounging Whale-chan
        if (surfaceAlpha > 0.02f)
        {
            var badgeX = mirrored
                ? cardPos.X + cardSize.X - 114f * scale
                : cardPos.X + 114f * scale;
            DeepSeekSkinAssets.DrawOceanBadgePill(
                draw,
                new Vector2(badgeX, cardPos.Y),
                scale,
                surfaceAlpha,
                time,
                playing,
                "DEEPSEEK");
        }

        // 2. Rooftop cozy lounging Whale-chan + DeepSeek baby whale resting right on top of the aquarium roof
        var loungeReveal = isMini ? SmoothStep(SubProgress(miniExpandProgress, 0.35f, 1.0f)) : 1f;
        if (loungeReveal > 0.01f)
        {
            var popScale = isMini ? (0.86f + 0.14f * EaseOutCubic(loungeReveal)) : 1f;
            var loungeW = Math.Clamp(cardSize.X * 0.22f, 90f * scale, 102f * scale) * popScale;
            var bobY = -MathF.Abs(MathF.Sin(time * 2.3f)) * 1.8f * scale * eqActivityAnim;
            var slideY = isMini ? (1f - EaseOutCubic(loungeReveal)) * 10f * scale : 0f;

            var loungeX = mirrored
                ? cardPos.X + 76f * scale
                : cardPos.X + cardSize.X - 78f * scale;
            var loungeBottom = new Vector2(loungeX, cardPos.Y + 7f * scale + bobY + slideY);

            assets.TryDrawLoungingChibi(
                draw,
                loungeBottom,
                loungeW,
                loungeReveal,
                flipHorizontal: mirrored);

            // 2 delicate floating glossy ocean bubbles drifting softly beside her
            var sideDir = mirrored ? -1f : 1f;
            var bCycle1 = (time * 0.35f) % 1f;
            var bCycle2 = (time * 0.28f + 0.52f) % 1f;
            DeepSeekSkinAssets.DrawOceanBubble(
                draw,
                new Vector2(loungeX + sideDir * 52f * scale, cardPos.Y - 12f * scale - bCycle1 * 28f * scale),
                4.0f * scale,
                MathF.Sin(bCycle1 * MathF.PI) * 0.90f * loungeReveal);
            DeepSeekSkinAssets.DrawOceanBubble(
                draw,
                new Vector2(loungeX + sideDir * 60f * scale, cardPos.Y - 4f * scale - bCycle2 * 22f * scale),
                2.6f * scale,
                MathF.Sin(bCycle2 * MathF.PI) * 0.85f * loungeReveal);
        }

        // 3. Mini Mode collapsed sitting Whale-chan cradling baby whale riding on the upper curve of the spinning ocean vinyl orb
        if (isMini)
        {
            var sitAlpha = 1f - SmoothStep(SubProgress(miniExpandProgress, 0.0f, 0.42f));
            if (sitAlpha > 0.01f)
            {
                var sitScale = 0.88f + 0.12f * sitAlpha;
                var sitH = Math.Clamp(vinylDiameter * 0.90f, 68f * scale, 148f * scale) * sitScale;
                var bob = -MathF.Abs(MathF.Sin(time * 2.4f)) * 2.2f * scale * eqActivityAnim;
                var sway = MathF.Sin(time * 1.25f) * 0.024f * eqActivityAnim;
                var sitCenter = new Vector2(
                    vinylCenter.X + vinylDiameter * 0.12f,
                    vinylCenter.Y - vinylDiameter * 0.44f - sitH * 0.24f + bob);
                assets.TryDrawSittingChibi(draw, sitCenter, sitH, sitAlpha, flipHorizontal: false, tiltRadians: sway);
            }
        }
    }
}
