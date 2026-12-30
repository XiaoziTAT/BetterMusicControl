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

internal sealed class ProgressBar(Configuration config, OverlayPalette palette,
    OverlayFrameClock clock, IPlaybackActions playback)
{
    private bool seekDragging;
    private float seekPreviewSeconds;
    private long seekDragSequence;
    private bool seekDragAborted;
    private TimeSpan frameSmoothPosition;
    private long lastTimelineSampleTick = -1;
    private long lastTimelineSamplePosTicks = -1;
    private bool lastTimelineWasPlaying;
    private double lastTimelineAnchorTime;
    private double lastTimelineAnchorSeconds;
    private float seekHoverAnim;
    private const float ProgressRewindDurationSeconds = 0.36f;
    private bool progressTrackInitialized;
    private long lastProgressSequence;
    private long lastObservedTrackSwitchNonce;
    private float currentVisualProgress;
    private float lastVisualProgress;
    private bool progressRewindActive;
    private float progressRewindFrom;
    private float progressRewindT = 1f;
    private float progressOriginFlash;
    private bool progressOriginFlashTriggered;

    public bool Dragging => seekDragging;
    public float PreviewSeconds => seekPreviewSeconds;
    public float VisualProgress => currentVisualProgress;

    public void Sample(MediaSnapshot state, double now) => frameSmoothPosition = ComputeSmoothPosition(state, now);

    public void CancelDrag()
    {
        seekDragging = false;
        seekDragSequence = 0;
    }

    public void Reset()
    {
        CancelDrag();
        seekDragAborted = false;
        seekPreviewSeconds = seekHoverAnim = 0f;
        progressTrackInitialized = progressRewindActive = progressOriginFlashTriggered = false;
        progressRewindT = 1f;
        progressOriginFlash = 0f;
        lastObservedTrackSwitchNonce = playback.TrackSwitchNonce;
    }

    internal TimeSpan GetSmoothPosition(MediaSnapshot state) => frameSmoothPosition;

    private TimeSpan ComputeSmoothPosition(MediaSnapshot state, double now)
    {
        var maxInterpolationSeconds = Math.Max(2.0, config.RefreshIntervalMs / 1000.0 + 1.5);
        if (state.PositionSampledAtTick != lastTimelineSampleTick
            || state.Position.Ticks != lastTimelineSamplePosTicks)
        {
            lastTimelineSampleTick = state.PositionSampledAtTick;
            lastTimelineSamplePosTicks = state.Position.Ticks;
            var sampleLagSeconds = state.IsPlaying && state.PositionSampledAtTick > 0
                ? Math.Clamp((Environment.TickCount64 - state.PositionSampledAtTick) / 1000.0, 0.0, maxInterpolationSeconds)
                : 0.0;
            lastTimelineAnchorTime = now;
            lastTimelineAnchorSeconds = state.Duration > TimeSpan.Zero
                ? Math.Min(state.Duration.TotalSeconds, state.Position.TotalSeconds + sampleLagSeconds)
                : state.Position.TotalSeconds + sampleLagSeconds;
            lastTimelineWasPlaying = state.IsPlaying;
        }
        else if (state.IsPlaying != lastTimelineWasPlaying)
        {
            if (!state.IsPlaying)
            {
                var frozenElapsed = Math.Clamp(now - lastTimelineAnchorTime, 0.0, maxInterpolationSeconds);
                lastTimelineAnchorSeconds = state.Duration > TimeSpan.Zero
                    ? Math.Min(state.Duration.TotalSeconds, lastTimelineAnchorSeconds + frozenElapsed)
                    : lastTimelineAnchorSeconds + frozenElapsed;
            }

            lastTimelineAnchorTime = now;
            lastTimelineWasPlaying = state.IsPlaying;
        }

        if (!state.HasSession || state.Duration <= TimeSpan.Zero)
        {
            return state.Position;
        }

        var seconds = lastTimelineAnchorSeconds;
        if (state.IsPlaying && !seekDragging)
        {
            var elapsed = Math.Clamp(now - lastTimelineAnchorTime, 0.0, maxInterpolationSeconds);
            seconds = Math.Min(state.Duration.TotalSeconds, seconds + elapsed);
        }

        return TimeSpan.FromSeconds(Math.Max(0.0, seconds));
    }

    internal void UpdateVisualProgress(MediaSnapshot state, float deltaTime)
    {
        var trackSwitchResetting = playback.IsTrackSwitchResetActive(state);
        var liveSmooth = trackSwitchResetting ? TimeSpan.Zero : GetSmoothPosition(state);
        var liveTarget = state.HasSession && state.Duration > TimeSpan.Zero
            ? Math.Clamp((float)(liveSmooth.TotalSeconds / state.Duration.TotalSeconds), 0f, 1f)
            : 0f;

        var switchNonce = playback.TrackSwitchNonce;
        if (switchNonce != lastObservedTrackSwitchNonce)
        {
            lastObservedTrackSwitchNonce = switchNonce;
            if (!seekDragging && lastVisualProgress > 0.015f)
            {
                progressRewindActive = true;
                progressRewindFrom = lastVisualProgress;
                progressRewindT = 0f;
                progressOriginFlashTriggered = false;
            }
        }
        else if (progressTrackInitialized && !seekDragging)
        {
            var trackChanged = state.PlaybackSequence != lastProgressSequence;
            var sameTrackRestarted = !trackChanged && lastVisualProgress > 0.12f && liveTarget < 0.02f;
            if ((trackChanged && lastVisualProgress > 0.015f && liveTarget < lastVisualProgress - 0.03f)
                || sameTrackRestarted)
            {
                if (!progressRewindActive)
                {
                    progressRewindActive = true;
                    progressRewindFrom = lastVisualProgress;
                    progressRewindT = 0f;
                    progressOriginFlashTriggered = false;
                }
            }
        }

        lastProgressSequence = state.PlaybackSequence;
        progressTrackInitialized = state.HasSession;

        if (!state.HasSession)
        {
            progressRewindActive = false;
            progressRewindT = 1f;
            progressOriginFlash = 0f;
            currentVisualProgress = 0f;
            lastVisualProgress = 0f;
            return;
        }

        if (seekDragging)
        {
            progressRewindActive = false;
            progressRewindT = 1f;
            progressOriginFlash = 0f;
            currentVisualProgress = state.Duration > TimeSpan.Zero
                ? Math.Clamp(seekPreviewSeconds / (float)state.Duration.TotalSeconds, 0f, 1f)
                : 0f;
        }
        else if (progressRewindActive)
        {
            progressRewindT = Math.Clamp(progressRewindT + deltaTime / ProgressRewindDurationSeconds, 0f, 1f);
            var inv = 1f - progressRewindT;
            var eased = 1f - inv * inv * inv * inv; // EaseOutQuart: brisk launch, silky magnetic deceleration
            currentVisualProgress = Math.Clamp(progressRewindFrom + (liveTarget - progressRewindFrom) * eased, 0f, 1f);
            if (!progressOriginFlashTriggered && progressRewindT >= 0.84f)
            {
                progressOriginFlashTriggered = true;
                progressOriginFlash = 1f;
            }

            if (progressRewindT >= 1f)
            {
                progressRewindActive = false;
                currentVisualProgress = liveTarget;
            }
        }
        else
        {
            currentVisualProgress = liveTarget;
        }

        progressOriginFlash = MathF.Max(0f, progressOriginFlash - deltaTime * 3.8f);
        lastVisualProgress = currentVisualProgress;
    }

    internal void DrawProgressRewindFx(
        ImDrawListPtr draw,
        float barLeft,
        float barWidth,
        float centerY,
        float thickness,
        float progress,
        float scale)
    {
        if (!progressRewindActive && progressOriginFlash <= 0.01f)
        {
            return;
        }

        var accent = palette.AccentColor;
        var coreVec = palette.IsGpt
            ? GptSkinAssets.MirrorSilver
            : palette.IsGeminiAnime
                ? GeminiSkinAssets.StarGold
                : palette.IsClaude
                    ? ClaudeSkinAssets.Peach
                    : palette.IsDeepSeekWhale
                        ? DeepSeekSkinAssets.FoamWhite
                        : Vector4.Lerp(accent, Vector4.One, 0.55f);
        var glowVec = palette.IsGpt
            ? GptSkinAssets.IceAstralGlow
            : palette.IsGeminiAnime
                ? GeminiSkinAssets.Periwinkle
                : palette.IsClaude
                    ? ClaudeSkinAssets.Coral
                    : palette.IsDeepSeekWhale
                        ? DeepSeekSkinAssets.SkyPulse
                        : accent;

        if (progressRewindActive)
        {
            var sweepEnv = MathF.Sin(progressRewindT * MathF.PI);
            if (sweepEnv > 0.01f)
            {
                var tipX = barLeft + barWidth * progress;
                var speedFactor = MathF.Max(0.08f, (progressRewindFrom - progress) * (1f - progressRewindT * 0.55f));
                var maxTrail = MathF.Max(0f, barWidth * 0.30f);
                var minTrail = MathF.Min(12f * scale, maxTrail);
                var trailLen = Math.Clamp(barWidth * speedFactor * 0.70f, minTrail, maxTrail) * sweepEnv;
                var trailEndX = MathF.Min(barLeft + barWidth, tipX + trailLen);
                if (trailEndX > tipX + 1f)
                {
                    var outerHalfH = thickness * 0.78f;
                    var leftGlow = ImGui.GetColorU32(new Vector4(glowVec.X, glowVec.Y, glowVec.Z, 0.44f * sweepEnv));
                    var rightClear = ImGui.GetColorU32(new Vector4(glowVec.X, glowVec.Y, glowVec.Z, 0f));
                    draw.AddRectFilledMultiColor(
                        new Vector2(tipX, centerY - outerHalfH),
                        new Vector2(trailEndX, centerY + outerHalfH),
                        leftGlow,
                        rightClear,
                        rightClear,
                        leftGlow);

                    var coreEndX = tipX + (trailEndX - tipX) * 0.62f;
                    var coreHalfH = thickness * 0.36f;
                    var leftCore = ImGui.GetColorU32(new Vector4(coreVec.X, coreVec.Y, coreVec.Z, 0.82f * sweepEnv));
                    var rightCoreClear = ImGui.GetColorU32(new Vector4(coreVec.X, coreVec.Y, coreVec.Z, 0f));
                    draw.AddRectFilledMultiColor(
                        new Vector2(tipX, centerY - coreHalfH),
                        new Vector2(coreEndX, centerY + coreHalfH),
                        leftCore,
                        rightCoreClear,
                        rightCoreClear,
                        leftCore);
                }

                var tipRadius = (thickness * 0.82f + 1.3f * scale) * (0.45f + 0.55f * sweepEnv);
                draw.AddCircleFilled(
                    new Vector2(tipX, centerY),
                    tipRadius * 1.45f,
                    ImGui.GetColorU32(new Vector4(glowVec.X, glowVec.Y, glowVec.Z, 0.34f * sweepEnv)),
                    18);
                draw.AddCircleFilled(
                    new Vector2(tipX, centerY),
                    tipRadius * 0.72f,
                    ImGui.GetColorU32(new Vector4(coreVec.X, coreVec.Y, coreVec.Z, 0.88f * sweepEnv)),
                    16);
            }
        }

        if (progressOriginFlash > 0.01f)
        {
            var expand = 1f - progressOriginFlash;
            var origin = new Vector2(barLeft + 1f * scale, centerY);
            draw.AddCircleFilled(
                origin,
                (3.0f + expand * 6.4f) * scale,
                ImGui.GetColorU32(new Vector4(glowVec.X, glowVec.Y, glowVec.Z, 0.36f * progressOriginFlash)),
                20);
            draw.AddCircleFilled(
                origin,
                (1.9f + expand * 1.5f) * scale,
                ImGui.GetColorU32(new Vector4(coreVec.X, coreVec.Y, coreVec.Z, 0.68f * progressOriginFlash)),
                16);
        }
    }


    internal void DrawSeek(MediaSnapshot state, Vector2 position, Vector2 size, float scale, bool interactive, TimeSpan smoothPosition, float deltaTime)
    {
        var duration = (float)Math.Max(0.0, state.Duration.TotalSeconds);
        var progress = seekDragging
            ? (duration > 0f ? Math.Clamp(seekPreviewSeconds / duration, 0f, 1f) : 0f)
            : currentVisualProgress;

        var hovered = false;
        var active = false;
        if (interactive)
        {
            ImGui.SetCursorScreenPos(position);
            var seekDisabled = !state.CanSeek;
            if (seekDisabled)
            {
                ImGui.BeginDisabled();
            }

            ImGui.InvisibleButton("##ModernSeek", size);
            if (seekDisabled)
            {
                ImGui.EndDisabled();
            }

            hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
            active = ImGui.IsItemActive();
        }

        if (!active)
        {
            seekDragAborted = false;
        }

        if (seekDragging && state.PlaybackSequence != seekDragSequence)
        {
            // Active track changed mid-drag: abort drag and block re-arming until mouse release.
            seekDragging = false;
            seekDragAborted = true;
            seekDragSequence = 0;
        }

        if (!state.CanSeek)
        {
            if (seekDragging)
            {
                seekDragAborted = true;
            }

            seekDragging = false;
            seekDragSequence = 0;
            if (hovered && state.HasSession && state.Duration > TimeSpan.Zero)
            {
                SetPaddedTooltip(config, "当前播放器不可用");
            }
        }

        if (state.CanSeek && interactive && active && !seekDragAborted)
        {
            if (!seekDragging)
            {
                seekDragSequence = state.PlaybackSequence;
            }

            seekDragging = true;
            progress = Math.Clamp((ImGui.GetIO().MousePos.X - position.X) / MathF.Max(1f, size.X), 0f, 1f);
            seekPreviewSeconds = progress * duration;
        }

        if (seekDragging && (ImGui.IsMouseReleased(ImGuiMouseButton.Left) || !ImGui.IsMouseDown(ImGuiMouseButton.Left)))
        {
            seekDragging = false;
            seekDragSequence = 0;
            _ = playback.SeekToAsync(TimeSpan.FromSeconds(seekPreviewSeconds));
        }

        seekHoverAnim = ExpApproach(seekHoverAnim, (state.CanSeek && (hovered || seekDragging)) ? 1f : 0f, 18f, deltaTime);

        var draw = ImGui.GetWindowDrawList();
        var centerY = position.Y + size.Y * 0.5f;
        var thickness = (3.6f + 1.4f * seekHoverAnim) * scale;
        var trackMin = new Vector2(position.X, centerY - thickness * 0.5f);
        var trackMax = new Vector2(position.X + size.X, centerY + thickness * 0.5f);
        if (palette.IsDeepSeekWhale)
        {
            var tipRadius = seekHoverAnim > 0.02f
                ? (5.6f + (seekDragging ? 1.0f : 0f)) * scale * (0.65f + 0.35f * seekHoverAnim)
                : 4.1f * scale;
            DeepSeekSkinAssets.DrawTideWaveBar(
                draw,
                new Vector2(position.X, centerY),
                size.X,
                progress,
                thickness,
                scale,
                (float)ImGui.GetTime(),
                clock.Activity,
                alpha: state.CanSeek ? 0.96f : 0.45f,
                drawBubbleTip: true,
                bubbleRadius: tipRadius);
            if (!seekDragging)
            {
                DrawProgressRewindFx(draw, position.X, size.X, centerY, thickness, progress, scale);
            }

            return;
        }

        if (palette.IsJokebear)
        {
            JokebearSkinAssets.DrawDoodleTrack(draw, trackMin, trackMax, scale, seekHoverAnim);
            if (progress > 0f)
            {
                JokebearSkinAssets.DrawDoodleBarFill(
                    draw,
                    trackMin,
                    new Vector2(position.X + size.X * progress, trackMax.Y),
                    scale,
                    alpha: state.CanSeek ? 0.98f : 0.45f,
                    time: clock.Time,
                    drawTipBear: seekHoverAnim <= 0.05f);
            }

            if (!seekDragging)
            {
                DrawProgressRewindFx(draw, position.X, size.X, centerY, thickness, progress, scale);
            }

            if (seekHoverAnim > 0.02f)
            {
                var handle = new Vector2(position.X + size.X * progress, centerY);
                var kr = (6.4f + (seekDragging ? 1.1f : 0f)) * scale * seekHoverAnim;
                JokebearSkinAssets.DrawMiniBearHeadKnob(draw, handle, kr, scale, seekHoverAnim);
            }

            return;
        }

        var trackBg = palette.IsGeminiAnime
            ? new Vector4(0.47f, 0.41f, 0.85f, 0.16f + 0.06f * seekHoverAnim)
            : palette.IsGpt
                ? new Vector4(GptSkinAssets.PlatinumSilver.X, GptSkinAssets.PlatinumSilver.Y, GptSkinAssets.PlatinumSilver.Z, 0.16f + 0.06f * seekHoverAnim)
            : palette.IsClaude
                ? new Vector4(0.78f, 0.38f, 0.17f, 0.15f + 0.06f * seekHoverAnim)
                : (palette.IsDark
                ? new Vector4(1f, 1f, 1f, 0.14f + 0.05f * seekHoverAnim)
                : new Vector4(0.12f, 0.16f, 0.22f, 0.13f + 0.04f * seekHoverAnim));
        draw.AddRectFilled(trackMin, trackMax, ImGui.GetColorU32(trackBg), thickness);

        var accent = palette.AccentColor;
        if (progress > 0f)
        {
            if (palette.IsGpt)
            {
                GptSkinAssets.DrawSilverLeylineBar(
                    draw,
                    trackMin,
                    new Vector2(position.X + size.X * progress, trackMax.Y),
                    thickness,
                    alpha: state.CanSeek ? 0.96f : 0.45f,
                    (float)ImGui.GetTime(),
                    scale,
                    drawTipCrystal: seekHoverAnim <= 0.05f,
                    tipRadius: 4.4f * scale);
            }
            else if (palette.IsClaude)
            {
                ClaudeSkinAssets.DrawRibbonBar(
                    draw,
                    trackMin,
                    new Vector2(position.X + size.X * progress, trackMax.Y),
                    thickness,
                    alpha: state.CanSeek ? 0.96f : 0.45f,
                    (float)ImGui.GetTime(),
                    drawTipSpark: seekHoverAnim <= 0.05f,
                    sparkRadius: 4.8f * scale);
            }
            else if (palette.IsGeminiAnime)
            {
                GeminiSkinAssets.DrawStarlightGradientBar(
                    draw,
                    trackMin,
                    new Vector2(position.X + size.X * progress, trackMax.Y),
                    thickness,
                    alpha: state.CanSeek ? 0.96f : 0.45f,
                    drawTipStar: seekHoverAnim <= 0.05f,
                    starRadius: 4.6f * scale);
            }
            else
            {
                var baseFill = palette.IsDark
                    ? new Vector4(0.88f, 0.92f, 0.96f, state.CanSeek ? 0.85f : 0.40f)
                    : new Vector4(0.15f, 0.18f, 0.22f, state.CanSeek ? 0.84f : 0.35f);
                var fillColor = state.CanSeek
                    ? Vector4.Lerp(baseFill, new Vector4(accent.X, accent.Y, accent.Z, 0.96f), seekHoverAnim * 0.80f)
                    : baseFill;
                draw.AddRectFilled(trackMin, new Vector2(position.X + size.X * progress, trackMax.Y), ImGui.GetColorU32(fillColor), thickness);
            }
        }

        if (!seekDragging)
        {
            DrawProgressRewindFx(draw, position.X, size.X, centerY, thickness, progress, scale);
        }

        if (seekHoverAnim > 0.02f)
        {
            var handle = new Vector2(position.X + size.X * progress, centerY);
            if (palette.IsGpt)
            {
                var gr = (6.8f + (seekDragging ? 1.1f : 0f)) * scale * seekHoverAnim;
                GptSkinAssets.DrawSilverCrystalHandle(
                    draw,
                    handle,
                    gr,
                    scale,
                    seekHoverAnim,
                    (float)ImGui.GetTime(),
                    expanded: true);
            }
            else if (palette.IsClaude)
            {
                var sr = (7.4f + (seekDragging ? 1.2f : 0f)) * scale * seekHoverAnim;
                draw.AddCircleFilled(handle, sr * 1.25f, ImGui.GetColorU32(new Vector4(ClaudeSkinAssets.Peach.X, ClaudeSkinAssets.Peach.Y, ClaudeSkinAssets.Peach.Z, 0.35f * seekHoverAnim)), 24);
                ClaudeSkinAssets.DrawSpark(
                    draw,
                    handle,
                    sr,
                    (float)ImGui.GetTime() * 1.2f,
                    ImGui.GetColorU32(ClaudeSkinAssets.Coral),
                    0.30f,
                    ImGui.GetColorU32(ClaudeSkinAssets.Gold));
            }
            else if (palette.IsGeminiAnime)
            {
                var starR = (7.2f + (seekDragging ? 1.2f : 0f)) * scale * seekHoverAnim;
                GeminiSkinAssets.DrawFourPointStar(
                    draw,
                    handle,
                    starR * 1.38f,
                    ImGui.GetColorU32(new Vector4(GeminiSkinAssets.LilacPink.X, GeminiSkinAssets.LilacPink.Y, GeminiSkinAssets.LilacPink.Z, 0.34f * seekHoverAnim)),
                    null,
                    0f);
                GeminiSkinAssets.DrawFourPointStar(
                    draw,
                    handle,
                    starR,
                    ImGui.GetColorU32(Vector4.One),
                    ImGui.GetColorU32(GeminiSkinAssets.StarGold),
                    1.6f * scale);
            }
            else
            {
                var radius = (5.4f + (seekDragging ? 0.8f : 0f)) * scale * seekHoverAnim;
                draw.AddCircleFilled(handle, radius + 2.4f * scale, ImGui.GetColorU32(new Vector4(accent.X, accent.Y, accent.Z, 0.22f * seekHoverAnim)), 28);
                draw.AddCircleFilled(handle, radius, ImGui.GetColorU32(Vector4.One), 28);
                draw.AddCircle(handle, radius, ImGui.GetColorU32(palette.IsDark ? accent : LightInk), 28, 1.8f * scale);
            }
        }
    }
}
