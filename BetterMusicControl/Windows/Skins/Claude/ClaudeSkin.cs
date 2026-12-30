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

internal sealed class ClaudeSkin(ClaudeSkinAssets assets) : IOverlaySkin
{
    public void DrawCard(ImDrawListPtr draw, Vector2 pos, Vector2 size, float radius,
        float bgOpacity, float borderOpacity, float scale, float hoverEased, float frameNowTimeF, float eqActivityAnim)
    {
        ClaudeSkinAssets.DrawTeaPartyCard(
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
        // 1. Black satin "CLAUDE" pill with gold piping straddling the roof
        if (surfaceAlpha > 0.02f)
        {
            var badgeX = mirrored
                ? cardPos.X + cardSize.X - 114f * scale
                : cardPos.X + 114f * scale;
            ClaudeSkinAssets.DrawBadgePill(draw, new Vector2(badgeX, cardPos.Y), scale, surfaceAlpha, time, playing, "CLAUDE");
        }

        // 2. The young lady lying on the roof reading her book, page-turn bob synced to playback
        var loungeReveal = isMini ? SmoothStep(SubProgress(miniExpandProgress, 0.35f, 1.0f)) : 1f;
        if (loungeReveal > 0.01f)
        {
            var popScale = isMini ? (0.86f + 0.14f * EaseOutCubic(loungeReveal)) : 1f;
            var loungeW = Math.Clamp(cardSize.X * 0.23f, 94f * scale, 108f * scale) * popScale;
            var bobY = -MathF.Abs(MathF.Sin(time * 1.9f)) * 1.4f * scale * eqActivityAnim;
            var slideY = isMini ? (1f - EaseOutCubic(loungeReveal)) * 10f * scale : 0f;
            var loungeX = mirrored
                ? cardPos.X + 80f * scale
                : cardPos.X + cardSize.X - 82f * scale;
            var loungeBottom = new Vector2(loungeX, cardPos.Y + 8f * scale + bobY + slideY);
            assets.TryDrawLoungingChibi(draw, loungeBottom, loungeW, loungeReveal, flipHorizontal: mirrored);

            // Two little flower sparks drifting up beside her like tea steam
            var sideDir = mirrored ? -1f : 1f;
            var c1 = (time * 0.30f) % 1f;
            var c2 = (time * 0.24f + 0.5f) % 1f;
            ClaudeSkinAssets.DrawSpark(
                draw,
                new Vector2(loungeX + sideDir * 58f * scale + MathF.Sin(time * 1.7f) * 3f * scale, cardPos.Y - 10f * scale - c1 * 26f * scale),
                4.4f * scale,
                time * 0.9f,
                ImGui.GetColorU32(new Vector4(ClaudeSkinAssets.Coral.X, ClaudeSkinAssets.Coral.Y, ClaudeSkinAssets.Coral.Z, MathF.Sin(c1 * MathF.PI) * 0.90f * loungeReveal)),
                0.30f,
                ImGui.GetColorU32(new Vector4(ClaudeSkinAssets.Gold.X, ClaudeSkinAssets.Gold.Y, ClaudeSkinAssets.Gold.Z, MathF.Sin(c1 * MathF.PI) * 0.90f * loungeReveal)));
            draw.AddCircleFilled(
                new Vector2(loungeX + sideDir * 66f * scale, cardPos.Y - 2f * scale - c2 * 20f * scale),
                1.8f * scale,
                ImGui.GetColorU32(new Vector4(ClaudeSkinAssets.Gold.X, ClaudeSkinAssets.Gold.Y, ClaudeSkinAssets.Gold.Z, MathF.Sin(c2 * MathF.PI) * 0.85f * loungeReveal)),
                10);
        }

        // 3. Mini mode: she sits on top of the spinning record sipping tea
        if (isMini)
        {
            var sitAlpha = 1f - SmoothStep(SubProgress(miniExpandProgress, 0.0f, 0.42f));
            if (sitAlpha > 0.01f)
            {
                var sitScale = 0.88f + 0.12f * sitAlpha;
                var sitH = Math.Clamp(vinylDiameter * 0.90f, 68f * scale, 148f * scale) * sitScale;
                var bob = -MathF.Abs(MathF.Sin(time * 2.0f)) * 1.8f * scale * eqActivityAnim;
                var sway = MathF.Sin(time * 1.1f) * 0.02f * eqActivityAnim;
                var sitCenter = new Vector2(
                    vinylCenter.X + vinylDiameter * 0.10f,
                    vinylCenter.Y - vinylDiameter * 0.44f - sitH * 0.24f + bob);
                assets.TryDrawSittingChibi(draw, sitCenter, sitH, sitAlpha, flipHorizontal: false, tiltRadians: sway);
            }
        }
    }
}
