using static BetterMusicControl.Windows.OverlayLayout;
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

internal sealed class MusicOverlayWindow : Window, IDisposable
{

    private const float ModernCoverSize = 70f;
    private const float ModernCoverArtSize = 48f;
    private const float ModernCoverLeft = 14f;
    private const float ModernCoverTop = 8f;

    private const float MiniWindowPadding = 26f;
    private const float ModernCoverSpinSpeed = 0.24f;
    private const float ModernHoverInSeconds = 0.24f;
    private const float ModernHoverOutSeconds = 0.20f;
    private const float MiniExpandSeconds = 0.30f;
    private const float MiniCollapseSeconds = 0.26f;
    private const float ModernBackdropFadeSeconds = 0.40f;

    private readonly Plugin plugin;
    private readonly OverlayPalette palette;
    private readonly OverlayFrameClock clock = new();
    private readonly ProgressBar progressBar;
    private readonly VolumeControl volumeSlider;
    private readonly IconButtons iconButtons;
    private readonly LyricsRenderer lyricDisplay;
    private readonly VectorIconRenderer icons;
    private readonly OverlayTextRenderer textRenderer;
    private bool IsMiniMode => palette.IsMiniMode;
    private bool IsGeminiAnime => palette.IsGeminiAnime;
    private bool IsDeepSeekWhale => palette.IsDeepSeekWhale;
    private bool IsClaude => palette.IsClaude;
    private bool IsGpt => palette.IsGpt;
    private bool IsJokebear => palette.IsJokebear;
    private bool IsCustomTheme => palette.IsCustomTheme;
    private bool IsDark => palette.IsDark;
    private Vector4 AccentColor => palette.AccentColor;
    private Vector4 InkColor => palette.InkColor;
    private Vector4 MutedColor => palette.MutedColor;

    private bool stylePushed;
    private IDisposable? preDrawFontScope;
    private IFontHandle? preDrawFontHandle;

    private bool applySize = true;
    private bool prewarmRequested;
    private int lastObservedAtlasVersion = -1;
    private ImGuiWindowFlags lastAppliedFlags;
    private float lastAppliedConstraintScale = -1f;
    private float lastAppliedUiScale = -1f;
    private OverlayIdleMode lastAppliedIdleMode = OverlayIdleMode.Lyrics;
    private int lastAppliedMiniVinylSize = -1;
    private OverlayThemeStyle lastAppliedTheme = OverlayThemeStyle.Light;
    private bool lastAppliedMiniShrunk;
    private MiniExpandDirection lastAppliedMiniDirection = MiniExpandDirection.Auto;

    private Vector2 lastWindowPos;
    private Vector2 lastWindowSize;
    private Vector2 lastCardPos;
    private Vector2 lastCardSize;
    private float framePadLeft;
    private float framePadTop;
    private float framePadRight;
    private float framePadBottom;
    private Vector2 miniAnchorCenter;
    private bool miniAnchorInitialized;
    private float miniExpandProgress;
    private float miniExpandEased;
    private float miniHoverAccumulator;
    private float miniLeaveAccumulator;
    private bool miniWantExpanded;
    private bool miniAnchoredRight;
    private bool miniHoveredFrame;
    private float miniFrameDiscSize = ModernCoverSize;
    private Vector2 miniFrameLocalCenter;

    private Vector2 pendingWindowDrag;
    private bool cardResizeDragging;
    private Vector2 cardResizeStartMouse;
    private int cardResizeStartWidth;
    private int cardResizeStartHeight;
    private int lastDrawnFrame = -1;

    private float modernHoverProgress;
    private bool modernHoverEntering;
    private float modernCoverAngle;
    private float modernCoverVelocity;
    private long modernCoverSequence;

    private string cachedModernCoverPath = string.Empty;
    private bool cachedModernCoverExists;
    private ISharedImmediateTexture? cachedModernCoverTexture;
    private string prevModernCoverPath = string.Empty;
    private ISharedImmediateTexture? prevModernCoverTexture;
    private float modernCoverCrossfade = 1f;
    private string cachedModernBackdropPath = string.Empty;
    private bool cachedModernBackdropExists;
    private ISharedImmediateTexture? cachedModernBackdropTexture;
    private string prevModernBackdropPath = string.Empty;
    private ISharedImmediateTexture? prevModernBackdropTexture;
    private float modernBackdropCrossfade = 1f;
    private Vector4 modernSurfaceTint = new(0.07f, 0.76f, 0.43f, 1f);

    private bool lastKnownPlaying;
    private bool lastKnownPlayingInit;
    private float vinylTogglePulse;
    private float vinylTrackWave;
    private float eqActivityAnim;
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

    private double frameNowTime;
    private float frameNowTimeF;
    private float frameViewportHeight = 1080f;

    // Smooth track-switch progress rewind animation (purely visual; authoritative
    // playback timeline stays untouched so lyrics and seek remain 100% accurate).

    // Standby vinyl launch button & 8-skin Connection Awakening transition state
    private float vinylLaunchHover;
    private float vinylLaunchPress;
    private float vinylLaunchPulse;
    private bool vinylLaunchTracking;
    private bool vinylLaunchDraggingWindow;
    private Vector2 vinylLaunchMouseDownPos;
    private bool hasObservedSessionState;
    private bool prevHasSessionState;
    private bool hasRenderedStandbyFrame;
    private bool connectionAnimActive;
    private bool connectionPreviewMode;
    private float connectionAnimProgress = 1f;
    private string outgoingStandbyTitle = "未检测到媒体会话";
    private string outgoingStandbySubtitle = string.Empty;

    public bool SuppressedByGameState { get; set; }

    public (Vector2 Pos, Vector2 Size) LastWindowRect =>
        lastCardSize.X > 1f && lastCardSize.Y > 1f
            ? (lastCardPos, lastCardSize)
            : (lastWindowPos, lastWindowSize);

    public (Vector2 Pos, Vector2 Size) LastFullWindowRect => (lastWindowPos, lastWindowSize);

    public bool ContainsScreenPoint(Vector2 pt)
    {
        if (!IsOpen || SuppressedByGameState)
        {
            return false;
        }

        var pos = lastCardSize.X > 1f ? lastCardPos : lastWindowPos;
        var size = lastCardSize.X > 1f ? lastCardSize : lastWindowSize;
        return size.X > 1f
            && size.Y > 1f
            && pt.X >= pos.X
            && pt.X <= pos.X + size.X
            && pt.Y >= pos.Y
            && pt.Y <= pos.Y + size.Y;
    }

    private IFontHandle? PrimaryFont => plugin.FontManager.PrimaryFont;
    private IFontHandle? TitleFont => plugin.FontManager.TitleFont;
    private IFontHandle? BodyFont => plugin.FontManager.BodyFont;
    private IFontHandle? SmallFont => plugin.FontManager.SmallFont;

    public MusicOverlayWindow(Plugin plugin)
        : base("更好的音乐控制界面###BetterMusicControlOverlay", GetBaseFlags())
    {
        this.plugin = plugin;
        palette = new(plugin.Config);
        icons = new(plugin.Config, palette, plugin.IconAtlas, plugin.JokebearAssets);
        progressBar = new(plugin.Config, palette, clock, plugin.PlaybackActions);
        volumeSlider = new(plugin.Config, palette, clock, plugin.PlaybackActions, icons);
        iconButtons = new(plugin.Config, palette, clock, icons, plugin.IconAtlas);

        textRenderer = new(plugin.Config, palette, plugin.FontManager, plugin.VectorTextCache);
        lyricDisplay = new(plugin.Config, palette, clock, textRenderer, plugin.VectorTextCache,
            plugin.FontManager, progressBar, new MiniEqualizer(palette, clock));
        RespectCloseHotkey = false;
        PrewarmLayoutFonts();
    }

    public void Dispose()
    {
        cachedModernCoverTexture = null;
        prevModernCoverTexture = null;
        cachedModernCoverPath = string.Empty;
        prevModernCoverPath = string.Empty;
        cachedModernCoverExists = false;
        cachedModernBackdropTexture = null;
        prevModernBackdropTexture = null;
        cachedModernBackdropPath = string.Empty;
        prevModernBackdropPath = string.Empty;
        cachedModernBackdropExists = false;
    }

    public void RequestSizeApply(bool prewarmFonts = true)
    {
        applySize = true;
        if (prewarmFonts)
        {
            prewarmRequested = true;
        }
    }

    public void RequestFontPrewarm() => prewarmRequested = true;

    public void TriggerConnectionAnimationPreview()
    {
        var targetName = plugin.ResolveQuickLaunchTarget().DisplayName;
        outgoingStandbyTitle = "未检测到媒体会话";
        outgoingStandbySubtitle = plugin.Config.QuickLaunchEnabled
            ? $"点击左侧黑胶一键启动 {targetName}"
            : "确认播放器已开启系统媒体控制";
        connectionPreviewMode = true;
        connectionAnimActive = true;
        connectionAnimProgress = 0f;
        modernHoverProgress = 0f;
        modernCoverAngle = 0f;
        modernCoverVelocity = ModernCoverSpinSpeed * 2.8f;
        vinylTrackWave = 1f;
    }

    private void PrewarmLayoutFonts()
    {
        var config = plugin.Config;
        var scale = plugin.LayoutScale;
        var cardHeight = Math.Clamp(config.WindowHeight, 110, 220) * scale;
        var primaryRawSize = MathF.Round(config.PrimaryFontSize * scale);
        var secondaryRawSize = MathF.Round(config.SecondaryFontSize * scale);

        var idleTopBound = (IsJokebear ? 18f : 10f) * scale;
        var idleBottomBound = cardHeight - 26f * scale;
        var idleAvailH = MathF.Max(24f * scale, idleBottomBound - idleTopBound);
        var idleLayout = ComputeTwoLineLayout(primaryRawSize, secondaryRawSize, idleAvailH, minGap: 8f * scale, maxGap: 18f * scale, scale);

        var extraHeight = MathF.Max(0f, cardHeight - 110f * scale);
        var controlsCenterY = 63f * scale + extraHeight * 0.48f;
        var controlsTopY = controlsCenterY - 20f * scale - 4f * scale;

        var headerShiftPre = extraHeight * 0.14f;
        var transitionTop = (IsJokebear ? 15f : 6f) * scale + extraHeight * (IsJokebear ? 0.08f : 0.10f);
        var transitionAvailH = MathF.Max(22f * scale, controlsTopY - transitionTop);
        var transitionLayout = ComputeHeaderLayout(primaryRawSize, secondaryRawSize, transitionAvailH, minGap: 6f * scale, maxGap: 13f * scale, scale);

        var headerTop = (IsJokebear ? 15f : 6f) * scale + headerShiftPre * (IsJokebear ? 0.55f : 1f);
        var headerAvailH = MathF.Max(22f * scale, controlsTopY - headerTop);
        var headerLayout = ComputeHeaderLayout(primaryRawSize, secondaryRawSize, headerAvailH, minGap: 6f * scale, maxGap: 13f * scale, scale);

        var dualPrimaryCompact = MathF.Max(13f * scale, MathF.Round(idleLayout.FirstSize * 0.84f));
        var dualPrimaryExtraCompact = MathF.Max(12f * scale, MathF.Round(idleLayout.FirstSize * 0.76f));
        var dualArtistCompact = MathF.Max(10f * scale, MathF.Round(idleLayout.SecondSize * 0.92f));

        plugin.FontManager.PrewarmFonts(
        [
            primaryRawSize,
            idleLayout.FirstSize,
            dualPrimaryCompact,
            dualPrimaryExtraCompact,
            transitionLayout.FirstSize,
            headerLayout.FirstSize,
        ], preferMediumFallback: true);

        plugin.FontManager.PrewarmFonts(
        [
            secondaryRawSize,
            idleLayout.SecondSize,
            dualArtistCompact,
            transitionLayout.SecondSize,
            headerLayout.SecondSize,
        ], preferMediumFallback: false);
    }

    public void OnIdleModeChanged()
    {
        miniHoverAccumulator = 0f;
        miniLeaveAccumulator = 0f;
        miniWantExpanded = IsMiniMode && plugin.Config.OverlayLocked && plugin.Current.HasSession;
        miniExpandProgress = (!IsMiniMode || miniWantExpanded) ? 1f : 0f;
        miniExpandEased = miniExpandProgress;
        modernHoverProgress = IsMiniMode ? miniExpandProgress : 0f;
        miniAnchorInitialized = false;
        applySize = true;
    }

    public void ClearInteractionState()
    {
        progressBar.Reset();
        volumeSlider.Reset();
        pendingWindowDrag = Vector2.Zero;
        cardResizeDragging = false;
        lastDrawnFrame = -1;

        modernHoverEntering = false;
        miniHoverAccumulator = 0f;
        miniLeaveAccumulator = 0f;
        miniWantExpanded = IsMiniMode && plugin.Config.OverlayLocked && plugin.Current.HasSession;
        miniExpandProgress = (!IsMiniMode || miniWantExpanded) ? 1f : 0f;
        miniExpandEased = miniExpandProgress;
        modernHoverProgress = IsMiniMode ? miniExpandProgress : 0f;
        // Preserve miniAnchorCenter when hiding & reopening in Mini mode so a right-anchored
        // vinyl does not jump leftward to the expanded top-left corner on reopen.
        if (!IsMiniMode)
        {
            miniAnchorInitialized = false;
        }
        modernCoverVelocity = 0f;
        modernCoverCrossfade = 1f;
        prevModernCoverPath = string.Empty;
        prevModernCoverTexture = null;
        modernBackdropCrossfade = 1f;
        prevModernBackdropPath = string.Empty;
        prevModernBackdropTexture = null;
        lyricDisplay.Reset();
        vinylTogglePulse = 0f;
        vinylTrackWave = 0f;
        eqActivityAnim = 0f;
        prevKickAnim = 0f;
        nextKickAnim = 0f;
        modePopAnim = 1f;
        lockPopAnim = 1f;
        lastKnownPlayingInit = false;
        lastKnownLockedInit = false;
        vinylLaunchHover = 0f;
        vinylLaunchPress = 0f;
        vinylLaunchPulse = 0f;
        vinylLaunchTracking = false;
        vinylLaunchDraggingWindow = false;
        connectionAnimActive = false;
        connectionPreviewMode = false;
        connectionAnimProgress = 1f;
    }

