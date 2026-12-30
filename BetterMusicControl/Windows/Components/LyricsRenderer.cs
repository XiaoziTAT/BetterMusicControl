using static BetterMusicControl.Windows.OverlayLayout;
using static BetterMusicControl.Windows.DrawingPrimitives;
using static BetterMusicControl.Windows.AnimationMath;
using static BetterMusicControl.Windows.OverlayPalette;
using System.Numerics;
using BetterMusicControl.Core;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Interface.Textures;

namespace BetterMusicControl.Windows;

internal sealed class LyricsRenderer(Configuration config, OverlayPalette palette, OverlayFrameClock clock,
    OverlayTextRenderer textRenderer, OverlayVectorTextCache cache, OverlayFontManager fonts,
    ProgressBar progressBar, MiniEqualizer equalizer)
{
    private const float ModernLyricFadeSeconds = 0.25f;
    private long lastSequence;
    private IFontHandle? PrimaryFont => fonts.PrimaryFont;
    private IFontHandle? BodyFont => fonts.BodyFont;
    private string currentLyricText = string.Empty;
    private bool currentLyricIsTimed;
    private string currentLyricSongTitle = string.Empty;
    private int currentLyricIndex = -1;
    private string previousLyricText = string.Empty;
    private string previousDualLine1 = string.Empty;
    private string previousDualLine2 = string.Empty;
    private float previousDualFontSize;
    private float previousDualRowGap;
    private float previousDualStartY;
    private bool previousLyricWasDual;
    private float lyricTransitionProgress = 1f;
    private double lyricMarqueeStartedAt;
    private int lastIdleDrawnFrame = -1;
    private readonly record struct ScrollKey(int Width, int Font, double Duration, ScrollMode Mode,
        OverlayFontSource Source, string FontPath, bool Vector, int Weight, int Outline, int Atlas);
    private ScrollKey scrollKey;
    private ScrollPlan? scrollPlan;
    private string visiblePhrase = string.Empty;
    private int visibleStart = -1;
    private double recentDuration;
    private bool lastWasAdaptive;
    private float lastPrimaryMarqueeOffset;
    private float previousLyricScrollOffset;
    private bool previousLyricWasAdaptive;

    private readonly record struct DualWrapCacheKey(
        string Text,
        int WidthBucket,
        int PrimarySize,
        int ArtistSize,
        int AvailH,
        OverlayFontSource FontSource,
        string ResolvedFontPath,
        bool UseVector,
        int WeightHundredths,
        int OutlineHundredths,
        int AtlasVersion);

    private bool hasCachedDualWrap;
    private DualWrapCacheKey cachedDualWrapKey;
    private WrappedLyricLines cachedDualWrapLines;
    private float cachedDualLyricSize;
    private float cachedDualArtistSize;
    private float cachedDualRowGap;
    private float cachedDualArtistGap;
    private string lastRenderedDualLine1 = string.Empty;
    private string lastRenderedDualLine2 = string.Empty;
    private float lastRenderedDualFontSize;
    private float lastRenderedDualRowGap;
    private float lastRenderedDualStartY;
    private bool lastRenderedWasDual;

    private string lastPrewarmedTitle = string.Empty;
    private string lastPrewarmedSubtitle = string.Empty;
    private int lastPrewarmedStyleHash;

    public void InvalidateWrap()
    {
        hasCachedDualWrap = false;
        scrollPlan = null;
    }

    public void Reset()
    {
        lastIdleDrawnFrame = -1;
        lyricTransitionProgress = 1f;
        previousLyricText = string.Empty;
        previousDualLine1 = string.Empty;
        previousDualLine2 = string.Empty;
        previousLyricWasDual = false;
        hasCachedDualWrap = false;
        lastPrewarmedStyleHash = 0;
        lastRenderedWasDual = false;
        lastRenderedDualLine1 = string.Empty;
        lastRenderedDualLine2 = string.Empty;
        currentLyricIsTimed = false;
        currentLyricSongTitle = string.Empty;
        currentLyricIndex = -1;
        currentLyricText = string.Empty;
        scrollPlan = null;
        recentDuration = 0;
        visiblePhrase = string.Empty;
        lastWasAdaptive = false;
        lastPrimaryMarqueeOffset = 0f;
        previousLyricScrollOffset = 0f;
        previousLyricWasAdaptive = false;
    }

    public void DrawIdle(Vector2 cardPos, Vector2 cardSize, MediaSnapshot state, float scale, float deltaTime,
        float hoverMorph, (string Title, string Subtitle) copy, int lastDrawnFrame, int lastObservedAtlasVersion,
        bool connectionAnimActive, float connectionAnimProgress, string outgoingStandbyTitle, string outgoingStandbySubtitle)
    {
        if (lastSequence != state.PlaybackSequence)
        {
            Reset();
            lastSequence = state.PlaybackSequence;
        }
        // Frame-accurate (60/120+ FPS) lyric line cueing: advance on the exact render frame
        // when smooth playback crosses NextLyricStartSeconds instead of waiting for the 500ms poll.
        // Do not gate on state.IsPlaying because GetSmoothPosition already freezes on Pause;
        // gating on IsPlaying would cause a backward flicker if paused right after a predicted cue.
        var smoothPosSeconds = progressBar.GetSmoothPosition(state).TotalSeconds;
        var usePredictedNext = state.HasSession
            && !progressBar.Dragging
            && !string.IsNullOrWhiteSpace(state.NextLyricText)
            && state.NextLyricLineIndex >= 0
            && state.NextLyricStartSeconds >= 0.0
            && smoothPosSeconds >= state.NextLyricStartSeconds;

        var activeLyricText = usePredictedNext ? state.NextLyricText : state.LyricText;
        var activeLyricIndex = usePredictedNext ? state.NextLyricLineIndex : state.LyricLineIndex;
        var activeLyricStart = usePredictedNext ? state.NextLyricStartSeconds : state.LyricLineStartSeconds;
        var activeLyricDuration = usePredictedNext ? state.NextLyricDurationSeconds : state.LyricLineDurationSeconds;

        var hasTimedLyric = state.HasSession && !string.IsNullOrWhiteSpace(activeLyricText);
        var idleResumedAfterGap = lastIdleDrawnFrame >= 0 && lastDrawnFrame - lastIdleDrawnFrame > 1;
        lastIdleDrawnFrame = lastDrawnFrame;

        var primary = hasTimedLyric ? activeLyricText : copy.Title;
        var secondary = copy.Subtitle;
        var songTitle = state.Title ?? string.Empty;
        var lyricChanged = hasTimedLyric != currentLyricIsTimed
            || !string.Equals(primary, currentLyricText, StringComparison.Ordinal)
            || (hasTimedLyric && (activeLyricIndex != currentLyricIndex
                || !string.Equals(songTitle, currentLyricSongTitle, StringComparison.Ordinal)));

        if (lyricChanged)
        {
            if (idleResumedAfterGap)
            {
                // Snap directly to the live lyric when returning from hover controls so a
                // frozen pre-hover / previous-song lyric never flashes and animates out.
                previousLyricText = string.Empty;
                previousDualLine1 = string.Empty;
                previousDualLine2 = string.Empty;
                previousLyricWasDual = false;
                previousLyricScrollOffset = 0f;
                lyricTransitionProgress = 1f;
            }
            else if (currentLyricText.Length > 0 && !string.Equals(primary, currentLyricText, StringComparison.Ordinal))
            {
                previousLyricText = lastWasAdaptive ? visiblePhrase : currentLyricText;
                previousLyricScrollOffset = lastPrimaryMarqueeOffset;
                previousLyricWasAdaptive = lastWasAdaptive;
                previousLyricWasDual = lastRenderedWasDual;
                previousDualLine1 = lastRenderedDualLine1;
                previousDualLine2 = lastRenderedDualLine2;
                previousDualFontSize = lastRenderedDualFontSize;
                previousDualRowGap = lastRenderedDualRowGap;
                previousDualStartY = lastRenderedDualStartY;
                lyricTransitionProgress = 0f;
            }

            currentLyricIsTimed = hasTimedLyric;
            currentLyricSongTitle = hasTimedLyric ? songTitle : string.Empty;
            currentLyricIndex = hasTimedLyric ? activeLyricIndex : -1;
            currentLyricText = primary;
            lyricMarqueeStartedAt = textRenderer.FrameTime;
            lastPrimaryMarqueeOffset = 0f;

            scrollPlan = null;
            lastWasAdaptive = false;
            if (hasTimedLyric && activeLyricDuration is > .25 and < 20)
                recentDuration = recentDuration == 0 ? activeLyricDuration : .75 * recentDuration + .25 * activeLyricDuration;
        }

        if (lyricTransitionProgress < 1f)
        {
            lyricTransitionProgress = Math.Clamp(lyricTransitionProgress + deltaTime / ModernLyricFadeSeconds, 0f, 1f);
            if (lyricTransitionProgress >= 1f)
            {
                previousLyricText = string.Empty;
                previousDualLine1 = string.Empty;
                previousDualLine2 = string.Empty;
                previousLyricWasDual = false;
                previousLyricScrollOffset = 0f;
            }
        }

        var lyricEased = EaseOutCubic(lyricTransitionProgress);
        var textX = ModernTextX * scale;
        var rightReserve = (palette.IsGeminiAnime ? 50f : palette.IsGpt ? 44f : 18f) * scale;
        var laneWidth = MathF.Max(10f, cardSize.X - rightReserve - textX);
        var draw = ImGui.GetWindowDrawList();
        var lyricElapsed = (float)Math.Max(0.0, textRenderer.FrameTime - lyricMarqueeStartedAt);
        var secondaryElapsed = textRenderer.UpdateIdleSecondaryMarquee(secondary);

        var (primaryRawSize, secondaryRawSize) = textRenderer.GetPrimaryAndSecondaryRawSizes();

        // Dynamic vertical layout: always keep a clean gap between primary & secondary
        // lines regardless of how large or different the two font sizes are.
        var idleTopBound = (palette.IsJokebear ? 18f : 10f) * scale;
        var idleBottomBound = cardSize.Y - 26f * scale;
        var idleAvailH = MathF.Max(24f * scale, idleBottomBound - idleTopBound);
        var idleLayout = ComputeTwoLineLayout(primaryRawSize, secondaryRawSize, idleAvailH, minGap: 8f * scale, maxGap: 18f * scale, scale);
        var idlePrimaryY = idleTopBound + MathF.Max(0f, (idleAvailH - idleLayout.TotalHeight) * 0.45f);
        var idleSecondaryY = idlePrimaryY + idleLayout.FirstSize + idleLayout.Gap;

        // Silently pre-warm the hover header's exact vector text textures when track or style changes
        // so the very first hover frame renders razor-sharp vector text with zero pop and zero idle per-frame overhead.
        if (hoverMorph <= 0.01f
            && config.UseVectorTextRenderer
            && config.FontSource != OverlayFontSource.GameAxis)
        {
            var cfg = config;
            var styleHash = HashCode.Combine(
                (int)MathF.Round(cardSize.Y),
                (int)MathF.Round(primaryRawSize),
                (int)MathF.Round(secondaryRawSize),
                cfg.ThemeStyle,
                cfg.FontSource,
                (int)MathF.Round(cfg.Display.FontWeight * 100f),
                HashCode.Combine(
                    cfg.Edges,
                    (int)MathF.Round(cfg.VectorTextSharpness * 100f),
                    (int)MathF.Round(cfg.TextOutlineThickness * 100f),
                    cfg.TextShadow,
                    (int)MathF.Round(cfg.TextShadowOpacity * 100f),
                    lastObservedAtlasVersion,
                    ImGui.GetColorU32(palette.InkColor),
                    ImGui.GetColorU32(palette.MutedColor)));
            if (styleHash != lastPrewarmedStyleHash
                || !string.Equals(copy.Title, lastPrewarmedTitle, StringComparison.Ordinal)
                || !string.Equals(copy.Subtitle, lastPrewarmedSubtitle, StringComparison.Ordinal))
            {
                lastPrewarmedStyleHash = styleHash;
                lastPrewarmedTitle = copy.Title;
                lastPrewarmedSubtitle = copy.Subtitle;
                var headerShiftPre = MathF.Max(0f, cardSize.Y - 110f * scale) * 0.14f;
                var controlsCenterYPre = 63f * scale + MathF.Max(0f, cardSize.Y - 110f * scale) * 0.48f;
                var headerTopYPre = (palette.IsJokebear ? 15f : 6f) * scale + headerShiftPre * (palette.IsJokebear ? 0.55f : 1f);
                var headerAvailHPre = MathF.Max(22f * scale, (controlsCenterYPre - 20f * scale - 4f * scale) - headerTopYPre);
                var hoverHeaderLayout = ComputeHeaderLayout(primaryRawSize, secondaryRawSize, headerAvailHPre, minGap: 6f * scale, maxGap: 13f * scale, scale);
                textRenderer.PrewarmVectorLine(copy.Title, hoverHeaderLayout.FirstSize, palette.InkColor, bold: true);
                textRenderer.PrewarmVectorLine(copy.Subtitle, hoverHeaderLayout.SecondSize, palette.MutedColor, bold: false);
            }
        }

        // Dual-Line Lyrics mode: short lyrics stay in the exact crisp single-line layout;
        // only when a lyric overflows the lane does it split cleanly into two balanced rows.
        var isDualLineMode = config.LyricMode == OverlayLyricMode.DoubleLine && hasTimedLyric;
        var useDualLayout = false;
        WrappedLyricLines dualLines = default;
        float dualLyricSize = idleLayout.FirstSize;
        float dualArtistSize = idleLayout.SecondSize;
        float dualRowGap = 0f;
        float dualArtistGap = idleLayout.Gap;

        if (isDualLineMode)
        {
            EnsureDualWrapCached(primary, laneWidth, idleLayout.FirstSize, idleLayout.SecondSize, idleAvailH, scale);
            if (cachedDualWrapLines.IsDualLine)
            {
                useDualLayout = true;
                dualLines = cachedDualWrapLines;
                dualLyricSize = cachedDualLyricSize;
                dualArtistSize = cachedDualArtistSize;
                dualRowGap = cachedDualRowGap;
                dualArtistGap = cachedDualArtistGap;
            }
        }

        var ink = palette.InkColor;

        // Connection Awakening choreography: smoothly dissolve outgoing standby text
        // ("未检测到媒体会话") over t = [0.00..0.38] and bloom incoming song title/lyrics
        // over t = [0.34..0.86] so the text reveal pairs harmoniously with the vinyl flip.
        var connectIncomingAlpha = 1f;
        var connectIncomingOffsetY = 0f;
        if (connectionAnimActive)
        {
            var exitRaw = SubProgress(connectionAnimProgress, 0.00f, 0.38f);
            if (exitRaw < 0.999f && !string.IsNullOrEmpty(outgoingStandbyTitle))
            {
                var exitAlpha = 1f - SmoothStep(exitRaw);
                var drift = ConnectionTransitionEffects.ComputeOutgoingTextDrift(config.ThemeStyle, exitRaw, scale);
                textRenderer.DrawMarqueeText(
                    draw,
                    outgoingStandbyTitle,
                    cardPos + new Vector2(textX + drift.X, idlePrimaryY + drift.Y),
                    new Vector2(laneWidth, idleLayout.FirstSize + 6f * scale),
                    idleLayout.FirstSize,
                    ImGui.GetColorU32(new Vector4(ink.X, ink.Y, ink.Z, exitAlpha)),
                    bold: true,
                    elapsed: 0f,
                    fixedOffset: 0f,
                    allowSubpixelY: true,
                    fallbackFont: PrimaryFont);

                if (!string.IsNullOrEmpty(outgoingStandbySubtitle))
                {
                    var mutedOut = palette.MutedColor;
                    textRenderer.DrawMarqueeText(
                        draw,
                        outgoingStandbySubtitle,
                        cardPos + new Vector2(textX + drift.X * 0.85f, idleSecondaryY + drift.Y * 0.85f),
                        new Vector2(laneWidth, idleLayout.SecondSize + 4f * scale),
                        idleLayout.SecondSize,
                        ImGui.GetColorU32(new Vector4(mutedOut.X, mutedOut.Y, mutedOut.Z, exitAlpha)),
                        bold: false,
                        elapsed: 0f,
                        fixedOffset: 0f,
                        allowSubpixelY: true,
                        fallbackFont: BodyFont);
                }
            }

            var inRaw = SubProgress(connectionAnimProgress, 0.34f, 0.86f);
            connectIncomingAlpha = SmoothStep(inRaw);
            connectIncomingOffsetY = (1f - EaseOutQuart(inRaw)) * 10f * scale;
            if (connectIncomingAlpha <= 0.005f)
            {
                return;
            }
        }

        var incomingLayerStart = draw.VtxBuffer.Size;
        var idleMotionY = lyricEased < 0.999f || hoverMorph > 0.004f || connectionAnimActive;
        // Subtle upward lift during hover exit (no size snap, no fake motion-blur ghosts).
        var hoverLiftY = -9f * scale * hoverMorph + connectIncomingOffsetY;

        if (useDualLayout)
        {
            var dualLyricBlockH = dualLyricSize * 2f + dualRowGap;
            var dualTotalH = dualLyricBlockH + dualArtistGap + dualArtistSize;
            var dualTopBound = (palette.IsJokebear ? 18f : 8f) * scale;
            var dualAvailH = MathF.Max(24f * scale, (cardSize.Y - 24f * scale) - dualTopBound);
            var dualIdlePrimaryY = dualTopBound + MathF.Max(0f, (dualAvailH - dualTotalH) * 0.44f);
            var dualIdleSecondaryY = dualIdlePrimaryY + dualLyricBlockH + dualArtistGap;

            var morphedDualY = dualIdlePrimaryY + hoverLiftY;
            var morphedDualSecY = dualIdleSecondaryY + hoverLiftY * 0.78f;

            var lineSize = new Vector2(laneWidth, dualLyricSize + 5f * scale);

            // Smoothly fade out the outgoing lyric (whether it was single-line or dual-line).
            if (previousLyricText.Length > 0 && lyricEased < 0.999f)
            {
                DrawOutgoingLyric(draw, cardPos, textX, laneWidth, idlePrimaryY + hoverLiftY, idleLayout.FirstSize, scale, lyricEased, ink);
            }

            var inOffsetY = 7f * scale * (1f - lyricEased);
            var line1Pos = cardPos + new Vector2(textX, morphedDualY + inOffsetY);
            var line2Pos = cardPos + new Vector2(textX, morphedDualY + dualLyricSize + dualRowGap + inOffsetY);

            var inColor = ImGui.GetColorU32(new Vector4(ink.X, ink.Y, ink.Z, lyricEased));
            textRenderer.DrawMarqueeText(draw, dualLines.FirstLine, line1Pos, lineSize, dualLyricSize, inColor, bold: true, elapsed: 0f, fixedOffset: 0f, allowSubpixelY: idleMotionY, fallbackFont: PrimaryFont);
            textRenderer.DrawMarqueeText(draw, dualLines.SecondLine, line2Pos, lineSize, dualLyricSize, inColor, bold: true, elapsed: 0f, fixedOffset: 0f, allowSubpixelY: idleMotionY, fallbackFont: PrimaryFont);

            lastWasAdaptive = false;
            lastRenderedWasDual = true;
            lastRenderedDualLine1 = dualLines.FirstLine;
            lastRenderedDualLine2 = dualLines.SecondLine;
            lastRenderedDualFontSize = dualLyricSize;
            lastRenderedDualRowGap = dualRowGap;
            lastRenderedDualStartY = morphedDualY;
            lastPrimaryMarqueeOffset = 0f;

            var eqReserveDual = state.HasSession ? 24f * scale : 0f;
            textRenderer.DrawMarqueeText(
                draw,
                secondary,
                cardPos + new Vector2(textX, morphedDualSecY),
                new Vector2(MathF.Max(10f, laneWidth - eqReserveDual), dualArtistSize + 4f * scale),
                dualArtistSize,
                ImGui.GetColorU32(palette.MutedColor),
                bold: false,
                secondaryElapsed,
                allowSubpixelY: hoverMorph > 0.004f,
                fallbackFont: BodyFont);

            if (state.HasSession)
            {
                var eqRightOffset = (palette.IsGeminiAnime ? 62f : palette.IsGpt ? 56f : 30f) * scale;
                equalizer.DrawMiniEqualizer(
                    draw,
                    new Vector2(cardPos.X + cardSize.X - eqRightOffset, cardPos.Y + morphedDualSecY + dualArtistSize * 0.78f),
                    scale,
                    clock.Activity);
            }

            DrawIdleProgress(cardPos, cardSize, state, scale, hoverMorph, connectionAnimActive, connectionAnimProgress);
            if (connectIncomingAlpha < 0.999f)
            {
                ApplyLayerAlpha(draw, incomingLayerStart, connectIncomingAlpha);
            }

            return;
        }

        // Keep constant native integer font sizes throughout the exit lift so
        // VectorTextCache never misses or snaps mid-transition.
        var morphedPrimaryY = idlePrimaryY + hoverLiftY;
        var primaryFontSize = idleLayout.FirstSize;
        var allowScrollingLyric = hasTimedLyric && config.LyricMode == OverlayLyricMode.Scrolling;
        // Instrumental / no-lyric tracks display the song title in the primary slot:
        // always allow smooth marquee scrolling when a long song title exceeds the lane width,
        // regardless of whether Scrolling or Dual-Line lyric mode is selected.
        var allowMarqueeScroll = !hasTimedLyric || allowScrollingLyric;

        {
            var fontSize = primaryFontSize;
            var basePos = cardPos + new Vector2(textX, morphedPrimaryY);
            var laneSize = new Vector2(laneWidth, fontSize + 6f * scale);

            if (previousLyricText.Length > 0 && lyricEased < 0.999f)
            {
                DrawOutgoingLyric(draw, cardPos, textX, laneWidth, morphedPrimaryY, fontSize, scale, lyricEased, ink);
            }

            var inPos = basePos + new Vector2(0f, 8f * scale * (1f - lyricEased));
            var inColor = ImGui.GetColorU32(new Vector4(ink.X, ink.Y, ink.Z, lyricEased));
            var adaptive = allowScrollingLyric && config.Scroll != ScrollMode.Manual;
            float? offset = allowMarqueeScroll ? null : 0;
            if (adaptive)
            {
                var duration = !usePredictedNext && state.NextLyricLineIndex > activeLyricIndex
                    && state.NextLyricStartSeconds > activeLyricStart
                    ? state.NextLyricStartSeconds - activeLyricStart : activeLyricDuration;
                var elapsed = smoothPosSeconds - activeLyricStart;
                (primary, offset) = GetScrollingPhrase(primary, laneWidth, fontSize, duration, elapsed);
            }
            lastWasAdaptive = adaptive;
            lastPrimaryMarqueeOffset = textRenderer.DrawMarqueeText(draw, primary, inPos, laneSize,
                fontSize, inColor, bold: true, lyricElapsed, adaptive: adaptive, fixedOffset: offset,
                allowSubpixelY: idleMotionY, fallbackFont: PrimaryFont);
        }

        lastRenderedWasDual = false;
        lastRenderedDualLine1 = primary;
        lastRenderedDualLine2 = string.Empty;
        lastRenderedDualFontSize = primaryFontSize;
        lastRenderedDualRowGap = 0f;
        lastRenderedDualStartY = morphedPrimaryY;

        var morphedSecondaryY = idleSecondaryY + hoverLiftY * 0.78f;
        var secondaryFontSize = idleLayout.SecondSize;
        var eqReserve = state.HasSession ? 24f * scale : 0f;

        {
            var fontSize = secondaryFontSize;
            textRenderer.DrawMarqueeText(
                draw,
                secondary,
                cardPos + new Vector2(textX, morphedSecondaryY),
                new Vector2(MathF.Max(10f, laneWidth - eqReserve), fontSize + 4f * scale),
                fontSize,
                ImGui.GetColorU32(palette.MutedColor),
                bold: false,
                secondaryElapsed,
                allowSubpixelY: hoverMorph > 0.004f,
                fallbackFont: BodyFont);

            if (state.HasSession)
            {
                var eqRightOffset = (palette.IsGeminiAnime ? 62f : palette.IsGpt ? 56f : 30f) * scale;
                equalizer.DrawMiniEqualizer(
                    draw,
                    new Vector2(cardPos.X + cardSize.X - eqRightOffset, cardPos.Y + morphedSecondaryY + fontSize * 0.78f),
                    scale,
                    clock.Activity);
            }
        }

        DrawIdleProgress(cardPos, cardSize, state, scale, hoverMorph, connectionAnimActive, connectionAnimProgress);
        if (connectIncomingAlpha < 0.999f)
        {
            ApplyLayerAlpha(draw, incomingLayerStart, connectIncomingAlpha);
        }
    }

    // Reset on track or line change, including repeated lyrics. Within a line, layout and
    // timing changes rebuild the plan, while pause, seek and hover use the same media clock.
    private (string Text, float Offset) GetScrollingPhrase(string text, float laneWidth,
        float fontSize, double duration, double elapsed)
    {
        var vector = config.UseVectorTextRenderer && config.FontSource != OverlayFontSource.GameAxis;
        var px = (int)MathF.Round(fontSize);
        var outline = vector ? VectorRenderTuning.Resolve(config, palette.IsDark, px,
            ImGui.GetColorU32(palette.InkColor)).OutlineThicknessPx : 0;
        var key = new ScrollKey((int)MathF.Floor(laneWidth), px, duration, config.Scroll,
            config.FontSource, vector ? cache.ResolveFontPath(config) : "", vector,
            (int)MathF.Round(config.Display.FontWeight * 100), (int)MathF.Round(outline * 100), fonts.AtlasVersion);
        if (scrollPlan is null || key != scrollKey)
        {
            scrollPlan = BuildPlan(text, key);
            scrollKey = key;
            visibleStart = -1;
        }

        var frame = scrollPlan.At(elapsed);
        if (frame.Start != visibleStart)
        {
            visibleStart = frame.Start;
            visiblePhrase = text.Substring(frame.Start, frame.Length);
            if (vector && frame.Start + frame.Length < text.Length)
            {
                foreach (var next in scrollPlan.Pages)
                {
                    if (next.Start <= frame.Start) continue;
                    textRenderer.PrewarmVectorLine(text.Substring(next.Start, next.Length), px, palette.InkColor, bold: true);
                    break;
                }
            }
        }
        return (visiblePhrase, (float)frame.OffsetPx);
    }

    private ScrollPlan BuildPlan(string text, ScrollKey key)
    {
        double Measure(int start, int length) =>
            textRenderer.MeasureOverlayText(text.Substring(start, length), key.Font);
        var preference = key.Mode switch { ScrollMode.Relaxed => 20, ScrollMode.Compact => 55, _ => 32 };
        return AdaptiveScroll.Plan(text, Measure, key.Width, key.Font, key.Duration, preference, recentDuration);
    }

    private void DrawOutgoingLyric(
        ImDrawListPtr draw,
        Vector2 cardPos,
        float textX,
        float laneWidth,
        float fallbackY,
        float fallbackFontSize,
        float scale,
        float lyricEased,
        Vector4 ink)
    {
        var outOffsetY = -8f * scale * lyricEased;
        var outColor = ImGui.GetColorU32(new Vector4(ink.X, ink.Y, ink.Z, 1f - lyricEased));
        if (previousLyricWasDual && previousDualLine1.Length > 0 && previousDualFontSize > 1f)
        {
            var lineSize = new Vector2(laneWidth, previousDualFontSize + 5f * scale);
            textRenderer.DrawMarqueeText(draw, previousDualLine1, cardPos + new Vector2(textX, previousDualStartY + outOffsetY), lineSize, previousDualFontSize, outColor, bold: true, elapsed: 0f, fixedOffset: 0f, allowSubpixelY: true, fallbackFont: PrimaryFont);
            if (previousDualLine2.Length > 0)
            {
                textRenderer.DrawMarqueeText(draw, previousDualLine2, cardPos + new Vector2(textX, previousDualStartY + previousDualFontSize + previousDualRowGap + outOffsetY), lineSize, previousDualFontSize, outColor, bold: true, elapsed: 0f, fixedOffset: 0f, allowSubpixelY: true, fallbackFont: PrimaryFont);
            }

            return;
        }

        var singleLane = new Vector2(laneWidth, fallbackFontSize + 6f * scale);
        textRenderer.DrawMarqueeText(
            draw,
            previousLyricText,
            cardPos + new Vector2(textX, fallbackY + outOffsetY),
            singleLane,
            fallbackFontSize,
            outColor,
            bold: true,
            elapsed: 0f,
            adaptive: previousLyricWasAdaptive,
            fixedOffset: previousLyricScrollOffset,
            allowSubpixelY: true,
            fallbackFont: PrimaryFont);
    }

    private void EnsureDualWrapCached(
        string text,
        float laneWidth,
        float singlePrimarySize,
        float singleArtistSize,
        float idleAvailH,
        float scale)
    {
        var widthBucket = (int)MathF.Floor(laneWidth);
        var useVector = config.UseVectorTextRenderer && config.FontSource != OverlayFontSource.GameAxis;
        var resolvedFontPath = useVector
            ? cache.ResolveFontPath(config)
            : string.Empty;
        var resolvedOutlinePx = useVector
            ? VectorRenderTuning.Resolve(
                config,
                palette.IsDark,
                Math.Clamp((int)MathF.Round(singlePrimarySize), 8, 96),
                ImGui.GetColorU32(palette.InkColor)).OutlineThicknessPx
            : config.TextOutlineThickness;
        var atlasVersion = fonts.AtlasVersion;
        var exactHandle = useVector ? null : fonts.GetCachedFont(singlePrimarySize, preferMediumFallback: true);
        var nonVectorReady = useVector || exactHandle is { Available: true } || PrimaryFont is { Available: true };
        var key = new DualWrapCacheKey(
            text,
            widthBucket,
            (int)MathF.Round(singlePrimarySize),
            (int)MathF.Round(singleArtistSize),
            (int)MathF.Round(idleAvailH),
            config.FontSource,
            resolvedFontPath,
            config.UseVectorTextRenderer,
            (int)MathF.Round(config.Display.FontWeight * 100f),
            (int)MathF.Round(resolvedOutlinePx * 100f),
            atlasVersion);
        if (hasCachedDualWrap && key == cachedDualWrapKey)
        {
            return;
        }

        hasCachedDualWrap = nonVectorReady;
        cachedDualWrapKey = key;

        // Leave a small 4px safety margin so GDI+ glyph overhang never grazes the right clip edge.
        var wrapBudget = MathF.Max(24f, laneWidth - 4f * scale);

        // First check if the lyric fits cleanly on 1 line at normal primary size.
        var fullWidth = textRenderer.MeasureOverlayText(text, singlePrimarySize);
        if (fullWidth <= wrapBudget)
        {
            cachedDualWrapLines = new WrappedLyricLines(text, string.Empty, IsDualLine: false, Truncated: false);
            cachedDualLyricSize = singlePrimarySize;
            cachedDualArtistSize = singleArtistSize;
            cachedDualRowGap = 0f;
            cachedDualArtistGap = MathF.Max(6f * scale, singleArtistSize * 0.44f);
            return;
        }

        // Compute refined dual-row typography: slightly gentler font size + tight coupled gap
        // between the two lyric lines + clear separation before the artist row so it stays airy and unbloated.
        var lyricSize = MathF.Max(13f * scale, MathF.Round(singlePrimarySize * 0.84f));
        var artistSize = MathF.Max(10f * scale, MathF.Round(singleArtistSize * 0.92f));
        var rowGap = MathF.Max(2f * scale, MathF.Round(lyricSize * 0.16f));
        var artistGap = MathF.Max(5f * scale, MathF.Round(artistSize * 0.44f));

        var totalH = lyricSize * 2f + rowGap + artistGap + artistSize;
        if (totalH > idleAvailH)
        {
            var fit = Math.Clamp((idleAvailH - rowGap - artistGap) / MathF.Max(1f, lyricSize * 2f + artistSize), 0.72f, 1f);
            lyricSize = MathF.Max(12f * scale, MathF.Round(lyricSize * fit));
            artistSize = MathF.Max(10f * scale, MathF.Round(artistSize * fit));
            rowGap = MathF.Max(2f * scale, MathF.Round(lyricSize * 0.14f));
            artistGap = MathF.Max(4f * scale, MathF.Round(artistSize * 0.36f));
        }

        var wrapped = LyricWrapLayout.SplitBalanced(text, wrapBudget, s => textRenderer.MeasureOverlayText(s, lyricSize));

        // If an extra-long lyric would be truncated at 0.84x, try one slightly trimmer step (down to 0.76x, >=12px)
        // so the full sentence can fit cleanly across two rows without losing ending words.
        if (wrapped.Truncated)
        {
            var altSize = MathF.Max(12f * scale, MathF.Round(singlePrimarySize * 0.76f));
            if (altSize < lyricSize - 0.5f)
            {
                var altWrapped = LyricWrapLayout.SplitBalanced(text, wrapBudget, s => textRenderer.MeasureOverlayText(s, altSize));
                if (!altWrapped.Truncated || altWrapped.SecondLine.Length > wrapped.SecondLine.Length + 2)
                {
                    lyricSize = altSize;
                    rowGap = MathF.Max(2f * scale, MathF.Round(lyricSize * 0.16f));
                    wrapped = altWrapped;
                }
            }
        }

        // If the lyric still fit on 1 line at the slightly smaller 0.84x size (e.g., it barely
        // overflowed singlePrimarySize by a few pixels), split it cleanly into 2 balanced rows
        // using a balanced midpoint width so the user clearly sees two tidy rows instead of
        // a shrunk single line.
        if (!wrapped.IsDualLine)
        {
            var balancedCap = MathF.Min(wrapBudget, textRenderer.MeasureOverlayText(text, lyricSize) * 0.62f);
            var forced = LyricWrapLayout.SplitBalanced(text, MathF.Max(40f, balancedCap), s => textRenderer.MeasureOverlayText(s, lyricSize));
            if (forced.IsDualLine && !forced.Truncated)
            {
                wrapped = forced;
            }
        }

        cachedDualWrapLines = wrapped;
        cachedDualLyricSize = lyricSize;
        cachedDualArtistSize = artistSize;
        cachedDualRowGap = rowGap;
        cachedDualArtistGap = artistGap;
    }

    private void DrawIdleProgress(Vector2 cardPos, Vector2 cardSize, MediaSnapshot state, float scale, float hoverMorph, bool connectionAnimActive, float connectionAnimProgress)
    {
        if (!state.HasSession || state.Duration <= TimeSpan.Zero)
        {
            return;
        }

        var draw = ImGui.GetWindowDrawList();
        var sideInset = (22f + 31f * hoverMorph) * scale;
        var left = cardPos.X + sideInset;
        var right = cardPos.X + cardSize.X - sideInset - (palette.IsGeminiAnime ? 32f * scale : palette.IsGpt ? 30f * scale : 0f);
        var thickness = (palette.IsGeminiAnime ? 4.4f : 3.4f) * scale;
        var y = cardPos.Y + cardSize.Y - 21f * scale;
        var progress = progressBar.VisualProgress;
        if (connectionAnimActive)
        {
            progress *= EaseOutCubic(SubProgress(connectionAnimProgress, 0.40f, 0.94f));
        }
        var accent = palette.AccentColor;
        var trackColor = palette.IsGeminiAnime
            ? new Vector4(0.47f, 0.41f, 0.85f, 0.16f)
            : palette.IsGpt
                ? new Vector4(GptSkinAssets.PlatinumSilver.X, GptSkinAssets.PlatinumSilver.Y, GptSkinAssets.PlatinumSilver.Z, 0.16f)
            : palette.IsClaude
                ? new Vector4(0.78f, 0.38f, 0.17f, 0.15f)
                : (palette.IsDark
                ? new Vector4(1f, 1f, 1f, 0.14f)
                : new Vector4(0.10f, 0.14f, 0.20f, 0.13f));
        var fillColor = (palette.IsDark || palette.IsCustomTheme || config.UseCustomAccentInPreset)
            ? new Vector4(accent.X, accent.Y, accent.Z, 0.85f)
            : new Vector4(0.12f, 0.16f, 0.21f, 0.78f);

        if (palette.IsDeepSeekWhale)
        {
            DeepSeekSkinAssets.DrawTideWaveBar(
                draw,
                new Vector2(left, y + thickness * 0.5f),
                MathF.Max(1f, right - left),
                progress,
                thickness,
                scale,
                (float)ImGui.GetTime(),
                clock.Activity,
                alpha: 0.96f,
                drawBubbleTip: true,
                bubbleRadius: 4.3f * scale);
            progressBar.DrawProgressRewindFx(draw, left, MathF.Max(1f, right - left), y + thickness * 0.5f, thickness, progress, scale);
            return;
        }

        if (palette.IsJokebear)
        {
            JokebearSkinAssets.DrawDoodleTrack(draw, new Vector2(left, y), new Vector2(right, y + thickness), scale, 0f);
            if (progress > 0f)
            {
                JokebearSkinAssets.DrawDoodleBarFill(
                    draw,
                    new Vector2(left, y),
                    new Vector2(left + (right - left) * progress, y + thickness),
                    scale,
                    alpha: 0.98f,
                    time: clock.Time,
                    drawTipBear: true);
            }

            progressBar.DrawProgressRewindFx(draw, left, MathF.Max(1f, right - left), y + thickness * 0.5f, thickness, progress, scale);
            return;
        }

        draw.AddRectFilled(new Vector2(left, y), new Vector2(right, y + thickness), ImGui.GetColorU32(trackColor), thickness);
        if (progress > 0f)
        {
            if (palette.IsGpt)
            {
                GptSkinAssets.DrawSilverLeylineBar(
                    draw,
                    new Vector2(left, y),
                    new Vector2(left + (right - left) * progress, y + thickness),
                    thickness,
                    alpha: 0.96f,
                    (float)ImGui.GetTime(),
                    scale,
                    drawTipCrystal: true,
                    tipRadius: 4.5f * scale);
            }
            else if (palette.IsClaude)
            {
                ClaudeSkinAssets.DrawRibbonBar(
                    draw,
                    new Vector2(left, y),
                    new Vector2(left + (right - left) * progress, y + thickness),
                    thickness,
                    alpha: 0.96f,
                    (float)ImGui.GetTime(),
                    drawTipSpark: true,
                    sparkRadius: 5.0f * scale);
            }
            else if (palette.IsGeminiAnime)
            {
                GeminiSkinAssets.DrawStarlightGradientBar(
                    draw,
                    new Vector2(left, y),
                    new Vector2(left + (right - left) * progress, y + thickness),
                    thickness,
                    alpha: 0.96f,
                    drawTipStar: true,
                    starRadius: 4.8f * scale);
            }
            else
            {
                draw.AddRectFilled(
                    new Vector2(left, y),
                    new Vector2(left + (right - left) * progress, y + thickness),
                    ImGui.GetColorU32(fillColor),
                    thickness);
            }
        }

        progressBar.DrawProgressRewindFx(draw, left, MathF.Max(1f, right - left), y + thickness * 0.5f, thickness, progress, scale);
    }
}
