using static BetterMusicControl.Windows.DrawingPrimitives;
using System.Numerics;
using BetterMusicControl.Core;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;

namespace BetterMusicControl.Windows;

internal sealed class VectorIconRenderer(Configuration config, OverlayPalette palette,
    OverlayIconAtlas atlas, JokebearSkinAssets jokebear)
{
    public float ViewportHeight { get; set; } = 1080f;

    internal void DrawIcon(ImDrawListPtr draw, ModernIcon icon, Vector2 center, float buttonSize, float restButtonSize, float scale, Vector4 color, bool animating = false)
    {
        if (palette.IsJokebear)
        {
            var doodleIcon = icon switch
            {
                ModernIcon.Previous => JokebearDoodleIcon.Previous,
                ModernIcon.Next => JokebearDoodleIcon.Next,
                ModernIcon.Play => JokebearDoodleIcon.Play,
                ModernIcon.Pause => JokebearDoodleIcon.Pause,
                ModernIcon.Back => JokebearDoodleIcon.Back,
                ModernIcon.List => JokebearDoodleIcon.List,
                ModernIcon.ModeCycle => JokebearDoodleIcon.ModeCycle,
                ModernIcon.ModeSingle => JokebearDoodleIcon.ModeSingle,
                ModernIcon.ModeRandom => JokebearDoodleIcon.ModeRandom,
                ModernIcon.ModeOrder => JokebearDoodleIcon.ModeOrder,
                ModernIcon.Lock => JokebearDoodleIcon.Lock,
                ModernIcon.Unlock => JokebearDoodleIcon.Unlock,
                ModernIcon.Settings => JokebearDoodleIcon.Settings,
                ModernIcon.Link => JokebearDoodleIcon.Link,
                _ => JokebearDoodleIcon.Close,
            };
            JokebearSkinAssets.DrawDoodleIcon(draw, doodleIcon, center, buttonSize, scale, color, doodleIconAtlas: jokebear.GetDoodleIconAtlas());
            return;
        }

        if (palette.IsGpt)
        {
            var arcaneIcon = icon switch
            {
                ModernIcon.Previous => GptArcaneIcon.Previous,
                ModernIcon.Next => GptArcaneIcon.Next,
                ModernIcon.Play => GptArcaneIcon.Play,
                ModernIcon.Pause => GptArcaneIcon.Pause,
                ModernIcon.Back => GptArcaneIcon.Back,
                ModernIcon.List => GptArcaneIcon.List,
                ModernIcon.ModeCycle => GptArcaneIcon.ModeCycle,
                ModernIcon.ModeSingle => GptArcaneIcon.ModeSingle,
                ModernIcon.ModeRandom => GptArcaneIcon.ModeRandom,
                ModernIcon.ModeOrder => GptArcaneIcon.ModeOrder,
                ModernIcon.Lock => GptArcaneIcon.Lock,
                ModernIcon.Unlock => GptArcaneIcon.Unlock,
                ModernIcon.Settings => GptArcaneIcon.Settings,
                ModernIcon.Link => GptArcaneIcon.Link,
                _ => GptArcaneIcon.Close,
            };
            GptSkinAssets.DrawArcaneIcon(draw, arcaneIcon, center, buttonSize, scale, color, (float)ImGui.GetTime());
            return;
        }

        var hdIcon = icon switch
        {
            ModernIcon.Previous => HdIcon.Previous,
            ModernIcon.Next => HdIcon.Next,
            ModernIcon.Play => HdIcon.Play,
            ModernIcon.Pause => HdIcon.Pause,
            ModernIcon.Back => HdIcon.Back,
            ModernIcon.List => HdIcon.List,
            ModernIcon.ModeCycle => HdIcon.ModeCycle,
            ModernIcon.ModeSingle => HdIcon.ModeSingle,
            ModernIcon.ModeRandom => HdIcon.ModeRandom,
            ModernIcon.ModeOrder => HdIcon.ModeOrder,
            ModernIcon.Lock => HdIcon.Lock,
            ModernIcon.Unlock => HdIcon.Unlock,
            ModernIcon.Settings => HdIcon.Settings,
            ModernIcon.Link => HdIcon.Link,
            ModernIcon.Close => HdIcon.Close,
            _ => HdIcon.Music,
        };

        var fillRatio = icon switch
        {
            ModernIcon.Play or ModernIcon.Pause => 0.58f,
            ModernIcon.Previous or ModernIcon.Next => 0.72f,
            ModernIcon.Close => 0.68f,
            _ => 0.80f,
        };
        if (atlas.TryDraw(
                draw,
                hdIcon,
                center,
                buttonSize * fillRatio,
                color,
                rotationRadians: 0f,
                useCrispVector: config.UseVectorIconRenderer,
                sharpness: GetCurrentIconSharpness(),
                animating: animating,
                baseDrawSize: restButtonSize * fillRatio))
        {
            return;
        }

        var colorValue = ImGui.GetColorU32(color);
        var unit = buttonSize / 24f;
        switch (icon)
        {
            case ModernIcon.Previous:
                FillRoundedTriangleAA(draw, colorValue, center + new Vector2(-4.8f * unit, 0f), center + new Vector2(8.6f * unit, -7.8f * unit), center + new Vector2(8.6f * unit, 7.8f * unit), 1.35f * unit);
                draw.AddRectFilled(center + new Vector2(-9.8f * unit, -7.4f * unit), center + new Vector2(-7.0f * unit, 7.4f * unit), colorValue, 1.4f * unit);
                break;

            case ModernIcon.Next:
                FillRoundedTriangleAA(draw, colorValue, center + new Vector2(-8.6f * unit, -7.8f * unit), center + new Vector2(-8.6f * unit, 7.8f * unit), center + new Vector2(4.8f * unit, 0f), 1.35f * unit);
                draw.AddRectFilled(center + new Vector2(7.0f * unit, -7.4f * unit), center + new Vector2(9.8f * unit, 7.4f * unit), colorValue, 1.4f * unit);
                break;

            case ModernIcon.Play:
                FillRoundedTriangleAA(draw, colorValue, center + new Vector2(-3.9f * unit, -7.8f * unit), center + new Vector2(-3.9f * unit, 7.8f * unit), center + new Vector2(8.9f * unit, 0f), 1.6f * unit);
                break;

            case ModernIcon.Pause:
                draw.AddRectFilled(center + new Vector2(-6.2f * unit, -7.8f * unit), center + new Vector2(-1.8f * unit, 7.8f * unit), colorValue, 1.9f * unit);
                draw.AddRectFilled(center + new Vector2(1.8f * unit, -7.8f * unit), center + new Vector2(6.2f * unit, 7.8f * unit), colorValue, 1.9f * unit);
                break;

            case ModernIcon.Back:
            {
                var stroke = MathF.Max(1.7f, 2.15f * unit);
                var tip = center + new Vector2(-5.8f * unit, 0f);
                var upper = center + new Vector2(-1.2f * unit, -4.6f * unit);
                var lower = center + new Vector2(-1.2f * unit, 4.6f * unit);
                DrawSmoothLine(draw, center + new Vector2(6.0f * unit, 0f), tip, colorValue, stroke);
                draw.PathClear();
                draw.PathLineTo(upper);
                draw.PathLineTo(tip);
                draw.PathLineTo(lower);
                draw.PathStroke(colorValue, ImDrawFlags.None, stroke);
                DrawRoundCap(draw, upper, stroke, colorValue);
                DrawRoundCap(draw, lower, stroke, colorValue);
                break;
            }

            case ModernIcon.List:
                FillRoundedTriangleAA(draw, colorValue, center + new Vector2(-9.0f * unit, -9.0f * unit), center + new Vector2(-3.8f * unit, -6.0f * unit), center + new Vector2(-9.0f * unit, -3.0f * unit), 0.75f * unit);
                draw.AddRectFilled(center + new Vector2(-2.6f * unit, -7.3f * unit), center + new Vector2(8.8f * unit, -4.8f * unit), colorValue, 1.25f * unit);
                draw.AddRectFilled(center + new Vector2(-9.0f * unit, -1.25f * unit), center + new Vector2(8.8f * unit, 1.25f * unit), colorValue, 1.25f * unit);
                draw.AddRectFilled(center + new Vector2(-9.0f * unit, 4.8f * unit), center + new Vector2(8.8f * unit, 7.3f * unit), colorValue, 1.25f * unit);
                break;

            case ModernIcon.ModeCycle:
                DrawModeLoop(draw, center, unit, colorValue, false);
                break;

            case ModernIcon.ModeSingle:
                DrawModeLoop(draw, center, unit, colorValue, true);
                break;

            case ModernIcon.ModeRandom:
                DrawCubic(draw, center, unit, colorValue, new(-8.4f, -4.2f), new(-4.4f, -4.2f), new(-0.8f, 3.8f), new(5.6f, 4.3f), 1.85f);
                DrawCubic(draw, center, unit, colorValue, new(-8.4f, 4.2f), new(-4.4f, 4.2f), new(-0.8f, -3.8f), new(5.6f, -4.3f), 1.85f);
                DrawArrowHead(draw, colorValue, center + new Vector2(9.1f * unit, 4.7f * unit), new(1f, 0.20f), unit, 3.7f, 2.8f);
                DrawArrowHead(draw, colorValue, center + new Vector2(9.1f * unit, -4.7f * unit), new(1f, -0.20f), unit, 3.7f, 2.8f);
                break;

            case ModernIcon.ModeOrder:
            {
                var stroke = MathF.Max(1.6f, 1.85f * unit);
                DrawSmoothLine(draw, center + new Vector2(-8.8f * unit, -3.8f * unit), center + new Vector2(4.8f * unit, -3.8f * unit), colorValue, stroke);
                DrawArrowHead(draw, colorValue, center + new Vector2(9.0f * unit, -3.8f * unit), new(1f, 0f), unit, 3.8f, 2.7f);
                DrawSmoothLine(draw, center + new Vector2(-8.8f * unit, 3.8f * unit), center + new Vector2(4.8f * unit, 3.8f * unit), colorValue, stroke);
                DrawArrowHead(draw, colorValue, center + new Vector2(9.0f * unit, 3.8f * unit), new(1f, 0f), unit, 3.8f, 2.7f);
                break;
            }

            case ModernIcon.Lock:
            {
                var stroke = MathF.Max(1.65f, 1.95f * unit);
                var sc = center + new Vector2(0f, -3.4f * unit);
                var sr = 3.5f * unit;
                draw.PathClear();
                draw.PathLineTo(new Vector2(sc.X - sr, center.Y - 0.5f * unit));
                draw.PathArcTo(sc, sr, MathF.PI, MathF.Tau, 20);
                draw.PathLineTo(new Vector2(sc.X + sr, center.Y - 0.5f * unit));
                draw.PathStroke(colorValue, ImDrawFlags.None, stroke);
                draw.AddRectFilled(center + new Vector2(-5.4f * unit, -0.7f * unit), center + new Vector2(5.4f * unit, 6.8f * unit), colorValue, 2.0f * unit);
                break;
            }

            case ModernIcon.Unlock:
            {
                var stroke = MathF.Max(1.65f, 1.95f * unit);
                var sc = center + new Vector2(0f, -4.0f * unit);
                var sr = 3.5f * unit;
                draw.PathClear();
                draw.PathLineTo(new Vector2(sc.X - sr, center.Y - 0.5f * unit));
                draw.PathArcTo(sc, sr, MathF.PI, MathF.Tau - 0.35f, 18);
                draw.PathStroke(colorValue, ImDrawFlags.None, stroke);
                DrawRoundCap(draw, sc + new Vector2(MathF.Cos(-0.35f) * sr, MathF.Sin(-0.35f) * sr), stroke, colorValue);
                draw.AddRectFilled(center + new Vector2(-5.4f * unit, -0.7f * unit), center + new Vector2(5.4f * unit, 6.8f * unit), colorValue, 2.0f * unit);
                break;
            }

            case ModernIcon.Settings:
            {
                var stroke = MathF.Max(1.6f, 1.9f * unit);
                draw.AddCircle(center, 4.6f * unit, colorValue, 20, stroke);
                for (var i = 0; i < 8; i++)
                {
                    var ang = i * (MathF.Tau / 8f);
                    var dir = new Vector2(MathF.Cos(ang), MathF.Sin(ang));
                    DrawSmoothLine(draw, center + dir * (5.2f * unit), center + dir * (7.2f * unit), colorValue, stroke);
                }

                break;
            }

            case ModernIcon.Link:
            {
                var stroke = MathF.Max(1.6f, 1.85f * unit);
                const float invSqrt2 = 0.70710678f;
                Vector2 Rot(float u, float v) => center + new Vector2((u + v) * invSqrt2, (-u + v) * invSqrt2) * unit;
                var r = 3.1f * unit;

                // Two diagonal rounded U-arches + center connector bar.
                for (var side = -1; side <= 1; side += 2)
                {
                    var arcC = Rot(side * 4.4f, 0f);
                    var baseAng = side > 0 ? -MathF.PI * 0.25f : MathF.PI * 0.75f;
                    draw.PathClear();
                    draw.PathLineTo(Rot(side * 1.4f, -3.1f));
                    draw.PathArcTo(arcC, r, baseAng - MathF.PI * 0.5f, baseAng + MathF.PI * 0.5f, 14);
                    draw.PathLineTo(Rot(side * 1.4f, 3.1f));
                    draw.PathStroke(colorValue, ImDrawFlags.None, stroke);
                    DrawRoundCap(draw, Rot(side * 1.4f, -3.1f), stroke, colorValue);
                    DrawRoundCap(draw, Rot(side * 1.4f, 3.1f), stroke, colorValue);
                }

                DrawSmoothLine(draw, Rot(-3.0f, 0f), Rot(3.0f, 0f), colorValue, stroke);
                break;
            }

            case ModernIcon.Close:
            {
                var stroke = MathF.Max(1.6f, 1.85f * unit);
                var d = 4.6f * unit;
                DrawSmoothLine(draw, center + new Vector2(-d, -d), center + new Vector2(d, d), colorValue, stroke);
                DrawSmoothLine(draw, center + new Vector2(d, -d), center + new Vector2(-d, d), colorValue, stroke);
                break;
            }
        }
    }

    internal void DrawSpeaker(ImDrawListPtr draw, Vector2 center, float scale, Vector4 color, bool muted, float volumeRatio)
    {
        if (palette.IsJokebear)
        {
            JokebearSkinAssets.DrawDoodleSpeaker(draw, center, scale, color, muted, volumeRatio);
            return;
        }

        if (palette.IsGpt)
        {
            GptSkinAssets.DrawArcaneSpeaker(draw, center, scale, color, muted, volumeRatio);
            return;
        }

        var hdIcon = muted
            ? HdIcon.VolumeMute
            : volumeRatio <= 0.01f
                ? HdIcon.VolumeOff
                : volumeRatio < 0.45f
                    ? HdIcon.VolumeLow
                    : HdIcon.VolumeHigh;
        if (atlas.TryDraw(
                draw,
                hdIcon,
                center,
                19f * scale,
                color,
                rotationRadians: 0f,
                useCrispVector: config.UseVectorIconRenderer,
                sharpness: GetCurrentIconSharpness()))
        {
            return;
        }

        var colorValue = ImGui.GetColorU32(color);
        var c = new Vector2(MathF.Round(center.X), MathF.Round(center.Y));
        draw.AddRectFilled(c + new Vector2(-7.2f * scale, -2.6f * scale), c + new Vector2(-3.2f * scale, 2.6f * scale), colorValue, 1.2f * scale);
        FillPolygonAA(draw, colorValue,
        [
            c + new Vector2(-3.6f * scale, -2.7f * scale),
            c + new Vector2(1.4f * scale, -6.2f * scale),
            c + new Vector2(1.4f * scale, 6.2f * scale),
            c + new Vector2(-3.6f * scale, 2.7f * scale),
        ]);

        if (muted)
        {
            var stroke = MathF.Max(1.5f, 1.7f * scale);
            DrawSmoothLine(draw, c + new Vector2(3.6f * scale, -2.8f * scale), c + new Vector2(8.4f * scale, 2.8f * scale), colorValue, stroke);
            DrawSmoothLine(draw, c + new Vector2(8.4f * scale, -2.8f * scale), c + new Vector2(3.6f * scale, 2.8f * scale), colorValue, stroke);
        }
        else if (volumeRatio > 0.01f)
        {
            var stroke = MathF.Max(1.35f, 1.45f * scale);
            var waveOrigin = c + new Vector2(1.2f * scale, 0f);
            var r1 = 3.6f * scale;
            draw.PathClear();
            draw.PathArcTo(waveOrigin, r1, -0.72f, 0.72f, 14);
            draw.PathStroke(colorValue, ImDrawFlags.None, stroke);
            DrawRoundCap(draw, waveOrigin + new Vector2(MathF.Cos(-0.72f) * r1, MathF.Sin(-0.72f) * r1), stroke, colorValue);
            DrawRoundCap(draw, waveOrigin + new Vector2(MathF.Cos(0.72f) * r1, MathF.Sin(0.72f) * r1), stroke, colorValue);

            if (volumeRatio >= 0.45f)
            {
                var r2 = 6.3f * scale;
                var outerColor = ImGui.GetColorU32(new Vector4(color.X, color.Y, color.Z, color.W * 0.78f));
                draw.PathClear();
                draw.PathArcTo(waveOrigin, r2, -0.82f, 0.82f, 18);
                draw.PathStroke(outerColor, ImDrawFlags.None, stroke);
                DrawRoundCap(draw, waveOrigin + new Vector2(MathF.Cos(-0.82f) * r2, MathF.Sin(-0.82f) * r2), stroke, outerColor);
                DrawRoundCap(draw, waveOrigin + new Vector2(MathF.Cos(0.82f) * r2, MathF.Sin(0.82f) * r2), stroke, outerColor);
            }
        }
    }

    internal float GetCurrentIconSharpness() =>
        VectorRenderTuning.Resolve(
            config,
            palette.IsDark,
            MathF.Round(config.PrimaryFontSize * config.UiScale),
            ViewportHeight).IconSharpness;
}
