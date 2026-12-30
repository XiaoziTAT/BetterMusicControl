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

internal sealed class IconButtons(Configuration config, OverlayPalette palette, OverlayFrameClock clock,
    VectorIconRenderer icons, OverlayIconAtlas atlas)
{
    private readonly Dictionary<string, ButtonVisualState> buttonVisuals = new(StringComparer.Ordinal);
    private float playPauseMorph;

    public void UpdatePlayPause(bool playing, float dt, bool snap = false)
    {
        var target = playing ? 1f : 0f;
        playPauseMorph = snap ? target : ExpApproach(playPauseMorph, target, 15f, dt);
    }

    internal bool DrawIconButton(
        string buttonId,
        ModernIcon icon,
        Vector2 position,
        float size,
        float scale,
        bool enabled,
        string tooltip,
        bool primary = false,
        bool interactive = true,
        float deltaTime = 0.016f,
        bool toggled = false,
        string? disabledTooltip = null,
        float extraScale = 1f,
        bool morphPlayPause = false)
    {
        var clicked = false;
        var hovered = false;
        var active = false;
        if (interactive)
        {
            ImGui.SetCursorScreenPos(position);
            var btnDisabled = !enabled;
            if (btnDisabled)
            {
                ImGui.BeginDisabled();
            }

            clicked = ImGui.InvisibleButton(buttonId, new Vector2(size, size));
            if (btnDisabled)
            {
                ImGui.EndDisabled();
            }

            hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
            active = ImGui.IsItemActive();
        }

        if (!buttonVisuals.TryGetValue(buttonId, out var visual))
        {
            visual = buttonVisuals[buttonId] = new ButtonVisualState();
        }

        visual.Hover = ExpApproach(visual.Hover, (enabled && hovered) ? 1f : 0f, 18f, deltaTime);
        visual.Press = ExpApproach(visual.Press, (enabled && active) ? 1f : 0f, 28f, deltaTime);
        if (enabled && clicked)
        {
            visual.Pulse = 1f;
        }

        if (visual.Pulse > 0f)
        {
            visual.Pulse = MathF.Max(0f, visual.Pulse - deltaTime * 3.0f);
        }

        var draw = ImGui.GetWindowDrawList();
        var isButtonAnimating = visual.Hover is > 0.005f and < 0.995f
            || visual.Press is > 0.005f and < 0.995f
            || visual.Pulse > 0.005f
            || MathF.Abs(extraScale - 1f) > 0.003f;
        var center = isButtonAnimating
            ? new Vector2(position.X + size * 0.5f, position.Y + size * 0.5f)
            : new Vector2(MathF.Round(position.X + size * 0.5f), MathF.Round(position.Y + size * 0.5f));
        var alpha = enabled ? 1f : 0.30f;
        var scaleFactor = (1f + visual.Hover * (primary ? 0.065f : 0.08f) - visual.Press * 0.09f) * extraScale;
        var animatedSize = size * scaleFactor;
        var ink = palette.InkColor;
        var accent = palette.AccentColor;

        if (primary)
        {
            var radius = animatedSize * 0.5f;
            if (palette.IsJokebear)
            {
                JokebearSkinAssets.DrawDoodlePrimaryButton(
                    draw,
                    center,
                    radius,
                    scale,
                    visual.Hover,
                    visual.Press,
                    visual.Pulse,
                    clock.Activity,
                    morphPlayPause ? playPauseMorph : (icon == ModernIcon.Pause ? 1f : 0f),
                    alpha,
                    enabled,
                    clock.Time);
            }
            else if (palette.IsGpt)
            {
                GptSkinAssets.DrawArcanePrimaryButton(
                    draw,
                    center,
                    radius,
                    scale,
                    visual.Hover,
                    visual.Press,
                    visual.Pulse,
                    clock.Activity,
                    morphPlayPause ? playPauseMorph : (icon == ModernIcon.Pause ? 1f : 0f),
                    alpha,
                    enabled,
                    (float)ImGui.GetTime());
            }
            else
            {
                var bright = visual.Hover * 0.04f - visual.Press * 0.04f;
                var circleColor = new Vector4(
                    Math.Clamp(accent.X + bright, 0f, 1f),
                    Math.Clamp(accent.Y + bright, 0f, 1f),
                    Math.Clamp(accent.Z + bright, 0f, 1f),
                    enabled ? (0.90f + visual.Hover * 0.07f + visual.Press * 0.03f) : 0.30f);

                if (enabled)
                {
                    var breath = clock.Activity > 0.02f ? (0.5f + 0.5f * MathF.Sin((float)ImGui.GetTime() * 2.8f)) * clock.Activity : 0f;
                    draw.AddCircleFilled(center, radius + (2.0f + visual.Hover * 2.4f + breath * 1.8f) * scale, ImGui.GetColorU32(new Vector4(accent.X, accent.Y, accent.Z, (palette.IsDark ? 0.10f : 0.07f) + visual.Hover * 0.11f + breath * 0.06f)), 32);
                    draw.AddCircleFilled(center + new Vector2(0f, (2.2f - visual.Press * 1.2f) * scale), radius + 0.8f * scale, ImGui.GetColorU32(new Vector4(accent.X * 0.45f, accent.Y * 0.45f, accent.Z * 0.45f, 0.18f + visual.Hover * 0.08f)), 32);
                }

                if (visual.Pulse > 0.01f && enabled)
                {
                    var rippleProgress = EaseOutCubic(1f - visual.Pulse);
                    draw.AddCircle(center, radius * (1.0f + rippleProgress * 0.48f), ImGui.GetColorU32(new Vector4(accent.X, accent.Y, accent.Z, visual.Pulse * 0.42f)), 32, (1.8f - rippleProgress * 0.6f) * scale);
                }

                draw.AddCircleFilled(center, radius, ImGui.GetColorU32(circleColor), 32);
                if (palette.IsGeminiAnime && enabled)
                {
                    draw.AddCircle(center, radius - 0.8f * scale, ImGui.GetColorU32(new Vector4(GeminiSkinAssets.StarGold.X, GeminiSkinAssets.StarGold.Y, GeminiSkinAssets.StarGold.Z, 0.72f)), 32, 1.35f * scale);
                }
                else if (palette.IsDeepSeekWhale && enabled)
                {
                    draw.AddCircle(center, radius - 0.8f * scale, ImGui.GetColorU32(new Vector4(DeepSeekSkinAssets.FoamWhite.X, DeepSeekSkinAssets.FoamWhite.Y, DeepSeekSkinAssets.FoamWhite.Z, 0.75f)), 32, 1.35f * scale);
                }
                else if (palette.IsClaude && enabled)
                {
                    draw.AddCircle(center, radius - 0.8f * scale, ImGui.GetColorU32(new Vector4(ClaudeSkinAssets.Gold.X, ClaudeSkinAssets.Gold.Y, ClaudeSkinAssets.Gold.Z, 0.80f)), 32, 1.35f * scale);
                }

                if (morphPlayPause)
                {
                    DrawMorphingPlayPause(draw, center, animatedSize, size, scale, alpha, playPauseMorph, isButtonAnimating);
                }
                else
                {
                    icons.DrawIcon(draw, icon, center, animatedSize, size, scale, new Vector4(1f, 1f, 1f, alpha), isButtonAnimating);
                }
            }
        }
        else
        {
            var pillRadius = size * (0.52f + visual.Hover * 0.06f - visual.Press * 0.04f) * extraScale;
            if (palette.IsJokebear)
            {
                JokebearSkinAssets.DrawDoodleButtonBackplate(draw, center, pillRadius, scale, visual.Hover, visual.Press, visual.Pulse, toggled, enabled);
                var lift = new Vector2(visual.Press * 0.9f * scale, (visual.Press * 1.1f - visual.Hover * 0.8f) * scale);
                var iconColor = toggled
                    ? new Vector4(JokebearSkinAssets.PaperCream.X, JokebearSkinAssets.PaperCream.Y, JokebearSkinAssets.PaperCream.Z, enabled ? 0.98f : 0.45f)
                    : new Vector4(JokebearSkinAssets.InkBlack.X, JokebearSkinAssets.InkBlack.Y, JokebearSkinAssets.InkBlack.Z, alpha);
                icons.DrawIcon(draw, icon, center + lift, animatedSize, size, scale, iconColor, isButtonAnimating);
            }
            else if (palette.IsGpt)
            {
                GptSkinAssets.DrawArcaneButtonBackplate(draw, center, pillRadius, scale, visual.Hover, visual.Press, visual.Pulse, toggled, enabled);
                var iconColor = toggled
                    ? new Vector4(GptSkinAssets.MirrorSilver.X, GptSkinAssets.MirrorSilver.Y, GptSkinAssets.MirrorSilver.Z, enabled ? 1f : 0.45f)
                    : new Vector4(ink.X, ink.Y, ink.Z, alpha);
                icons.DrawIcon(draw, icon, center, animatedSize, size, scale, iconColor, isButtonAnimating);
            }
            else
            {
                if (enabled && toggled)
                {
                    var toggleBg = (palette.IsDark || palette.IsCustomTheme || palette.IsGeminiAnime || palette.IsClaude || config.UseCustomAccentInPreset)
                        ? accent
                        : new Vector4(LightInk.X, LightInk.Y, LightInk.Z, 0.90f + visual.Hover * 0.08f);
                    draw.AddCircleFilled(center, pillRadius, ImGui.GetColorU32(toggleBg), 24);
                }
                else if (enabled && visual.Hover > 0.01f)
                {
                    var hoverBg = palette.IsDark
                        ? new Vector4(1f, 1f, 1f, visual.Hover * 0.12f + visual.Press * 0.08f)
                        : new Vector4(0.12f, 0.16f, 0.22f, visual.Hover * 0.08f + visual.Press * 0.06f);
                    draw.AddCircleFilled(center, pillRadius, ImGui.GetColorU32(hoverBg), 24);
                }

                if (visual.Pulse > 0.01f && enabled)
                {
                    var rippleProgress = EaseOutCubic(1f - visual.Pulse);
                    draw.AddCircle(center, size * (0.38f + rippleProgress * 0.30f), ImGui.GetColorU32(new Vector4(ink.X, ink.Y, ink.Z, visual.Pulse * 0.24f)), 24, 1.35f * scale);
                }

                var iconColor = toggled
                    ? new Vector4(1f, 1f, 1f, enabled ? 0.96f : 0.45f)
                    : new Vector4(ink.X, ink.Y, ink.Z, alpha);
                icons.DrawIcon(draw, icon, center, animatedSize, size, scale, iconColor, isButtonAnimating);
            }
        }

        if (hovered && (!string.IsNullOrEmpty(tooltip) || !string.IsNullOrEmpty(disabledTooltip)))
        {
            var tip = enabled
                ? tooltip
                : !string.IsNullOrEmpty(disabledTooltip)
                    ? disabledTooltip
                    : tooltip + "（当前不可用）";
            if (!string.IsNullOrEmpty(tip))
            {
                SetPaddedTooltip(config, tip);
            }
        }

        return enabled && clicked;
    }

    private void DrawMorphingPlayPause(ImDrawListPtr draw, Vector2 center, float buttonSize, float restButtonSize, float scale, float alpha, float morph, bool animating)
    {
        var t = SmoothStep(morph);
        var playAlpha = (1f - t) * alpha;
        var pauseAlpha = t * alpha;
        var iconBaseSize = buttonSize * 0.58f;
        var restIconSize = restButtonSize * 0.58f;
        var isMorphing = t > 0.005f && t < 0.995f;
        var smooth = animating || isMorphing;

        var useCrispIcons = config.UseVectorIconRenderer;
        var iconSharpness = icons.GetCurrentIconSharpness();
        var drewPlay = playAlpha <= 0.01f
            || atlas.TryDraw(draw, HdIcon.Play, center, iconBaseSize * (1f - 0.28f * t), new Vector4(1f, 1f, 1f, playAlpha), t * 0.42f, useCrispIcons, iconSharpness, animating: smooth, baseDrawSize: restIconSize);
        var drewPause = pauseAlpha <= 0.01f
            || atlas.TryDraw(draw, HdIcon.Pause, center, iconBaseSize * (0.72f + 0.28f * t), new Vector4(1f, 1f, 1f, pauseAlpha), -(1f - t) * 0.30f, useCrispIcons, iconSharpness, animating: smooth, baseDrawSize: restIconSize);
        if (drewPlay && drewPause)
        {
            return;
        }

        if (playAlpha > 0.01f)
        {
            var playScale = 1f - 0.34f * t;
            var angle = t * 0.42f;
            var unit = (buttonSize * playScale) / 24f;
            var cos = MathF.Cos(angle);
            var sin = MathF.Sin(angle);
            Vector2 Rot(float x, float y) => center + new Vector2(x * cos - y * sin, x * sin + y * cos) * unit;
            FillRoundedTriangleAA(draw, ImGui.GetColorU32(new Vector4(1f, 1f, 1f, playAlpha)), Rot(-3.9f, -7.8f), Rot(-3.9f, 7.8f), Rot(8.9f, 0f), 1.6f * unit);
        }

        if (pauseAlpha > 0.01f)
        {
            var pauseScale = 0.66f + 0.34f * t;
            var barSpread = 1f + (1f - t) * 0.25f;
            var unit = (buttonSize * pauseScale) / 24f;
            var col = ImGui.GetColorU32(new Vector4(1f, 1f, 1f, pauseAlpha));
            draw.AddRectFilled(center + new Vector2(-6.2f * barSpread * unit, -7.8f * unit), center + new Vector2(-1.8f * barSpread * unit, 7.8f * unit), col, 1.9f * unit);
            draw.AddRectFilled(center + new Vector2(1.8f * barSpread * unit, -7.8f * unit), center + new Vector2(6.2f * barSpread * unit, 7.8f * unit), col, 1.9f * unit);
        }
    }



    private sealed class ButtonVisualState
    {
        public float Hover;
        public float Press;
        public float Pulse;
    }
}