    public void ApplyOptions()
    {
        var flags = GetBaseFlags();
        var miniShrunk = IsMiniMode && miniExpandProgress < 0.995f;
        if (plugin.Config.OverlayLocked)
        {
            flags |= ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove;
        }
        else if (miniShrunk)
        {
            flags |= ImGuiWindowFlags.NoResize;
        }

        var constraintScale = MathF.Max(ImGuiHelpers.GlobalScale, 0.01f);
        var uiScale = plugin.LayoutScale;
        var idleMode = plugin.Config.IdleMode;
        var miniVinylSize = plugin.Config.MiniVinylSize;
        var theme = plugin.Config.ThemeStyle;
        if (flags == lastAppliedFlags
            && MathF.Abs(constraintScale - lastAppliedConstraintScale) < 0.0001f
            && MathF.Abs(uiScale - lastAppliedUiScale) < 0.0001f
            && idleMode == lastAppliedIdleMode
            && miniVinylSize == lastAppliedMiniVinylSize
            && theme == lastAppliedTheme
            && miniShrunk == lastAppliedMiniShrunk)
        {
            return;
        }

        lastAppliedFlags = flags;
        lastAppliedConstraintScale = constraintScale;
        lastAppliedUiScale = uiScale;
        lastAppliedIdleMode = idleMode;
        lastAppliedMiniVinylSize = miniVinylSize;
        lastAppliedTheme = theme;
        lastAppliedMiniShrunk = miniShrunk;
        Flags = flags;
        // Only relax SizeConstraints to mini vinyl dimensions while collapsed/animating;
        // when fully expanded, enforce strict card bounds so user cannot shrink panel to 74x74.
        var (minimum, maximum) = GetSizeBounds(uiScale, allowMini: miniShrunk, miniVinylSize, theme);
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = minimum / constraintScale,
            MaximumSize = maximum / constraintScale,
        };
    }

    public override bool DrawConditions() => !SuppressedByGameState;

    public override void PreDraw()
    {
        var currentFrame = ImGui.GetFrameCount();
        if (lastDrawnFrame >= 0 && currentFrame - lastDrawnFrame > 1)
        {
            // Window was suppressed/hidden for one or more frames (combat, cutscene, GPose, etc.):
            // cancel any in-flight drag so releasing the mouse while hidden never fires a stale seek/volume change later.
            progressBar.CancelDrag();
            volumeSlider.CancelDrag();
            pendingWindowDrag = Vector2.Zero;
            cardResizeDragging = false;
            vinylLaunchTracking = false;
            vinylLaunchDraggingWindow = false;
        }

        PrepareWindowLayoutBeforeBegin();
        ApplyOptions();
        preDrawFontHandle = SmallFont is { Available: true } ? SmallFont : null;
        textRenderer.ActiveFont = preDrawFontHandle;
        preDrawFontScope = OverlayTextRenderer.PushFont(preDrawFontHandle);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, plugin.Config.CornerRadius * plugin.LayoutScale);
        // Hide ImGui's font-scale-dependent native grip; we draw a crisp scale-locked grip in DrawOverlay().
        ImGui.PushStyleColor(ImGuiCol.ResizeGrip, Vector4.Zero);
        ImGui.PushStyleColor(ImGuiCol.ResizeGripHovered, Vector4.Zero);
        ImGui.PushStyleColor(ImGuiCol.ResizeGripActive, Vector4.Zero);
        stylePushed = true;
    }

    public override void PostDraw()
    {
        if (stylePushed)
        {
            ImGui.PopStyleColor(3);
            ImGui.PopStyleVar(2);
            stylePushed = false;
        }

        preDrawFontScope?.Dispose();
        preDrawFontScope = null;
        textRenderer.ActiveFont = preDrawFontHandle = null;
    }

    public override void Draw()
    {
        lastWindowPos = ImGui.GetWindowPos();
        lastWindowSize = ImGui.GetWindowSize();
        if (IsMiniMode && !miniAnchorInitialized && lastWindowSize.X > 1f && lastWindowSize.Y > 1f)
        {
            var scale = plugin.LayoutScale;
            miniAnchoredRight = ComputeMiniAnchoredRight(lastWindowPos.X + lastWindowSize.X * 0.5f);
            var localCenter = ComputeMiniLocalCenter(miniExpandEased, lastWindowSize.X, lastWindowSize.Y, scale, miniAnchoredRight);
            miniAnchorCenter = lastWindowPos + localCenter;
            miniAnchorInitialized = true;
            lastAppliedMiniDirection = plugin.Config.MiniExpandDirection;
        }
        else if (IsMiniMode && miniAnchorInitialized && miniExpandProgress >= 0.995f && pendingWindowDrag == Vector2.Zero)
        {
            // Resync anchor before DrawOverlay so native card dragging in expanded Mini mode
            // has zero 1-frame vinyl/halo/hitbox tearing.
            var curScale = plugin.LayoutScale;
            var localCenter = ComputeMiniLocalCenter(1f, lastWindowSize.X, lastWindowSize.Y, curScale, miniAnchoredRight);
            miniAnchorCenter = lastWindowPos + localCenter;
        }

        DrawOverlay();
        PersistWindowSize();
    }

    private static ImGuiWindowFlags GetBaseFlags() =>
        ImGuiWindowFlags.NoTitleBar
        | ImGuiWindowFlags.NoScrollbar
        | ImGuiWindowFlags.NoScrollWithMouse
        | ImGuiWindowFlags.NoBackground
        | ImGuiWindowFlags.NoDocking;

    private static (float Left, float Top, float Right, float Bottom) GetExpandedOverflow(float scale, OverlayThemeStyle theme, bool mirrored)
    {
        if (theme == OverlayThemeStyle.GeminiAnime)
        {
            var chibiSide = 70f * scale;
            var vinylSide = 14f * scale;
            return mirrored
                ? (chibiSide, 34f * scale, vinylSide, 14f * scale)
                : (vinylSide, 34f * scale, chibiSide, 14f * scale);
        }

        if (theme == OverlayThemeStyle.GptDragon)
        {
            // Right-edge IME-style overlapping chibi padding (compact 75% chibi proportions)
            var chibiSide = 60f * scale;
            var vinylSide = 16f * scale;
            return mirrored
                ? (chibiSide, 20f * scale, vinylSide, 10f * scale)
                : (vinylSide, 20f * scale, chibiSide, 10f * scale);
        }

        if (theme == OverlayThemeStyle.Jokebear)
        {
            // Space for BOTH Pose 2 (lounging lyrics bear on top-right roof)
            // and Pose 1 (headphones vibing bear on right corner when expanded).
            var chibiSide = 62f * scale;
            var vinylSide = 16f * scale;
            var topPad = 68f * scale;
            return mirrored
                ? (chibiSide, topPad, vinylSide, 14f * scale)
                : (vinylSide, topPad, chibiSide, 14f * scale);
        }

        if (theme == OverlayThemeStyle.DeepSeekWhale || theme == OverlayThemeStyle.ClaudeOjousama)
        {
            // Rooftop layout: sleek symmetric sides + rooftop lounge space above card
            var topPad = theme == OverlayThemeStyle.ClaudeOjousama ? 80f : 76f;
            return (14f * scale, topPad * scale, 14f * scale, 12f * scale);
        }

        return (0f, 0f, 0f, 0f);
    }

    private static (float Side, float Top, float Bottom) GetMiniCollapsedOverflow(float scale, OverlayThemeStyle theme, int miniVinylSize)
    {
        var miniDisc = Math.Clamp(miniVinylSize, 48, 240) * scale;
        var haloBoost = MathF.Sqrt(MathF.Max(1f, miniDisc / MathF.Max(1f, ModernCoverSize * scale)));

        if (theme == OverlayThemeStyle.GeminiAnime)
        {
            var peekW = Math.Clamp(miniDisc * 0.78f, 48f * scale, 128f * scale);
            var peekH = peekW * (248f / 256f);
            var haloPad = MathF.Ceiling(18f * scale * haloBoost);
            var top = MathF.Max(haloPad, peekH - miniDisc * 0.06f + 12f * scale);
            return (haloPad, top, haloPad);
        }

        if (theme == OverlayThemeStyle.GptDragon)
        {
            var chibiH = Math.Clamp(miniDisc * 1.06f, 74f * scale, 156f * scale);
            var haloPad = MathF.Ceiling(20f * scale * haloBoost);
            var top = MathF.Max(haloPad + 6f * scale, chibiH * 0.84f + 14f * scale);
            var side = MathF.Max(haloPad, chibiH * GptSkinAssets.MiniChibiAspect * 0.5f + miniDisc * 0.12f - miniDisc * 0.5f + 16f * scale);
            return (side, top, haloPad);
        }

        if (theme == OverlayThemeStyle.Jokebear)
        {
            var bearH = Math.Clamp(miniDisc * 0.84f, 56f * scale, 134f * scale);
            var haloPad = MathF.Ceiling(20f * scale * haloBoost);
            var top = MathF.Max(haloPad + 6f * scale, bearH * 0.82f + 14f * scale);
            var side = MathF.Max(haloPad, bearH * JokebearSkinAssets.MiniAspect * 0.5f - miniDisc * 0.5f + 16f * scale);
            return (side, top, haloPad);
        }

        if (theme == OverlayThemeStyle.DeepSeekWhale || theme == OverlayThemeStyle.ClaudeOjousama)
        {
            var chibiH = Math.Clamp(miniDisc * 0.90f, 68f * scale, 148f * scale);
            var aspect = theme == OverlayThemeStyle.ClaudeOjousama ? ClaudeSkinAssets.SittingAspect : 241f / 360f;
            var chibiW = chibiH * aspect;
            var haloPad = MathF.Ceiling(20f * scale * haloBoost);
            var top = MathF.Max(haloPad + 6f * scale, chibiH * 0.78f + 12f * scale);
            var side = MathF.Max(haloPad, chibiW * 0.5f + miniDisc * 0.14f - miniDisc * 0.5f + 16f * scale);
            return (side, top, haloPad);
        }

        var half = MathF.Ceiling(MiniWindowPadding * 0.5f * scale * haloBoost);
        return (half, half, half);
    }

    private static (Vector2 Minimum, Vector2 Maximum) GetSizeBounds(
        float uiScale = 1f,
        bool allowMini = false,
        int miniVinylSize = 70,
        OverlayThemeStyle theme = OverlayThemeStyle.Light)
    {
        var expPad = GetExpandedOverflow(uiScale, theme, mirrored: false);
        var expExtra = new Vector2(expPad.Left + expPad.Right, expPad.Top + expPad.Bottom);
        var fullMinW = 400f * uiScale + expExtra.X;
        var fullMinH = 110f * uiScale + expExtra.Y;
        var fullMaxW = 900f * uiScale + expExtra.X;
        var fullMaxH = 220f * uiScale + expExtra.Y;
        if (!allowMini)
        {
            return (new Vector2(fullMinW, fullMinH), new Vector2(fullMaxW, fullMaxH));
        }

        var miniDisc = Math.Clamp(miniVinylSize, 48, 240) * uiScale;
        var miniPad = GetMiniCollapsedOverflow(uiScale, theme, miniVinylSize);
        var miniWinW = miniDisc + miniPad.Side * 2f;
        var miniWinH = miniDisc + miniPad.Top + miniPad.Bottom;
        return (
            new Vector2(MathF.Min(fullMinW, miniWinW), MathF.Min(fullMinH, miniWinH)),
            new Vector2(MathF.Max(fullMaxW, miniWinW), MathF.Max(fullMaxH, miniWinH)));
    }

    private Vector2 ComputeMiniLocalCenter(float expandT, float targetW, float targetH, float uiScale, bool anchoredRight)
    {
        var theme = plugin.Config.ThemeStyle;
        var miniDisc = plugin.Config.MiniVinylSize * uiScale;
        var miniPad = GetMiniCollapsedOverflow(uiScale, theme, plugin.Config.MiniVinylSize);
        var miniCenterX = miniPad.Side + miniDisc * 0.5f;
        var miniCenterY = miniPad.Top + miniDisc * 0.5f;

        var expPad = GetExpandedOverflow(uiScale, theme, anchoredRight);
        var expCardH = MathF.Max(110f * uiScale, targetH - expPad.Top - expPad.Bottom);
        var expandedDisc = ModernCoverSize * uiScale;
        var expandedEdgeOffset = (anchoredRight ? expPad.Right : expPad.Left) + ModernCoverLeft * uiScale + expandedDisc * 0.5f;
        var verticalShift = MathF.Max(0f, expCardH - 110f * uiScale) * 0.48f;
        var expandedCenterY = expPad.Top + ModernCoverTop * uiScale + verticalShift + expandedDisc * 0.5f;

        var offsetFromAnchorEdge = miniCenterX + (expandedEdgeOffset - miniCenterX) * expandT;
        var localX = anchoredRight ? (targetW - offsetFromAnchorEdge) : offsetFromAnchorEdge;
        var localY = miniCenterY + (expandedCenterY - miniCenterY) * expandT;
        return new Vector2(localX, localY);
    }

    private bool ComputeMiniAnchoredRight(float anchorCenterX) => plugin.Config.MiniExpandDirection switch
    {
        MiniExpandDirection.Left => true,
        MiniExpandDirection.Right => false,
        _ => anchorCenterX > ImGui.GetMainViewport().WorkPos.X + ImGui.GetMainViewport().WorkSize.X * 0.5f,
    };

    private void PrepareWindowLayoutBeforeBegin()
    {
        var uiScale = plugin.LayoutScale;
        var theme = plugin.Config.ThemeStyle;
        var fullCardWidth = Math.Clamp(plugin.Config.WindowWidth * uiScale, 400f * uiScale, 900f * uiScale);
        var fullCardHeight = Math.Clamp(plugin.Config.WindowHeight * uiScale, 110f * uiScale, 220f * uiScale);
        var deltaTime = Math.Clamp(ImGui.GetIO().DeltaTime, 0f, 0.05f);

        if (!IsMiniMode)
        {
            miniAnchoredRight = false;
            miniExpandProgress = 1f;
            miniExpandEased = 1f;
            miniFrameDiscSize = ModernCoverSize * uiScale;
            miniAnchorInitialized = false;

            var pad = GetExpandedOverflow(uiScale, theme, mirrored: false);
            framePadLeft = pad.Left;
            framePadTop = pad.Top;
            framePadRight = pad.Right;
            framePadBottom = pad.Bottom;

            if (pendingWindowDrag != Vector2.Zero && lastWindowSize.X > 1f)
            {
                lastWindowPos = ClampCardWindowPosToViewport(
                    lastWindowPos + pendingWindowDrag,
                    fullCardWidth,
                    fullCardHeight,
                    pad.Left,
                    pad.Top);
                ImGui.SetNextWindowPos(lastWindowPos, ImGuiCond.Always);
                pendingWindowDrag = Vector2.Zero;
            }

            var size = new Vector2(fullCardWidth + pad.Left + pad.Right, fullCardHeight + pad.Top + pad.Bottom);
            if (applySize)
            {
                ImGui.SetNextWindowSize(size, ImGuiCond.Always);
                applySize = false;
            }
            else
            {
                ImGui.SetNextWindowSize(size, ImGuiCond.FirstUseEver);
            }

            return;
        }

        // Mini Vinyl Mode: compute hover, eased progress, disc size, window size,
        // and center-locked window position BEFORE ImGui.Begin() so there is zero 1-frame jitter.
        var miniDiscSize = plugin.Config.MiniVinylSize * uiScale;
        var expandedDiscSize = ModernCoverSize * uiScale;
        var miniPad = GetMiniCollapsedOverflow(uiScale, theme, plugin.Config.MiniVinylSize);
        var miniWinW = miniDiscSize + miniPad.Side * 2f;
        var miniWinH = miniDiscSize + miniPad.Top + miniPad.Bottom;

        if (!miniAnchorInitialized)
        {
            if (lastWindowSize.X > 1f)
            {
                miniAnchoredRight = ComputeMiniAnchoredRight(lastWindowPos.X + lastWindowSize.X * 0.5f);
            }

            var startExpanded = plugin.Config.OverlayLocked && plugin.Current.HasSession;
            var expPadInit = GetExpandedOverflow(uiScale, theme, miniAnchoredRight);
            var fullWinWInit = fullCardWidth + expPadInit.Left + expPadInit.Right;
            var fullWinHInit = fullCardHeight + expPadInit.Top + expPadInit.Bottom;
            miniWantExpanded = startExpanded;
            miniExpandProgress = startExpanded ? 1f : 0f;
            miniExpandEased = miniExpandProgress;
            miniFrameDiscSize = startExpanded ? expandedDiscSize : miniDiscSize;
            miniFrameLocalCenter = startExpanded
                ? ComputeMiniLocalCenter(1f, fullWinWInit, fullWinHInit, uiScale, miniAnchoredRight)
                : new Vector2(miniPad.Side + miniDiscSize * 0.5f, miniPad.Top + miniDiscSize * 0.5f);
            miniHoveredFrame = startExpanded;
            framePadLeft = startExpanded ? expPadInit.Left : miniPad.Side;
            framePadTop = startExpanded ? expPadInit.Top : miniPad.Top;
            framePadRight = startExpanded ? expPadInit.Right : miniPad.Side;
            framePadBottom = startExpanded ? expPadInit.Bottom : miniPad.Bottom;
            ImGui.SetNextWindowSize(startExpanded ? new Vector2(fullWinWInit, fullWinHInit) : new Vector2(miniWinW, miniWinH), ImGuiCond.Always);
            applySize = false;
            return;
        }

        var draggedThisFrame = false;
        if (pendingWindowDrag != Vector2.Zero)
        {
            miniAnchorCenter = ClampMiniAnchorToViewport(miniAnchorCenter + pendingWindowDrag, miniDiscSize * 0.5f);
            pendingWindowDrag = Vector2.Zero;
            draggedThisFrame = true;
        }

        var mouse = ImGui.GetIO().MousePos;
        var stayMargin = 12f * uiScale;
        var stayPos = lastCardSize.X > 1f ? lastCardPos : lastWindowPos;
        var staySize = lastCardSize.X > 1f ? lastCardSize : lastWindowSize;
        var insideCurrentRectWithMargin = staySize.X > 1f
            && mouse.X >= stayPos.X - stayMargin && mouse.X <= stayPos.X + staySize.X + stayMargin
            && mouse.Y >= stayPos.Y - stayMargin && mouse.Y <= stayPos.Y + staySize.Y + stayMargin;
        var insideFullWindowWithMargin = lastWindowSize.X > 1f
            && mouse.X >= lastWindowPos.X - stayMargin && mouse.X <= lastWindowPos.X + lastWindowSize.X + stayMargin
            && mouse.Y >= lastWindowPos.Y - stayMargin && mouse.Y <= lastWindowPos.Y + lastWindowSize.Y + stayMargin;
        var overVinylEnter = Vector2.Distance(mouse, miniAnchorCenter) <= miniDiscSize * 0.5f + 2f * uiScale;
        var insideMiniCircleWithMargin = Vector2.Distance(mouse, miniAnchorCenter) <= miniDiscSize * 0.5f + stayMargin;
        var resizingOrInteracting = ImGui.IsMouseDown(ImGuiMouseButton.Left) && ImGui.IsAnyItemActive();
        var insideStayZone = insideCurrentRectWithMargin
            || insideFullWindowWithMargin
            || insideMiniCircleWithMargin
            || progressBar.Dragging
            || volumeSlider.Dragging
            || cardResizeDragging
            || resizingOrInteracting;

        var hasActiveSession = plugin.Current.HasSession;
        if (!hasActiveSession)
        {
            // No media session: keep mini mode as the sleek vinyl button; never expand empty controls.
            miniWantExpanded = false;
            miniHoverAccumulator = 0f;
            miniLeaveAccumulator = 0f;
        }
        else if (plugin.Config.OverlayLocked)
        {
            // Locking in Mini mode pins the full control panel open even when mouse leaves.
            miniWantExpanded = true;
            miniHoverAccumulator = 0f;
            miniLeaveAccumulator = 0f;
        }
        else if (!miniWantExpanded)
        {
            miniLeaveAccumulator = 0f;
            if (overVinylEnter && !ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                miniHoverAccumulator += deltaTime;
                if (miniHoverAccumulator * 1000f >= plugin.Config.MiniHoverDelayMs)
                {
                    miniWantExpanded = true;
                    miniHoverAccumulator = 0f;
                }
            }
            else
            {
                miniHoverAccumulator = 0f;
            }
        }
        else
        {
            miniHoverAccumulator = 0f;
            if (insideStayZone)
            {
                miniLeaveAccumulator = 0f;
            }
            else
            {
                // Schmitt-trigger grace delay prevents border ping-pong oscillation.
                miniLeaveAccumulator += deltaTime;
                if (miniLeaveAccumulator >= 0.18f)
                {
                    miniWantExpanded = false;
                    miniLeaveAccumulator = 0f;
                }
            }
        }

        var wantExpanded = miniWantExpanded;
        if (wantExpanded && miniExpandProgress < 1f)
        {
            modernHoverEntering = true;
        }
        else if (!wantExpanded && miniExpandProgress > 0f)
        {
            modernHoverEntering = false;
        }

        var prevProgress = miniExpandProgress;
        var step = deltaTime / (wantExpanded ? MiniExpandSeconds : MiniCollapseSeconds);
        miniExpandProgress = Math.Clamp(miniExpandProgress + (wantExpanded ? 1f : -1f) * step, 0f, 1f);
        miniExpandEased = EaseInOutCubic(miniExpandProgress);
        modernHoverProgress = miniExpandProgress;
        miniHoveredFrame = wantExpanded || (miniExpandProgress > 0.2f && insideStayZone);

        var directionChanged = plugin.Config.MiniExpandDirection != lastAppliedMiniDirection;
        if (prevProgress <= 0.005f || miniExpandProgress <= 0.005f || directionChanged)
        {
            miniAnchoredRight = ComputeMiniAnchoredRight(miniAnchorCenter.X);
            lastAppliedMiniDirection = plugin.Config.MiniExpandDirection;
            if (directionChanged)
            {
                applySize = true;
            }
        }

        var expPad = GetExpandedOverflow(uiScale, theme, miniAnchoredRight);
        var fullWinW = fullCardWidth + expPad.Left + expPad.Right;
        var fullWinH = fullCardHeight + expPad.Top + expPad.Bottom;
        framePadLeft = miniPad.Side + (expPad.Left - miniPad.Side) * miniExpandEased;
        framePadTop = miniPad.Top + (expPad.Top - miniPad.Top) * miniExpandEased;
        framePadRight = miniPad.Side + (expPad.Right - miniPad.Side) * miniExpandEased;
        framePadBottom = miniPad.Bottom + (expPad.Bottom - miniPad.Bottom) * miniExpandEased;

        var targetW = MathF.Round(miniWinW + (fullWinW - miniWinW) * miniExpandEased);
        var targetH = MathF.Round(miniWinH + (fullWinH - miniWinH) * miniExpandEased);
        var localCenter = ComputeMiniLocalCenter(miniExpandEased, targetW, targetH, uiScale, miniAnchoredRight);

        miniFrameDiscSize = miniDiscSize + (expandedDiscSize - miniDiscSize) * miniExpandEased;
        miniFrameLocalCenter = localCenter;

        var animating = miniExpandProgress > 0.001f && miniExpandProgress < 0.999f;
        var progressChanged = MathF.Abs(miniExpandProgress - prevProgress) > 0.0001f;
        var rawTargetPos = new Vector2(
            MathF.Round(miniAnchorCenter.X - localCenter.X),
            MathF.Round(miniAnchorCenter.Y - localCenter.Y));
        var visibleW = miniDiscSize + (fullCardWidth - miniDiscSize) * miniExpandEased;
        var visibleH = miniDiscSize + (fullCardHeight - miniDiscSize) * miniExpandEased;
        var targetPos = ClampCardWindowPosToViewport(
            rawTargetPos,
            visibleW,
            visibleH,
            framePadLeft,
            framePadTop);

        if (applySize || animating || progressChanged || draggedThisFrame || miniExpandProgress <= 0.001f)
        {
            ImGui.SetNextWindowSize(new Vector2(targetW, targetH), ImGuiCond.Always);
            ImGui.SetNextWindowPos(targetPos, ImGuiCond.Always);
            applySize = false;
        }
    }

    private static Vector2 ClampCardWindowPosToViewport(
        Vector2 windowPos,
        float cardWidth,
        float cardHeight,
        float padLeft,
        float padTop)
    {
        var vp = ImGui.GetMainViewport();
        if (vp.WorkSize.X <= 1f || vp.WorkSize.Y <= 1f)
        {
            return windowPos;
        }

        var minCardX = vp.WorkPos.X;
        var maxCardX = MathF.Max(minCardX, vp.WorkPos.X + vp.WorkSize.X - cardWidth);
        var minCardY = vp.WorkPos.Y;
        var maxCardY = MathF.Max(minCardY, vp.WorkPos.Y + vp.WorkSize.Y - cardHeight);
        var clampedCardX = Math.Clamp(windowPos.X + padLeft, minCardX, maxCardX);
        var clampedCardY = Math.Clamp(windowPos.Y + padTop, minCardY, maxCardY);
        return new Vector2(MathF.Round(clampedCardX - padLeft), MathF.Round(clampedCardY - padTop));
    }

    private static Vector2 ClampMiniAnchorToViewport(Vector2 anchorCenter, float discRadius)
    {
        var vp = ImGui.GetMainViewport();
        if (vp.WorkSize.X <= 1f || vp.WorkSize.Y <= 1f)
        {
            return anchorCenter;
        }

        var minX = vp.WorkPos.X + discRadius;
        var maxX = MathF.Max(minX, vp.WorkPos.X + vp.WorkSize.X - discRadius);
        var minY = vp.WorkPos.Y + discRadius;
        var maxY = MathF.Max(minY, vp.WorkPos.Y + vp.WorkSize.Y - discRadius);
        return new Vector2(Math.Clamp(anchorCenter.X, minX, maxX), Math.Clamp(anchorCenter.Y, minY, maxY));
    }

    private void PersistWindowSize()
    {
        if (IsMiniMode && miniAnchorInitialized && miniExpandProgress >= 0.995f && pendingWindowDrag == Vector2.Zero)
        {
            // Keep center anchor synced if user moved/resized the fully expanded window via ImGui chrome.
            var curScale = plugin.LayoutScale;
            var curPos = ImGui.GetWindowPos();
            var curSize = ImGui.GetWindowSize();
            var localCenter = ComputeMiniLocalCenter(1f, curSize.X, curSize.Y, curScale, miniAnchoredRight);
            miniAnchorCenter = curPos + localCenter;
        }

        if (applySize
            || cardResizeDragging
            || plugin.Config.OverlayLocked
            || (IsMiniMode && miniExpandProgress < 0.995f)
            || !ImGui.IsMouseReleased(ImGuiMouseButton.Left))
        {
            return;
        }

        var uiScale = MathF.Max(plugin.LayoutScale, 0.01f);
        var expPad = GetExpandedOverflow(uiScale, plugin.Config.ThemeStyle, IsMiniMode && miniAnchoredRight);
        var logical = (ImGui.GetWindowSize() - new Vector2(expPad.Left + expPad.Right, expPad.Top + expPad.Bottom)) / uiScale;
        var width = Math.Clamp((int)MathF.Round(logical.X), 400, 900);
        var height = Math.Clamp((int)MathF.Round(logical.Y), 110, 220);
        if (MathF.Abs(logical.X - width) > 2f || MathF.Abs(logical.Y - height) > 2f)
        {
            applySize = true;
        }

        if (Math.Abs(plugin.Config.WindowWidth - width) < 2 && Math.Abs(plugin.Config.WindowHeight - height) < 2)
        {
            return;
        }

        plugin.Config.WindowWidth = width;
        plugin.Config.WindowHeight = height;
        plugin.SaveConfig();
    }

    private void DrawOverlay()
    {
        lastDrawnFrame = ImGui.GetFrameCount();
        var atlasVersion = plugin.FontManager.AtlasVersion;
        if (atlasVersion != lastObservedAtlasVersion)
        {
            lastObservedAtlasVersion = atlasVersion;
            lyricDisplay.InvalidateWrap();
            prewarmRequested = true;
        }

        if (prewarmRequested && !cardResizeDragging && !plugin.FontManager.HasPendingRebuild)
        {
            prewarmRequested = false;
            PrewarmLayoutFonts();
        }

        var state = plugin.Current;
        ImGui.SetWindowFontScale(plugin.Config.FontSource == OverlayFontSource.GameAxis
            ? 1f / MathF.Max(ImGuiHelpers.GlobalScale, 0.01f)
            : 1f);
        if (plugin.PlaylistOpen && !state.HasSession)
        {
            plugin.ClosePlaylistPanel();
        }

        var winPos = ImGui.GetCursorScreenPos();
        var winSize = ImGui.GetContentRegionAvail();
        var cardPos = winPos + new Vector2(framePadLeft, framePadTop);
        var cardSize = winSize - new Vector2(framePadLeft + framePadRight, framePadTop + framePadBottom);
        var minCardSize = IsMiniMode ? 16f : 40f;
        if (cardSize.X < minCardSize || cardSize.Y < minCardSize)
        {
            return;
        }

        lastCardPos = cardPos;
        lastCardSize = cardSize;

        var scale = plugin.LayoutScale;
        var deltaTime = Math.Clamp(ImGui.GetIO().DeltaTime, 0f, 0.05f);
        frameNowTime = ImGui.GetTime();
        clock.Time = frameNowTimeF = (float)frameNowTime;
        frameViewportHeight = ImGui.GetMainViewport().Size.Y;
        icons.ViewportHeight = textRenderer.ViewportHeight = frameViewportHeight;
        textRenderer.FrameTime = frameNowTime;
        progressBar.Sample(state, frameNowTime);
        var isMini = IsMiniMode;

        // Track standby <-> connected state transitions to fire the bespoke skin awakening choreography.
        if (!hasObservedSessionState)
        {
            hasObservedSessionState = true;
            prevHasSessionState = state.HasSession;
            if (!state.HasSession)
            {
                hasRenderedStandbyFrame = true;
            }
        }
        else if (state.HasSession != prevHasSessionState)
        {
            if (state.HasSession && hasRenderedStandbyFrame)
            {
                connectionPreviewMode = false;
                connectionAnimActive = true;
                connectionAnimProgress = 0f;
                modernHoverProgress = 0f;
                modernCoverVelocity = ModernCoverSpinSpeed * 2.8f;
                vinylTrackWave = 1f;
            }
            else if (!state.HasSession)
            {
                hasRenderedStandbyFrame = true;
                connectionAnimActive = false;
                connectionPreviewMode = false;
                connectionAnimProgress = 1f;
            }

            prevHasSessionState = state.HasSession;
        }

        if (!state.HasSession)
        {
            progressBar.CancelDrag();
            volumeSlider.CancelDrag();
            hasRenderedStandbyFrame = true;
            var standbyCopy = GetModernCopy(state);
            outgoingStandbyTitle = standbyCopy.Title;
            outgoingStandbySubtitle = standbyCopy.Subtitle;
        }

        if (connectionAnimActive)
        {
            connectionAnimProgress = Math.Clamp(
                connectionAnimProgress + deltaTime / ConnectionTransitionEffects.DurationSeconds,
                0f,
                1f);
            if (connectionAnimProgress >= 1f)
            {
                connectionAnimActive = false;
                connectionPreviewMode = false;
            }
        }

        var mouse = ImGui.GetIO().MousePos;
        var cardEnd = cardPos + cardSize;
        var rawHovered = mouse.X >= cardPos.X && mouse.X <= cardEnd.X
            && mouse.Y >= cardPos.Y && mouse.Y <= cardEnd.Y;
        if (progressBar.Dragging || volumeSlider.Dragging || cardResizeDragging)
        {
            rawHovered = true;
        }

        // Strict standby rule: when no media session is detected, never transition into
        // the hover control bar (even when the mouse hovers the card). During the awakening
        // reveal, wait until the vinyl flip & title bloom finish (t >= 0.62) before allowing
        // hover controls to emerge so the choreography plays cleanly.
        var allowControlsHover = state.HasSession && (!connectionAnimActive || connectionAnimProgress >= 0.62f);

        bool hovered;
        float hoverSmooth;

        if (isMini)
        {
            hovered = allowControlsHover && miniHoveredFrame;
            hoverSmooth = state.HasSession ? miniExpandEased : 0f;
        }
        else
        {
            hovered = allowControlsHover && rawHovered;
            miniExpandProgress = 1f;
            miniExpandEased = 1f;
            miniHoverAccumulator = 0f;
            if (hovered && modernHoverProgress < 1f)
            {
                modernHoverEntering = true;
            }
            else if (!hovered && modernHoverProgress > 0f)
            {
                modernHoverEntering = false;
            }

            var hoverStep = deltaTime / (hovered ? ModernHoverInSeconds : ModernHoverOutSeconds);
            modernHoverProgress = Math.Clamp(
                modernHoverProgress + (hovered ? 1f : -1f) * hoverStep,
                0f,
                1f);
            hoverSmooth = SmoothStep(modernHoverProgress);
        }

        var isPlayingNow = state.HasSession && state.IsPlaying;
        if (!lastKnownPlayingInit)
        {
            lastKnownPlayingInit = true;
            lastKnownPlaying = isPlayingNow;
            iconButtons.UpdatePlayPause(isPlayingNow, deltaTime, snap: true);
        }
        else if (isPlayingNow != lastKnownPlaying)
        {
            lastKnownPlaying = isPlayingNow;
            vinylTogglePulse = 1f;
        }

        iconButtons.UpdatePlayPause(isPlayingNow, deltaTime);
        clock.Activity = eqActivityAnim = ExpApproach(eqActivityAnim, isPlayingNow ? 1f : 0f, 9f, deltaTime);
        vinylTogglePulse = MathF.Max(0f, vinylTogglePulse - deltaTime * 2.8f);
        vinylTrackWave = MathF.Max(0f, vinylTrackWave - deltaTime * 2.2f);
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
            lastKnownLocked = plugin.Config.OverlayLocked;
        }
        else if (plugin.Config.OverlayLocked != lastKnownLocked)
        {
            lastKnownLocked = plugin.Config.OverlayLocked;
            lockPopAnim = 0f;
        }

        if (lockPopAnim < 1f)
        {
            lockPopAnim = Math.Clamp(lockPopAnim + deltaTime / 0.22f, 0f, 1f);
        }

        progressBar.UpdateVisualProgress(state, deltaTime);

        var drawList = ImGui.GetWindowDrawList();
        var surfaceAlpha = isMini ? SmoothStep(SubProgress(miniExpandProgress, 0.05f, 0.85f)) : 1f;
        if (IsGpt && surfaceAlpha > 0.01f)
        {
            var chibiReveal = isMini ? SmoothStep(SubProgress(miniExpandProgress, 0.25f, 1.0f)) : 1f;
            if (chibiReveal > 0.01f)
            {
                drawList.PushClipRectFullScreen();
                try
                {
                    plugin.GptAssets.DrawMainChibiBack(
                        drawList,
                        cardPos,
                        cardSize,
                        scale,
                        surfaceAlpha * chibiReveal,
                        frameNowTimeF,
                        hoverSmooth,
                        eqActivityAnim,
                        mirrored: isMini && miniAnchoredRight);
                }
                finally
                {
                    drawList.PopClipRect();
                }
            }
        }

        if (surfaceAlpha > 0.01f)
        {
            var surfaceStart = drawList.VtxBuffer.Size;
            DrawSurface(cardPos, cardSize, state, scale, deltaTime, hoverSmooth);
            if (surfaceAlpha < 0.999f)
            {
                ApplyLayerAlpha(drawList, surfaceStart, surfaceAlpha);
            }
        }

        // Theme-matched awakening light sweep / tide surge across the card surface
        if (connectionAnimActive && surfaceAlpha > 0.05f)
        {
            var previewCenterX = isMini
                ? (miniAnchorInitialized ? miniAnchorCenter.X : lastWindowPos.X + miniFrameLocalCenter.X)
                : cardPos.X + ModernCoverLeft * scale + ModernCoverSize * 0.5f * scale;
            var previewCenterY = isMini
                ? (miniAnchorInitialized ? miniAnchorCenter.Y : lastWindowPos.Y + miniFrameLocalCenter.Y)
                : cardPos.Y + ModernCoverTop * scale + MathF.Max(0f, cardSize.Y - 110f * scale) * 0.48f + ModernCoverSize * 0.5f * scale;
            ConnectionTransitionEffects.DrawCardAwakeningSweep(
                drawList,
                plugin.Config.ThemeStyle,
                cardPos,
                cardSize,
                new Vector2(previewCenterX, previewCenterY),
                scale,
                connectionAnimProgress,
                AccentColor,
                modernSurfaceTint,
                IsDark);
        }

        var coverRect = DrawCover(cardPos, cardSize, state, scale, deltaTime, hoverSmooth, isMini);

        // Theme-matched vinyl awakening burst (stars, bubbles, spark corona, acoustic rings)
        if (connectionAnimActive)
        {
            drawList.PushClipRectFullScreen();
            try
            {
                ConnectionTransitionEffects.DrawVinylAwakeningBurst(
                    drawList,
                    plugin.Config.ThemeStyle,
                    coverRect.Pos + coverRect.Size * 0.5f,
                    coverRect.Size.X * 0.5f,
                    scale,
                    connectionAnimProgress,
                    AccentColor);
            }
            finally
            {
                drawList.PopClipRect();
            }
        }

        if (!isMini)
        {
            // Staged lift-out -> settle-in choreography:
            // Idle text glides gently up and exits cleanly over [0.00 .. 0.44] at its
            // constant native font size (zero mid-flight size snap or cache-miss flash),
            // before the pre-warmed hover header emerges over [0.34 .. 0.94].
            var idleFade = 1f - SubProgress(modernHoverProgress, 0.0f, 0.44f);
            if (idleFade > 0.002f)
            {
                var idleMorph = EaseOutCubic(SubProgress(modernHoverProgress, 0.0f, 0.48f));
                var idleAlpha = SmoothStep(idleFade);
                var idleStart = drawList.VtxBuffer.Size;
                lyricDisplay.DrawIdle(cardPos, cardSize, state, scale, deltaTime, idleMorph, GetModernCopy(state),
                    lastDrawnFrame, lastObservedAtlasVersion, connectionAnimActive, connectionAnimProgress,
                    outgoingStandbyTitle, outgoingStandbySubtitle);
                ApplyLayerAlpha(drawList, idleStart, idleAlpha);
            }
        }

        if (state.HasSession && modernHoverProgress > (isMini ? 0.22f : 0.14f))
        {
            var controlsReveal = isMini ? SmoothStep(SubProgress(modernHoverProgress, 0.22f, 1.0f)) : modernHoverProgress;
            drawList.PushClipRect(cardPos, cardEnd, true);
            try
            {
                DrawControls(
                    cardPos,
                    cardSize,
                    state,
                    scale,
                    interactive: (hovered || progressBar.Dragging || volumeSlider.Dragging) && (!isMini || miniExpandProgress > 0.65f),
                    deltaTime,
                    controlsReveal,
                    modernHoverEntering,
                    mirrored: isMini && miniAnchoredRight,
                    smoothNoOvershoot: isMini,
                    coverHitPos: coverRect.Pos,
                    coverHitSize: coverRect.Size);
            }
            finally
            {
                drawList.PopClipRect();
            }
        }
        else if (!state.HasSession)
        {
            // In standby mode, allow dragging the card body to move the overlay when unlocked
            // (the vinyl button itself handles click-to-launch vs drag separately in DrawCover).
            if (!isMini)
            {
                var dragLeft = coverRect.Pos.X + coverRect.Size.X + 4f * scale;
                var resizeReserve = plugin.Config.OverlayLocked ? 0f : 22f * scale;
                var dragW = cardEnd.X - resizeReserve - dragLeft;
                if (dragW > 12f * scale)
                {
                    DrawDragRegion(new Vector2(dragLeft, cardPos.Y), new Vector2(dragW, cardSize.Y), "##StandbyBodyDrag");
                }

                if (!plugin.Config.QuickLaunchEnabled)
                {
                    DrawDragRegion(coverRect.Pos, coverRect.Size, "##StandbyVinylDrag");
                }
            }
            else if (!plugin.Config.QuickLaunchEnabled)
            {
                DrawDragRegion(coverRect.Pos, coverRect.Size, "##MiniVinylDrag");
            }
        }
        else if (isMini)
        {
            // Allow dragging the collapsed mini vinyl disc freely when unlocked.
            DrawDragRegion(coverRect.Pos, coverRect.Size, "##MiniVinylDrag");
        }

        if (IsGeminiAnime)
        {
            drawList.PushClipRectFullScreen();
            try
            {
                DrawGeminiBreakoutOrnaments(
                    drawList,
                    cardPos,
                    cardSize,
                    coverRect.Pos + coverRect.Size * 0.5f,
                    coverRect.Size.X,
                    scale,
                    surfaceAlpha,
                    isMini,
                    mirrored: isMini && miniAnchoredRight,
                    playing: isPlayingNow);
            }
            finally
            {
                drawList.PopClipRect();
            }
        }
        else if (IsDeepSeekWhale)
        {
            drawList.PushClipRectFullScreen();
            try
            {
                DrawDeepSeekBreakoutOrnaments(
                    drawList,
                    cardPos,
                    cardSize,
                    coverRect.Pos + coverRect.Size * 0.5f,
                    coverRect.Size.X,
                    scale,
                    surfaceAlpha,
                    isMini,
                    mirrored: isMini && miniAnchoredRight,
                    playing: isPlayingNow);
            }
            finally
            {
                drawList.PopClipRect();
            }
        }
        else if (IsClaude)
        {
            drawList.PushClipRectFullScreen();
            try
            {
                DrawClaudeBreakoutOrnaments(
                    drawList,
                    cardPos,
                    cardSize,
                    coverRect.Pos + coverRect.Size * 0.5f,
                    coverRect.Size.X,
                    scale,
                    surfaceAlpha,
                    isMini,
                    mirrored: isMini && miniAnchoredRight,
                    playing: isPlayingNow);
            }
            finally
            {
                drawList.PopClipRect();
            }
        }
        else if (IsGpt)
        {
            DrawGptBreakoutOrnaments(
                drawList,
                cardPos,
                cardSize,
                coverRect.Pos + coverRect.Size * 0.5f,
                coverRect.Size.X,
                scale,
                surfaceAlpha,
                isMini,
                mirrored: isMini && miniAnchoredRight,
                playing: isPlayingNow);
        }
        else if (IsJokebear)
        {
            DrawJokebearBreakoutOrnaments(
                drawList,
                cardPos,
                cardSize,
                coverRect.Pos + coverRect.Size * 0.5f,
                coverRect.Size.X,
                scale,
                surfaceAlpha,
                isMini,
                mirrored: isMini && miniAnchoredRight);
        }

        if (!string.IsNullOrWhiteSpace(state.Error)
            && state.Error.StartsWith("刷新失败", StringComparison.Ordinal)
            && ImGui.IsWindowHovered()
            && !ImGui.IsAnyItemHovered()
            && ImGui.IsMouseHoveringRect(cardPos, cardEnd))
        {
            SetPaddedTooltip(plugin.Config, state.Error);
        }

        var gripAlpha = (!plugin.Config.OverlayLocked && (!IsMiniMode || miniExpandProgress >= 0.98f)) ? 1f : 0f;
        if (gripAlpha > 0.01f)
        {
            DrawScaleLockedResizeGrip(cardPos, cardSize, scale, gripAlpha);
        }
        else if (cardResizeDragging)
        {
            cardResizeDragging = false;
        }
    }

    private void DrawScaleLockedResizeGrip(Vector2 cardPos, Vector2 cardSize, float scale, float visibilityAlpha)
    {
        var hitSize = 18f * scale;
        var cardEnd = cardPos + cardSize;
        var hitPos = cardEnd - new Vector2(hitSize, hitSize);

        ImGui.SetCursorScreenPos(hitPos);
        ImGui.InvisibleButton("##CardResizeGrip", new Vector2(hitSize, hitSize));
        var hovered = ImGui.IsItemHovered();
        var active = ImGui.IsItemActive();

        if (ImGui.IsItemActivated())
        {
            cardResizeDragging = true;
            cardResizeStartMouse = ImGui.GetIO().MousePos;
            cardResizeStartWidth = plugin.Config.WindowWidth;
            cardResizeStartHeight = plugin.Config.WindowHeight;
        }

        if (cardResizeDragging)
        {
            if (!ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                cardResizeDragging = false;
                prewarmRequested = true;
                plugin.SaveConfig();
            }
            else
            {
                var invScale = 1f / MathF.Max(scale, 0.01f);
                var delta = (ImGui.GetIO().MousePos - cardResizeStartMouse) * invScale;
                var nextW = Math.Clamp(cardResizeStartWidth + (int)MathF.Round(delta.X), 400, 900);
                var nextH = Math.Clamp(cardResizeStartHeight + (int)MathF.Round(delta.Y), 110, 220);
                if (nextW != plugin.Config.WindowWidth || nextH != plugin.Config.WindowHeight)
                {
                    plugin.Config.WindowWidth = nextW;
                    plugin.Config.WindowHeight = nextH;
                    applySize = true;
                }
            }
        }

        if (hovered || active || cardResizeDragging)
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeNwse);
            if (!cardResizeDragging)
            {
                SetPaddedTooltip(plugin.Config, "拖动调整悬浮窗大小");
            }
        }

        var draw = ImGui.GetWindowDrawList();
        var hot = hovered || active || cardResizeDragging;
        var accent = AccentColor;
        var alpha = (hot ? 0.96f : 0.62f) * visibilityAlpha;

        if (IsGpt)
        {
            // Crisp obsidian-backed forged-silver resize bevel at the bottom-right corner
            // so it stays unmistakably visible and draggable even beside the right-corner chibi.
            var corner = cardEnd - new Vector2(3.0f * scale, 3.0f * scale);
            var badgeBg = ImGui.GetColorU32(new Vector4(
                GptSkinAssets.ObsidianGlass.X,
                GptSkinAssets.ObsidianGlass.Y,
                GptSkinAssets.ObsidianGlass.Z,
                (hot ? 0.92f : 0.72f) * visibilityAlpha));
            draw.AddTriangleFilled(
                new Vector2(corner.X - 13.5f * scale, corner.Y + 1f * scale),
                new Vector2(corner.X + 1f * scale, corner.Y - 13.5f * scale),
                new Vector2(corner.X + 1f * scale, corner.Y + 1f * scale),
                badgeBg);

            var lineCol = ImGui.GetColorU32(new Vector4(
                GptSkinAssets.MirrorSilver.X,
                GptSkinAssets.MirrorSilver.Y,
                GptSkinAssets.MirrorSilver.Z,
                alpha));
            if (hot)
            {
                draw.AddCircleFilled(
                    corner - new Vector2(4.5f * scale, 4.5f * scale),
                    9.5f * scale,
                    ImGui.GetColorU32(new Vector4(GptSkinAssets.IceAstralGlow.X, GptSkinAssets.IceAstralGlow.Y, GptSkinAssets.IceAstralGlow.Z, 0.28f * visibilityAlpha)),
                    16);
            }

            // Crisp corner bracket + dual diagonal grip ticks aligned with the bottom-right chamfer
            var s1 = 10.5f * scale;
            var s2 = 6.0f * scale;
            draw.AddLine(new Vector2(corner.X - s1, corner.Y), new Vector2(corner.X, corner.Y - s1), lineCol, 1.60f * scale);
            draw.AddLine(new Vector2(corner.X - s2, corner.Y), new Vector2(corner.X, corner.Y - s2), lineCol, 1.45f * scale);
            GptSkinAssets.DrawCrystalDiamond(
                draw,
                corner - new Vector2(1.4f * scale, 1.4f * scale),
                2.0f * scale,
                ImGui.GetColorU32(new Vector4(GptSkinAssets.IceAstralGlow.X, GptSkinAssets.IceAstralGlow.Y, GptSkinAssets.IceAstralGlow.Z, alpha)));
        }
        else
        {
            var corner = cardEnd - new Vector2(3f * scale, 3f * scale);
            var gripSize = 11f * scale;
            draw.AddTriangleFilled(
                new Vector2(corner.X, corner.Y - gripSize),
                corner,
                new Vector2(corner.X - gripSize, corner.Y),
                ImGui.GetColorU32(new Vector4(accent.X, accent.Y, accent.Z, alpha)));
        }
    }

    private void DrawGeminiBreakoutOrnaments(
        ImDrawListPtr draw,
        Vector2 cardPos,
        Vector2 cardSize,
        Vector2 vinylCenter,
        float vinylDiameter,
        float scale,
        float surfaceAlpha,
        bool isMini,
        bool mirrored,
        bool playing)
    {
        var time = frameNowTimeF;

        // 1. Sleek Y2K "✦ GEMINI" pill badge straddling the top border of the expanded card
        if (surfaceAlpha > 0.02f)
        {
            var badgeX = mirrored
                ? cardPos.X + cardSize.X - 114f * scale
                : cardPos.X + 114f * scale;
            GeminiSkinAssets.DrawTopBadgePill(
                draw,
                new Vector2(badgeX, cardPos.Y),
                scale,
                surfaceAlpha,
                time,
                playing,
                "GEMINI");
        }

        // 2. Full-body Q-version Gemini chibi breaking out of the outer edge (opposite the vinyl)
        var chibiReveal = isMini ? SmoothStep(SubProgress(miniExpandProgress, 0.35f, 1.0f)) : 1f;
        if (chibiReveal > 0.01f)
        {
            var popScale = isMini ? (0.86f + 0.14f * EaseOutCubic(chibiReveal)) : 1f;
            var chibiH = Math.Clamp(cardSize.Y + 24f * scale, 134f * scale, 178f * scale) * popScale;
            var bobY = -MathF.Abs(MathF.Sin(time * 3.0f)) * 2.8f * scale * eqActivityAnim;
            var sway = MathF.Sin(time * 1.5f) * 0.022f * eqActivityAnim;
            var slideOffset = isMini ? (1f - EaseOutCubic(chibiReveal)) * 12f * scale : 0f;

            var chibiX = mirrored
                ? cardPos.X - 8f * scale - slideOffset
                : cardPos.X + cardSize.X + 8f * scale + slideOffset;
            var chibiY = cardPos.Y + cardSize.Y - chibiH * 0.47f + 4f * scale + bobY;

            plugin.SkinAssets.TryDrawChibiFull(
                draw,
                new Vector2(chibiX, chibiY),
                chibiH,
                chibiReveal,
                flipHorizontal: mirrored,
                tiltRadians: mirrored ? -sway : sway);

            // Subtle twinkling floating starlight accents near her hair/ears
            var twinkleA = 0.65f + 0.35f * MathF.Sin(time * 3.4f);
            var starDir = mirrored ? -1f : 1f;
            GeminiSkinAssets.DrawFourPointStar(
                draw,
                new Vector2(chibiX + starDir * 36f * scale, cardPos.Y - 6f * scale + bobY * 0.6f),
                (5.2f + twinkleA * 1.6f) * scale,
                ImGui.GetColorU32(new Vector4(1f, 0.99f, 1f, 0.96f * chibiReveal)),
                ImGui.GetColorU32(new Vector4(GeminiSkinAssets.StarGold.X, GeminiSkinAssets.StarGold.Y, GeminiSkinAssets.StarGold.Z, 0.95f * chibiReveal)),
                1.0f * scale);
            GeminiSkinAssets.DrawFourPointStar(
                draw,
                new Vector2(chibiX + starDir * 44f * scale, cardPos.Y + 12f * scale - bobY * 0.4f),
                (3.4f + (1f - twinkleA) * 1.2f) * scale,
                ImGui.GetColorU32(new Vector4(GeminiSkinAssets.LilacPink.X, GeminiSkinAssets.LilacPink.Y, GeminiSkinAssets.LilacPink.Z, 0.92f * chibiReveal)),
                null,
                0f);
        }

        // 3. Mini Mode collapsed peeking chibi perched adorably right on top of the spinning vinyl
        if (isMini)
        {
            var peekAlpha = 1f - SmoothStep(SubProgress(miniExpandProgress, 0.0f, 0.42f));
            if (peekAlpha > 0.01f)
            {
                var peekScale = 0.88f + 0.12f * peekAlpha;
                var peekW = Math.Clamp(vinylDiameter * 0.78f, 48f * scale, 128f * scale) * peekScale;
                var bob = -MathF.Abs(MathF.Sin(time * 2.8f)) * 1.8f * scale * eqActivityAnim;
                var sway = MathF.Sin(time * 1.4f) * 0.025f * eqActivityAnim;
                var peekBottom = new Vector2(
                    vinylCenter.X,
                    vinylCenter.Y - vinylDiameter * 0.42f + 2f * scale + bob);
                plugin.SkinAssets.TryDrawChibiPeek(draw, peekBottom, peekW, peekAlpha, flipHorizontal: false, tiltRadians: sway);
            }
        }
    }

    private void DrawDeepSeekBreakoutOrnaments(
        ImDrawListPtr draw,
        Vector2 cardPos,
        Vector2 cardSize,
        Vector2 vinylCenter,
        float vinylDiameter,
        float scale,
        float surfaceAlpha,
        bool isMini,
        bool mirrored,
        bool playing)
    {
        var time = frameNowTimeF;

        // 1. Sleek frosted ocean-glass "DEEPSEEK" pill badge straddling the top roof opposite the lounging Whale-chan
        if (surfaceAlpha > 0.02f)
        {
            var badgeX = mirrored
                ? cardPos.X + cardSize.X - 114f * scale
                : cardPos.X + 114f * scale;
            DeepSeekSkinAssets.DrawOceanBadgePill(
                draw,
                new Vector2(badgeX, cardPos.Y),
                scale,
                surfaceAlpha,
                time,
                playing,
                "DEEPSEEK");
        }

        // 2. Rooftop cozy lounging Whale-chan + DeepSeek baby whale resting right on top of the aquarium roof
        var loungeReveal = isMini ? SmoothStep(SubProgress(miniExpandProgress, 0.35f, 1.0f)) : 1f;
        if (loungeReveal > 0.01f)
        {
            var popScale = isMini ? (0.86f + 0.14f * EaseOutCubic(loungeReveal)) : 1f;
            var loungeW = Math.Clamp(cardSize.X * 0.22f, 90f * scale, 102f * scale) * popScale;
            var bobY = -MathF.Abs(MathF.Sin(time * 2.3f)) * 1.8f * scale * eqActivityAnim;
            var slideY = isMini ? (1f - EaseOutCubic(loungeReveal)) * 10f * scale : 0f;

            var loungeX = mirrored
                ? cardPos.X + 76f * scale
                : cardPos.X + cardSize.X - 78f * scale;
            var loungeBottom = new Vector2(loungeX, cardPos.Y + 7f * scale + bobY + slideY);

            plugin.DeepSeekAssets.TryDrawLoungingChibi(
                draw,
                loungeBottom,
                loungeW,
                loungeReveal,
                flipHorizontal: mirrored);

            // 2 delicate floating glossy ocean bubbles drifting softly beside her
            var sideDir = mirrored ? -1f : 1f;
            var bCycle1 = (time * 0.35f) % 1f;
            var bCycle2 = (time * 0.28f + 0.52f) % 1f;
            DeepSeekSkinAssets.DrawOceanBubble(
                draw,
                new Vector2(loungeX + sideDir * 52f * scale, cardPos.Y - 12f * scale - bCycle1 * 28f * scale),
                4.0f * scale,
                MathF.Sin(bCycle1 * MathF.PI) * 0.90f * loungeReveal);
            DeepSeekSkinAssets.DrawOceanBubble(
                draw,
                new Vector2(loungeX + sideDir * 60f * scale, cardPos.Y - 4f * scale - bCycle2 * 22f * scale),
                2.6f * scale,
                MathF.Sin(bCycle2 * MathF.PI) * 0.85f * loungeReveal);
        }

        // 3. Mini Mode collapsed sitting Whale-chan cradling baby whale riding on the upper curve of the spinning ocean vinyl orb
        if (isMini)
        {
            var sitAlpha = 1f - SmoothStep(SubProgress(miniExpandProgress, 0.0f, 0.42f));
            if (sitAlpha > 0.01f)
            {
                var sitScale = 0.88f + 0.12f * sitAlpha;
                var sitH = Math.Clamp(vinylDiameter * 0.90f, 68f * scale, 148f * scale) * sitScale;
                var bob = -MathF.Abs(MathF.Sin(time * 2.4f)) * 2.2f * scale * eqActivityAnim;
                var sway = MathF.Sin(time * 1.25f) * 0.024f * eqActivityAnim;
                var sitCenter = new Vector2(
                    vinylCenter.X + vinylDiameter * 0.12f,
                    vinylCenter.Y - vinylDiameter * 0.44f - sitH * 0.24f + bob);
                plugin.DeepSeekAssets.TryDrawSittingChibi(draw, sitCenter, sitH, sitAlpha, flipHorizontal: false, tiltRadians: sway);
            }
        }
    }

    private void DrawClaudeBreakoutOrnaments(
        ImDrawListPtr draw,
        Vector2 cardPos,
        Vector2 cardSize,
        Vector2 vinylCenter,
        float vinylDiameter,
        float scale,
        float surfaceAlpha,
        bool isMini,
        bool mirrored,
        bool playing)
    {
        var time = frameNowTimeF;

        // 1. Black satin "CLAUDE" pill with gold piping straddling the roof
        if (surfaceAlpha > 0.02f)
        {
            var badgeX = mirrored
                ? cardPos.X + cardSize.X - 114f * scale
                : cardPos.X + 114f * scale;
            ClaudeSkinAssets.DrawBadgePill(draw, new Vector2(badgeX, cardPos.Y), scale, surfaceAlpha, time, playing, "CLAUDE");
        }

        // 2. The young lady lying on the roof reading her book, page-turn bob synced to playback
        var loungeReveal = isMini ? SmoothStep(SubProgress(miniExpandProgress, 0.35f, 1.0f)) : 1f;
        if (loungeReveal > 0.01f)
        {
            var popScale = isMini ? (0.86f + 0.14f * EaseOutCubic(loungeReveal)) : 1f;
            var loungeW = Math.Clamp(cardSize.X * 0.23f, 94f * scale, 108f * scale) * popScale;
            var bobY = -MathF.Abs(MathF.Sin(time * 1.9f)) * 1.4f * scale * eqActivityAnim;
            var slideY = isMini ? (1f - EaseOutCubic(loungeReveal)) * 10f * scale : 0f;
            var loungeX = mirrored
                ? cardPos.X + 80f * scale
                : cardPos.X + cardSize.X - 82f * scale;
            var loungeBottom = new Vector2(loungeX, cardPos.Y + 8f * scale + bobY + slideY);
            plugin.ClaudeAssets.TryDrawLoungingChibi(draw, loungeBottom, loungeW, loungeReveal, flipHorizontal: mirrored);

            // Two little flower sparks drifting up beside her like tea steam
            var sideDir = mirrored ? -1f : 1f;
            var c1 = (time * 0.30f) % 1f;
            var c2 = (time * 0.24f + 0.5f) % 1f;
            ClaudeSkinAssets.DrawSpark(
                draw,
                new Vector2(loungeX + sideDir * 58f * scale + MathF.Sin(time * 1.7f) * 3f * scale, cardPos.Y - 10f * scale - c1 * 26f * scale),
                4.4f * scale,
                time * 0.9f,
                ImGui.GetColorU32(new Vector4(ClaudeSkinAssets.Coral.X, ClaudeSkinAssets.Coral.Y, ClaudeSkinAssets.Coral.Z, MathF.Sin(c1 * MathF.PI) * 0.90f * loungeReveal)),
                0.30f,
                ImGui.GetColorU32(new Vector4(ClaudeSkinAssets.Gold.X, ClaudeSkinAssets.Gold.Y, ClaudeSkinAssets.Gold.Z, MathF.Sin(c1 * MathF.PI) * 0.90f * loungeReveal)));
            draw.AddCircleFilled(
                new Vector2(loungeX + sideDir * 66f * scale, cardPos.Y - 2f * scale - c2 * 20f * scale),
                1.8f * scale,
                ImGui.GetColorU32(new Vector4(ClaudeSkinAssets.Gold.X, ClaudeSkinAssets.Gold.Y, ClaudeSkinAssets.Gold.Z, MathF.Sin(c2 * MathF.PI) * 0.85f * loungeReveal)),
                10);
        }

        // 3. Mini mode: she sits on top of the spinning record sipping tea
        if (isMini)
        {
            var sitAlpha = 1f - SmoothStep(SubProgress(miniExpandProgress, 0.0f, 0.42f));
            if (sitAlpha > 0.01f)
            {
                var sitScale = 0.88f + 0.12f * sitAlpha;
                var sitH = Math.Clamp(vinylDiameter * 0.90f, 68f * scale, 148f * scale) * sitScale;
                var bob = -MathF.Abs(MathF.Sin(time * 2.0f)) * 1.8f * scale * eqActivityAnim;
                var sway = MathF.Sin(time * 1.1f) * 0.02f * eqActivityAnim;
                var sitCenter = new Vector2(
                    vinylCenter.X + vinylDiameter * 0.10f,
                    vinylCenter.Y - vinylDiameter * 0.44f - sitH * 0.24f + bob);
                plugin.ClaudeAssets.TryDrawSittingChibi(draw, sitCenter, sitH, sitAlpha, flipHorizontal: false, tiltRadians: sway);
            }
        }
    }

    private void DrawGptBreakoutOrnaments(
        ImDrawListPtr draw,
        Vector2 cardPos,
        Vector2 cardSize,
        Vector2 vinylCenter,
        float vinylDiameter,
        float scale,
        float surfaceAlpha,
        bool isMini,
        bool mirrored,
        bool playing)
    {
        var time = frameNowTimeF;
        draw.PushClipRectFullScreen();
        try
        {
            // 1. Expanded overlay: winking silver-note chibi GPT hugging the right corner
            //    flush with the bottom silver border (IME-skin style).
            var chibiReveal = isMini ? SmoothStep(SubProgress(miniExpandProgress, 0.25f, 1.0f)) : 1f;
            if (chibiReveal > 0.01f && surfaceAlpha > 0.01f)
            {
                plugin.GptAssets.DrawMainChibiFront(
                    draw,
                    cardPos,
                    cardSize,
                    scale,
                    surfaceAlpha * chibiReveal,
                    time,
                    modernHoverProgress,
                    eqActivityAnim,
                    mirrored);
            }

            // 2. Mini vinyl mode (collapsed): cheerful closed-eye smile chibi GPT cradling her starlight orb.
            if (isMini)
            {
                var sitAlpha = 1f - SmoothStep(SubProgress(miniExpandProgress, 0.0f, 0.42f));
                if (sitAlpha > 0.01f)
                {
                    plugin.GptAssets.DrawMiniChibi(
                        draw,
                        vinylCenter,
                        vinylDiameter,
                        scale,
                        sitAlpha,
                        time,
                        eqActivityAnim);
                }
            }
        }
        finally
        {
            draw.PopClipRect();
        }
    }

    private void DrawJokebearBreakoutOrnaments(
        ImDrawListPtr draw,
        Vector2 cardPos,
        Vector2 cardSize,
        Vector2 vinylCenter,
        float vinylDiameter,
        float scale,
        float surfaceAlpha,
        bool isMini,
        bool mirrored)
    {
        var time = frameNowTimeF;
        draw.PushClipRectFullScreen();
        try
        {
            // Distinct pose per mode:
            // - Lyrics idle mode (not mini, unhovered): Pose 2 (lounging chin-resting bear on roof)
            // - Expanded controls mode (hovered or mini expanded): Pose 1 (headphones vibing bear on right corner)
            // - Mini collapsed mode: Pose 3 (peeking bow bear gripping the top of the sketch vinyl)
            if (isMini)
            {
                var controlsReveal = SmoothStep(SubProgress(miniExpandProgress, 0.28f, 1.0f));
                if (controlsReveal > 0.01f && surfaceAlpha > 0.01f)
                {
                    plugin.JokebearAssets.DrawControlsBear(
                        draw,
                        cardPos,
                        cardSize,
                        scale,
                        surfaceAlpha * controlsReveal,
                        time,
                        eqActivityAnim,
                        mirrored);
                }

                var miniReveal = 1f - SmoothStep(SubProgress(miniExpandProgress, 0.0f, 0.42f));
                if (miniReveal > 0.01f)
                {
                    plugin.JokebearAssets.DrawMiniBear(
                        draw,
                        vinylCenter,
                        vinylDiameter,
                        scale,
                        miniReveal,
                        time,
                        eqActivityAnim);
                }
            }
            else if (surfaceAlpha > 0.01f)
            {
                var hoverBlend = SmoothStep(modernHoverProgress);
                var lyricsAlpha = (1f - hoverBlend) * surfaceAlpha;
                var controlsAlpha = hoverBlend * surfaceAlpha;

                if (lyricsAlpha > 0.01f)
                {
                    plugin.JokebearAssets.DrawLyricsBear(
                        draw,
                        cardPos,
                        cardSize,
                        scale,
                        lyricsAlpha,
                        time,
                        eqActivityAnim,
                        mirrored);
                }

                if (controlsAlpha > 0.01f)
                {
                    plugin.JokebearAssets.DrawControlsBear(
                        draw,
                        cardPos,
                        cardSize,
                        scale,
                        controlsAlpha,
                        time,
                        eqActivityAnim,
                        mirrored);
                }
            }
        }
        finally
        {
            draw.PopClipRect();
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

    private void DrawBackdrop(ImDrawListPtr draw, ISharedImmediateTexture? textureHandle, Vector2 min, Vector2 max, float alpha, float radius)
    {
        if (alpha <= 0.001f || textureHandle is null || max.X <= min.X || max.Y <= min.Y)
        {
            return;
        }

        try
        {
            var texture = textureHandle.GetWrapOrDefault();
            if (texture != null)
            {
                draw.AddImageRounded(
                    texture.Handle,
                    min,
                    max,
                    Vector2.Zero,
                    Vector2.One,
                    ImGui.GetColorU32(new Vector4(1f, 1f, 1f, Math.Clamp(alpha, 0f, 1f))),
                    radius);
            }
        }
        catch
        {
        }
    }

    private void DrawSurface(Vector2 pos, Vector2 size, MediaSnapshot state, float scale, float deltaTime, float hoverEased)
    {
        var config = plugin.Config;
        var radius = config.CornerRadius * scale;
        var draw = ImGui.GetWindowDrawList();
        var end = pos + size;
        var accent = AccentColor;

        var nextBackdrop = config.ShowCoverBackdrop ? (state.BlurredCoverPath ?? string.Empty) : string.Empty;
        if (!string.Equals(nextBackdrop, cachedModernBackdropPath, StringComparison.Ordinal))
        {
            if (cachedModernBackdropExists && cachedModernBackdropTexture is not null)
            {
                prevModernBackdropPath = cachedModernBackdropPath;
                prevModernBackdropTexture = cachedModernBackdropTexture;
                modernBackdropCrossfade = 0f;
            }

            cachedModernBackdropPath = nextBackdrop;
            cachedModernBackdropExists = nextBackdrop.Length > 0 && File.Exists(nextBackdrop);
            cachedModernBackdropTexture = cachedModernBackdropExists
                ? plugin.TextureProvider.GetFromFile(nextBackdrop)
                : null;
        }

        if (modernBackdropCrossfade < 1f)
        {
            modernBackdropCrossfade = Math.Clamp(
                modernBackdropCrossfade + deltaTime / ModernBackdropFadeSeconds,
                0f,
                1f);
            if (modernBackdropCrossfade >= 1f)
            {
                prevModernBackdropPath = string.Empty;
                prevModernBackdropTexture = null;
            }
        }

        var targetTint = state.HasSession && state.CoverAccent.W > 0.05f
            ? state.CoverAccent
            : accent;
        modernSurfaceTint = Vector4.Lerp(modernSurfaceTint, targetTint, 1f - MathF.Exp(-deltaTime * 4.5f));

        var backdropEased = SmoothStep(modernBackdropCrossfade);
        var hasBackdrop = config.ShowCoverBackdrop && (cachedModernBackdropExists || prevModernBackdropTexture is not null);
        var backdropStrength = config.ShowCoverBackdrop
            ? config.CoverBackdropOpacity * Math.Clamp(config.BackgroundOpacity + 0.15f, 0f, 1f)
            : 0f;
        if (backdropStrength > 0.005f)
        {
            if (prevModernBackdropTexture is not null && backdropEased < 0.999f)
            {
                DrawBackdrop(draw, prevModernBackdropTexture, pos, end, backdropStrength * (1f - backdropEased), radius);
            }

            if (cachedModernBackdropTexture is not null)
            {
                DrawBackdrop(draw, cachedModernBackdropTexture, pos, end, backdropStrength * backdropEased, radius);
            }
        }

        var bgOpacity = config.BackgroundOpacity;
        var borderOpacity = config.BorderOpacity;

        if (IsGeminiAnime)
        {
            GeminiSkinAssets.DrawStarlightCardSurface(
                draw,
                pos,
                size,
                radius,
                bgOpacity,
                borderOpacity,
                scale,
                hoverEased,
                frameNowTimeF,
                isPlaylist: false);
            return;
        }

        if (IsClaude)
        {
            ClaudeSkinAssets.DrawTeaPartyCard(
                draw,
                pos,
                size,
                radius,
                bgOpacity,
                borderOpacity,
                scale,
                hoverEased,
                frameNowTimeF,
                eqActivityAnim,
                isPlaylist: false);
            return;
        }

        if (IsJokebear)
        {
            JokebearSkinAssets.DrawDoodleWindowCard(
                draw,
                pos,
                size,
                radius,
                bgOpacity,
                borderOpacity,
                scale,
                hoverEased,
                frameNowTimeF,
                eqActivityAnim,
                isPlaylist: false,
                dotGridTexture: plugin.JokebearAssets.GetDotGridTexture());
            return;
        }

        if (IsGpt)
        {
            GptSkinAssets.DrawSilverArcaneCard(
                draw,
                pos,
                size,
                radius,
                bgOpacity,
                borderOpacity,
                scale,
                hoverEased,
                frameNowTimeF,
                eqActivityAnim,
                isPlaylist: false,
                magicCircleTexture: plugin.GptAssets.GetMagicCircleTexture());
            return;
        }

        if (IsDeepSeekWhale)
        {
            DeepSeekSkinAssets.DrawOceanAquariumCard(
                draw,
                pos,
                size,
                radius,
                bgOpacity,
                borderOpacity,
                scale,
                hoverEased,
                frameNowTimeF,
                eqActivityAnim,
                isPlaylist: false);
            return;
        }

        var darkSurface = IsDark;

        if (bgOpacity > 0.004f)
        {
            float r, g, b;
            if (IsCustomTheme)
            {
                var custom = config.CustomBackgroundColor;
                var tintMix = config.ShowCoverBackdrop ? 0.05f : 0f;
                r = Math.Clamp(custom.X * (1f - tintMix) + modernSurfaceTint.X * tintMix, 0f, 1f);
                g = Math.Clamp(custom.Y * (1f - tintMix) + modernSurfaceTint.Y * tintMix, 0f, 1f);
                b = Math.Clamp(custom.Z * (1f - tintMix) + modernSurfaceTint.Z * tintMix, 0f, 1f);
            }
            else if (darkSurface)
            {
                r = Math.Clamp(0.085f + modernSurfaceTint.X * 0.055f, 0f, 1f);
                g = Math.Clamp(0.095f + modernSurfaceTint.Y * 0.055f, 0f, 1f);
                b = Math.Clamp(0.125f + modernSurfaceTint.Z * 0.065f, 0f, 1f);
            }
            else
            {
                r = Math.Clamp(0.968f + (modernSurfaceTint.X - 0.5f) * 0.024f, 0f, 1f);
                g = Math.Clamp(0.974f + (modernSurfaceTint.Y - 0.5f) * 0.024f, 0f, 1f);
                b = Math.Clamp(0.985f + (modernSurfaceTint.Z - 0.5f) * 0.024f, 0f, 1f);
            }

            var hoverDrop = hasBackdrop ? hoverEased * 0.03f : 0f;
            var fillAlpha = Math.Clamp(bgOpacity - hoverDrop, 0f, 1f);
            draw.AddRectFilled(pos, end, ImGui.GetColorU32(new Vector4(r, g, b, fillAlpha)), radius);
        }

        if (borderOpacity > 0.004f)
        {
            var sheenInset = radius * (0.80f - hoverEased * 0.22f);
            if (darkSurface)
            {
                draw.AddLine(
                    new Vector2(pos.X + sheenInset, pos.Y + 1.2f * scale),
                    new Vector2(end.X - sheenInset, pos.Y + 1.2f * scale),
                    ImGui.GetColorU32(new Vector4(1f, 1f, 1f, (0.16f + hoverEased * 0.12f) * borderOpacity)),
                    (1.1f + hoverEased * 0.25f) * scale);

                draw.AddRect(
                    pos + new Vector2(0.5f * scale),
                    end - new Vector2(0.5f * scale),
                    ImGui.GetColorU32(new Vector4(0.88f, 0.93f, 1f, (0.12f + hoverEased * 0.09f) * borderOpacity)),
                    radius,
                    ImDrawFlags.None,
                    1.1f * scale);
            }
            else
            {
                draw.AddLine(
                    new Vector2(pos.X + sheenInset, pos.Y + 1.25f * scale),
                    new Vector2(end.X - sheenInset, pos.Y + 1.25f * scale),
                    ImGui.GetColorU32(new Vector4(1f, 1f, 1f, (0.72f + hoverEased * 0.20f) * borderOpacity)),
                    (1.2f + hoverEased * 0.3f) * scale);

                var borderR = 0.16f + (modernSurfaceTint.X - 0.16f) * hoverEased * 0.25f;
                var borderG = 0.20f + (modernSurfaceTint.Y - 0.20f) * hoverEased * 0.25f;
                var borderB = 0.27f + (modernSurfaceTint.Z - 0.27f) * hoverEased * 0.25f;
                draw.AddRect(
                    pos + new Vector2(0.5f * scale),
                    end - new Vector2(0.5f * scale),
                    ImGui.GetColorU32(new Vector4(borderR, borderG, borderB, (0.11f + hoverEased * 0.07f) * borderOpacity)),
                    radius,
                    ImDrawFlags.None,
                    1.1f * scale);
            }
        }
    }

    private (Vector2 Pos, Vector2 Size) DrawCover(
        Vector2 cardPos,
        Vector2 cardSize,
        MediaSnapshot state,
        float scale,
        float deltaTime,
        float hoverEased,
        bool isMini)
    {
        var baseOuterSize = isMini ? miniFrameDiscSize : ModernCoverSize * scale;
        var discRatio = baseOuterSize / MathF.Max(1f, ModernCoverSize * scale);
        Vector2 center;
        if (isMini)
        {
            center = miniAnchorInitialized
                ? new Vector2(MathF.Round(miniAnchorCenter.X), MathF.Round(miniAnchorCenter.Y))
                : lastWindowPos + miniFrameLocalCenter;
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
                ? plugin.TextureProvider.GetFromFile(nextCover)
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
        var standbyLaunchActive = !state.HasSession && plugin.Config.QuickLaunchEnabled;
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
                if (!plugin.Config.OverlayLocked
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
                    && !plugin.QuickLaunchInProgress)
                {
                    vinylLaunchPulse = 1f;
                    _ = plugin.LaunchQuickPlayerAsync();
                }
            }

            if (vinylHoveredNow && !vinylLaunchDraggingWindow)
            {
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                var target = plugin.ResolveQuickLaunchTarget();
                if (plugin.QuickLaunchInProgress)
                {
                    SetPaddedTooltip(plugin.Config, string.IsNullOrWhiteSpace(plugin.QuickLaunchStatus)
                        ? $"正在启动 {target.DisplayName}…"
                        : plugin.QuickLaunchStatus);
                }
                else if (target.IsAvailable)
                {
                    SetPaddedTooltip(plugin.Config, $"点击一键后台启动 {target.DisplayName}");
                }
                else
                {
                    SetPaddedTooltip(plugin.Config, $"未检测到 {target.DisplayName} 路径，请输入 /music config 手动配置");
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
        var useIrisReveal = connectionAnimActive && ConnectionTransitionEffects.UsesIrisSpinReveal(plugin.Config.ThemeStyle);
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
            showingLaunchFront = flipT < 0.5f && (plugin.Config.QuickLaunchEnabled || connectionPreviewMode);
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
            irisLaunchScale = (1f - EaseInCubic(shrinkT)) * ((plugin.Config.QuickLaunchEnabled || connectionPreviewMode) ? 1f : 0f);
            irisCoverScale = EaseOutBack(bloomT, 1.18f);
            showingLaunchFront = false;
            discScale *= 1f + 0.05f * MathF.Sin(SubProgress(connectionAnimProgress, 0.10f, 0.68f) * MathF.PI);
        }

        var outerRadius = baseOuterSize * 0.5f * discScale;
        var artRadius = baseOuterSize * (ModernCoverArtSize / ModernCoverSize) * 0.5f * discScale;
        var detailScale = scale * discRatio;

        // Sagitta-calibrated circle segment counts (<0.09px chord error at all disc sizes 48..240px)
        var outerSegs = Math.Clamp((int)MathF.Ceiling(outerRadius * 1.15f), 40, 84);
        var grooveSegs = Math.Clamp((int)MathF.Ceiling(outerRadius * 0.85f), 32, 64);
        var innerSegs = Math.Clamp((int)MathF.Ceiling(artRadius * 1.15f), 32, 64);
        var sheenSegs = Math.Clamp((int)MathF.Ceiling(outerRadius * 0.35f), 12, 24);
        var strokeBoost = MathF.Sqrt(MathF.Max(0.5f, discRatio));
        var nowTime = frameNowTimeF;

        if (IsGeminiAnime)
        {
            GeminiSkinAssets.DrawStarlightVinylHalo(
                draw,
                center,
                outerRadius,
                scale,
                strokeBoost,
                nowTime,
                MathF.Max(eqActivityAnim, launchInteractive ? (0.35f + vinylLaunchHover * 0.65f) : 0f),
                isMini ? (1f - miniExpandEased * 0.5f) : MathF.Max(hoverEased * 0.45f, vinylLaunchHover * 0.65f));
        }
        else if (IsDeepSeekWhale)
        {
            DeepSeekSkinAssets.DrawOceanVinylHalo(
                draw,
                center,
                outerRadius,
                scale,
                strokeBoost,
                nowTime,
                MathF.Max(eqActivityAnim, launchInteractive ? (0.35f + vinylLaunchHover * 0.65f) : 0f),
                isMini ? (1f - miniExpandEased * 0.5f) : MathF.Max(hoverEased * 0.45f, vinylLaunchHover * 0.65f));
        }
        else if (IsClaude)
        {
            ClaudeSkinAssets.DrawVinylHalo(
                draw,
                center,
                outerRadius,
                scale,
                strokeBoost,
                nowTime,
                MathF.Max(eqActivityAnim, launchInteractive ? (0.35f + vinylLaunchHover * 0.65f) : 0f),
                isMini ? (1f - miniExpandEased * 0.5f) : MathF.Max(hoverEased * 0.45f, vinylLaunchHover * 0.65f));
        }
        else if (IsGpt)
        {
            GptSkinAssets.DrawArcaneVinylHalo(
                draw,
                center,
                outerRadius,
                scale,
                strokeBoost,
                nowTime,
                MathF.Max(eqActivityAnim, launchInteractive ? (0.35f + vinylLaunchHover * 0.65f) : 0f),
                isMini ? (1f - miniExpandEased * 0.5f) : MathF.Max(hoverEased * 0.55f, vinylLaunchHover * 0.70f));
        }
        else if (IsJokebear)
        {
            JokebearSkinAssets.DrawDoodleVinylHalo(
                draw,
                center,
                outerRadius,
                scale,
                strokeBoost,
                nowTime,
                MathF.Max(eqActivityAnim, launchInteractive ? (0.35f + vinylLaunchHover * 0.65f) : 0f),
                isMini ? (1f - miniExpandEased * 0.5f) : MathF.Max(hoverEased * 0.50f, vinylLaunchHover * 0.65f),
                dashedHaloTexture: plugin.JokebearAssets.GetDashedHaloTexture());
        }

        var accent = AccentColor;
        if (eqActivityAnim > 0.01f || launchInteractive)
        {
            var breath = 0.5f + 0.5f * MathF.Sin(nowTime * (plugin.QuickLaunchInProgress ? 5.2f : 2.4f));
            var activityGlow = launchInteractive
                ? (0.48f + 0.52f * vinylLaunchHover + (plugin.QuickLaunchInProgress ? 0.35f : 0f))
                : eqActivityAnim;
            var auraRadius = outerRadius + (2.4f + breath * 2.4f + vinylLaunchHover * 2.2f) * scale * strokeBoost;
            var auraAlpha = (IsDark ? 0.13f : 0.08f + breath * 0.07f) * activityGlow;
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
        var shadowAlpha = IsDark ? (0.28f + hoverEased * 0.10f) : (0.10f + hoverEased * 0.05f);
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
            var edgeCol = IsJokebear
                ? new Vector4(JokebearSkinAssets.PastelPink.X, JokebearSkinAssets.PastelPink.Y, JokebearSkinAssets.PastelPink.Z, 0.92f)
                : IsGpt
                ? new Vector4(GptSkinAssets.MirrorSilver.X, GptSkinAssets.MirrorSilver.Y, GptSkinAssets.MirrorSilver.Z, 0.90f)
                : IsClaude
                ? new Vector4(ClaudeSkinAssets.Gold.X, ClaudeSkinAssets.Gold.Y, ClaudeSkinAssets.Gold.Z, 0.85f)
                : IsGeminiAnime
                    ? new Vector4(GeminiSkinAssets.Periwinkle.X, GeminiSkinAssets.Periwinkle.Y, GeminiSkinAssets.Periwinkle.Z, 0.82f)
                    : IsDeepSeekWhale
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

        var vinylBaseColor = IsJokebear
            ? JokebearSkinAssets.SketchVinyl
            : IsGpt
            ? GptSkinAssets.SilverVinyl
            : IsGeminiAnime
            ? GeminiSkinAssets.NavyVinyl
            : (IsDeepSeekWhale ? DeepSeekSkinAssets.AbyssVinyl : (IsClaude ? ClaudeSkinAssets.CocoaVinyl : new Vector4(0.055f, 0.062f, 0.076f, 1f)));
        var rimColor = IsJokebear
            ? new Vector4(JokebearSkinAssets.InkBlack.X, JokebearSkinAssets.InkBlack.Y, JokebearSkinAssets.InkBlack.Z, 0.94f)
            : IsGpt
            ? new Vector4(GptSkinAssets.PlatinumSilver.X, GptSkinAssets.PlatinumSilver.Y, GptSkinAssets.PlatinumSilver.Z, 0.86f + MathF.Max(hoverEased, vinylLaunchHover) * 0.14f)
            : IsGeminiAnime
            ? new Vector4(0.76f, 0.70f, 1.00f, 0.85f + MathF.Max(hoverEased, vinylLaunchHover) * 0.14f)
            : (IsDeepSeekWhale
                ? new Vector4(0.45f, 0.88f, 1.00f, 0.84f + MathF.Max(hoverEased, vinylLaunchHover) * 0.15f)
                : IsClaude
                    ? new Vector4(ClaudeSkinAssets.Gold.X, ClaudeSkinAssets.Gold.Y, ClaudeSkinAssets.Gold.Z, 0.82f + MathF.Max(hoverEased, vinylLaunchHover) * 0.16f)
                    : new Vector4(0.36f, 0.41f, 0.50f, (IsDark ? 0.58f : 0.48f) + MathF.Max(hoverEased, vinylLaunchHover) * 0.18f));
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
            var medBase = IsJokebear ? JokebearSkinAssets.PastelPink : IsGpt ? GptSkinAssets.AstralSlate : accent;
            var medColor = new Vector4(
                Math.Clamp(medBase.X + medBright, 0f, 1f),
                Math.Clamp(medBase.Y + medBright, 0f, 1f),
                Math.Clamp(medBase.Z + medBright, 0f, 1f),
                IsGpt ? 0.96f : (0.92f + vinylLaunchHover * 0.08f));
            if (use3DFlip && flipSin > 0.02f)
            {
                DrawEllipticalDisc(draw, center, rxArt, ryArt, ImGui.GetColorU32(medColor), 56);
                DrawEllipticalRing(draw, center, rxArt, ryArt, ImGui.GetColorU32(new Vector4(1f, 1f, 1f, IsGpt ? 0.85f : 0.36f)), 56, 1.25f * scale * strokeBoost);
            }
            else
            {
                draw.AddCircleFilled(center, artRadius, ImGui.GetColorU32(medColor), innerSegs);
                draw.AddCircle(center, artRadius - 0.8f * scale * strokeBoost, ImGui.GetColorU32(new Vector4(1f, 1f, 1f, (IsGpt ? 0.72f : 0.34f) + vinylLaunchHover * 0.24f)), innerSegs, (IsGpt ? 1.5f : 1.25f) * scale * strokeBoost);
                draw.AddCircle(center, artRadius + 0.5f * scale * strokeBoost, ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 0.58f)), innerSegs, 1.25f * scale * strokeBoost);
            }

            var linkIconSize = MathF.Max(14f * detailScale, artRadius * 1.06f);
            var linkRot = plugin.QuickLaunchInProgress ? MathF.Sin(nowTime * 4.5f) * 0.16f : 0f;
            if (IsJokebear)
            {
                JokebearSkinAssets.DrawDoodleIcon(
                    draw,
                    JokebearDoodleIcon.Link,
                    center,
                    linkIconSize * 1.15f * MathF.Max(0.25f, flipScaleX),
                    scale,
                    new Vector4(JokebearSkinAssets.InkBlack.X, JokebearSkinAssets.InkBlack.Y, JokebearSkinAssets.InkBlack.Z, 0.95f),
                    doodleIconAtlas: plugin.JokebearAssets.GetDoodleIconAtlas());
            }
            else if (IsGpt)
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
            else if (!plugin.IconAtlas.TryDraw(
                    draw,
                    HdIcon.Link,
                    center,
                    linkIconSize,
                    new Vector4(1f, 1f, 1f, 0.96f),
                    rotationRadians: linkRot,
                    useCrispVector: true,
                    sharpness: icons.GetCurrentIconSharpness(),
                    animating: launchInteractive || use3DFlip || plugin.QuickLaunchInProgress,
                    baseDrawSize: MathF.Max(14f * detailScale, baseOuterSize * (ModernCoverArtSize / ModernCoverSize) * 0.53f),
                    scaleX: flipScaleX))
            {
                icons.DrawIcon(draw, ModernIcon.Link, center, linkIconSize, linkIconSize, scale, new Vector4(1f, 1f, 1f, 0.96f), animating: true);
            }

            // Orbiting energy loading arc while launching the preset player in the background
            if (plugin.QuickLaunchInProgress && !use3DFlip)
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

                if (IsJokebear)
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
                plugin.IconAtlas.TryDraw(
                    draw,
                    HdIcon.Link,
                    center,
                    MathF.Max(4f, rMed * 1.05f),
                    new Vector4(1f, 1f, 1f, irisLaunchScale),
                    rotationRadians: iconSpin,
                    useCrispVector: true,
                    sharpness: icons.GetCurrentIconSharpness(),
                    animating: true,
                    baseDrawSize: MathF.Max(14f * detailScale, baseOuterSize * (ModernCoverArtSize / ModernCoverSize) * 0.53f));
            }

            draw.AddCircleFilled(center, 3.0f * detailScale * discScale, ColorPack.Rgba(0.08f, 0.10f, 0.13f, 0.82f), 16);
            draw.AddCircle(center, 3.0f * detailScale * discScale, ColorPack.Rgba(1f, 1f, 1f, 0.34f), 16, 0.9f * scale * strokeBoost);

            if (!drewImage && !(useIrisReveal && irisLaunchScale > 0.35f))
            {
                if (!plugin.IconAtlas.TryDraw(
                        draw,
                        HdIcon.Music,
                        center,
                        22f * detailScale * discScale,
                        new Vector4(0.9f, 0.94f, 1f, 0.88f),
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

    private void DrawControls(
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
        var copy = GetModernCopy(state);
        var draw = ImGui.GetWindowDrawList();
        var elapsed = textRenderer.UpdateMarquee(copy.Title, copy.Subtitle);
        var chibiEdgeMargin = (IsGeminiAnime ? 48f : (IsGpt || IsJokebear) ? 46f : 14f) * scale;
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
        var headerTopY = (IsJokebear ? 15f : 6f) * scale + headerShift * (IsJokebear ? 0.55f : 1f);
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
                textRenderer.DrawMarqueeText(draw, copy.Title, cardPos + new Vector2(textX, titleY + headerSlide), new Vector2(headerWidth, fSize + 3f * scale), fSize, ColorPack.Rgba(InkColor), bold: true, elapsed, allowSubpixelY: headerSliding, fallbackFont: PrimaryFont);
            }

            {
                var fSize = headerLayout.SecondSize;
                textRenderer.DrawMarqueeText(draw, copy.Subtitle, cardPos + new Vector2(textX, subY + headerSlide * 1.15f), new Vector2(headerWidth, fSize + 3f * scale), fSize, ColorPack.Rgba(MutedColor), bold: false, elapsed, allowSubpixelY: headerSliding, fallbackFont: BodyFont);
            }

            ApplyLayerAlpha(draw, headerVtx, headerAlpha);
        }

        var actionsRaw = SubProgress(revealProgress, 0.16f, 0.88f);
        var actionsAlpha = SmoothStep(actionsRaw);
        var actionsSlideX = (1f - EaseOutCubic(actionsRaw)) * 6f * scale;
        var actionTopY = (IsJokebear ? 17f : 8f) * scale + headerShift * (IsJokebear ? 0.55f : 1f);
        var hidePosition = cardPos + new Vector2(right - hideSize + actionsSlideX, actionTopY);
        var settingsPosition = cardPos + new Vector2(right - hideSize - buttonGap - settingsSize + actionsSlideX * 1.15f, actionTopY + 1f * scale);
        var lockPosition = cardPos + new Vector2(right - hideSize - settingsSize - buttonGap * 2f - lockSize + actionsSlideX * 1.3f, actionTopY + 1f * scale);

        if (actionsAlpha > 0.005f)
        {
            var actionsVtx = draw.VtxBuffer.Size;
            var lockBounce = lockPopAnim < 1f ? (0.82f + 0.18f * EaseOutBack(lockPopAnim, 1.8f)) : 1f;
            var lockTooltip = IsMiniMode
                ? (plugin.Config.OverlayLocked ? "解锁窗口（移开鼠标后恢复收起为黑胶唱片）" : "锁定窗口位置、尺寸并保持展开（移开鼠标不收起）")
                : (plugin.Config.OverlayLocked ? "解锁窗口位置和尺寸" : "锁定窗口位置和尺寸");
            if (iconButtons.DrawIconButton(
                    "##ModernLock",
                    plugin.Config.OverlayLocked ? ModernIcon.Lock : ModernIcon.Unlock,
                    lockPosition,
                    lockSize,
                    scale,
                    true,
                    lockTooltip,
                    interactive: interactive,
                    deltaTime: deltaTime,
                    toggled: plugin.Config.OverlayLocked,
                    extraScale: lockBounce))
            {
                plugin.ToggleLock();
            }

            if (iconButtons.DrawIconButton(
                    "##ModernSettings",
                    ModernIcon.Settings,
                    settingsPosition,
                    settingsSize,
                    scale,
                    true,
                    plugin.IsConfigOpen ? "关闭设置" : "打开设置",
                    interactive: interactive,
                    deltaTime: deltaTime))
            {
                plugin.ToggleConfigUi();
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
                plugin.SetOverlayVisible(false);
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
                _ = plugin.CyclePlaybackModeAsync();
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
                _ = plugin.ExecuteMediaCommandAsync(MediaControlKind.Previous);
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
                _ = plugin.ExecuteMediaCommandAsync(MediaControlKind.PlayPause);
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
                _ = plugin.ExecuteMediaCommandAsync(MediaControlKind.Next);
            }

            ApplyLayerAlpha(draw, nextVtx, innerSpring.Alpha);
        }

        var hasNativePlaylist = Plugin.IsNetEaseSource(state.SourceAppUserModelId)
            || Plugin.IsQQMusicSource(state.SourceAppUserModelId)
            || Plugin.IsKugouSource(state.SourceAppUserModelId);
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
                    plugin.PlaylistOpen ? "关闭播放列表" : (hasNativePlaylist ? "打开播放列表" : "打开播放记录（当前会话）"),
                    interactive: interactive,
                    deltaTime: deltaTime,
                    toggled: plugin.PlaylistOpen,
                    disabledTooltip: "当前播放器不可用",
                    extraScale: outerSpring.Scale))
            {
                plugin.TogglePlaylistPanel();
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

    private void DrawDragRegion(Vector2 pos, Vector2 size, string buttonId)
    {
        if (plugin.Config.OverlayLocked || size.X <= 1f || size.Y <= 1f)
        {
            return;
        }

        ImGui.SetCursorScreenPos(pos);
        ImGui.InvisibleButton(buttonId, size);
        if (ImGui.IsItemActive())
        {
            pendingWindowDrag += ImGui.GetIO().MouseDelta;
        }

        if (ImGui.IsItemHovered())
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeAll);
        }
    }

    private void DrawHoverProgress(Vector2 cardPos, Vector2 cardSize, MediaSnapshot state, float scale, bool interactive, float deltaTime, bool mirrored)
    {
        var draw = ImGui.GetWindowDrawList();
        var left = cardPos.X + ((IsGeminiAnime || IsGpt || IsJokebear) && mirrored ? ((IsGpt || IsJokebear) ? 46f : 50f) : 18f) * scale;
        var right = cardPos.X + cardSize.X - ((IsGeminiAnime || IsGpt || IsJokebear) && !mirrored ? ((IsGpt || IsJokebear) ? 46f : 50f) : 18f) * scale;
        var shownPosition = progressBar.Dragging
            ? TimeSpan.FromSeconds(progressBar.PreviewSeconds)
            : (plugin.IsTrackSwitchResetActive(state) ? TimeSpan.Zero : progressBar.GetSmoothPosition(state));
        var leftText = FormatSecondsCached(shownPosition, ref cachedPosSeconds, ref cachedPosText);
        var rightText = FormatSecondsCached(state.Duration, ref cachedDurSeconds, ref cachedDurText);
        var barCenterY = 0f;
        var leftTimeW = 34f * scale;
        var rightTimeW = 34f * scale;

        using (textRenderer.PushFontIfDifferent(SmallFont))
        {
            var fSize = SmallFont is { Available: true } ? ImGui.GetFontSize() : plugin.FontManager.SmallSizePx;
            var atlasVer = plugin.FontManager.AtlasVersion;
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
            var mutedU32 = ColorPack.Rgba(MutedColor);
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

    private (string Title, string Subtitle) GetModernCopy(MediaSnapshot state)
    {
        if (state.HasSession)
        {
            var title = string.IsNullOrWhiteSpace(state.Title) ? "未知曲目" : state.Title;
            var subtitle = string.IsNullOrWhiteSpace(state.Artist)
                ? (string.IsNullOrWhiteSpace(state.SourceDisplayName) ? "未知歌手" : state.SourceDisplayName)
                : state.Artist;
            return (title, subtitle);
        }

        var launchingStatus = plugin.QuickLaunchStatus;
        if (!string.IsNullOrWhiteSpace(launchingStatus))
        {
            return (launchingStatus, "后台静默启动中");
        }

        var error = state.Error ?? string.Empty;
        if (error.Contains("网易云音乐", StringComparison.Ordinal))
        {
            if (error.Contains("已关闭 SMTC", StringComparison.Ordinal))
            {
                return ("网易云音乐未开启 SMTC", "设置 → 系统 → 开启 SMTC 后播放");
            }

            if (error.Contains("当前播放队列为空", StringComparison.Ordinal))
            {
                return ("网易云音乐播放队列为空", "在网易云音乐点播任意歌曲即可连接");
            }

            if (error.Contains("已开启 SMTC", StringComparison.Ordinal))
            {
                return ("网易云音乐等待开始播放", "在网易云音乐点击播放即可连接");
            }

            return ("网易云音乐暂无媒体会话", "点击播放，或检查 设置 → 系统 → SMTC");
        }

        if (error.StartsWith("刷新失败", StringComparison.Ordinal))
        {
            return ("媒体控制暂时不可用", "鼠标悬停查看错误信息");
        }

        if (plugin.Config.QuickLaunchEnabled)
        {
            var target = plugin.ResolveQuickLaunchTarget();
            return ("未检测到媒体会话", $"点击左侧黑胶一键启动 {target.DisplayName}");
        }

        return ("未检测到媒体会话", "确认播放器已开启系统媒体控制");
    }

}
