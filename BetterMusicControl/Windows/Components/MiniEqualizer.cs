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

internal sealed class MiniEqualizer(OverlayPalette palette, OverlayFrameClock clock)
{



    internal void DrawMiniEqualizer(ImDrawListPtr draw, Vector2 basePos, float scale, float activity)
    {
        var accent = palette.AccentColor;
        var time = clock.Time;
        var barWidth = 2.4f * scale;
        var barGap = 2.2f * scale;
        var maxBarHeight = 10.5f * scale;
        var minBarHeight = 2.4f * scale;
        var color = ImGui.GetColorU32(new Vector4(
            accent.X,
            accent.Y,
            accent.Z,
            0.40f + activity * 0.56f));

        for (var i = 0; i < 3; i++)
        {
            var wave = 0.5f + 0.5f * MathF.Sin(time * (5.2f + i * 1.45f) + i * 1.9f);
            var secondaryWave = 0.5f + 0.5f * MathF.Cos(time * (3.1f + i * 0.9f) + i * 0.7f);
            var combined = wave * 0.65f + secondaryWave * 0.35f;
            var height = minBarHeight + (maxBarHeight - minBarHeight) * combined * activity;
            var x = basePos.X + i * (barWidth + barGap);
            var barColor = color;
            if (palette.IsGeminiAnime)
            {
                var barVec = i == 0 ? GeminiSkinAssets.Periwinkle : (i == 1 ? GeminiSkinAssets.RoyalViolet : GeminiSkinAssets.StarGold);
                barColor = ImGui.GetColorU32(new Vector4(barVec.X, barVec.Y, barVec.Z, 0.62f + activity * 0.36f));
            }
            else if (palette.IsDeepSeekWhale)
            {
                var barVec = i == 0 ? DeepSeekSkinAssets.GlacierAqua : (i == 1 ? DeepSeekSkinAssets.SkyPulse : DeepSeekSkinAssets.FoamWhite);
                barColor = ImGui.GetColorU32(new Vector4(barVec.X, barVec.Y, barVec.Z, 0.62f + activity * 0.36f));
            }
            else if (palette.IsClaude)
            {
                var barVec = i == 0 ? ClaudeSkinAssets.Terracotta : (i == 1 ? ClaudeSkinAssets.Coral : ClaudeSkinAssets.Gold);
                barColor = ImGui.GetColorU32(new Vector4(barVec.X, barVec.Y, barVec.Z, 0.66f + activity * 0.32f));
            }
            else if (palette.IsGpt)
            {
                var barVec = i == 0 ? GptSkinAssets.MoonlightChrome : (i == 1 ? GptSkinAssets.PlatinumSilver : GptSkinAssets.MirrorSilver);
                barColor = ImGui.GetColorU32(new Vector4(barVec.X, barVec.Y, barVec.Z, 0.72f + activity * 0.28f));
            }
            else if (palette.IsJokebear)
            {
                var barVec = i == 0 ? JokebearSkinAssets.BlushCoral : (i == 1 ? JokebearSkinAssets.SkyRibbon : JokebearSkinAssets.ButterYellow);
                barColor = ImGui.GetColorU32(new Vector4(barVec.X, barVec.Y, barVec.Z, 0.95f));
            }

            draw.AddRectFilled(
                new Vector2(x, basePos.Y - height),
                new Vector2(x + barWidth, basePos.Y),
                barColor,
                barWidth * 0.5f);
            if (palette.IsJokebear)
            {
                draw.AddRect(
                    new Vector2(x, basePos.Y - height),
                    new Vector2(x + barWidth, basePos.Y),
                    ColorPack.Rgba(JokebearSkinAssets.InkBlack, 0.88f),
                    barWidth * 0.5f,
                    ImDrawFlags.None,
                    MathF.Max(1.0f, 1.15f * scale));
            }
        }
    }
}
