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

internal sealed class JokebearSkin(JokebearSkinAssets assets) : IOverlaySkin
{
    public void DrawCard(ImDrawListPtr draw, Vector2 pos, Vector2 size, float radius,
        float bgOpacity, float borderOpacity, float scale, float hoverEased, float frameNowTimeF, float eqActivityAnim)
    {
        JokebearSkinAssets.DrawDoodleWindowCard(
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
            isPlaylist: false,
            dotGridTexture: assets.GetDotGridTexture());
    }

    public void DrawOrnaments(ImDrawListPtr draw, Vector2 cardPos, Vector2 cardSize, Vector2 vinylCenter,
        float vinylDiameter, float scale, float surfaceAlpha, bool isMini, bool mirrored, bool playing,
        float frameNowTimeF, float eqActivityAnim, float miniExpandProgress, float modernHoverProgress)
    {
        var time = frameNowTimeF;
        // Distinct pose per mode:
        // - Lyrics idle mode (not mini, unhovered): Pose 2 (lounging chin-resting bear on roof)
        // - Expanded controls mode (hovered or mini expanded): Pose 1 (headphones vibing bear on right corner)
        // - Mini collapsed mode: Pose 3 (peeking bow bear gripping the top of the sketch vinyl)
        if (isMini)
        {
            var controlsReveal = SmoothStep(SubProgress(miniExpandProgress, 0.28f, 1.0f));
            if (controlsReveal > 0.01f && surfaceAlpha > 0.01f)
            {
                assets.DrawControlsBear(
                    draw,
                    cardPos,
                    cardSize,
                    scale,
                    surfaceAlpha * controlsReveal,
                    time,
                    eqActivityAnim,
                    mirrored);
            }

            var miniReveal = 1f - SmoothStep(SubProgress(miniExpandProgress, 0.0f, 0.42f));
            if (miniReveal > 0.01f)
            {
                assets.DrawMiniBear(
                    draw,
                    vinylCenter,
                    vinylDiameter,
                    scale,
                    miniReveal,
                    time,
                    eqActivityAnim);
            }
        }
        else if (surfaceAlpha > 0.01f)
        {
            var hoverBlend = SmoothStep(modernHoverProgress);
            var lyricsAlpha = (1f - hoverBlend) * surfaceAlpha;
            var controlsAlpha = hoverBlend * surfaceAlpha;

            if (lyricsAlpha > 0.01f)
            {
                assets.DrawLyricsBear(
                    draw,
                    cardPos,
                    cardSize,
                    scale,
                    lyricsAlpha,
                    time,
                    eqActivityAnim,
                    mirrored);
            }

            if (controlsAlpha > 0.01f)
            {
                assets.DrawControlsBear(
                    draw,
                    cardPos,
                    cardSize,
                    scale,
                    controlsAlpha,
                    time,
                    eqActivityAnim,
                    mirrored);
            }
        }
    }
}
