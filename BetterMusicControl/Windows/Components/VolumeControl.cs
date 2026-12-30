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

internal sealed class VolumeControl(Configuration config, OverlayPalette palette,
    OverlayFrameClock clock, IPlaybackActions playback, VectorIconRenderer icons)
{
    private bool modernVolumeDragging;
    private float modernVolumePreview;
    private float volumeHoverAnim;

    public bool Dragging => modernVolumeDragging;
    public void CancelDrag() => modernVolumeDragging = false;
    public void Reset()
    {
        CancelDrag();
        modernVolumePreview = volumeHoverAnim = 0;
    }

    internal void DrawVolume(Vector2 position, float width, float centerY, MediaSnapshot state, float scale, bool interactive, float deltaTime)
    {
        var draw = ImGui.GetWindowDrawList();
        var iconX = position.X;
        var muted = state.HasSession && state.IsMuted;
        var displayPercent = modernVolumeDragging ? modernVolumePreview : state.HasVolume ? state.VolumePercent : 0f;
        var ratio = Math.Clamp(displayPercent / 100f, 0f, 1f);
        var ink = palette.InkColor;

        var iconColor = state.HasSession
            ? muted ? palette.MutedColor : ink
            : new Vector4(ink.X, ink.Y, ink.Z, 0.32f);
        icons.DrawSpeaker(draw, new Vector2(iconX + 10f * scale, centerY), scale, iconColor, muted, ratio);

        var muteClicked = false;
        var muteHovered = false;
        if (interactive)
        {
            ImGui.SetCursorScreenPos(new Vector2(iconX + 1f * scale, centerY - 12f * scale));
            var muteDisabled = !state.HasSession;
            if (muteDisabled)
            {
                ImGui.BeginDisabled();
            }

            muteClicked = ImGui.InvisibleButton("##ModernMute", new Vector2(18f * scale, 24f * scale));
            if (muteDisabled)
            {
                ImGui.EndDisabled();
            }

            muteHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
        }

        if (muteClicked)
        {
            _ = playback.SetMutedAsync(!state.IsMuted);
        }

        if (muteHovered)
        {
            SetPaddedTooltip(config, state.HasSession ? (state.IsMuted ? "取消静音" : "静音") : "当前没有可静音的播放器会话");
        }

        var barLeft = iconX + 23f * scale;
        var barRight = position.X + width;
        var barWidth = MathF.Max(8f, barRight - barLeft);
        var active = false;
        var hovered = false;
        if (interactive)
        {
            ImGui.SetCursorScreenPos(new Vector2(barLeft - 3f * scale, centerY - 13f * scale));
            var volDisabled = !state.HasSession;
            if (volDisabled)
            {
                ImGui.BeginDisabled();
            }

            ImGui.InvisibleButton("##ModernVolume", new Vector2(barWidth + 6f * scale, 26f * scale));
            if (volDisabled)
            {
                ImGui.EndDisabled();
            }

            active = ImGui.IsItemActive();
            hovered = ImGui.IsItemHovered();
        }

        if (state.HasSession && interactive && active)
        {
            modernVolumeDragging = true;
            modernVolumePreview = Math.Clamp((ImGui.GetIO().MousePos.X - barLeft) / barWidth, 0f, 1f) * 100f;
            displayPercent = modernVolumePreview;
            ratio = Math.Clamp(displayPercent / 100f, 0f, 1f);
        }

        volumeHoverAnim = ExpApproach(volumeHoverAnim, (state.HasSession && (hovered || modernVolumeDragging)) ? 1f : 0f, 18f, deltaTime);

        var trackHeight = (3.6f + 1.2f * volumeHoverAnim) * scale;
        var trackMin = new Vector2(barLeft, centerY - trackHeight * 0.5f);
        var trackMax = new Vector2(barRight, centerY + trackHeight * 0.5f);
        if (palette.IsJokebear)
        {
            JokebearSkinAssets.DrawDoodleTrack(draw, trackMin, trackMax, scale, volumeHoverAnim);
            if (ratio > 0f)
            {
                JokebearSkinAssets.DrawDoodleBarFill(
                    draw,
                    trackMin,
                    new Vector2(barLeft + barWidth * ratio, trackMax.Y),
                    scale,
                    alpha: state.HasSession && !muted ? 0.96f : 0.35f,
                    time: clock.Time,
                    drawTipBear: false);
            }

            if (volumeHoverAnim > 0.02f)
            {
                var handle = new Vector2(barLeft + barWidth * ratio, centerY);
                var radius = (5.2f + (modernVolumeDragging ? 0.8f : 0f)) * scale * volumeHoverAnim;
                JokebearSkinAssets.DrawMiniBearHeadKnob(draw, handle, radius, scale, volumeHoverAnim);
            }
        }
        else
        {
            var trackBg = palette.IsDark
                ? new Vector4(1f, 1f, 1f, 0.14f + 0.05f * volumeHoverAnim)
                : new Vector4(0.12f, 0.16f, 0.22f, 0.13f + 0.04f * volumeHoverAnim);
            draw.AddRectFilled(trackMin, trackMax, ImGui.GetColorU32(trackBg), trackHeight);

            var accent = palette.AccentColor;
            if (ratio > 0f)
            {
                if (palette.IsGpt)
                {
                    GptSkinAssets.DrawSilverLeylineBar(
                        draw,
                        trackMin,
                        new Vector2(barLeft + barWidth * ratio, trackMax.Y),
                        trackHeight,
                        alpha: state.HasSession && !muted ? 0.95f : 0.35f,
                        (float)ImGui.GetTime(),
                        scale);
                }
                else if (palette.IsClaude)
                {
                    ClaudeSkinAssets.DrawRibbonBar(
                        draw,
                        trackMin,
                        new Vector2(barLeft + barWidth * ratio, trackMax.Y),
                        trackHeight,
                        alpha: state.HasSession && !muted ? 0.95f : 0.35f,
                        (float)ImGui.GetTime());
                }
                else if (palette.IsGeminiAnime)
                {
                    GeminiSkinAssets.DrawStarlightGradientBar(
                        draw,
                        trackMin,
                        new Vector2(barLeft + barWidth * ratio, trackMax.Y),
                        trackHeight,
                        alpha: state.HasSession && !muted ? 0.95f : 0.35f);
                }
                else
                {
                    draw.AddRectFilled(
                        trackMin,
                        new Vector2(barLeft + barWidth * ratio, trackMax.Y),
                        ImGui.GetColorU32(new Vector4(accent.X, accent.Y, accent.Z, state.HasSession && !muted ? 0.95f : 0.35f)),
                        trackHeight);
                }
            }

            if (volumeHoverAnim > 0.02f)
            {
                var handle = new Vector2(barLeft + barWidth * ratio, centerY);
                var radius = (4.8f + (modernVolumeDragging ? 0.7f : 0f)) * scale * volumeHoverAnim;
                if (palette.IsGpt)
                {
                    GptSkinAssets.DrawSilverCrystalHandle(draw, handle, radius * 1.05f, scale, volumeHoverAnim, (float)ImGui.GetTime(), expanded: false);
                }
                else
                {
                    draw.AddCircleFilled(handle, radius + 2.0f * scale, ImGui.GetColorU32(new Vector4(accent.X, accent.Y, accent.Z, 0.20f * volumeHoverAnim)), 28);
                    draw.AddCircleFilled(handle, radius, ImGui.GetColorU32(Vector4.One), 28);
                    draw.AddCircle(handle, radius, ImGui.GetColorU32(accent), 28, 1.8f * scale);
                }
            }
        }

        if (modernVolumeDragging && (ImGui.IsMouseReleased(ImGuiMouseButton.Left) || !ImGui.IsMouseDown(ImGuiMouseButton.Left)))
        {
            modernVolumeDragging = false;
            _ = playback.SetVolumeAsync(modernVolumePreview);
        }

        if (hovered)
        {
            SetPaddedTooltip(config, state.HasSession
                ? (state.IsMuted ? $"音量：{displayPercent:F0}%（已静音）" : $"音量：{displayPercent:F0}%")
                : "当前没有可调节音量的播放器会话");
        }
    }
}
