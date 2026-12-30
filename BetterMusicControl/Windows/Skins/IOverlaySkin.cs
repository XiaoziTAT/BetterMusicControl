using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace BetterMusicControl.Windows;

// Both passes use the same skin instance. Window owns the clip stack and lifetime of textures.
internal interface IOverlaySkin
{
    void DrawCard(ImDrawListPtr draw, Vector2 pos, Vector2 size, float radius,
        float bgOpacity, float borderOpacity, float scale, float hoverEased, float frameNowTimeF, float eqActivityAnim);

    void DrawOrnaments(ImDrawListPtr draw, Vector2 cardPos, Vector2 cardSize, Vector2 vinylCenter,
        float vinylDiameter, float scale, float surfaceAlpha, bool isMini, bool mirrored, bool playing,
        float frameNowTimeF, float eqActivityAnim, float miniExpandProgress, float modernHoverProgress);
}
