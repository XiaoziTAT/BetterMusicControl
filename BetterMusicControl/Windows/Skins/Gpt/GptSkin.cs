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

internal sealed class GptSkin(GptSkinAssets assets) : IOverlaySkin
{
    public void DrawCard(ImDrawListPtr draw, Vector2 pos, Vector2 size, float radius,
        float bgOpacity, float borderOpacity, float scale, float hoverEased, float frameNowTimeF, float eqActivityAnim)
    {
        GptSkinAssets.DrawSilverArcaneCard(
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
            magicCircleTexture: assets.GetMagicCircleTexture());
    }

    public void DrawOrnaments(ImDrawListPtr draw, Vector2 cardPos, Vector2 cardSize, Vector2 vinylCenter,
        float vinylDiameter, float scale, float surfaceAlpha, bool isMini, bool mirrored, bool playing,
        float frameNowTimeF, float eqActivityAnim, float miniExpandProgress, float modernHoverProgress)
    {
        var time = frameNowTimeF;
        // 1. Expanded overlay: winking silver-note chibi GPT hugging the right corner
        //    flush with the bottom silver border (IME-skin style).
        var chibiReveal = isMini ? SmoothStep(SubProgress(miniExpandProgress, 0.25f, 1.0f)) : 1f;
        if (chibiReveal > 0.01f && surfaceAlpha > 0.01f)
        {
            assets.DrawMainChibiFront(
                draw,
                cardPos,
                cardSize,
                scale,
                surfaceAlpha * chibiReveal,
                time,
                modernHoverProgress,
                eqActivityAnim,
                mirrored);
        }

        // 2. Mini vinyl mode (collapsed): cheerful closed-eye smile chibi GPT cradling her starlight orb.
        if (isMini)
        {
            var sitAlpha = 1f - SmoothStep(SubProgress(miniExpandProgress, 0.0f, 0.42f));
            if (sitAlpha > 0.01f)
            {
                assets.DrawMiniChibi(
                    draw,
                    vinylCenter,
                    vinylDiameter,
                    scale,
                    sitAlpha,
                    time,
                    eqActivityAnim);
            }
        }
    }
}
