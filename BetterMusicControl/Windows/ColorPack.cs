using System.Numerics;
using System.Runtime.CompilerServices;

namespace BetterMusicControl.Windows;

/// <summary>
/// Zero-P/Invoke inline Dear ImGui ABGR (0xAABBGGRR) color packer.
/// Bit-identical to ImGui.GetColorU32(Vector4) when ImGuiStyle.Alpha == 1.0f
/// (always true inside BetterMusicControl's custom drawlists), eliminating
/// hundreds of managed-to-native P/Invokes per frame.
/// </summary>
internal static class ColorPack
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Rgba(float r, float g, float b, float a)
    {
        var rb = (uint)(Math.Clamp(r, 0f, 1f) * 255f + 0.5f);
        var gb = (uint)(Math.Clamp(g, 0f, 1f) * 255f + 0.5f);
        var bb = (uint)(Math.Clamp(b, 0f, 1f) * 255f + 0.5f);
        var ab = (uint)(Math.Clamp(a, 0f, 1f) * 255f + 0.5f);
        return rb | (gb << 8) | (bb << 16) | (ab << 24);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Rgba(Vector4 c) => Rgba(c.X, c.Y, c.Z, c.W);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Rgba(Vector4 rgb, float a) => Rgba(rgb.X, rgb.Y, rgb.Z, a);
}
