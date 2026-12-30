using static BetterMusicControl.Windows.OverlayLayout;
using Dalamud.Plugin.Services;
using static BetterMusicControl.Windows.DrawingPrimitives;
using static BetterMusicControl.Windows.AnimationMath;
using static BetterMusicControl.Windows.OverlayPalette;
using System.Numerics;
using BetterMusicControl.Core;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;

namespace BetterMusicControl.Windows;

internal sealed class VinylRenderer(Configuration config, OverlayPalette palette, OverlayFrameClock clock,
    ITextureProvider textures, VectorIconRenderer icons, OverlayIconAtlas atlas, JokebearSkinAssets jokebear,
    QuickLaunchService launcher)
{
    private const float ModernCoverArtSize = 48f;
    private const float ModernCoverSpinSpeed = 0.24f;
    private float modernCoverAngle;
    private float modernCoverVelocity;
    private long modernCoverSequence;
    private string cachedModernCoverPath = string.Empty;
    private bool cachedModernCoverExists;
    private ISharedImmediateTexture? cachedModernCoverTexture;
    private string prevModernCoverPath = string.Empty;
    private ISharedImmediateTexture? prevModernCoverTexture;
    private float modernCoverCrossfade = 1f;
    private float vinylTogglePulse;
    private float vinylTrackWave;
    private float vinylLaunchHover;
    private float vinylLaunchPress;
    private float vinylLaunchPulse;
    private bool vinylLaunchTracking;
    private bool vinylLaunchDraggingWindow;
    private Vector2 vinylLaunchMouseDownPos;

    public void ClearTextures()
    {
        cachedModernCoverTexture = null;
        prevModernCoverTexture = null;
        cachedModernCoverPath = string.Empty;
        prevModernCoverPath = string.Empty;
        cachedModernCoverExists = false;
    }

    public void Preview()
    {
        modernCoverAngle = 0f;
        modernCoverVelocity = ModernCoverSpinSpeed * 2.8f;
        vinylTrackWave = 1f;
    }

    public void Reset()
    {
        modernCoverVelocity = 0f;
        modernCoverCrossfade = 1f;
        prevModernCoverPath = string.Empty;
        prevModernCoverTexture = null;
        vinylTogglePulse = 0f;
        vinylTrackWave = 0f;
        vinylLaunchHover = 0f;
        vinylLaunchPress = 0f;
        vinylLaunchPulse = 0f;
        vinylLaunchTracking = false;
        vinylLaunchDraggingWindow = false;
    }

    public void CancelLaunchDrag()
    {
        vinylLaunchTracking = false;
        vinylLaunchDraggingWindow = false;
    }

    public void StartSpin()
    {
        modernCoverVelocity = ModernCoverSpinSpeed * 2.8f;
        vinylTrackWave = 1f;
    }

    public void Pulse() => vinylTogglePulse = 1f;

    public void Tick(float deltaTime)
    {
        vinylTogglePulse = MathF.Max(0f, vinylTogglePulse - deltaTime * 2.8f);
        vinylTrackWave = MathF.Max(0f, vinylTrackWave - deltaTime * 2.2f);
    }

    public (Vector2 Pos, Vector2 Size) DrawCover(
        Vector2 cardPos,
        Vector2 cardSize,
        MediaSnapshot state,
        float scale,
        float deltaTime,
        float hoverEased,
        bool isMini, float miniFrameDiscSize, float miniExpandEased, Vector2 miniCenter,
        bool connectionAnimActive, bool connectionPreviewMode, float connectionAnimProgress, ref Vector2 pendingWindowDrag)
    {
        var baseOuterSize = isMini ? miniFrameDiscSize : ModernCoverSize * scale;
        var discRatio = baseOuterSize / MathF.Max(1f, ModernCoverSize * scale);
        Vector2 center;
        if (isMini)
        {
            center = miniCenter;
        }
        else
        {
            var verticalShift = MathF.Max(0f, cardSize.Y - 110f * scale) * 0.48f;
            center = cardPos + new Vector2(ModernCoverLeft * scale + baseOuterSize * 0.5f, ModernCoverTop * scale + verticalShift + baseOuterSize * 0.5f);
        }

        var position = center - new Vector2(baseOuterSize * 0.5f);
        var draw = ImGui.GetWindowDrawList();

        if (state.PlaybackSequence != modernCoverSequence)
        {
            if (modernCoverSequence != 0) vinylTrackWave = 1f;
            modernCoverSequence = state.PlaybackSequence;
            modernCoverAngle = 0f;
        }

        var targetSpeed = (state.HasSession && state.IsPlaying) ? ModernCoverSpinSpeed : 0f;
        modernCoverVelocity = ExpApproach(modernCoverVelocity, targetSpeed, 5.2f, deltaTime);
        if (modernCoverVelocity > 0.0005f)
        {
            modernCoverAngle += deltaTime * modernCoverVelocity;
            if (modernCoverAngle >= MathF.Tau)
            {
                modernCoverAngle -= MathF.Tau;
            }
        }

        var nextCover = state.CoverPath ?? string.Empty;
        if (!string.Equals(nextCover, cachedModernCoverPath, StringComparison.Ordinal))
        {
            if (cachedModernCoverExists && cachedModernCoverTexture is not null)
            {
                prevModernCoverPath = cachedModernCoverPath;
                prevModernCoverTexture = cachedModernCoverTexture;
                modernCoverCrossfade = 0f;
                vinylTrackWave = 1f;
            }

            cachedModernCoverPath = nextCover;
            cachedModernCoverExists = nextCover.Length > 0 && File.Exists(nextCover);
            cachedModernCoverTexture = cachedModernCoverExists
                ? textures.GetFromFile(nextCover)
                : null;
        }

        if (modernCoverCrossfade < 1f)
        {
            modernCoverCrossfade = Math.Clamp(modernCoverCrossfade + deltaTime / 0.34f, 0f, 1f);
            if (modernCoverCrossfade >= 1f)
            {
                prevModernCoverPath = string.Empty;
                prevModernCoverTexture = null;
            }
        }

        var coverEased = EaseOutCubic(modernCoverCrossfade);
        var standbyLaunchActive = !state.HasSession && config.QuickLaunchEnabled;
        var launchInteractive = standbyLaunchActive && !connectionAnimActive;

        // Interactive click-vs-drag handling on the standby vinyl launch button
        var vinylHoveredNow = false;
        var vinylPressedNow = false;
        if (launchInteractive)
        {
            ImGui.SetCursorScreenPos(position);
            ImGui.InvisibleButton("##VinylQuickLaunch", new Vector2(baseOuterSize));
            var mousePos = ImGui.GetIO().MousePos;
            var insideCircle = Vector2.Distance(mousePos, center) <= baseOuterSize * 0.52f;
            vinylHoveredNow = ImGui.IsItemHovered() && insideCircle;
            var isItemActive = ImGui.IsItemActive();

            if (ImGui.IsItemActivated() && insideCircle)
            {
                vinylLaunchTracking = true;
                vinylLaunchDraggingWindow = false;
                vinylLaunchMouseDownPos = mousePos;
            }

            if (vinylLaunchTracking && isItemActive)
            {
                vinylPressedNow = !vinylLaunchDraggingWindow;
                if (!config.OverlayLocked
                    && !vinylLaunchDraggingWindow
                    && Vector2.Distance(mousePos, vinylLaunchMouseDownPos) >= 5f * scale)
                {
                    vinylLaunchDraggingWindow = true;
                }

                if (vinylLaunchDraggingWindow)
                {
                    pendingWindowDrag += ImGui.GetIO().MouseDelta;
                }
            }

            if (vinylLaunchTracking && !isItemActive)
            {
                var wasDrag = vinylLaunchDraggingWindow;
                vinylLaunchTracking = false;
                vinylLaunchDraggingWindow = false;
                if (!wasDrag
                    && insideCircle
                    && ImGui.IsMouseReleased(ImGuiMouseButton.Left)
                    && !launcher.QuickLaunchInProgress)
                {
                    vinylLaunchPulse = 1f;
                    _ = launcher.LaunchQuickPlayerAsync();
                }
            }

            if (vinylHoveredNow && !vinylLaunchDraggingWindow)
            {
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                var target = launcher.ResolveQuickLaunchTarget();
                if (launcher.QuickLaunchInProgress)
                {
                    SetPaddedTooltip(config, string.IsNullOrWhiteSpace(launcher.QuickLaunchStatus)
                        ? $"正在启动 {target.DisplayName}…"
                        : launcher.QuickLaunchStatus);
                }
                else if (target.IsAvailable)
                {
                    SetPaddedTooltip(config, $"点击一键后台启动 {target.DisplayName}");
                }
                else
                {
                    SetPaddedTooltip(config, $"未检测到 {target.DisplayName} 路径，请输入 /music config 手动配置");
                }
            }
            else if (vinylLaunchDraggingWindow)
            {
                ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeAll);
            }
        }
        else
        {
            vinylLaunchTracking = false;
            vinylLaunchDraggingWindow = false;
        }

        vinylLaunchHover = ExpApproach(vinylLaunchHover, vinylHoveredNow ? 1f : 0f, 16f, deltaTime);
        vinylLaunchPress = ExpApproach(vinylLaunchPress, vinylPressedNow ? 1f : 0f, 26f, deltaTime);
        vinylLaunchPulse = MathF.Max(0f, vinylLaunchPulse - deltaTime * 2.6f);

        var toggleKick = MathF.Sin(vinylTogglePulse * MathF.PI) * 0.032f;
        var launchScaleBoost = launchInteractive
            ? (vinylLaunchHover * 0.058f - vinylLaunchPress * 0.065f)
            : 0f;
        var discScale = (isMini ? (1f + toggleKick) : (1f + hoverEased * 0.038f + toggleKick)) + launchScaleBoost;

        // Compute 3D flip / NetEase crimson iris reveal transforms when awakening from standby
        var useIrisReveal = connectionAnimActive && ConnectionTransitionEffects.UsesIrisSpinReveal(config.ThemeStyle);
        var use3DFlip = connectionAnimActive && !useIrisReveal;
        var flipScaleX = 1f;
        var flipSin = 0f;
        var showingLaunchFront = standbyLaunchActive;
        var irisCoverScale = 1f;
        var irisLaunchScale = 0f;

        if (use3DFlip)
        {
            var flipT = EaseInOutCubic(SubProgress(connectionAnimProgress, 0.02f, 0.56f));
            var phi = flipT * MathF.PI;
            flipSin = MathF.Sin(phi);
            flipScaleX = MathF.Max(0.055f, MathF.Abs(MathF.Cos(phi)));
            showingLaunchFront = flipT < 0.5f && (config.QuickLaunchEnabled || connectionPreviewMode);
            var lift = 1f + 0.085f * flipSin;
            var settle = flipT >= 0.5f
                ? 0.96f + 0.04f * EaseOutBack(SubProgress(connectionAnimProgress, 0.34f, 0.72f), 1.35f)
                : 1f;
            discScale *= lift * settle;
        }
        else if (useIrisReveal)
        {
            var shrinkT = SubProgress(connectionAnimProgress, 0.00f, 0.36f);
            var bloomT = SubProgress(connectionAnimProgress, 0.24f, 0.66f);
            irisLaunchScale = (1f - EaseInCubic(shrinkT)) * ((config.QuickLaunchEnabled || connectionPreviewMode) ? 1f : 0f);
            irisCoverScale = EaseOutBack(bloomT, 1.18f);
            showingLaunchFront = false;
            discScale *= 1f + 0.05f * MathF.Sin(SubProgress(connectionAnimProgress, 0.10f, 0.68f) * MathF.PI);
        }

        var outerRadius = baseOuterSize * 0.5f * discScale;
        var artRadius = baseOuterSize * (ModernCoverArtSize / ModernCoverSize) * 0.5f * discScale;
        var detailScale = scale * discRatio;
        var baseLinkSize = MathF.Max(14f * detailScale, baseOuterSize * (ModernCoverArtSize / ModernCoverSize) * 0.53f);

        // Sagitta-calibrated circle segment counts (<0.09px chord error at all disc sizes 48..240px)
        var outerSegs = Math.Clamp((int)MathF.Ceiling(outerRadius * 1.15f), 40, 84);
        var grooveSegs = Math.Clamp((int)MathF.Ceiling(outerRadius * 0.85f), 32, 64);
        var innerSegs = Math.Clamp((int)MathF.Ceiling(artRadius * 1.15f), 32, 64);
        var sheenSegs = Math.Clamp((int)MathF.Ceiling(outerRadius * 0.35f), 12, 24);
        var strokeBoost = MathF.Sqrt(MathF.Max(0.5f, discRatio));
        var nowTime = clock.Time;

        if (palette.IsGeminiAnime)
        {
            GeminiSkinAssets.DrawStarlightVinylHalo(
                draw,
                center,
                outerRadius,
                scale,
                strokeBoost,
                nowTime,
                MathF.Max(clock.Activity, launchInteractive ? (0.35f + vinylLaunchHover * 0.65f) : 0f),
                isMini ? (1f - miniExpandEased * 0.5f) : MathF.Max(hoverEased * 0.45f, vinylLaunchHover * 0.65f));
        }
        else if (palette.IsDeepSeekWhale)
        {
            DeepSeekSkinAssets.DrawOceanVinylHalo(
                draw,
                center,
                outerRadius,
                scale,
                strokeBoost,
                nowTime,
                MathF.Max(clock.Activity, launchInteractive ? (0.35f + vinylLaunchHover * 0.65f) : 0f),
                isMini ? (1f - miniExpandEased * 0.5f) : MathF.Max(hoverEased * 0.45f, vinylLaunchHover * 0.65f));
        }
        else if (palette.IsClaude)
        {
            ClaudeSkinAssets.DrawVinylHalo(
                draw,
                center,
                outerRadius,
                scale,
                strokeBoost,
                nowTime,
                MathF.Max(clock.Activity, launchInteractive ? (0.35f + vinylLaunchHover * 0.65f) : 0f),
                isMini ? (1f - miniExpandEased * 0.5f) : MathF.Max(hoverEased * 0.45f, vinylLaunchHover * 0.65f));
        }
        else if (palette.IsGpt)
        {
            GptSkinAssets.DrawArcaneVinylHalo(
                draw,
                center,
                outerRadius,
                scale,
                strokeBoost,
                nowTime,
                MathF.Max(clock.Activity, launchInteractive ? (0.35f + vinylLaunchHover * 0.65f) : 0f),
                isMini ? (1f - miniExpandEased * 0.5f) : MathF.Max(hoverEased * 0.55f, vinylLaunchHover * 0.70f));
        }
        else if (palette.IsJokebear)
        {
            JokebearSkinAssets.DrawDoodleVinylHalo(
                draw,
                center,
                outerRadius,
                scale,
                strokeBoost,
                nowTime,
                MathF.Max(clock.Activity, launchInteractive ? (0.35f + vinylLaunchHover * 0.65f) : 0f),
                isMini ? (1f - miniExpandEased * 0.5f) : MathF.Max(hoverEased * 0.50f, vinylLaunchHover * 0.65f),
                dashedHaloTexture: jokebear.GetDashedHaloTexture());
        }

        var accent = palette.AccentColor;
        if (clock.Activity > 0.01f || launchInteractive)
        {
            var breath = 0.5f + 0.5f * MathF.Sin(nowTime * (launcher.QuickLaunchInProgress ? 5.2f : 2.4f));
            var activityGlow = launchInteractive
                ? (0.48f + 0.52f * vinylLaunchHover + (launcher.QuickLaunchInProgress ? 0.35f : 0f))
                : clock.Activity;
            var auraRadius = outerRadius + (2.4f + breath * 2.4f + vinylLaunchHover * 2.2f) * scale * strokeBoost;
            var auraAlpha = (palette.IsDark ? 0.13f : 0.08f + breath * 0.07f) * activityGlow;
            draw.AddCircleFilled(
                center,
                auraRadius,
                ColorPack.Rgba(accent, auraAlpha),
                outerSegs);
        }

        if (vinylLaunchPulse > 0.01f)
        {
            var p = 1f - vinylLaunchPulse;
            var pr = outerRadius + (2f + EaseOutCubic(p) * 14f) * scale * strokeBoost;
            draw.AddCircle(
                center,
                pr,
                ColorPack.Rgba(accent, vinylLaunchPulse * 0.58f),
                outerSegs,
                1.9f * scale * strokeBoost);
        }

        var waveSignal = MathF.Max(vinylTogglePulse, vinylTrackWave);
        if (waveSignal > 0.01f && !connectionAnimActive)
        {
            var waveProgress = 1f - waveSignal;
            var waveRadius = outerRadius + (1f + EaseOutCubic(waveProgress) * 9.5f) * scale * strokeBoost;
            draw.AddCircle(
                center,
                waveRadius,
                ColorPack.Rgba(accent, waveSignal * 0.34f),
                outerSegs,
                1.5f * scale * strokeBoost);
        }

        var shadowOffset = (2.4f + MathF.Max(hoverEased, vinylLaunchHover) * 1.4f + flipSin * 2.6f) * scale * strokeBoost;
        var shadowAlpha = palette.IsDark ? (0.28f + hoverEased * 0.10f) : (0.10f + hoverEased * 0.05f);
        var rxOuter = outerRadius * flipScaleX;
        var ryOuter = outerRadius;
        var rxArt = artRadius * flipScaleX;
        var ryArt = artRadius;

        if (use3DFlip && flipSin > 0.02f)
        {
            DrawEllipticalDisc(
                draw,
                center + new Vector2(0f, shadowOffset),
                rxOuter + 1.4f * scale * strokeBoost,
                ryOuter + 1.4f * scale * strokeBoost,
                ImGui.GetColorU32(new Vector4(0.02f, 0.04f, 0.08f, shadowAlpha * (0.55f + 0.45f * flipScaleX))),
                64);

            // Physical vinyl rim edge thickness during mid-flip
            var edgeShift = (showingLaunchFront ? 1f : -1f) * 3.8f * scale * flipSin;
            var edgeCol = palette.IsJokebear
                ? new Vector4(JokebearSkinAssets.PastelPink.X, JokebearSkinAssets.PastelPink.Y, JokebearSkinAssets.PastelPink.Z, 0.92f)
                : palette.IsGpt
                ? new Vector4(GptSkinAssets.MirrorSilver.X, GptSkinAssets.MirrorSilver.Y, GptSkinAssets.MirrorSilver.Z, 0.90f)
                : palette.IsClaude
                ? new Vector4(ClaudeSkinAssets.Gold.X, ClaudeSkinAssets.Gold.Y, ClaudeSkinAssets.Gold.Z, 0.85f)
                : palette.IsGeminiAnime
                    ? new Vector4(GeminiSkinAssets.Periwinkle.X, GeminiSkinAssets.Periwinkle.Y, GeminiSkinAssets.Periwinkle.Z, 0.82f)
                    : palette.IsDeepSeekWhale
                        ? new Vector4(DeepSeekSkinAssets.GlacierAqua.X, DeepSeekSkinAssets.GlacierAqua.Y, DeepSeekSkinAssets.GlacierAqua.Z, 0.82f)
                        : new Vector4(0.28f, 0.32f, 0.40f, 0.85f);
            DrawEllipticalDisc(draw, center + new Vector2(edgeShift, 0f), rxOuter, ryOuter, ImGui.GetColorU32(edgeCol), 64);
        }
        else
        {
            draw.AddCircleFilled(
                center + new Vector2(0f, shadowOffset),
                outerRadius + (1.4f + hoverEased * 0.8f) * scale * strokeBoost,
                ColorPack.Rgba(0.02f, 0.04f, 0.08f, shadowAlpha),
                outerSegs);
        }

        var cos = MathF.Cos(modernCoverAngle);
        var sin = MathF.Sin(modernCoverAngle);

        bool DrawRotatedCover(ISharedImmediateTexture? textureHandle, float radiusScale, float alpha)
        {
            if (textureHandle is null || alpha <= 0.005f || radiusScale <= 0.01f)
            {
                return false;
            }

            try
            {
                var texture = textureHandle.GetWrapOrDefault();
                if (texture != null)
                {
                    // Clamp quad extent to artRadius when zooming (radiusScale > 1) and contract UVs
                    // inward so rotated square corners never protrude outside the circular vinyl rim.
                    var quadRadius = radiusScale > 1f ? artRadius : artRadius * radiusScale;
                    var uvHalf = radiusScale > 1f ? 0.5f / radiusScale : 0.5f;
                    var uvMin = 0.5f - uvHalf;
                    var uvMax = 0.5f + uvHalf;
                    var right = new Vector2(cos * flipScaleX, sin) * quadRadius;
                    var down = new Vector2(-sin * flipScaleX, cos) * quadRadius;
                    draw.AddImageQuad(
                        texture.Handle,
                        center - right - down,
                        center + right - down,
                        center + right + down,
                        center - right + down,
                        new Vector2(uvMin, uvMin),
                        new Vector2(uvMax, uvMin),
                        new Vector2(uvMax, uvMax),
                        new Vector2(uvMin, uvMax),
                        ColorPack.Rgba(1f, 1f, 1f, alpha));
                    return true;
                }
            }
            catch
            {
            }

            return false;
        }

        var vinylBaseColor = palette.IsJokebear
            ? JokebearSkinAssets.SketchVinyl
            : palette.IsGpt
            ? GptSkinAssets.SilverVinyl
            : palette.IsGeminiAnime
            ? GeminiSkinAssets.NavyVinyl
            : (palette.IsDeepSeekWhale ? DeepSeekSkinAssets.AbyssVinyl : (palette.IsClaude ? ClaudeSkinAssets.CocoaVinyl : new Vector4(0.055f, 0.062f, 0.076f, 1f)));
        var rimColor = palette.IsJokebear
            ? new Vector4(JokebearSkinAssets.InkBlack.X, JokebearSkinAssets.InkBlack.Y, JokebearSkinAssets.InkBlack.Z, 0.94f)
            : palette.IsGpt
            ? new Vector4(GptSkinAssets.PlatinumSilver.X, GptSkinAssets.PlatinumSilver.Y, GptSkinAssets.PlatinumSilver.Z, 0.86f + MathF.Max(hoverEased, vinylLaunchHover) * 0.14f)
            : palette.IsGeminiAnime
            ? new Vector4(0.76f, 0.70f, 1.00f, 0.85f + MathF.Max(hoverEased, vinylLaunchHover) * 0.14f)
            : (palette.IsDeepSeekWhale
                ? new Vector4(0.45f, 0.88f, 1.00f, 0.84f + MathF.Max(hoverEased, vinylLaunchHover) * 0.15f)
                : palette.IsClaude
                    ? new Vector4(ClaudeSkinAssets.Gold.X, ClaudeSkinAssets.Gold.Y, ClaudeSkinAssets.Gold.Z, 0.82f + MathF.Max(hoverEased, vinylLaunchHover) * 0.16f)
                    : new Vector4(0.36f, 0.41f, 0.50f, (palette.IsDark ? 0.58f : 0.48f) + MathF.Max(hoverEased, vinylLaunchHover) * 0.18f));
        var ringThickness = outerRadius - artRadius;
        var grooveStroke = Math.Clamp(0.85f * scale * strokeBoost, 0.8f, 1.5f);

        if (showingLaunchFront)
        {
            // Render the interactive Standby Launch Vinyl Button (supports both rest & 3D flip front-face).
            if (use3DFlip && flipSin > 0.02f)
            {
                DrawEllipticalDisc(draw, center, rxOuter, ryOuter, ImGui.GetColorU32(vinylBaseColor), 64);
                DrawEllipticalRing(draw, center, (rxOuter + rxArt) * 0.5f, (ryOuter + ryArt) * 0.5f, ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.06f)), 64, grooveStroke);
                DrawEllipticalRing(draw, center, rxOuter - 0.6f * scale * strokeBoost * flipScaleX, ryOuter - 0.6f * scale * strokeBoost, ImGui.GetColorU32(rimColor), 64, 1.35f * scale * strokeBoost);
            }
            else
            {
                draw.AddCircleFilled(center, outerRadius, ImGui.GetColorU32(vinylBaseColor), outerSegs);
                draw.AddCircle(center, artRadius + ringThickness * 0.24f, ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.055f)), grooveSegs, grooveStroke);
                draw.AddCircle(center, artRadius + ringThickness * 0.50f, ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.062f)), grooveSegs, grooveStroke);
                draw.AddCircle(center, artRadius + ringThickness * 0.76f, ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.044f)), grooveSegs, grooveStroke);
                draw.AddCircle(center, outerRadius - 0.6f * scale * strokeBoost, ImGui.GetColorU32(rimColor), outerSegs, 1.35f * scale * strokeBoost);
            }

            // Center launch medallion in skin-harmonized accent color + subtle glossy rim + HD Link icon
            var medBright = vinylLaunchHover * 0.08f - vinylLaunchPress * 0.06f;
            var medBase = palette.IsJokebear ? JokebearSkinAssets.PastelPink : palette.IsGpt ? GptSkinAssets.AstralSlate : accent;
            var medColor = new Vector4(
                Math.Clamp(medBase.X + medBright, 0f, 1f),
                Math.Clamp(medBase.Y + medBright, 0f, 1f),
                Math.Clamp(medBase.Z + medBright, 0f, 1f),
                palette.IsGpt ? 0.96f : (0.92f + vinylLaunchHover * 0.08f));
            if (use3DFlip && flipSin > 0.02f)
            {
                DrawEllipticalDisc(draw, center, rxArt, ryArt, ImGui.GetColorU32(medColor), 56);
                DrawEllipticalRing(draw, center, rxArt, ryArt, ImGui.GetColorU32(new Vector4(1f, 1f, 1f, palette.IsGpt ? 0.85f : 0.36f)), 56, 1.25f * scale * strokeBoost);
            }
            else
            {
                draw.AddCircleFilled(center, artRadius, ImGui.GetColorU32(medColor), innerSegs);
                draw.AddCircle(center, artRadius - 0.8f * scale * strokeBoost, ImGui.GetColorU32(new Vector4(1f, 1f, 1f, (palette.IsGpt ? 0.72f : 0.34f) + vinylLaunchHover * 0.24f)), innerSegs, (palette.IsGpt ? 1.5f : 1.25f) * scale * strokeBoost);
                draw.AddCircle(center, artRadius + 0.5f * scale * strokeBoost, ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 0.58f)), innerSegs, 1.25f * scale * strokeBoost);
            }

            var linkIconSize = MathF.Max(14f * detailScale, artRadius * 1.06f);
            var linkRot = launcher.QuickLaunchInProgress ? MathF.Sin(nowTime * 4.5f) * 0.16f : 0f;
            if (palette.IsJokebear)
            {
                JokebearSkinAssets.DrawDoodleIcon(
                    draw,
                    JokebearDoodleIcon.Link,
                    center,
                    linkIconSize * 1.15f * MathF.Max(0.25f, flipScaleX),
                    scale,
                    new Vector4(JokebearSkinAssets.InkBlack.X, JokebearSkinAssets.InkBlack.Y, JokebearSkinAssets.InkBlack.Z, 0.95f),
                    doodleIconAtlas: jokebear.GetDoodleIconAtlas());
            }
            else if (palette.IsGpt)
            {
                // Bespoke Silver Dragon Summoning Sigil on the standby scrying-mirror vinyl!
                GptSkinAssets.DrawArcaneIcon(
                    draw,
                    GptArcaneIcon.Link,
                    center,
                    linkIconSize * 1.12f * MathF.Max(0.25f, flipScaleX),
                    scale,
                    new Vector4(GptSkinAssets.MirrorSilver.X, GptSkinAssets.MirrorSilver.Y, GptSkinAssets.MirrorSilver.Z, 0.96f),
                    nowTime);
            }
            else if (!atlas.TryDraw(
                    draw,
                    HdIcon.Link,
                    center,
                    linkIconSize,
                    new Vector4(1f, 1f, 1f, 0.96f),
                    rotationRadians: linkRot,
                    useCrispVector: true,
                    sharpness: icons.GetCurrentIconSharpness(baseLinkSize, Vector4.One),
                    animating: launchInteractive || use3DFlip || launcher.QuickLaunchInProgress,
                    baseDrawSize: baseLinkSize,
                    scaleX: flipScaleX))
            {
                icons.DrawIcon(draw, ModernIcon.Link, center, linkIconSize, linkIconSize, scale, new Vector4(1f, 1f, 1f, 0.96f), animating: true);
            }

            // Orbiting energy loading arc while launching the preset player in the background
            if (launcher.QuickLaunchInProgress && !use3DFlip)
            {
                var spinAng = nowTime * 4.2f;
                draw.PathClear();
                draw.PathArcTo(center, outerRadius + 1.8f * scale * strokeBoost, spinAng, spinAng + 2.15f, 36);
                draw.PathStroke(ImGui.GetColorU32(new Vector4(accent.X, accent.Y, accent.Z, 0.95f)), ImDrawFlags.None, 2.2f * scale * strokeBoost);
                draw.PathClear();
                draw.PathArcTo(center, outerRadius + 1.8f * scale * strokeBoost, spinAng + 2.15f, spinAng + 2.65f, 14);
                draw.PathStroke(ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.90f)), ImDrawFlags.None, 2.0f * scale * strokeBoost);
            }
        }
        else
        {
            // Render Album Cover Vinyl (normal connected state, 3D flip back-face, or NetEase iris reveal)
            var drewImage = false;
            if (prevModernCoverTexture is not null && coverEased < 0.999f && !connectionAnimActive)
            {
                drewImage |= DrawRotatedCover(prevModernCoverTexture, 1f + 0.06f * coverEased, 1f - coverEased);
            }

            if (cachedModernCoverTexture is not null)
            {
                var scaleIn = useIrisReveal
                    ? Math.Clamp(irisCoverScale, 0.01f, 1.15f)
                    : (0.88f + 0.12f * EaseOutBack(modernCoverCrossfade, 1.1f));
                drewImage |= DrawRotatedCover(cachedModernCoverTexture, scaleIn, useIrisReveal ? Math.Clamp(irisCoverScale, 0f, 1f) : coverEased);
            }

            if (!drewImage)
            {
                if (use3DFlip && flipSin > 0.02f)
                {
                    DrawEllipticalDisc(draw, center, rxArt, ryArt, ImGui.GetColorU32(new Vector4(0.14f, 0.17f, 0.22f, 1f)), 56);
                }
                else
                {
                    draw.AddCircleFilled(center, artRadius, ImGui.GetColorU32(new Vector4(0.14f, 0.17f, 0.22f, 1f)), innerSegs);
                }
            }

            if (use3DFlip && flipSin > 0.02f)
            {
                DrawEllipticalAnnulus(draw, center, rxArt, ryArt, rxOuter, ryOuter, ImGui.GetColorU32(vinylBaseColor), 64);
                DrawEllipticalRing(draw, center, (rxOuter + rxArt) * 0.5f, (ryOuter + ryArt) * 0.5f, ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.06f)), 64, grooveStroke);
                DrawEllipticalRing(draw, center, rxOuter - 0.6f * scale * strokeBoost * flipScaleX, ryOuter - 0.6f * scale * strokeBoost, ImGui.GetColorU32(rimColor), 64, 1.25f * scale * strokeBoost);
            }
            else
            {
                draw.AddCircle(center, (outerRadius + artRadius) * 0.5f, ColorPack.Rgba(vinylBaseColor), outerSegs, ringThickness);

                if (palette.IsJokebear)
                {
                    var inkGroove = ColorPack.Rgba(JokebearSkinAssets.InkBlack, 0.16f);
                    var pinkGroove = ColorPack.Rgba(JokebearSkinAssets.PastelPink, 0.52f);
                    var rimU32 = ColorPack.Rgba(rimColor);
                    draw.AddCircle(center, artRadius + ringThickness * 0.28f, pinkGroove, grooveSegs, grooveStroke * 1.45f);
                    draw.AddCircle(center, artRadius + ringThickness * 0.56f, inkGroove, grooveSegs, grooveStroke * 1.15f);
                    draw.AddCircle(center, artRadius + ringThickness * 0.78f, inkGroove, grooveSegs, grooveStroke);
                    draw.AddCircle(center, outerRadius - 0.8f * scale * strokeBoost, rimU32, outerSegs, 2.0f * scale * strokeBoost);
                    draw.AddCircle(center, artRadius + 0.5f * scale * strokeBoost, rimU32, innerSegs, 1.8f * scale * strokeBoost);
                }
                else
                {
                    draw.AddCircle(center, artRadius + ringThickness * 0.20f, ColorPack.Rgba(1f, 1f, 1f, 0.048f), grooveSegs, grooveStroke);
                    draw.AddCircle(center, artRadius + ringThickness * 0.38f, ColorPack.Rgba(1f, 1f, 1f, 0.055f), grooveSegs, grooveStroke);
                    draw.AddCircle(center, artRadius + ringThickness * 0.56f, ColorPack.Rgba(1f, 1f, 1f, 0.045f), grooveSegs, grooveStroke);
                    draw.AddCircle(center, artRadius + ringThickness * 0.74f, ColorPack.Rgba(1f, 1f, 1f, 0.036f), grooveSegs, grooveStroke);
                    if (discRatio > 1.30f)
                    {
                        draw.AddCircle(center, artRadius + ringThickness * 0.88f, ColorPack.Rgba(1f, 1f, 1f, 0.028f), grooveSegs, grooveStroke);
                    }

                    var sheenRadius = artRadius + ringThickness * 0.50f;
                    var sheenShift = MathF.Sin(modernCoverAngle * 2f) * 0.14f + hoverEased * 0.22f;
                    var sheenColor = ColorPack.Rgba(1f, 1f, 1f, 0.085f + hoverEased * 0.04f);
                    draw.PathClear();
                    draw.PathArcTo(center, sheenRadius, -2.55f + sheenShift, -1.82f + sheenShift, sheenSegs);
                    draw.PathStroke(sheenColor, ImDrawFlags.None, ringThickness * 0.52f);
                    draw.PathClear();
                    draw.PathArcTo(center, sheenRadius, 0.60f + sheenShift, 1.33f + sheenShift, sheenSegs);
                    draw.PathStroke(sheenColor, ImDrawFlags.None, ringThickness * 0.52f);

                    draw.AddCircle(center, outerRadius - 0.6f * scale * strokeBoost, ColorPack.Rgba(rimColor), outerSegs, 1.25f * scale * strokeBoost);
                    draw.AddCircle(center, artRadius + 0.35f * scale * strokeBoost, ColorPack.Rgba(0f, 0f, 0f, 0.68f), innerSegs, 1.35f * scale * strokeBoost);
                }
            }

            // NetEase Red crimson iris reveal: shrinking spinning launch medallion during early frames
            if (useIrisReveal && irisLaunchScale > 0.02f)
            {
                var rMed = artRadius * irisLaunchScale;
                draw.AddCircleFilled(center, rMed, ColorPack.Rgba(0.92f, 0.22f, 0.25f, 0.94f * irisLaunchScale), 36);
                var iconSpin = (1f - irisLaunchScale) * 2.8f;
                atlas.TryDraw(
                    draw,
                    HdIcon.Link,
                    center,
                    MathF.Max(4f, rMed * 1.05f),
                    new Vector4(1f, 1f, 1f, irisLaunchScale),
                    rotationRadians: iconSpin,
                    useCrispVector: true,
                    sharpness: icons.GetCurrentIconSharpness(baseLinkSize, Vector4.One),
                    animating: true,
                    baseDrawSize: baseLinkSize);
            }

            draw.AddCircleFilled(center, 3.0f * detailScale * discScale, ColorPack.Rgba(0.08f, 0.10f, 0.13f, 0.82f), 16);
            draw.AddCircle(center, 3.0f * detailScale * discScale, ColorPack.Rgba(1f, 1f, 1f, 0.34f), 16, 0.9f * scale * strokeBoost);

            if (!drewImage && !(useIrisReveal && irisLaunchScale > 0.35f))
            {
                var fallbackInk = new Vector4(0.9f, 0.94f, 1f, 0.88f);
                if (!atlas.TryDraw(
                        draw,
                        HdIcon.Music,
                        center,
                        22f * detailScale * discScale,
                        fallbackInk,
                        useCrispVector: config.UseVectorIconRenderer,
                        sharpness: icons.GetCurrentIconSharpness(22f * detailScale, fallbackInk),
                        animating: use3DFlip || MathF.Abs(discScale - 1f) > 0.005f,
                        baseDrawSize: 22f * detailScale,
                        scaleX: flipScaleX))
                {
                    draw.AddText(ImGui.GetFont(), 15f * detailScale, center - new Vector2(7f, 11f) * detailScale, ImGui.GetColorU32(new Vector4(0.9f, 0.94f, 1f, 0.85f)), "♪");
                }
            }
        }

        // Specular light sheen gliding across the turning disc at 90 degrees during 3D flip
        if (use3DFlip && flipSin > 0.12f)
        {
            var glintAlpha = MathF.Pow(flipSin, 2.2f) * 0.36f;
            DrawEllipticalDisc(
                draw,
                center,
                rxOuter * 0.96f,
                ryOuter * 0.96f,
                ImGui.GetColorU32(new Vector4(1f, 1f, 1f, glintAlpha)),
                48);
        }

        return (position, new Vector2(baseOuterSize));
    }
}
