using static BetterMusicControl.Windows.OverlayLayout;
using static BetterMusicControl.Windows.DrawingPrimitives;
using static BetterMusicControl.Windows.AnimationMath;
using static BetterMusicControl.Windows.OverlayPalette;
using System.Numerics;
using BetterMusicControl.Core;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ManagedFontAtlas;

namespace BetterMusicControl.Windows;

internal interface IOverlayCommands
{
    bool IsConfigOpen { get; }
    bool PlaylistOpen { get; }
    void ToggleConfigUi();
    void TogglePlaylistPanel();
    void ToggleLock();
    void SetOverlayVisible(bool visible);
    Task CyclePlaybackModeAsync();
    Task ExecuteMediaCommandAsync(MediaControlKind command);
    bool IsTrackSwitchResetActive(MediaSnapshot state);
}

internal sealed class PlaybackControls(IOverlayCommands commands, Configuration config, OverlayPalette palette,
    OverlayTextRenderer textRenderer, OverlayFontManager fonts, ProgressBar progressBar, VolumeControl volumeSlider,
    IconButtons iconButtons, Action<Vector2> dragWindow)
{
    private float prevKickAnim;
    private float nextKickAnim;
    private string lastKnownPlaybackMode = string.Empty;
    private float modePopAnim = 1f;
    private bool lastKnownLocked;
    private bool lastKnownLockedInit;
    private float lockPopAnim = 1f;
    private int cachedPosSeconds = -1;
    private string cachedPosText = "00:00";
    private int cachedDurSeconds = -1;
    private string cachedDurText = "00:00";
    private int cachedTimeMeasureAtlasVersion = -1;
    private float cachedTimeMeasureFontSize = -1f;
    private string cachedPosWidthKey = string.Empty;
    private float cachedPosWidth;
    private string cachedDurWidthKey = string.Empty;
    private float cachedDurWidth;
    private IFontHandle? PrimaryFont => fonts.PrimaryFont;
    private IFontHandle? BodyFont => fonts.BodyFont;
    private IFontHandle? SmallFont => fonts.SmallFont;

    public void Reset()
    {
        prevKickAnim = 0f;
        nextKickAnim = 0f;
        modePopAnim = 1f;
        lockPopAnim = 1f;
        lastKnownLockedInit = false;
    }

    public void Tick(MediaSnapshot state, float deltaTime)
    {
        prevKickAnim = MathF.Max(0f, prevKickAnim - deltaTime * 5.2f);
        nextKickAnim = MathF.Max(0f, nextKickAnim - deltaTime * 5.2f);

        var playbackMode = state.PlaybackMode ?? string.Empty;
        if (!string.Equals(playbackMode, lastKnownPlaybackMode, StringComparison.Ordinal))
        {
            if (lastKnownPlaybackMode.Length > 0 && playbackMode.Length > 0)
            {
                modePopAnim = 0f;
            }

            lastKnownPlaybackMode = playbackMode;
        }

        if (modePopAnim < 1f)
        {
            modePopAnim = Math.Clamp(modePopAnim + deltaTime / 0.24f, 0f, 1f);
        }

        if (!lastKnownLockedInit)
        {
            lastKnownLockedInit = true;
            lastKnownLocked = config.OverlayLocked;
        }
        else if (config.OverlayLocked != lastKnownLocked)
        {
            lastKnownLocked = config.OverlayLocked;
            lockPopAnim = 0f;
        }

        if (lockPopAnim < 1f)
        {
            lockPopAnim = Math.Clamp(lockPopAnim + deltaTime / 0.22f, 0f, 1f);
        }
    }

    private string FormatSecondsCached(TimeSpan value, ref int cachedSec, ref string cachedText)
    {
        var total = Math.Max(0, (int)value.TotalSeconds);
        if (total != cachedSec)
        {
            cachedSec = total;
            cachedText = MediaTimeline.FormatTime(TimeSpan.FromSeconds(total));
        }

        return cachedText;
    }

    public void DrawControls(
        (string Title, string Subtitle) copy,
        Vector2 cardPos,
        Vector2 cardSize,
        MediaSnapshot state,
        float scale,
        bool interactive,
        float deltaTime,
        float revealProgress,
        bool entering,
        bool mirrored,
        bool smoothNoOvershoot,
        Vector2 coverHitPos,
        Vector2 coverHitSize)
    {

        var draw = ImGui.GetWindowDrawList();
        var elapsed = textRenderer.UpdateMarquee(copy.Title, copy.Subtitle);
        var chibiEdgeMargin = (palette.IsGeminiAnime ? 48f : (palette.IsGpt || palette.IsJokebear) ? 46f : 14f) * scale;
        var textX = mirrored ? chibiEdgeMargin : ModernTextX * scale;
        var right = mirrored ? cardSize.X - ModernTextX * scale : cardSize.X - chibiEdgeMargin;
        var hideSize = 24f * scale;
        var lockSize = 22f * scale;
        var settingsSize = 22f * scale;
        var listSize = 22f * scale;
        var buttonGap = 8f * scale;
        var headerShift = MathF.Max(0f, cardSize.Y - 110f * scale) * 0.14f;
        var headerWidth = MathF.Max(10f, right - textX - hideSize - lockSize - settingsSize - buttonGap * 2f - 8f * scale);
        var verticalShiftPre = MathF.Max(0f, cardSize.Y - 110f * scale) * 0.48f;
        var controlsCenterYPre = 63f * scale + verticalShiftPre;
        var controlsTopY = controlsCenterYPre - 20f * scale - 4f * scale;
        var headerTopY = (palette.IsJokebear ? 15f : 6f) * scale + headerShift * (palette.IsJokebear ? 0.55f : 1f);
        var headerAvailableH = MathF.Max(22f * scale, controlsTopY - headerTopY);

        var headerRaw = smoothNoOvershoot
            ? SubProgress(revealProgress, 0.14f, 0.85f)
            : SubProgress(revealProgress, 0.34f, 0.94f);
        var headerAlpha = SmoothStep(headerRaw);
        var headerSlide = (1f - EaseOutQuart(headerRaw)) * 6f * scale;
        if (headerAlpha > 0.005f)
        {
            var (titleRawH, subRawH) = textRenderer.GetPrimaryAndSecondaryRawSizes();

            var headerLayout = ComputeHeaderLayout(titleRawH, subRawH, headerAvailableH, minGap: 6f * scale, maxGap: 13f * scale, scale);
            var titleY = headerTopY + 1.5f * scale + MathF.Max(0f, (headerAvailableH - headerLayout.TotalHeight) * 0.30f);
            var subY = titleY + headerLayout.FirstSize + headerLayout.Gap;

            var headerVtx = draw.VtxBuffer.Size;
            var headerSliding = headerSlide > 0.04f;
            {
                var fSize = headerLayout.FirstSize;
                textRenderer.DrawMarqueeText(draw, copy.Title, cardPos + new Vector2(textX, titleY + headerSlide), new Vector2(headerWidth, fSize + 3f * scale), fSize, ColorPack.Rgba(palette.InkColor), bold: true, elapsed, allowSubpixelY: headerSliding, fallbackFont: PrimaryFont);
            }

            {
                var fSize = headerLayout.SecondSize;
                textRenderer.DrawMarqueeText(draw, copy.Subtitle, cardPos + new Vector2(textX, subY + headerSlide * 1.15f), new Vector2(headerWidth, fSize + 3f * scale), fSize, ColorPack.Rgba(palette.MutedColor), bold: false, elapsed, allowSubpixelY: headerSliding, fallbackFont: BodyFont);
            }

            ApplyLayerAlpha(draw, headerVtx, headerAlpha);
        }

        var actionsRaw = SubProgress(revealProgress, 0.16f, 0.88f);
        var actionsAlpha = SmoothStep(actionsRaw);
        var actionsSlideX = (1f - EaseOutCubic(actionsRaw)) * 6f * scale;
        var actionTopY = (palette.IsJokebear ? 17f : 8f) * scale + headerShift * (palette.IsJokebear ? 0.55f : 1f);
        var hidePosition = cardPos + new Vector2(right - hideSize + actionsSlideX, actionTopY);
        var settingsPosition = cardPos + new Vector2(right - hideSize - buttonGap - settingsSize + actionsSlideX * 1.15f, actionTopY + 1f * scale);
        var lockPosition = cardPos + new Vector2(right - hideSize - settingsSize - buttonGap * 2f - lockSize + actionsSlideX * 1.3f, actionTopY + 1f * scale);

        if (actionsAlpha > 0.005f)
        {
            var actionsVtx = draw.VtxBuffer.Size;
            var lockBounce = lockPopAnim < 1f ? (0.82f + 0.18f * EaseOutBack(lockPopAnim, 1.8f)) : 1f;
            var lockTooltip = palette.IsMiniMode
                ? (config.OverlayLocked ? "解锁窗口（移开鼠标后恢复收起为黑胶唱片）" : "锁定窗口位置、尺寸并保持展开（移开鼠标不收起）")
                : (config.OverlayLocked ? "解锁窗口位置和尺寸" : "锁定窗口位置和尺寸");
            if (iconButtons.DrawIconButton(
                    "##ModernLock",
                    config.OverlayLocked ? ModernIcon.Lock : ModernIcon.Unlock,
                    lockPosition,
                    lockSize,
                    scale,
                    true,
                    lockTooltip,
                    interactive: interactive,
                    deltaTime: deltaTime,
                    toggled: config.OverlayLocked,
                    extraScale: lockBounce))
            {
                commands.ToggleLock();
            }

            if (iconButtons.DrawIconButton(
                    "##ModernSettings",
                    ModernIcon.Settings,
                    settingsPosition,
                    settingsSize,
                    scale,
                    true,
                    commands.IsConfigOpen ? "关闭设置" : "打开设置",
                    interactive: interactive,
                    deltaTime: deltaTime))
            {
                commands.ToggleConfigUi();
            }

            if (iconButtons.DrawIconButton(
                    "##ModernHide",
                    ModernIcon.Close,
                    hidePosition,
                    hideSize,
                    scale,
                    true,
                    "隐藏悬浮窗",
                    interactive: interactive,
                    deltaTime: deltaTime))
            {
                commands.SetOverlayVisible(false);
            }

            ApplyLayerAlpha(draw, actionsVtx, actionsAlpha);
        }

        var contentWidth = MathF.Max(10f, right - textX);
        var volumeWidth = Math.Clamp(contentWidth * 0.32f, 72f * scale, 112f * scale);
        var volumeX = right - volumeWidth;
        var controlsRight = volumeX - 10f * scale;
        var previousSize = 30f * scale;
        var playSize = 40f * scale;
        var modeSize = 22f * scale;
        var verticalShift = MathF.Max(0f, cardSize.Y - 110f * scale) * 0.48f;
        var centerY = 63f * scale + verticalShift;

        var preferredModeGap = 16f * scale;
        var preferredGap = playSize * 0.45f;
        var fixedTransportWidth = modeSize + previousSize * 2f + playSize + listSize;
        var preferredGaps = preferredModeGap * 2f + preferredGap * 2f;
        var availableTransport = MathF.Max(0f, controlsRight - textX);
        var gapScale = MathF.Min(1f, MathF.Max(0f, availableTransport - fixedTransportWidth) / MathF.Max(1f, preferredGaps));
        var modeGap = preferredModeGap * gapScale;
        var gap = preferredGap * gapScale;
        var transportCenterX = (textX + controlsRight) * 0.5f;
        var transportWidth = fixedTransportWidth + modeGap * 2f + gap * 2f;
        var transportLeft = transportCenterX - transportWidth * 0.5f;
        var modeCenterX = transportLeft + modeSize * 0.5f;
        var previousCenterX = transportLeft + modeSize + modeGap + previousSize * 0.5f;
        var playCenterX = previousCenterX + previousSize * 0.5f + gap + playSize * 0.5f;
        var nextCenterX = playCenterX + playSize * 0.5f + gap + previousSize * 0.5f;
        var playlistCenterX = nextCenterX + previousSize * 0.5f + modeGap + listSize * 0.5f;

        var playSpring = ComputeStaggerSpring(revealProgress, entering, smoothNoOvershoot ? 0.04f : 0.22f, smoothNoOvershoot ? 0.72f : 0.86f, 12f * scale, 0.84f, 1.32f, smoothNoOvershoot);
        var innerSpring = ComputeStaggerSpring(revealProgress, entering, smoothNoOvershoot ? 0.12f : 0.28f, smoothNoOvershoot ? 0.82f : 0.92f, 10f * scale, 0.88f, 1.25f, smoothNoOvershoot);
        var outerSpring = ComputeStaggerSpring(revealProgress, entering, smoothNoOvershoot ? 0.20f : 0.34f, smoothNoOvershoot ? 0.92f : 0.98f, 9f * scale, 0.90f, 1.18f, smoothNoOvershoot);

        var hasPlaybackMode = !string.IsNullOrEmpty(state.PlaybackMode);
        if (outerSpring.Alpha > 0.005f)
        {
            var modeVtx = draw.VtxBuffer.Size;
            var modeBounce = modePopAnim < 1f ? (0.76f + 0.24f * EaseOutBack(modePopAnim, 1.7f)) : 1f;
            if (iconButtons.DrawIconButton(
                    "##ModernPlaybackMode",
                    GetPlaybackModeIcon(state.PlaybackMode),
                    cardPos + new Vector2(modeCenterX - modeSize * 0.5f, centerY - modeSize * 0.5f + outerSpring.OffsetY),
                    modeSize,
                    scale,
                    hasPlaybackMode,
                    GetPlaybackModeTooltip(state.PlaybackMode),
                    interactive: interactive,
                    deltaTime: deltaTime,
                    disabledTooltip: "当前播放器不可用",
                    extraScale: outerSpring.Scale * modeBounce))
            {
                _ = commands.CyclePlaybackModeAsync();
            }

            ApplyLayerAlpha(draw, modeVtx, outerSpring.Alpha);
        }

        if (innerSpring.Alpha > 0.005f)
        {
            var prevVtx = draw.VtxBuffer.Size;
            var prevKickX = -MathF.Sin(prevKickAnim * MathF.PI) * 3.8f * scale;
            if (iconButtons.DrawIconButton(
                    "##ModernPrevious",
                    ModernIcon.Previous,
                    cardPos + new Vector2(previousCenterX - previousSize * 0.5f + prevKickX, centerY - previousSize * 0.5f + innerSpring.OffsetY),
                    previousSize,
                    scale,
                    state.CanPrevious,
                    "上一曲",
                    interactive: interactive,
                    deltaTime: deltaTime,
                    extraScale: innerSpring.Scale))
            {
                prevKickAnim = 1f;
                _ = commands.ExecuteMediaCommandAsync(MediaControlKind.Previous);
            }

            ApplyLayerAlpha(draw, prevVtx, innerSpring.Alpha);
        }

        if (playSpring.Alpha > 0.005f)
        {
            var playVtx = draw.VtxBuffer.Size;
            if (iconButtons.DrawIconButton(
                    "##ModernPlayPause",
                    state.IsPlaying ? ModernIcon.Pause : ModernIcon.Play,
                    cardPos + new Vector2(playCenterX - playSize * 0.5f, centerY - playSize * 0.5f + playSpring.OffsetY),
                    playSize,
                    scale,
                    state.CanPlayPause,
                    state.IsPlaying ? "暂停" : "播放",
                    primary: true,
                    interactive: interactive,
                    deltaTime: deltaTime,
                    extraScale: playSpring.Scale,
                    morphPlayPause: true))
            {
                _ = commands.ExecuteMediaCommandAsync(MediaControlKind.PlayPause);
            }

            ApplyLayerAlpha(draw, playVtx, playSpring.Alpha);
        }

        if (innerSpring.Alpha > 0.005f)
        {
            var nextVtx = draw.VtxBuffer.Size;
            var nextKickX = MathF.Sin(nextKickAnim * MathF.PI) * 3.8f * scale;
            if (iconButtons.DrawIconButton(
                    "##ModernNext",
                    ModernIcon.Next,
                    cardPos + new Vector2(nextCenterX - previousSize * 0.5f + nextKickX, centerY - previousSize * 0.5f + innerSpring.OffsetY),
                    previousSize,
                    scale,
                    state.CanNext,
                    "下一曲",
                    interactive: interactive,
                    deltaTime: deltaTime,
                    extraScale: innerSpring.Scale))
            {
                nextKickAnim = 1f;
                _ = commands.ExecuteMediaCommandAsync(MediaControlKind.Next);
            }

            ApplyLayerAlpha(draw, nextVtx, innerSpring.Alpha);
        }

        var hasNativePlaylist = PlayerSources.IsNetEaseSource(state.SourceAppUserModelId)
            || PlayerSources.IsQqMusicSource(state.SourceAppUserModelId)
            || PlayerSources.IsKugouSource(state.SourceAppUserModelId);
        if (outerSpring.Alpha > 0.005f)
        {
            var listVtx = draw.VtxBuffer.Size;
            if (iconButtons.DrawIconButton(
                    "##ModernPlaylist",
                    ModernIcon.List,
                    cardPos + new Vector2(playlistCenterX - listSize * 0.5f, centerY - listSize * 0.5f + outerSpring.OffsetY),
                    listSize,
                    scale,
                    state.HasSession,
                    commands.PlaylistOpen ? "关闭播放列表" : (hasNativePlaylist ? "打开播放列表" : "打开播放记录（当前会话）"),
                    interactive: interactive,
                    deltaTime: deltaTime,
                    toggled: commands.PlaylistOpen,
                    disabledTooltip: "当前播放器不可用",
                    extraScale: outerSpring.Scale))
            {
                commands.TogglePlaylistPanel();
            }

            ApplyLayerAlpha(draw, listVtx, outerSpring.Alpha);
        }

        var volSpring = ComputeStaggerSpring(revealProgress, entering, 0.24f, 0.96f, 11f * scale, 1f, 1.15f, smoothNoOvershoot);
        if (volSpring.Alpha > 0.005f)
        {
            var volVtx = draw.VtxBuffer.Size;
            volumeSlider.DrawVolume(cardPos + new Vector2(volumeX, centerY - 13f * scale + volSpring.OffsetY), volumeWidth, cardPos.Y + centerY + volSpring.OffsetY, state, scale, interactive, deltaTime);
            ApplyLayerAlpha(draw, volVtx, volSpring.Alpha);
        }

        var seekSpring = ComputeStaggerSpring(revealProgress, entering, 0.18f, 0.94f, 10f * scale, 1f, 1.10f, smoothNoOvershoot);
        if (seekSpring.Alpha > 0.005f)
        {
            var seekVtx = draw.VtxBuffer.Size;
            DrawHoverProgress(cardPos + new Vector2(0f, seekSpring.OffsetY), cardSize, state, scale, interactive, deltaTime, mirrored);
            ApplyLayerAlpha(draw, seekVtx, seekSpring.Alpha);
        }

        if (interactive)
        {
            DrawDragRegion(coverHitPos, coverHitSize, "##ModernDrag");
        }
    }

    public void DrawDragRegion(Vector2 pos, Vector2 size, string buttonId)
    {
        if (config.OverlayLocked || size.X <= 1f || size.Y <= 1f)
        {
            return;
        }

        ImGui.SetCursorScreenPos(pos);
        ImGui.InvisibleButton(buttonId, size);
        if (ImGui.IsItemActive())
        {
            dragWindow(ImGui.GetIO().MouseDelta);
        }

        if (ImGui.IsItemHovered())
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeAll);
        }
    }

    private void DrawHoverProgress(Vector2 cardPos, Vector2 cardSize, MediaSnapshot state, float scale, bool interactive, float deltaTime, bool mirrored)
    {
        var draw = ImGui.GetWindowDrawList();
        var left = cardPos.X + ((palette.IsGeminiAnime || palette.IsGpt || palette.IsJokebear) && mirrored ? ((palette.IsGpt || palette.IsJokebear) ? 46f : 50f) : 18f) * scale;
        var right = cardPos.X + cardSize.X - ((palette.IsGeminiAnime || palette.IsGpt || palette.IsJokebear) && !mirrored ? ((palette.IsGpt || palette.IsJokebear) ? 46f : 50f) : 18f) * scale;
        var shownPosition = progressBar.Dragging
            ? TimeSpan.FromSeconds(progressBar.PreviewSeconds)
            : (commands.IsTrackSwitchResetActive(state) ? TimeSpan.Zero : progressBar.GetSmoothPosition(state));
        var leftText = FormatSecondsCached(shownPosition, ref cachedPosSeconds, ref cachedPosText);
        var rightText = FormatSecondsCached(state.Duration, ref cachedDurSeconds, ref cachedDurText);
        var barCenterY = 0f;
        var leftTimeW = 34f * scale;
        var rightTimeW = 34f * scale;

        using (textRenderer.PushFontIfDifferent(SmallFont))
        {
            var fSize = SmallFont is { Available: true } ? ImGui.GetFontSize() : fonts.SmallSizePx;
            var atlasVer = fonts.AtlasVersion;
            if (cachedTimeMeasureAtlasVersion != atlasVer || MathF.Abs(cachedTimeMeasureFontSize - fSize) > 0.05f)
            {
                cachedTimeMeasureAtlasVersion = atlasVer;
                cachedTimeMeasureFontSize = fSize;
                cachedPosWidthKey = string.Empty;
                cachedDurWidthKey = string.Empty;
            }

            var timeScale = fSize / MathF.Max(1f, ImGui.GetFontSize());
            if (!string.Equals(cachedPosWidthKey, leftText, StringComparison.Ordinal))
            {
                cachedPosWidthKey = leftText;
                cachedPosWidth = ImGui.CalcTextSize(leftText).X * timeScale;
            }

            if (!string.Equals(cachedDurWidthKey, rightText, StringComparison.Ordinal))
            {
                cachedDurWidthKey = rightText;
                cachedDurWidth = ImGui.CalcTextSize(rightText).X * timeScale;
            }

            leftTimeW = cachedPosWidth;
            rightTimeW = cachedDurWidth;
            // Align digits' optical cap-height center (~0.59 * fSize from line top in CJK fonts)
            // directly onto barCenterY so the progress bar bisects both timestamps dead-center.
            barCenterY = MathF.Round(cardPos.Y + cardSize.Y - MathF.Max(18f * scale, fSize * 0.50f + 10f * scale));
            var timeY = MathF.Round(barCenterY - fSize * 0.59f);
            var mutedU32 = ColorPack.Rgba(palette.MutedColor);
            textRenderer.DrawCrispText(draw, ImGui.GetFont(), fSize, new Vector2(left, timeY), mutedU32, leftText);
            textRenderer.DrawCrispText(draw, ImGui.GetFont(), fSize, new Vector2(right - rightTimeW, timeY), mutedU32, rightText);
        }

        var barLeft = left + MathF.Max(34f * scale, leftTimeW + 7f * scale);
        var barRight = right - MathF.Max(34f * scale, rightTimeW + 7f * scale);
        var seekHeight = 18f * scale;
        progressBar.DrawSeek(state, new Vector2(barLeft, barCenterY - seekHeight * 0.5f), new Vector2(MathF.Max(10f, barRight - barLeft), seekHeight), scale, interactive, shownPosition, deltaTime);
    }

    private static string GetPlaybackModeTooltip(string mode) => mode switch
    {
        "single" => "播放模式：单曲循环",
        "random" => "播放模式：随机播放",
        "order" => "播放模式：顺序播放",
        _ => "播放模式：列表循环",
    };

    private static ModernIcon GetPlaybackModeIcon(string mode) => mode switch
    {
        "single" => ModernIcon.ModeSingle,
        "random" => ModernIcon.ModeRandom,
        "order" => ModernIcon.ModeOrder,
        _ => ModernIcon.ModeCycle,
    };
}
