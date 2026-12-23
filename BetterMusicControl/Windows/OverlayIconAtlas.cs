using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Plugin.Services;

namespace BetterMusicControl.Windows;

internal enum HdIcon
{
    Previous = 0,
    Next = 1,
    Play = 2,
    Pause = 3,
    Back = 4,
    List = 5,
    ModeCycle = 6,
    ModeSingle = 7,
    ModeRandom = 8,
    ModeOrder = 9,
    Lock = 10,
    Unlock = 11,
    Close = 12,
    VolumeMute = 13,
    VolumeOff = 14,
    VolumeLow = 15,
    VolumeHigh = 16,
    Music = 17,
    Settings = 18,
}

/// <summary>
/// Dual-mip HD vector icon atlas (48px & 96px cells, supersampled from 512x512
/// vector paths with pure-white RGB and smooth alpha) loaded from embedded
/// resources via Dalamud's ITextureProvider for halo-free GPU tinting.
/// </summary>
internal sealed class OverlayIconAtlas
{
    private const int IconCount = 19;
    private const int PadPx = 4;
    private const int SmallCellIconPx = 48;
    private const int LargeCellIconPx = 96;

    private readonly ISharedImmediateTexture atlas48;
    private readonly ISharedImmediateTexture atlas96;

    public OverlayIconAtlas(ITextureProvider textureProvider)
    {
        var assembly = typeof(OverlayIconAtlas).Assembly;
        atlas48 = textureProvider.GetFromManifestResource(assembly, "BetterMusicControl.Embedded.icons_hd_48.png");
        atlas96 = textureProvider.GetFromManifestResource(assembly, "BetterMusicControl.Embedded.icons_hd_96.png");
    }

    public bool TryDraw(
        ImDrawListPtr draw,
        HdIcon icon,
        Vector2 center,
        float drawSize,
        Vector4 color,
        float rotationRadians = 0f)
    {
        if (drawSize <= 1f || color.W <= 0.005f)
        {
            return true;
        }

        // Choose mip level so GPU bilinear sampling ratio stays in the crisp 1.5x-2.5x sweet spot.
        var useLarge = drawSize > 24f;
        var texture = (useLarge ? atlas96 : atlas48).GetWrapOrDefault();
        if (texture is null)
        {
            return false;
        }

        var iconPx = useLarge ? LargeCellIconPx : SmallCellIconPx;
        var cellPx = iconPx + PadPx * 2;
        var totalWidth = (float)(cellPx * IconCount);
        var totalHeight = (float)cellPx;
        var idx = (int)icon;

        var u0 = (idx * cellPx + PadPx) / totalWidth;
        var u1 = (idx * cellPx + PadPx + iconPx) / totalWidth;
        var v0 = PadPx / totalHeight;
        var v1 = (PadPx + iconPx) / totalHeight;

        var tint = ImGui.GetColorU32(color);
        var half = drawSize * 0.5f;

        if (MathF.Abs(rotationRadians) < 0.001f)
        {
            var min = new Vector2(MathF.Round(center.X - half), MathF.Round(center.Y - half));
            var max = min + new Vector2(MathF.Round(drawSize), MathF.Round(drawSize));
            draw.AddImage(texture.Handle, min, max, new Vector2(u0, v0), new Vector2(u1, v1), tint);
        }
        else
        {
            var cos = MathF.Cos(rotationRadians);
            var sin = MathF.Sin(rotationRadians);
            var right = new Vector2(cos, sin) * half;
            var down = new Vector2(-sin, cos) * half;
            draw.AddImageQuad(
                texture.Handle,
                center - right - down,
                center + right - down,
                center + right + down,
                center - right + down,
                new Vector2(u0, v0),
                new Vector2(u1, v0),
                new Vector2(u1, v1),
                new Vector2(u0, v1),
                tint);
        }

        return true;
    }
}
