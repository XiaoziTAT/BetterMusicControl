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
    private static readonly Vector4 LightInk = new(0.105f, 0.122f, 0.150f, 1f);
    private static readonly Vector4 LightMuted = new(0.42f, 0.46f, 0.52f, 1f);
    private static readonly Vector4 DarkInk = new(0.95f, 0.965f, 0.985f, 1f);
    private static readonly Vector4 DarkMuted = new(0.62f, 0.67f, 0.74f, 1f);
    private static readonly Vector4 ModernAccent = new(0.07f, 0.76f, 0.43f, 1f);

    private const float ModernCoverSize = 70f;
    private const float ModernCoverArtSize = 48f;
    private const float ModernCoverLeft = 14f;
    private const float ModernCoverTop = 8f;
    private const float ModernTextX = 96f;
    private const float MiniWindowPadding = 26f;
    private const float ModernCoverSpinSpeed = 0.24f;
    private const float ModernHoverInSeconds = 0.24f;
    private const float ModernHoverOutSeconds = 0.20f;
    private const float MiniExpandSeconds = 0.30f;
    private const float MiniCollapseSeconds = 0.26f;
    private const float ModernBackdropFadeSeconds = 0.40f;
    private const float ModernLyricFadeSeconds = 0.25f;

    private readonly Plugin plugin;
    private readonly Dictionary<string, ButtonVisualState> buttonVisuals = new(StringComparer.Ordinal);

    private bool stylePushed;
    private IDisposable? preDrawFontScope;
    private IFontHandle? preDrawFontHandle;
    private int cachedGameAxisAtlasVersion = -1;
    private float cachedGameAxisGlobalScale = -1f;
    private int cachedGameAxisPrimaryReqPx = -1;
    private int cachedGameAxisSecondaryReqPx = -1;
    private float cachedGameAxisPrimaryPx;
    private float cachedGameAxisSecondaryPx;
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

    private bool seekDragging;
    private float seekPreviewSeconds;
    private Vector2 pendingWindowDrag;
    private bool cardResizeDragging;
    private Vector2 cardResizeStartMouse;
    private int cardResizeStartWidth;
    private int cardResizeStartHeight;
    private int lastDrawnFrame = -1;
    private bool modernVolumeDragging;
    private float modernVolumePreview;
    private float modernHoverProgress;
    private bool modernHoverEntering;
    private float modernCoverAngle;
    private float modernCoverVelocity;
    private string modernCoverSourceId = string.Empty;
    private string modernCoverTitle = string.Empty;
    private string modernCoverArtist = string.Empty;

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
    private float activeLyricAvailableSeconds;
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
    private string seekDragSourceId = string.Empty;
    private string seekDragTitle = string.Empty;
    private string seekDragArtist = string.Empty;
    private bool seekDragAborted;

    private float playPauseMorph;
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

    private string lastMarqueePrimary = string.Empty;
    private string lastMarqueeSecondary = string.Empty;
    private double marqueeStartedAt;
    private string lastIdleSecondaryMarquee = string.Empty;
    private double idleSecondaryMarqueeStartedAt;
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
    private TimeSpan frameSmoothPosition;

    private long lastTimelineSampleTick = -1;
    private long lastTimelineSamplePosTicks = -1;
    private bool lastTimelineWasPlaying;
    private double lastTimelineAnchorTime;
    private double lastTimelineAnchorSeconds;

    private float seekHoverAnim;
    private float volumeHoverAnim;

    // Smooth track-switch progress rewind animation (purely visual; authoritative
    // playback timeline stays untouched so lyrics and seek remain 100% accurate).
    private const float ProgressRewindDurationSeconds = 0.36f;
    private bool progressTrackInitialized;
    private string lastProgressSourceId = string.Empty;
    private string lastProgressTitle = string.Empty;
    private string lastProgressArtist = string.Empty;
    private long lastObservedTrackSwitchNonce;
    private float currentVisualProgress;
    private float lastVisualProgress;
    private bool progressRewindActive;
    private float progressRewindFrom;
    private float progressRewindT = 1f;
    private float progressOriginFlash;
    private bool progressOriginFlashTriggered;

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

    private bool IsMiniMode => plugin.Config.IdleMode == OverlayIdleMode.MiniVinyl;
    private bool IsGeminiAnime => plugin.Config.ThemeStyle == OverlayThemeStyle.GeminiAnime;
    private bool IsDeepSeekWhale => plugin.Config.ThemeStyle == OverlayThemeStyle.DeepSeekWhale;
    private bool IsClaude => plugin.Config.ThemeStyle == OverlayThemeStyle.ClaudeOjousama;
    private bool IsGpt => plugin.Config.ThemeStyle == OverlayThemeStyle.GptDragon;
    private bool IsJokebear => plugin.Config.ThemeStyle == OverlayThemeStyle.Jokebear;

    private bool IsCustomTheme => plugin.Config.ThemeStyle is OverlayThemeStyle.Custom
        or OverlayThemeStyle.TransparentLyric
        or OverlayThemeStyle.NetEaseRed;
    private bool IsDark => plugin.Config.ThemeStyle == OverlayThemeStyle.Dark
        || IsDeepSeekWhale
        || IsGpt
        || (IsCustomTheme && IsDarkSurface(plugin.Config.CustomBackgroundColor));
    private static readonly Vector4 NetEaseRedDefaultAccent = new(0.92f, 0.23f, 0.25f, 1f);

    private Vector4 AccentColor => plugin.Config.ThemeStyle switch
    {
        OverlayThemeStyle.Jokebear => plugin.Config.UseCustomAccentInPreset ? plugin.Config.CustomAccentColor : JokebearSkinAssets.BlushCoral,
        OverlayThemeStyle.GptDragon => plugin.Config.UseCustomAccentInPreset ? plugin.Config.CustomAccentColor : GptSkinAssets.PlatinumSilver,
        OverlayThemeStyle.ClaudeOjousama => plugin.Config.UseCustomAccentInPreset ? plugin.Config.CustomAccentColor : ClaudeSkinAssets.Coral,
        OverlayThemeStyle.GeminiAnime => plugin.Config.UseCustomAccentInPreset ? plugin.Config.CustomAccentColor : GeminiSkinAssets.RoyalViolet,
        OverlayThemeStyle.DeepSeekWhale => plugin.Config.UseCustomAccentInPreset ? plugin.Config.CustomAccentColor : DeepSeekSkinAssets.GlacierAqua,
        OverlayThemeStyle.NetEaseRed => plugin.Config.UseCustomAccentInPreset ? plugin.Config.CustomAccentColor : NetEaseRedDefaultAccent,
        OverlayThemeStyle.TransparentLyric => plugin.Config.UseCustomAccentInPreset ? plugin.Config.CustomAccentColor : ModernAccent,
        OverlayThemeStyle.Custom => plugin.Config.CustomAccentColor,
        _ => plugin.Config.UseCustomAccentInPreset ? plugin.Config.CustomAccentColor : ModernAccent,
    };
    private Vector4 InkColor => IsJokebear ? JokebearSkinAssets.InkBlack : IsGpt ? GptSkinAssets.MirrorSilver : IsClaude ? ClaudeSkinAssets.Cocoa : IsGeminiAnime
        ? GeminiSkinAssets.DeepIndigo
        : (IsDeepSeekWhale
            ? DeepSeekSkinAssets.FoamWhite
            : (IsCustomTheme
                ? plugin.Config.CustomPrimaryTextColor
                : (IsDark ? DarkInk : LightInk)));
    private Vector4 MutedColor => IsJokebear ? JokebearSkinAssets.PencilGray : IsGpt ? GptSkinAssets.SilverMist : IsClaude ? ClaudeSkinAssets.Mocha : IsGeminiAnime
        ? GeminiSkinAssets.DustyViolet
        : (IsDeepSeekWhale
            ? DeepSeekSkinAssets.IceMist
            : (IsCustomTheme
                ? plugin.Config.CustomSecondaryTextColor
                : (IsDark ? DarkMuted : LightMuted)));

    private IFontHandle? PrimaryFont => plugin.FontManager.PrimaryFont;
    private IFontHandle? TitleFont => plugin.FontManager.TitleFont;
    private IFontHandle? BodyFont => plugin.FontManager.BodyFont;
    private IFontHandle? SmallFont => plugin.FontManager.SmallFont;

    private static bool IsDarkSurface(Vector4 color) =>
        (color.X * 0.2126f + color.Y * 0.7152f + color.Z * 0.0722f) < 0.52f;

    public MusicOverlayWindow(Plugin plugin)
        : base("更好的音乐控制界面###BetterMusicControlOverlay", GetBaseFlags())
    {
        this.plugin = plugin;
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
        seekDragging = false;
        seekDragAborted = false;
        seekPreviewSeconds = 0f;
        seekDragSourceId = string.Empty;
        seekDragTitle = string.Empty;
        seekDragArtist = string.Empty;
        pendingWindowDrag = Vector2.Zero;
        cardResizeDragging = false;
        lastDrawnFrame = -1;
        lastIdleDrawnFrame = -1;
        modernVolumeDragging = false;
        modernVolumePreview = 0f;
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
        activeLyricAvailableSeconds = 0f;
        lastPrimaryMarqueeOffset = 0f;
        previousLyricScrollOffset = 0f;
        previousLyricWasAdaptive = false;
        progressTrackInitialized = false;
        progressRewindActive = false;
        progressRewindT = 1f;
        progressOriginFlash = 0f;
        progressOriginFlashTriggered = false;
        lastObservedTrackSwitchNonce = plugin.TrackSwitchNonce;
        vinylTogglePulse = 0f;
        vinylTrackWave = 0f;
        eqActivityAnim = 0f;
        prevKickAnim = 0f;
        nextKickAnim = 0f;
        modePopAnim = 1f;
        lockPopAnim = 1f;
        lastKnownPlayingInit = false;
        lastKnownLockedInit = false;
        seekHoverAnim = 0f;
        volumeHoverAnim = 0f;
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
            seekDragging = false;
            seekDragSourceId = string.Empty;
            seekDragTitle = string.Empty;
            seekDragArtist = string.Empty;
            modernVolumeDragging = false;
            pendingWindowDrag = Vector2.Zero;
            cardResizeDragging = false;
            vinylLaunchTracking = false;
            vinylLaunchDraggingWindow = false;
        }

        PrepareWindowLayoutBeforeBegin();
        ApplyOptions();
        preDrawFontHandle = SmallFont is { Available: true } ? SmallFont : null;
        preDrawFontScope = PushFont(preDrawFontHandle);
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
        preDrawFontHandle = null;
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
            || seekDragging
            || modernVolumeDragging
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

    private static float EaseInOutCubic(float t)
    {
        var c = Math.Clamp(t, 0f, 1f);
        return c < 0.5f
            ? 4f * c * c * c
            : 1f - MathF.Pow(-2f * c + 2f, 3f) * 0.5f;
    }

    private static float EaseOutCubic(float t)
    {
        var c = Math.Clamp(t, 0f, 1f);
        var inv = 1f - c;
        return 1f - inv * inv * inv;
    }

    private static float EaseOutQuart(float t)
    {
        var c = Math.Clamp(t, 0f, 1f);
        var inv = 1f - c;
        return 1f - inv * inv * inv * inv;
    }

    private static float EaseOutBack(float t, float overshoot = 1.45f)
    {
        var c = Math.Clamp(t, 0f, 1f);
        var u = c - 1f;
        return 1f + (overshoot + 1f) * u * u * u + overshoot * u * u;
    }

    private static float SmoothStep(float t)
    {
        var c = Math.Clamp(t, 0f, 1f);
        return c * c * (3f - 2f * c);
    }

    private static float SubProgress(float progress, float start, float end) =>
        end <= start
            ? (progress >= end ? 1f : 0f)
            : Math.Clamp((progress - start) / (end - start), 0f, 1f);

    private static float ExpApproach(float current, float target, float speed, float dt) =>
        MathF.Abs(target - current) < 0.0005f
            ? target
            : current + (target - current) * (1f - MathF.Exp(-speed * dt));

    private void DrawOverlay()
    {
        lastDrawnFrame = ImGui.GetFrameCount();
        var atlasVersion = plugin.FontManager.AtlasVersion;
        if (atlasVersion != lastObservedAtlasVersion)
        {
            lastObservedAtlasVersion = atlasVersion;
            hasCachedDualWrap = false;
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
        frameNowTimeF = (float)frameNowTime;
        frameViewportHeight = ImGui.GetMainViewport().Size.Y;
        frameSmoothPosition = ComputeSmoothPosition(state, frameNowTime);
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
            seekDragging = false;
            seekDragSourceId = string.Empty;
            seekDragTitle = string.Empty;
            seekDragArtist = string.Empty;
            modernVolumeDragging = false;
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
        if (seekDragging || modernVolumeDragging || cardResizeDragging)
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
            playPauseMorph = isPlayingNow ? 1f : 0f;
        }
        else if (isPlayingNow != lastKnownPlaying)
        {
            lastKnownPlaying = isPlayingNow;
            vinylTogglePulse = 1f;
        }

        playPauseMorph = ExpApproach(playPauseMorph, isPlayingNow ? 1f : 0f, 15f, deltaTime);
        eqActivityAnim = ExpApproach(eqActivityAnim, isPlayingNow ? 1f : 0f, 9f, deltaTime);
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

        UpdateVisualProgress(state, deltaTime);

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
                DrawIdle(cardPos, cardSize, state, scale, deltaTime, idleMorph);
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
                    interactive: (hovered || seekDragging || modernVolumeDragging) && (!isMini || miniExpandProgress > 0.65f),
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
            SetPaddedTooltip(state.Error);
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
                SetPaddedTooltip("拖动调整悬浮窗大小");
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

    private TimeSpan GetSmoothPosition(MediaSnapshot state) => frameSmoothPosition;

    private TimeSpan ComputeSmoothPosition(MediaSnapshot state, double now)
    {
        var maxInterpolationSeconds = Math.Max(2.0, plugin.Config.RefreshIntervalMs / 1000.0 + 1.5);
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

    private void UpdateVisualProgress(MediaSnapshot state, float deltaTime)
    {
        var trackSwitchResetting = plugin.IsTrackSwitchResetActive(state);
        var liveSmooth = trackSwitchResetting ? TimeSpan.Zero : GetSmoothPosition(state);
        var liveTarget = state.HasSession && state.Duration > TimeSpan.Zero
            ? Math.Clamp((float)(liveSmooth.TotalSeconds / state.Duration.TotalSeconds), 0f, 1f)
            : 0f;
        var curSrc = state.SourceAppUserModelId ?? string.Empty;
        var curTitle = state.Title ?? string.Empty;
        var curArtist = state.Artist ?? string.Empty;

        var switchNonce = plugin.TrackSwitchNonce;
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
            var trackChanged = !string.Equals(curSrc, lastProgressSourceId, StringComparison.Ordinal)
                || !string.Equals(curTitle, lastProgressTitle, StringComparison.Ordinal)
                || !string.Equals(curArtist, lastProgressArtist, StringComparison.Ordinal);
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

        lastProgressSourceId = curSrc;
        lastProgressTitle = curTitle;
        lastProgressArtist = curArtist;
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

    private void DrawProgressRewindFx(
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

        var accent = AccentColor;
        var coreVec = IsGpt
            ? GptSkinAssets.MirrorSilver
            : IsGeminiAnime
                ? GeminiSkinAssets.StarGold
                : IsClaude
                    ? ClaudeSkinAssets.Peach
                    : IsDeepSeekWhale
                        ? DeepSeekSkinAssets.FoamWhite
                        : Vector4.Lerp(accent, Vector4.One, 0.55f);
        var glowVec = IsGpt
            ? GptSkinAssets.IceAstralGlow
            : IsGeminiAnime
                ? GeminiSkinAssets.Periwinkle
                : IsClaude
                    ? ClaudeSkinAssets.Coral
                    : IsDeepSeekWhale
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

    private static unsafe void ApplyLayerAlpha(ImDrawListPtr draw, int vertexStart, float alpha)
    {
        if (alpha >= 0.999f)
        {
            return;
        }

        var scale256 = (uint)(Math.Clamp(alpha, 0f, 1f) * 256f + 0.5f);
        var vertices = draw.VtxBuffer;
        var data = vertices.Data;
        var count = vertices.Size;
        if (data == null)
        {
            return;
        }

        for (var index = Math.Max(0, vertexStart); index < count; index++)
        {
            var vertex = data + index;
            var color = vertex->Col;
            var sourceAlpha = (color >> 24) & 0xFFu;
            var targetAlpha = (sourceAlpha * scale256 + 128u) >> 8;
            vertex->Col = (color & 0x00FFFFFFu) | (targetAlpha << 24);
        }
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

        var src = state.SourceAppUserModelId ?? string.Empty;
        var title = state.Title ?? string.Empty;
        var artist = state.Artist ?? string.Empty;
        var sameTrackArtistEnriched = string.Equals(src, modernCoverSourceId, StringComparison.Ordinal)
            && string.Equals(title, modernCoverTitle, StringComparison.Ordinal)
            && modernCoverArtist.Length > 0
            && artist.Length > 0
            && (artist.Contains(modernCoverArtist, StringComparison.OrdinalIgnoreCase)
                || modernCoverArtist.Contains(artist, StringComparison.OrdinalIgnoreCase));
        if (sameTrackArtistEnriched)
        {
            modernCoverArtist = artist;
        }
        else if (!string.Equals(src, modernCoverSourceId, StringComparison.Ordinal)
            || !string.Equals(title, modernCoverTitle, StringComparison.Ordinal)
            || !string.Equals(artist, modernCoverArtist, StringComparison.Ordinal))
        {
            if (modernCoverTitle.Length > 0)
            {
                vinylTrackWave = 1f;
            }

            modernCoverSourceId = src;
            modernCoverTitle = title;
            modernCoverArtist = artist;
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
                    SetPaddedTooltip(string.IsNullOrWhiteSpace(plugin.QuickLaunchStatus)
                        ? $"正在启动 {target.DisplayName}…"
                        : plugin.QuickLaunchStatus);
                }
                else if (target.IsAvailable)
                {
                    SetPaddedTooltip($"点击一键后台启动 {target.DisplayName}");
                }
                else
                {
                    SetPaddedTooltip($"未检测到 {target.DisplayName} 路径，请输入 /music config 手动配置");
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
                    sharpness: GetCurrentIconSharpness(),
                    animating: launchInteractive || use3DFlip || plugin.QuickLaunchInProgress,
                    baseDrawSize: MathF.Max(14f * detailScale, baseOuterSize * (ModernCoverArtSize / ModernCoverSize) * 0.53f),
                    scaleX: flipScaleX))
            {
                DrawIcon(draw, ModernIcon.Link, center, linkIconSize, linkIconSize, scale, new Vector4(1f, 1f, 1f, 0.96f), animating: true);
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
                    sharpness: GetCurrentIconSharpness(),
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

    private void DrawIdle(Vector2 cardPos, Vector2 cardSize, MediaSnapshot state, float scale, float deltaTime, float hoverMorph)
    {
        var copy = GetModernCopy(state);
        // Frame-accurate (60/120+ FPS) lyric line cueing: advance on the exact render frame
        // when smooth playback crosses NextLyricStartSeconds instead of waiting for the 500ms poll.
        // Do not gate on state.IsPlaying because GetSmoothPosition already freezes on Pause;
        // gating on IsPlaying would cause a backward flicker if paused right after a predicted cue.
        var smoothPosSeconds = GetSmoothPosition(state).TotalSeconds;
        var usePredictedNext = state.HasSession
            && !seekDragging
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
                previousLyricText = currentLyricText;
                previousLyricScrollOffset = lastPrimaryMarqueeOffset;
                previousLyricWasAdaptive = plugin.Config.AutoAdaptiveLyricSpeed
                    && plugin.Config.LyricMode == OverlayLyricMode.Scrolling
                    && currentLyricIsTimed;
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
            lyricMarqueeStartedAt = frameNowTime;
            lastPrimaryMarqueeOffset = 0f;

            if (hasTimedLyric && activeLyricDuration > 0.25)
            {
                var lineEnd = activeLyricStart + activeLyricDuration;
                var remaining = lineEnd - smoothPosSeconds;
                activeLyricAvailableSeconds = remaining >= 0.8 && remaining <= activeLyricDuration + 0.6
                    ? (float)remaining
                    : (float)activeLyricDuration;
            }
            else
            {
                activeLyricAvailableSeconds = 0f;
            }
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
        var rightReserve = (IsGeminiAnime ? 50f : IsGpt ? 44f : 18f) * scale;
        var laneWidth = MathF.Max(10f, cardSize.X - rightReserve - textX);
        var draw = ImGui.GetWindowDrawList();
        var lyricElapsed = (float)Math.Max(0.0, frameNowTime - lyricMarqueeStartedAt);
        var secondaryElapsed = UpdateIdleSecondaryMarquee(secondary);

        var (primaryRawSize, secondaryRawSize) = GetPrimaryAndSecondaryRawSizes();

        // Dynamic vertical layout: always keep a clean gap between primary & secondary
        // lines regardless of how large or different the two font sizes are.
        var idleTopBound = (IsJokebear ? 18f : 10f) * scale;
        var idleBottomBound = cardSize.Y - 26f * scale;
        var idleAvailH = MathF.Max(24f * scale, idleBottomBound - idleTopBound);
        var idleLayout = ComputeTwoLineLayout(primaryRawSize, secondaryRawSize, idleAvailH, minGap: 8f * scale, maxGap: 18f * scale, scale);
        var idlePrimaryY = idleTopBound + MathF.Max(0f, (idleAvailH - idleLayout.TotalHeight) * 0.45f);
        var idleSecondaryY = idlePrimaryY + idleLayout.FirstSize + idleLayout.Gap;

        // Silently pre-warm the hover header's exact vector text textures when track or style changes
        // so the very first hover frame renders razor-sharp vector text with zero pop and zero idle per-frame overhead.
        if (hoverMorph <= 0.01f
            && plugin.Config.UseVectorTextRenderer
            && plugin.Config.FontSource != OverlayFontSource.GameAxis)
        {
            var cfg = plugin.Config;
            var styleHash = HashCode.Combine(
                (int)MathF.Round(cardSize.Y),
                (int)MathF.Round(primaryRawSize),
                (int)MathF.Round(secondaryRawSize),
                cfg.ThemeStyle,
                cfg.FontSource,
                (int)MathF.Round(cfg.FontWeight * 100f),
                HashCode.Combine(
                    cfg.VectorRenderAutoTune,
                    (int)MathF.Round(cfg.VectorTextSharpness * 100f),
                    (int)MathF.Round(cfg.TextOutlineThickness * 100f),
                    cfg.TextShadow,
                    (int)MathF.Round(cfg.TextShadowOpacity * 100f),
                    lastObservedAtlasVersion,
                    ImGui.GetColorU32(InkColor),
                    ImGui.GetColorU32(MutedColor)));
            if (styleHash != lastPrewarmedStyleHash
                || !string.Equals(copy.Title, lastPrewarmedTitle, StringComparison.Ordinal)
                || !string.Equals(copy.Subtitle, lastPrewarmedSubtitle, StringComparison.Ordinal))
            {
                lastPrewarmedStyleHash = styleHash;
                lastPrewarmedTitle = copy.Title;
                lastPrewarmedSubtitle = copy.Subtitle;
                var headerShiftPre = MathF.Max(0f, cardSize.Y - 110f * scale) * 0.14f;
                var controlsCenterYPre = 63f * scale + MathF.Max(0f, cardSize.Y - 110f * scale) * 0.48f;
                var headerTopYPre = (IsJokebear ? 15f : 6f) * scale + headerShiftPre * (IsJokebear ? 0.55f : 1f);
                var headerAvailHPre = MathF.Max(22f * scale, (controlsCenterYPre - 20f * scale - 4f * scale) - headerTopYPre);
                var hoverHeaderLayout = ComputeHeaderLayout(primaryRawSize, secondaryRawSize, headerAvailHPre, minGap: 6f * scale, maxGap: 13f * scale, scale);
                PrewarmVectorLine(copy.Title, hoverHeaderLayout.FirstSize, InkColor, bold: true);
                PrewarmVectorLine(copy.Subtitle, hoverHeaderLayout.SecondSize, MutedColor, bold: false);
            }
        }

        // Dual-Line Lyrics mode: short lyrics stay in the exact crisp single-line layout;
        // only when a lyric overflows the lane does it split cleanly into two balanced rows.
        var isDualLineMode = plugin.Config.LyricMode == OverlayLyricMode.DoubleLine && hasTimedLyric;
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

        var ink = InkColor;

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
                var drift = ConnectionTransitionEffects.ComputeOutgoingTextDrift(plugin.Config.ThemeStyle, exitRaw, scale);
                DrawMarqueeText(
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
                    var mutedOut = MutedColor;
                    DrawMarqueeText(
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
            var dualTopBound = (IsJokebear ? 18f : 8f) * scale;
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
            DrawMarqueeText(draw, dualLines.FirstLine, line1Pos, lineSize, dualLyricSize, inColor, bold: true, elapsed: 0f, isTimedLyric: false, fixedOffset: 0f, allowSubpixelY: idleMotionY, fallbackFont: PrimaryFont);
            DrawMarqueeText(draw, dualLines.SecondLine, line2Pos, lineSize, dualLyricSize, inColor, bold: true, elapsed: 0f, isTimedLyric: false, fixedOffset: 0f, allowSubpixelY: idleMotionY, fallbackFont: PrimaryFont);

            lastRenderedWasDual = true;
            lastRenderedDualLine1 = dualLines.FirstLine;
            lastRenderedDualLine2 = dualLines.SecondLine;
            lastRenderedDualFontSize = dualLyricSize;
            lastRenderedDualRowGap = dualRowGap;
            lastRenderedDualStartY = morphedDualY;
            lastPrimaryMarqueeOffset = 0f;

            var eqReserveDual = state.HasSession ? 24f * scale : 0f;
            DrawMarqueeText(
                draw,
                secondary,
                cardPos + new Vector2(textX, morphedDualSecY),
                new Vector2(MathF.Max(10f, laneWidth - eqReserveDual), dualArtistSize + 4f * scale),
                dualArtistSize,
                ImGui.GetColorU32(MutedColor),
                bold: false,
                secondaryElapsed,
                allowSubpixelY: hoverMorph > 0.004f,
                fallbackFont: BodyFont);

            if (state.HasSession)
            {
                var eqRightOffset = (IsGeminiAnime ? 62f : IsGpt ? 56f : 30f) * scale;
                DrawMiniEqualizer(
                    draw,
                    new Vector2(cardPos.X + cardSize.X - eqRightOffset, cardPos.Y + morphedDualSecY + dualArtistSize * 0.78f),
                    scale,
                    eqActivityAnim);
            }

            DrawIdleProgress(cardPos, cardSize, state, scale, hoverMorph);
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
        var allowScrollingLyric = hasTimedLyric && plugin.Config.LyricMode == OverlayLyricMode.Scrolling;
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
            lastPrimaryMarqueeOffset = DrawMarqueeText(draw, primary, inPos, laneSize, fontSize, inColor, bold: true, lyricElapsed, isTimedLyric: allowScrollingLyric, availableDurationSeconds: activeLyricAvailableSeconds, fixedOffset: allowMarqueeScroll ? null : 0f, allowSubpixelY: idleMotionY, fallbackFont: PrimaryFont);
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
            DrawMarqueeText(
                draw,
                secondary,
                cardPos + new Vector2(textX, morphedSecondaryY),
                new Vector2(MathF.Max(10f, laneWidth - eqReserve), fontSize + 4f * scale),
                fontSize,
                ImGui.GetColorU32(MutedColor),
                bold: false,
                secondaryElapsed,
                allowSubpixelY: hoverMorph > 0.004f,
                fallbackFont: BodyFont);

            if (state.HasSession)
            {
                var eqRightOffset = (IsGeminiAnime ? 62f : IsGpt ? 56f : 30f) * scale;
                DrawMiniEqualizer(
                    draw,
                    new Vector2(cardPos.X + cardSize.X - eqRightOffset, cardPos.Y + morphedSecondaryY + fontSize * 0.78f),
                    scale,
                    eqActivityAnim);
            }
        }

        DrawIdleProgress(cardPos, cardSize, state, scale, hoverMorph);
        if (connectIncomingAlpha < 0.999f)
        {
            ApplyLayerAlpha(draw, incomingLayerStart, connectIncomingAlpha);
        }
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
            DrawMarqueeText(draw, previousDualLine1, cardPos + new Vector2(textX, previousDualStartY + outOffsetY), lineSize, previousDualFontSize, outColor, bold: true, elapsed: 0f, isTimedLyric: false, fixedOffset: 0f, allowSubpixelY: true, fallbackFont: PrimaryFont);
            if (previousDualLine2.Length > 0)
            {
                DrawMarqueeText(draw, previousDualLine2, cardPos + new Vector2(textX, previousDualStartY + previousDualFontSize + previousDualRowGap + outOffsetY), lineSize, previousDualFontSize, outColor, bold: true, elapsed: 0f, isTimedLyric: false, fixedOffset: 0f, allowSubpixelY: true, fallbackFont: PrimaryFont);
            }

            return;
        }

        var singleLane = new Vector2(laneWidth, fallbackFontSize + 6f * scale);
        DrawMarqueeText(
            draw,
            previousLyricText,
            cardPos + new Vector2(textX, fallbackY + outOffsetY),
            singleLane,
            fallbackFontSize,
            outColor,
            bold: true,
            elapsed: 0f,
            isTimedLyric: previousLyricWasAdaptive,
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
        var config = plugin.Config;
        var useVector = config.UseVectorTextRenderer && config.FontSource != OverlayFontSource.GameAxis;
        var resolvedFontPath = useVector
            ? plugin.VectorTextCache.ResolveFontPath(config)
            : string.Empty;
        var resolvedOutlinePx = useVector
            ? VectorRenderTuning.Resolve(
                config,
                IsDark,
                Math.Clamp((int)MathF.Round(singlePrimarySize), 8, 96),
                frameViewportHeight).OutlineThicknessPx
            : config.TextOutlineThickness;
        var atlasVersion = plugin.FontManager.AtlasVersion;
        var exactHandle = useVector ? null : plugin.FontManager.GetCachedFont(singlePrimarySize, preferMediumFallback: true);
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
            (int)MathF.Round(config.FontWeight * 100f),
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
        var fullWidth = MeasureOverlayText(text, singlePrimarySize);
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

        var wrapped = LyricWrapLayout.SplitBalanced(text, wrapBudget, s => MeasureOverlayText(s, lyricSize));

        // If an extra-long lyric would be truncated at 0.84x, try one slightly trimmer step (down to 0.76x, >=12px)
        // so the full sentence can fit cleanly across two rows without losing ending words.
        if (wrapped.Truncated)
        {
            var altSize = MathF.Max(12f * scale, MathF.Round(singlePrimarySize * 0.76f));
            if (altSize < lyricSize - 0.5f)
            {
                var altWrapped = LyricWrapLayout.SplitBalanced(text, wrapBudget, s => MeasureOverlayText(s, altSize));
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
            var balancedCap = MathF.Min(wrapBudget, MeasureOverlayText(text, lyricSize) * 0.62f);
            var forced = LyricWrapLayout.SplitBalanced(text, MathF.Max(40f, balancedCap), s => MeasureOverlayText(s, lyricSize));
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

    private float MeasureOverlayText(string text, float fontSize)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0f;
        }

        var config = plugin.Config;
        if (config.UseVectorTextRenderer && config.FontSource != OverlayFontSource.GameAxis)
        {
            var roundedSize = Math.Clamp((int)MathF.Round(fontSize), 8, 96);
            var tuning = VectorRenderTuning.Resolve(
                config,
                IsDark,
                roundedSize,
                ImGui.GetMainViewport().Size.Y);
            var measured = plugin.VectorTextCache.MeasureLineWidthPx(
                text,
                config.FontSource,
                plugin.VectorTextCache.ResolveFontPath(config),
                roundedSize,
                bold: true,
                config.FontWeight,
                tuning.OutlineThicknessPx);
            if (measured > 0.5f)
            {
                return measured;
            }
        }

        var exact = plugin.FontManager.GetCachedFont(fontSize, preferMediumFallback: true);
        if (exact is { Available: true })
        {
            using var scope = PushFont(exact);
            return ImGui.CalcTextSize(text).X;
        }

        using var fallback = PushFont(PrimaryFont);
        var nativeSize = MathF.Max(1f, ImGui.GetFontSize());
        return ImGui.CalcTextSize(text).X * (fontSize / nativeSize);
    }
    private void DrawMiniEqualizer(ImDrawListPtr draw, Vector2 basePos, float scale, float activity)
    {
        var accent = AccentColor;
        var time = frameNowTimeF;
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
            if (IsGeminiAnime)
            {
                var barVec = i == 0 ? GeminiSkinAssets.Periwinkle : (i == 1 ? GeminiSkinAssets.RoyalViolet : GeminiSkinAssets.StarGold);
                barColor = ImGui.GetColorU32(new Vector4(barVec.X, barVec.Y, barVec.Z, 0.62f + activity * 0.36f));
            }
            else if (IsDeepSeekWhale)
            {
                var barVec = i == 0 ? DeepSeekSkinAssets.GlacierAqua : (i == 1 ? DeepSeekSkinAssets.SkyPulse : DeepSeekSkinAssets.FoamWhite);
                barColor = ImGui.GetColorU32(new Vector4(barVec.X, barVec.Y, barVec.Z, 0.62f + activity * 0.36f));
            }
            else if (IsClaude)
            {
                var barVec = i == 0 ? ClaudeSkinAssets.Terracotta : (i == 1 ? ClaudeSkinAssets.Coral : ClaudeSkinAssets.Gold);
                barColor = ImGui.GetColorU32(new Vector4(barVec.X, barVec.Y, barVec.Z, 0.66f + activity * 0.32f));
            }
            else if (IsGpt)
            {
                var barVec = i == 0 ? GptSkinAssets.MoonlightChrome : (i == 1 ? GptSkinAssets.PlatinumSilver : GptSkinAssets.MirrorSilver);
                barColor = ImGui.GetColorU32(new Vector4(barVec.X, barVec.Y, barVec.Z, 0.72f + activity * 0.28f));
            }
            else if (IsJokebear)
            {
                var barVec = i == 0 ? JokebearSkinAssets.BlushCoral : (i == 1 ? JokebearSkinAssets.SkyRibbon : JokebearSkinAssets.ButterYellow);
                barColor = ImGui.GetColorU32(new Vector4(barVec.X, barVec.Y, barVec.Z, 0.95f));
            }

            draw.AddRectFilled(
                new Vector2(x, basePos.Y - height),
                new Vector2(x + barWidth, basePos.Y),
                barColor,
                barWidth * 0.5f);
            if (IsJokebear)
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

    private void DrawIdleProgress(Vector2 cardPos, Vector2 cardSize, MediaSnapshot state, float scale, float hoverMorph)
    {
        if (!state.HasSession || state.Duration <= TimeSpan.Zero)
        {
            return;
        }

        var draw = ImGui.GetWindowDrawList();
        var sideInset = (22f + 31f * hoverMorph) * scale;
        var left = cardPos.X + sideInset;
        var right = cardPos.X + cardSize.X - sideInset - (IsGeminiAnime ? 32f * scale : IsGpt ? 30f * scale : 0f);
        var thickness = (IsGeminiAnime ? 4.4f : 3.4f) * scale;
        var y = cardPos.Y + cardSize.Y - 21f * scale;
        var progress = currentVisualProgress;
        if (connectionAnimActive)
        {
            progress *= EaseOutCubic(SubProgress(connectionAnimProgress, 0.40f, 0.94f));
        }
        var accent = AccentColor;
        var trackColor = IsGeminiAnime
            ? new Vector4(0.47f, 0.41f, 0.85f, 0.16f)
            : IsGpt
                ? new Vector4(GptSkinAssets.PlatinumSilver.X, GptSkinAssets.PlatinumSilver.Y, GptSkinAssets.PlatinumSilver.Z, 0.16f)
            : IsClaude
                ? new Vector4(0.78f, 0.38f, 0.17f, 0.15f)
                : (IsDark
                ? new Vector4(1f, 1f, 1f, 0.14f)
                : new Vector4(0.10f, 0.14f, 0.20f, 0.13f));
        var fillColor = (IsDark || IsCustomTheme || plugin.Config.UseCustomAccentInPreset)
            ? new Vector4(accent.X, accent.Y, accent.Z, 0.85f)
            : new Vector4(0.12f, 0.16f, 0.21f, 0.78f);

        if (IsDeepSeekWhale)
        {
            DeepSeekSkinAssets.DrawTideWaveBar(
                draw,
                new Vector2(left, y + thickness * 0.5f),
                MathF.Max(1f, right - left),
                progress,
                thickness,
                scale,
                (float)ImGui.GetTime(),
                eqActivityAnim,
                alpha: 0.96f,
                drawBubbleTip: true,
                bubbleRadius: 4.3f * scale);
            DrawProgressRewindFx(draw, left, MathF.Max(1f, right - left), y + thickness * 0.5f, thickness, progress, scale);
            return;
        }

        if (IsJokebear)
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
                    time: frameNowTimeF,
                    drawTipBear: true);
            }

            DrawProgressRewindFx(draw, left, MathF.Max(1f, right - left), y + thickness * 0.5f, thickness, progress, scale);
            return;
        }

        draw.AddRectFilled(new Vector2(left, y), new Vector2(right, y + thickness), ImGui.GetColorU32(trackColor), thickness);
        if (progress > 0f)
        {
            if (IsGpt)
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
            else if (IsClaude)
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
            else if (IsGeminiAnime)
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

        DrawProgressRewindFx(draw, left, MathF.Max(1f, right - left), y + thickness * 0.5f, thickness, progress, scale);
    }

    private static (float FirstSize, float SecondSize, float Gap, float TotalHeight) ComputeHeaderLayout(
        float firstRaw,
        float secondRaw,
        float availableHeight,
        float minGap,
        float maxGap,
        float scale)
    {
        var first = MathF.Max(1f, MathF.Round(firstRaw));
        var second = MathF.Max(1f, MathF.Round(secondRaw));
        var gap = Math.Clamp(MathF.Min(firstRaw, secondRaw) * 0.40f, minGap, maxGap);
        if (first + second + gap <= availableHeight)
        {
            return (first, second, gap, first + second + gap);
        }

        // Solve exact integer pixel sizes that fit while preserving airy title/artist spacing.
        gap = MathF.Max(4.5f * scale, minGap * 0.78f);
        var minFirst = MathF.Min(first, MathF.Max(1f, MathF.Round(12f * scale)));
        var minSecond = MathF.Min(second, MathF.Max(1f, MathF.Round(10f * scale)));
        while (first + second + gap > availableHeight + 0.001f
               && (first > minFirst || second > minSecond))
        {
            var firstRatio = first / MathF.Max(1f, firstRaw);
            var secondRatio = second / MathF.Max(1f, secondRaw);
            if (first > minFirst && (second <= minSecond || firstRatio >= secondRatio))
            {
                first -= 1f;
            }
            else if (second > minSecond)
            {
                second -= 1f;
            }
        }

        return (first, second, gap, first + second + gap);
    }

    private static (float FirstSize, float SecondSize, float Gap, float TotalHeight) ComputeTwoLineLayout(
        float firstRaw,
        float secondRaw,
        float availableHeight,
        float minGap,
        float maxGap,
        float scale)
    {
        var desiredGap = Math.Clamp(MathF.Min(firstRaw, secondRaw) * 0.44f, minGap, maxGap);
        var needed = firstRaw + desiredGap + secondRaw;
        if (needed <= availableHeight)
        {
            var roundedFirst = MathF.Max(1f, MathF.Round(firstRaw));
            var roundedSecond = MathF.Max(1f, MathF.Round(secondRaw));
            return (roundedFirst, roundedSecond, desiredGap, roundedFirst + desiredGap + roundedSecond);
        }

        var compactGap = MathF.Max(5f * scale, minGap * 0.72f);
        var usableText = MathF.Max(14f * scale, availableHeight - compactGap);
        var fitScale = Math.Clamp(usableText / MathF.Max(1f, firstRaw + secondRaw), 0.45f, 1f);
        var first = MathF.Max(1f, MathF.Round(firstRaw * fitScale));
        var second = MathF.Max(1f, MathF.Round(secondRaw * fitScale));
        return (first, second, compactGap, first + compactGap + second);
    }

    private static (float Alpha, float OffsetY, float Scale) ComputeStaggerSpring(
        float progress,
        bool entering,
        float start,
        float end,
        float liftPixels,
        float minScale,
        float overshoot,
        bool smoothNoOvershoot = false)
    {
        var raw = SubProgress(progress, start, end);
        var alpha = SmoothStep(raw);
        var motion = smoothNoOvershoot
            ? SmoothStep(raw)
            : (entering ? EaseOutBack(raw, overshoot) : EaseOutCubic(raw));
        var effectiveLift = smoothNoOvershoot ? liftPixels * 0.45f : liftPixels;
        var effectiveMinScale = smoothNoOvershoot ? MathF.Max(minScale, 0.92f) : minScale;
        return (alpha, (1f - motion) * effectiveLift, MathF.Max(0.2f, effectiveMinScale + (1f - effectiveMinScale) * motion));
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
        var elapsed = UpdateMarquee(copy.Title, copy.Subtitle);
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
            var (titleRawH, subRawH) = GetPrimaryAndSecondaryRawSizes();

            var headerLayout = ComputeHeaderLayout(titleRawH, subRawH, headerAvailableH, minGap: 6f * scale, maxGap: 13f * scale, scale);
            var titleY = headerTopY + 1.5f * scale + MathF.Max(0f, (headerAvailableH - headerLayout.TotalHeight) * 0.30f);
            var subY = titleY + headerLayout.FirstSize + headerLayout.Gap;

            var headerVtx = draw.VtxBuffer.Size;
            var headerSliding = headerSlide > 0.04f;
            {
                var fSize = headerLayout.FirstSize;
                DrawMarqueeText(draw, copy.Title, cardPos + new Vector2(textX, titleY + headerSlide), new Vector2(headerWidth, fSize + 3f * scale), fSize, ColorPack.Rgba(InkColor), bold: true, elapsed, allowSubpixelY: headerSliding, fallbackFont: PrimaryFont);
            }

            {
                var fSize = headerLayout.SecondSize;
                DrawMarqueeText(draw, copy.Subtitle, cardPos + new Vector2(textX, subY + headerSlide * 1.15f), new Vector2(headerWidth, fSize + 3f * scale), fSize, ColorPack.Rgba(MutedColor), bold: false, elapsed, allowSubpixelY: headerSliding, fallbackFont: BodyFont);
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
            if (DrawIconButton(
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

            if (DrawIconButton(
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

            if (DrawIconButton(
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
            if (DrawIconButton(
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
            if (DrawIconButton(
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
            if (DrawIconButton(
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
            if (DrawIconButton(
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
            if (DrawIconButton(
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
            DrawVolume(cardPos + new Vector2(volumeX, centerY - 13f * scale + volSpring.OffsetY), volumeWidth, cardPos.Y + centerY + volSpring.OffsetY, state, scale, interactive, deltaTime);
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
        var shownPosition = seekDragging
            ? TimeSpan.FromSeconds(seekPreviewSeconds)
            : (plugin.IsTrackSwitchResetActive(state) ? TimeSpan.Zero : GetSmoothPosition(state));
        var leftText = FormatSecondsCached(shownPosition, ref cachedPosSeconds, ref cachedPosText);
        var rightText = FormatSecondsCached(state.Duration, ref cachedDurSeconds, ref cachedDurText);
        var barCenterY = 0f;
        var leftTimeW = 34f * scale;
        var rightTimeW = 34f * scale;

        using (PushFontIfDifferent(SmallFont))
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
            DrawCrispText(draw, ImGui.GetFont(), fSize, new Vector2(left, timeY), mutedU32, leftText);
            DrawCrispText(draw, ImGui.GetFont(), fSize, new Vector2(right - rightTimeW, timeY), mutedU32, rightText);
        }

        var barLeft = left + MathF.Max(34f * scale, leftTimeW + 7f * scale);
        var barRight = right - MathF.Max(34f * scale, rightTimeW + 7f * scale);
        var seekHeight = 18f * scale;
        DrawSeek(state, new Vector2(barLeft, barCenterY - seekHeight * 0.5f), new Vector2(MathF.Max(10f, barRight - barLeft), seekHeight), scale, interactive, shownPosition, deltaTime);
    }

    private void DrawSeek(MediaSnapshot state, Vector2 position, Vector2 size, float scale, bool interactive, TimeSpan smoothPosition, float deltaTime)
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

        var curSrc = state.SourceAppUserModelId ?? string.Empty;
        var curTitle = state.Title ?? string.Empty;
        var curArtist = state.Artist ?? string.Empty;
        if (seekDragging
            && (!string.Equals(curSrc, seekDragSourceId, StringComparison.Ordinal)
                || !string.Equals(curTitle, seekDragTitle, StringComparison.Ordinal)
                || !string.Equals(curArtist, seekDragArtist, StringComparison.Ordinal)))
        {
            // Active track changed mid-drag: abort drag and block re-arming until mouse release.
            seekDragging = false;
            seekDragAborted = true;
            seekDragSourceId = string.Empty;
            seekDragTitle = string.Empty;
            seekDragArtist = string.Empty;
        }

        if (!state.CanSeek)
        {
            if (seekDragging)
            {
                seekDragAborted = true;
            }

            seekDragging = false;
            seekDragSourceId = string.Empty;
            seekDragTitle = string.Empty;
            seekDragArtist = string.Empty;
            if (hovered && state.HasSession && state.Duration > TimeSpan.Zero)
            {
                SetPaddedTooltip("当前播放器不可用");
            }
        }

        if (state.CanSeek && interactive && active && !seekDragAborted)
        {
            if (!seekDragging)
            {
                seekDragSourceId = curSrc;
                seekDragTitle = curTitle;
                seekDragArtist = curArtist;
            }

            seekDragging = true;
            progress = Math.Clamp((ImGui.GetIO().MousePos.X - position.X) / MathF.Max(1f, size.X), 0f, 1f);
            seekPreviewSeconds = progress * duration;
        }

        if (seekDragging && (ImGui.IsMouseReleased(ImGuiMouseButton.Left) || !ImGui.IsMouseDown(ImGuiMouseButton.Left)))
        {
            seekDragging = false;
            seekDragSourceId = string.Empty;
            seekDragTitle = string.Empty;
            seekDragArtist = string.Empty;
            _ = plugin.SeekToAsync(TimeSpan.FromSeconds(seekPreviewSeconds));
        }

        seekHoverAnim = ExpApproach(seekHoverAnim, (state.CanSeek && (hovered || seekDragging)) ? 1f : 0f, 18f, deltaTime);

        var draw = ImGui.GetWindowDrawList();
        var centerY = position.Y + size.Y * 0.5f;
        var thickness = (3.6f + 1.4f * seekHoverAnim) * scale;
        var trackMin = new Vector2(position.X, centerY - thickness * 0.5f);
        var trackMax = new Vector2(position.X + size.X, centerY + thickness * 0.5f);
        if (IsDeepSeekWhale)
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
                eqActivityAnim,
                alpha: state.CanSeek ? 0.96f : 0.45f,
                drawBubbleTip: true,
                bubbleRadius: tipRadius);
            if (!seekDragging)
            {
                DrawProgressRewindFx(draw, position.X, size.X, centerY, thickness, progress, scale);
            }

            return;
        }

        if (IsJokebear)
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
                    time: frameNowTimeF,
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

        var trackBg = IsGeminiAnime
            ? new Vector4(0.47f, 0.41f, 0.85f, 0.16f + 0.06f * seekHoverAnim)
            : IsGpt
                ? new Vector4(GptSkinAssets.PlatinumSilver.X, GptSkinAssets.PlatinumSilver.Y, GptSkinAssets.PlatinumSilver.Z, 0.16f + 0.06f * seekHoverAnim)
            : IsClaude
                ? new Vector4(0.78f, 0.38f, 0.17f, 0.15f + 0.06f * seekHoverAnim)
                : (IsDark
                ? new Vector4(1f, 1f, 1f, 0.14f + 0.05f * seekHoverAnim)
                : new Vector4(0.12f, 0.16f, 0.22f, 0.13f + 0.04f * seekHoverAnim));
        draw.AddRectFilled(trackMin, trackMax, ImGui.GetColorU32(trackBg), thickness);

        var accent = AccentColor;
        if (progress > 0f)
        {
            if (IsGpt)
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
            else if (IsClaude)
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
            else if (IsGeminiAnime)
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
                var baseFill = IsDark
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
            if (IsGpt)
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
            else if (IsClaude)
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
            else if (IsGeminiAnime)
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
                draw.AddCircle(handle, radius, ImGui.GetColorU32(IsDark ? accent : LightInk), 28, 1.8f * scale);
            }
        }
    }

    private void DrawVolume(Vector2 position, float width, float centerY, MediaSnapshot state, float scale, bool interactive, float deltaTime)
    {
        var draw = ImGui.GetWindowDrawList();
        var iconX = position.X;
        var muted = state.HasSession && state.IsMuted;
        var displayPercent = modernVolumeDragging ? modernVolumePreview : state.HasVolume ? state.VolumePercent : 0f;
        var ratio = Math.Clamp(displayPercent / 100f, 0f, 1f);
        var ink = InkColor;

        var iconColor = state.HasSession
            ? muted ? MutedColor : ink
            : new Vector4(ink.X, ink.Y, ink.Z, 0.32f);
        DrawSpeaker(draw, new Vector2(iconX + 10f * scale, centerY), scale, iconColor, muted, ratio);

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
            _ = plugin.SetMutedAsync(!state.IsMuted);
        }

        if (muteHovered)
        {
            SetPaddedTooltip(state.HasSession ? (state.IsMuted ? "取消静音" : "静音") : "当前没有可静音的播放器会话");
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
        if (IsJokebear)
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
                    time: frameNowTimeF,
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
            var trackBg = IsDark
                ? new Vector4(1f, 1f, 1f, 0.14f + 0.05f * volumeHoverAnim)
                : new Vector4(0.12f, 0.16f, 0.22f, 0.13f + 0.04f * volumeHoverAnim);
            draw.AddRectFilled(trackMin, trackMax, ImGui.GetColorU32(trackBg), trackHeight);

            var accent = AccentColor;
            if (ratio > 0f)
            {
                if (IsGpt)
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
                else if (IsClaude)
                {
                    ClaudeSkinAssets.DrawRibbonBar(
                        draw,
                        trackMin,
                        new Vector2(barLeft + barWidth * ratio, trackMax.Y),
                        trackHeight,
                        alpha: state.HasSession && !muted ? 0.95f : 0.35f,
                        (float)ImGui.GetTime());
                }
                else if (IsGeminiAnime)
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
                if (IsGpt)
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
            _ = plugin.SetVolumeAsync(modernVolumePreview);
        }

        if (hovered)
        {
            SetPaddedTooltip(state.HasSession
                ? (state.IsMuted ? $"音量：{displayPercent:F0}%（已静音）" : $"音量：{displayPercent:F0}%")
                : "当前没有可调节音量的播放器会话");
        }
    }

    private void SetPaddedTooltip(string text)
    {
        var scale = plugin.LayoutScale;
        using var pad = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(8f * scale, 6f * scale));
        using var tooltip = ImRaii.Tooltip();
        ImGui.SetWindowFontScale(plugin.Config.FontSource == OverlayFontSource.GameAxis
            ? 1f / MathF.Max(ImGuiHelpers.GlobalScale, 0.01f)
            : 1f);
        ImGui.TextUnformatted(text);
    }

    private bool DrawIconButton(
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
        var ink = InkColor;
        var accent = AccentColor;

        if (primary)
        {
            var radius = animatedSize * 0.5f;
            if (IsJokebear)
            {
                JokebearSkinAssets.DrawDoodlePrimaryButton(
                    draw,
                    center,
                    radius,
                    scale,
                    visual.Hover,
                    visual.Press,
                    visual.Pulse,
                    eqActivityAnim,
                    morphPlayPause ? playPauseMorph : (icon == ModernIcon.Pause ? 1f : 0f),
                    alpha,
                    enabled,
                    frameNowTimeF);
            }
            else if (IsGpt)
            {
                GptSkinAssets.DrawArcanePrimaryButton(
                    draw,
                    center,
                    radius,
                    scale,
                    visual.Hover,
                    visual.Press,
                    visual.Pulse,
                    eqActivityAnim,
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
                    var breath = eqActivityAnim > 0.02f ? (0.5f + 0.5f * MathF.Sin((float)ImGui.GetTime() * 2.8f)) * eqActivityAnim : 0f;
                    draw.AddCircleFilled(center, radius + (2.0f + visual.Hover * 2.4f + breath * 1.8f) * scale, ImGui.GetColorU32(new Vector4(accent.X, accent.Y, accent.Z, (IsDark ? 0.10f : 0.07f) + visual.Hover * 0.11f + breath * 0.06f)), 32);
                    draw.AddCircleFilled(center + new Vector2(0f, (2.2f - visual.Press * 1.2f) * scale), radius + 0.8f * scale, ImGui.GetColorU32(new Vector4(accent.X * 0.45f, accent.Y * 0.45f, accent.Z * 0.45f, 0.18f + visual.Hover * 0.08f)), 32);
                }

                if (visual.Pulse > 0.01f && enabled)
                {
                    var rippleProgress = EaseOutCubic(1f - visual.Pulse);
                    draw.AddCircle(center, radius * (1.0f + rippleProgress * 0.48f), ImGui.GetColorU32(new Vector4(accent.X, accent.Y, accent.Z, visual.Pulse * 0.42f)), 32, (1.8f - rippleProgress * 0.6f) * scale);
                }

                draw.AddCircleFilled(center, radius, ImGui.GetColorU32(circleColor), 32);
                if (IsGeminiAnime && enabled)
                {
                    draw.AddCircle(center, radius - 0.8f * scale, ImGui.GetColorU32(new Vector4(GeminiSkinAssets.StarGold.X, GeminiSkinAssets.StarGold.Y, GeminiSkinAssets.StarGold.Z, 0.72f)), 32, 1.35f * scale);
                }
                else if (IsDeepSeekWhale && enabled)
                {
                    draw.AddCircle(center, radius - 0.8f * scale, ImGui.GetColorU32(new Vector4(DeepSeekSkinAssets.FoamWhite.X, DeepSeekSkinAssets.FoamWhite.Y, DeepSeekSkinAssets.FoamWhite.Z, 0.75f)), 32, 1.35f * scale);
                }
                else if (IsClaude && enabled)
                {
                    draw.AddCircle(center, radius - 0.8f * scale, ImGui.GetColorU32(new Vector4(ClaudeSkinAssets.Gold.X, ClaudeSkinAssets.Gold.Y, ClaudeSkinAssets.Gold.Z, 0.80f)), 32, 1.35f * scale);
                }

                if (morphPlayPause)
                {
                    DrawMorphingPlayPause(draw, center, animatedSize, size, scale, alpha, playPauseMorph, isButtonAnimating);
                }
                else
                {
                    DrawIcon(draw, icon, center, animatedSize, size, scale, new Vector4(1f, 1f, 1f, alpha), isButtonAnimating);
                }
            }
        }
        else
        {
            var pillRadius = size * (0.52f + visual.Hover * 0.06f - visual.Press * 0.04f) * extraScale;
            if (IsJokebear)
            {
                JokebearSkinAssets.DrawDoodleButtonBackplate(draw, center, pillRadius, scale, visual.Hover, visual.Press, visual.Pulse, toggled, enabled);
                var lift = new Vector2(visual.Press * 0.9f * scale, (visual.Press * 1.1f - visual.Hover * 0.8f) * scale);
                var iconColor = toggled
                    ? new Vector4(JokebearSkinAssets.PaperCream.X, JokebearSkinAssets.PaperCream.Y, JokebearSkinAssets.PaperCream.Z, enabled ? 0.98f : 0.45f)
                    : new Vector4(JokebearSkinAssets.InkBlack.X, JokebearSkinAssets.InkBlack.Y, JokebearSkinAssets.InkBlack.Z, alpha);
                DrawIcon(draw, icon, center + lift, animatedSize, size, scale, iconColor, isButtonAnimating);
            }
            else if (IsGpt)
            {
                GptSkinAssets.DrawArcaneButtonBackplate(draw, center, pillRadius, scale, visual.Hover, visual.Press, visual.Pulse, toggled, enabled);
                var iconColor = toggled
                    ? new Vector4(GptSkinAssets.MirrorSilver.X, GptSkinAssets.MirrorSilver.Y, GptSkinAssets.MirrorSilver.Z, enabled ? 1f : 0.45f)
                    : new Vector4(ink.X, ink.Y, ink.Z, alpha);
                DrawIcon(draw, icon, center, animatedSize, size, scale, iconColor, isButtonAnimating);
            }
            else
            {
                if (enabled && toggled)
                {
                    var toggleBg = (IsDark || IsCustomTheme || IsGeminiAnime || IsClaude || plugin.Config.UseCustomAccentInPreset)
                        ? accent
                        : new Vector4(LightInk.X, LightInk.Y, LightInk.Z, 0.90f + visual.Hover * 0.08f);
                    draw.AddCircleFilled(center, pillRadius, ImGui.GetColorU32(toggleBg), 24);
                }
                else if (enabled && visual.Hover > 0.01f)
                {
                    var hoverBg = IsDark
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
                DrawIcon(draw, icon, center, animatedSize, size, scale, iconColor, isButtonAnimating);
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
                SetPaddedTooltip(tip);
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

        var useCrispIcons = plugin.Config.UseVectorIconRenderer;
        var iconSharpness = GetCurrentIconSharpness();
        var drewPlay = playAlpha <= 0.01f
            || plugin.IconAtlas.TryDraw(draw, HdIcon.Play, center, iconBaseSize * (1f - 0.28f * t), new Vector4(1f, 1f, 1f, playAlpha), t * 0.42f, useCrispIcons, iconSharpness, animating: smooth, baseDrawSize: restIconSize);
        var drewPause = pauseAlpha <= 0.01f
            || plugin.IconAtlas.TryDraw(draw, HdIcon.Pause, center, iconBaseSize * (0.72f + 0.28f * t), new Vector4(1f, 1f, 1f, pauseAlpha), -(1f - t) * 0.30f, useCrispIcons, iconSharpness, animating: smooth, baseDrawSize: restIconSize);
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

    private void DrawCrispText(ImDrawListPtr draw, ImFontPtr font, float fontSize, Vector2 pos, uint color, string text, float boldOffset = 0f)
    {
        var snapped = new Vector2(MathF.Round(pos.X), MathF.Round(pos.Y));
        var currentSize = MathF.Max(1f, ImGui.GetFontSize());
        var useNative = MathF.Abs(fontSize - currentSize) < 0.01f;
        var renderSize = useNative ? fontSize : fontSize * (font.FontSize / currentSize);
        if (plugin.Config.TextShadow)
        {
            var sourceAlpha = ((color >> 24) & 0xFFu) / 255f;
            var shadowAlpha = sourceAlpha * plugin.Config.TextShadowOpacity;
            if (shadowAlpha > 0.01f)
            {
                var shadowColor = ImGui.GetColorU32(new Vector4(0f, 0f, 0f, shadowAlpha));
                if (useNative)
                {
                    draw.AddText(snapped + new Vector2(1f, 1f), shadowColor, text);
                }
                else
                {
                    draw.AddText(font, renderSize, snapped + new Vector2(1f, 1f), shadowColor, text);
                }
            }
        }

        if (useNative)
        {
            draw.AddText(snapped, color, text);
            if (boldOffset > 0.01f)
            {
                draw.AddText(new Vector2(snapped.X + boldOffset, snapped.Y), color, text);
            }
        }
        else
        {
            draw.AddText(font, renderSize, snapped, color, text);
            if (boldOffset > 0.01f)
            {
                draw.AddText(font, renderSize, new Vector2(snapped.X + boldOffset, snapped.Y), color, text);
            }
        }
    }

    private void DrawNativeText(ImDrawListPtr draw, Vector2 pos, uint color, string text)
    {
        var snapped = new Vector2(MathF.Round(pos.X), MathF.Round(pos.Y));
        if (plugin.Config.TextShadow)
        {
            var sourceAlpha = ((color >> 24) & 0xFFu) / 255f;
            var shadowAlpha = sourceAlpha * plugin.Config.TextShadowOpacity;
            if (shadowAlpha > 0.01f)
            {
                var shadowColor = ImGui.GetColorU32(new Vector4(0f, 0f, 0f, shadowAlpha));
                draw.AddText(snapped + new Vector2(1f, 1f), shadowColor, text);
            }
        }

        draw.AddText(snapped, color, text);
    }

    private VectorTextSpec BuildVectorTextSpec(string text, float fontSize, uint color, bool bold)
    {
        // Dear ImGui packs uint color in ABGR order (R in low byte).
        var r = color & 0xFFu;
        var g = (color >> 8) & 0xFFu;
        var b = (color >> 16) & 0xFFu;
        var fillRgb = (r << 16) | (g << 8) | b;

        var tuning = VectorRenderTuning.Resolve(
            plugin.Config,
            IsDark,
            fontSize,
            frameViewportHeight);

        uint outlineRgba;
        if (tuning.AutoOutlineColor)
        {
            var lum = (r * 0.2126f + g * 0.7152f + b * 0.0722f) / 255f;
            outlineRgba = lum >= 0.48f ? 0xE8080A10u : 0xE0FCFDFDu;
        }
        else
        {
            var oc = tuning.CustomOutlineColor;
            var or = (uint)Math.Clamp((int)MathF.Round(oc.X * 255f), 0, 255);
            var og = (uint)Math.Clamp((int)MathF.Round(oc.Y * 255f), 0, 255);
            var ob = (uint)Math.Clamp((int)MathF.Round(oc.Z * 255f), 0, 255);
            var oa = (uint)Math.Clamp((int)MathF.Round(oc.W * 255f), 0, 255);
            outlineRgba = (oa << 24) | (or << 16) | (og << 8) | ob;
        }

        return new VectorTextSpec(
            text,
            plugin.Config.FontSource,
            plugin.VectorTextCache.ResolveFontPath(plugin.Config),
            (int)MathF.Max(1f, MathF.Round(fontSize)),
            bold,
            fillRgb,
            (int)MathF.Round(tuning.OutlineThicknessPx * 100f),
            outlineRgba,
            (int)MathF.Round(tuning.ShadowOpacity * 100f),
            (int)MathF.Round(tuning.TextSharpness * 100f),
            (int)MathF.Round(plugin.Config.FontWeight * 100f),
            tuning.Supersampling);
    }

    private void PrewarmVectorLine(string text, float fontSize, Vector4 color, bool bold)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        var spec = BuildVectorTextSpec(text, fontSize, ImGui.GetColorU32(color), bold);
        plugin.VectorTextCache.TryGetOrQueue(spec, out _);
    }

    private float DrawMarqueeText(
        ImDrawListPtr draw,
        string text,
        Vector2 pos,
        Vector2 laneSize,
        float fontSize,
        uint color,
        bool bold,
        float elapsed,
        bool isTimedLyric = false,
        float availableDurationSeconds = 0f,
        float? fixedOffset = null,
        bool allowSubpixelY = false,
        IFontHandle? fallbackFont = null)
    {
        if (laneSize.X <= 1f || string.IsNullOrEmpty(text))
        {
            return 0f;
        }

        fontSize = MathF.Max(1f, MathF.Round(fontSize));

        if (plugin.Config.UseVectorTextRenderer && plugin.Config.FontSource != OverlayFontSource.GameAxis)
        {
            var alpha = ((color >> 24) & 0xFFu) / 255f;
            if (alpha <= 0.005f)
            {
                return 0f;
            }

            var spec = BuildVectorTextSpec(text, fontSize, color, bold);

            if (plugin.VectorTextCache.TryGetOrQueue(spec, out var vecEntry) && vecEntry is not null)
            {
                var vecWidth = vecEntry.AdvanceWidth;
                var vecOverflow = MathF.Max(0f, vecWidth - laneSize.X);
                var vecOverflowing = vecOverflow > 0.5f;
                var vecGap = Math.Max(0f, plugin.Config.MarqueeGap);
                var vecScroll = fixedOffset.HasValue
                    ? new LyricScrollResult(
                        Math.Clamp(fixedOffset.Value, 0f, MathF.Max(0f, vecWidth + vecGap)),
                        0f,
                        0f,
                        0f,
                        0f,
                        isTimedLyric && plugin.Config.AutoAdaptiveLyricSpeed)
                    : LyricScrollMath.Compute(
                        vecWidth,
                        laneSize.X,
                        fontSize,
                        elapsed,
                        availableDurationSeconds,
                        plugin.Config.MarqueeSpeed,
                        vecGap,
                        plugin.Config.AutoAdaptiveLyricSpeed,
                        isTimedLyric);
                var vecOffset = vecScroll.OffsetPx;
                var vecWrap = vecOverflowing && !vecScroll.IsAdaptive;
                // Use sub-pixel DX11 linear sampling while actively scrolling so slow speeds
                // (e.g. 32px/s) glide at true 60/120/144+ FPS instead of 32-FPS 1px stepping;
                // snap to exact integers when stationary for razor-sharp static reading.
                var vecMovingX = vecOverflowing
                    && !fixedOffset.HasValue
                    && (vecScroll.IsAdaptive
                        ? (vecOffset > 0.01f && vecOffset < vecOverflow - 0.01f)
                        : (elapsed > LyricScrollMath.ClassicLeadDelaySeconds));

                // Expand vertical clip by PadPx so rounded outlines and radial shadows never clip.
                var clipPad = vecEntry.PadPx;
                draw.PushClipRect(
                    new Vector2(pos.X, pos.Y - clipPad),
                    new Vector2(pos.X + laneSize.X, pos.Y + laneSize.Y + clipPad),
                    true);
                try
                {
                    var drawX = (vecMovingX ? (pos.X - vecOffset) : MathF.Round(pos.X - vecOffset)) - vecEntry.PadPx;
                    var drawY = (allowSubpixelY ? (pos.Y - vecEntry.TopTrimPx) : MathF.Round(pos.Y - vecEntry.TopTrimPx)) - vecEntry.PadPx;
                    var tint = ColorPack.Rgba(1f, 1f, 1f, alpha);
                    draw.AddImage(
                        vecEntry.Texture.Handle,
                        new Vector2(drawX, drawY),
                        new Vector2(drawX + vecEntry.Width, drawY + vecEntry.Height),
                        Vector2.Zero,
                        Vector2.One,
                        tint);

                    if (vecWrap)
                    {
                        var wrappedX = drawX + (vecMovingX ? (vecWidth + vecGap) : MathF.Round(vecWidth + vecGap));
                        draw.AddImage(
                            vecEntry.Texture.Handle,
                            new Vector2(wrappedX, drawY),
                            new Vector2(wrappedX + vecEntry.Width, drawY + vecEntry.Height),
                            Vector2.Zero,
                            Vector2.One,
                            tint);
                    }
                }
                finally
                {
                    draw.PopClipRect();
                }

                return vecOffset;
            }
        }

        IFontHandle? exactFont;
        if (plugin.Config.FontSource == OverlayFontSource.GameAxis
            && fallbackFont is { Available: true }
            && ((ReferenceEquals(fallbackFont, PrimaryFont) && MathF.Abs(fontSize - cachedGameAxisPrimaryPx) < 0.5f)
                || (ReferenceEquals(fallbackFont, BodyFont) && MathF.Abs(fontSize - cachedGameAxisSecondaryPx) < 0.5f)))
        {
            exactFont = fallbackFont;
        }
        else
        {
            exactFont = plugin.FontManager.GetCachedFont(fontSize, preferMediumFallback: bold);
        }

        var exactReady = exactFont is not null && (ReferenceEquals(exactFont, preDrawFontHandle) || exactFont.Available);
        using var cachedFont = PushFontIfDifferent(exactReady ? exactFont : fallbackFont);

        // Apply a small controlled second pass for the native fallback path. Vector text
        // receives the same weight through VectorTextSpec, so both paths stay visually close.
        var fontWeight = Math.Clamp(plugin.Config.FontWeight, 0f, 1f);
        var boldOffset = plugin.Config.FontSource == OverlayFontSource.GameAxis
            ? (bold ? 1f : 0f)
            : Math.Clamp((fontWeight - 0.45f) * 0.70f, 0f, 0.38f);
        var useFauxBold = boldOffset > 0.01f;
        var font = ImGui.GetFont();
        var textWidth = exactReady
            ? ImGui.CalcTextSize(text).X + boldOffset
            : ImGui.CalcTextSize(text).X * (fontSize / Math.Max(1f, ImGui.GetFontSize())) + boldOffset;
        var overflowing = textWidth > laneSize.X + 0.5f;
        var gap = Math.Max(0f, plugin.Config.MarqueeGap);
        var scroll = fixedOffset.HasValue
            ? new LyricScrollResult(
                Math.Clamp(fixedOffset.Value, 0f, MathF.Max(0f, textWidth + gap)),
                0f,
                0f,
                0f,
                0f,
                isTimedLyric && plugin.Config.AutoAdaptiveLyricSpeed)
            : LyricScrollMath.Compute(
                textWidth,
                laneSize.X,
                fontSize,
                elapsed,
                availableDurationSeconds,
                plugin.Config.MarqueeSpeed,
                gap,
                plugin.Config.AutoAdaptiveLyricSpeed,
                isTimedLyric);
        var offset = scroll.OffsetPx;
        var wrap = overflowing && !scroll.IsAdaptive;

        draw.PushClipRect(pos, pos + laneSize, true);
        try
        {
            var origin = new Vector2(pos.X - offset, pos.Y);
            if (exactReady)
            {
                DrawNativeText(draw, origin, color, text);
                if (useFauxBold)
                {
                    draw.AddText(new Vector2(MathF.Round(origin.X) + boldOffset, MathF.Round(origin.Y)), color, text);
                }

                if (wrap)
                {
                    var wrapped = new Vector2(origin.X + textWidth + gap, origin.Y);
                    DrawNativeText(draw, wrapped, color, text);
                    if (useFauxBold)
                    {
                        draw.AddText(new Vector2(MathF.Round(wrapped.X) + boldOffset, MathF.Round(wrapped.Y)), color, text);
                    }
                }
            }
            else
            {
                DrawCrispText(draw, font, fontSize, origin, color, text, useFauxBold ? boldOffset : 0f);

                if (wrap)
                {
                    var wrapped = new Vector2(origin.X + textWidth + gap, origin.Y);
                    DrawCrispText(draw, font, fontSize, wrapped, color, text, useFauxBold ? boldOffset : 0f);
                }
            }
        }
        finally
        {
            draw.PopClipRect();
        }

        return offset;
    }

    private float UpdateIdleSecondaryMarquee(string text)
    {
        if (!string.Equals(text, lastIdleSecondaryMarquee, StringComparison.Ordinal))
        {
            lastIdleSecondaryMarquee = text;
            idleSecondaryMarqueeStartedAt = frameNowTime;
        }

        return (float)Math.Max(0.0, frameNowTime - idleSecondaryMarqueeStartedAt);
    }

    private float UpdateMarquee(string primary, string secondary)
    {
        if (!string.Equals(primary, lastMarqueePrimary, StringComparison.Ordinal)
            || !string.Equals(secondary, lastMarqueeSecondary, StringComparison.Ordinal))
        {
            lastMarqueePrimary = primary;
            lastMarqueeSecondary = secondary;
            marqueeStartedAt = frameNowTime;
        }

        return (float)Math.Max(0.0, frameNowTime - marqueeStartedAt);
    }

    private (float PrimaryRaw, float SecondaryRaw) GetPrimaryAndSecondaryRawSizes()
    {
        if (plugin.Config.FontSource != OverlayFontSource.GameAxis)
        {
            return (plugin.FontManager.PrimarySizePx, plugin.FontManager.BodySizePx);
        }

        var atlasVersion = plugin.FontManager.AtlasVersion;
        var globalScale = ImGuiHelpers.GlobalScale;
        var primaryReq = plugin.FontManager.PrimarySizePx;
        var secondaryReq = plugin.FontManager.BodySizePx;
        if (cachedGameAxisAtlasVersion != atlasVersion
            || MathF.Abs(cachedGameAxisGlobalScale - globalScale) > 0.0005f
            || cachedGameAxisPrimaryReqPx != primaryReq
            || cachedGameAxisSecondaryReqPx != secondaryReq)
        {
            var bothReady = PrimaryFont is { Available: true } && BodyFont is { Available: true };
            using (PushFontIfDifferent(PrimaryFont))
            {
                cachedGameAxisPrimaryPx = PrimaryFont is { Available: true } ? ImGui.GetFontSize() : primaryReq;
            }

            using (PushFontIfDifferent(BodyFont))
            {
                cachedGameAxisSecondaryPx = BodyFont is { Available: true } ? ImGui.GetFontSize() : secondaryReq;
            }

            if (bothReady)
            {
                cachedGameAxisAtlasVersion = atlasVersion;
                cachedGameAxisGlobalScale = globalScale;
                cachedGameAxisPrimaryReqPx = primaryReq;
                cachedGameAxisSecondaryReqPx = secondaryReq;
            }
        }

        return (cachedGameAxisPrimaryPx, cachedGameAxisSecondaryPx);
    }

    private IDisposable PushFontIfDifferent(IFontHandle? handle) =>
        handle is { Available: true } && !ReferenceEquals(handle, preDrawFontHandle)
            ? handle.Push()
            : EmptyScope.Instance;

    private static IDisposable PushFont(IFontHandle? handle) =>
        handle is { Available: true } ? handle.Push() : EmptyScope.Instance;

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

    private static float EaseInCubic(float t)
    {
        var c = Math.Clamp(t, 0f, 1f);
        return c * c * c;
    }

    private static void DrawEllipticalDisc(ImDrawListPtr draw, Vector2 center, float rx, float ry, uint color, int segments)
    {
        if (rx <= 0.25f || ry <= 0.25f)
        {
            return;
        }

        draw.PathClear();
        for (var i = 0; i < segments; i++)
        {
            var a = i * (MathF.Tau / segments);
            draw.PathLineTo(center + new Vector2(MathF.Cos(a) * rx, MathF.Sin(a) * ry));
        }

        draw.PathFillConvex(color);
    }

    private static void DrawEllipticalAnnulus(
        ImDrawListPtr draw,
        Vector2 center,
        float innerRx,
        float innerRy,
        float outerRx,
        float outerRy,
        uint color,
        int segments)
    {
        if (outerRx <= 0.25f || outerRy <= 0.25f || segments < 8)
        {
            return;
        }

        // Expand slightly outside outerRx/outerRy to cleanly mask any square cover texture corners
        // while keeping exact perspective-foreshortened ring thickness at every 3D flip angle.
        var step = MathF.Tau / segments;
        var prevCos = 1f;
        var prevSin = 0f;
        for (var i = 1; i <= segments; i++)
        {
            var a = i == segments ? 0f : i * step;
            var curCos = MathF.Cos(a);
            var curSin = MathF.Sin(a);
            var pOut0 = center + new Vector2(prevCos * outerRx, prevSin * outerRy);
            var pOut1 = center + new Vector2(curCos * outerRx, curSin * outerRy);
            var pIn1 = center + new Vector2(curCos * innerRx, curSin * innerRy);
            var pIn0 = center + new Vector2(prevCos * innerRx, prevSin * innerRy);
            draw.AddQuadFilled(pOut0, pOut1, pIn1, pIn0, color);
            prevCos = curCos;
            prevSin = curSin;
        }
    }

    private static void DrawEllipticalRing(ImDrawListPtr draw, Vector2 center, float rx, float ry, uint color, int segments, float thickness)
    {
        if (rx <= 0.25f || ry <= 0.25f || thickness <= 0.1f)
        {
            return;
        }

        draw.PathClear();
        for (var i = 0; i < segments; i++)
        {
            var a = i * (MathF.Tau / segments);
            draw.PathLineTo(center + new Vector2(MathF.Cos(a) * rx, MathF.Sin(a) * ry));
        }

        draw.PathStroke(color, ImDrawFlags.Closed, thickness);
    }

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

    // --- Anti-aliased HD vector icon primitives ---

    private static void DrawRoundCap(ImDrawListPtr draw, Vector2 point, float thickness, uint color) =>
        draw.AddCircleFilled(point, thickness * 0.5f, color, 16);

    private static void DrawSmoothLine(ImDrawListPtr draw, Vector2 p0, Vector2 p1, uint color, float thickness)
    {
        draw.AddLine(p0, p1, color, thickness);
        DrawRoundCap(draw, p0, thickness, color);
        DrawRoundCap(draw, p1, thickness, color);
    }

    private static void FillPolygonAA(ImDrawListPtr draw, uint color, ReadOnlySpan<Vector2> points)
    {
        if (points.Length < 3)
        {
            return;
        }

        draw.PathClear();
        for (var i = 0; i < points.Length; i++)
        {
            draw.PathLineTo(points[i]);
        }

        draw.PathFillConvex(color);
    }

    private static void FillRoundedTriangleAA(ImDrawListPtr draw, uint color, Vector2 p0, Vector2 p1, Vector2 p2, float cornerRadius)
    {
        if (cornerRadius <= 0.1f)
        {
            FillPolygonAA(draw, color, [p0, p1, p2]);
            return;
        }

        static (Vector2 Center, float Radius, float StartAngle, float EndAngle) ComputeCorner(Vector2 prev, Vector2 curr, Vector2 next, float radius)
        {
            var v1 = Vector2.Normalize(prev - curr);
            var v2 = Vector2.Normalize(next - curr);
            var halfAngle = MathF.Acos(Math.Clamp(Vector2.Dot(v1, v2), -0.999f, 0.999f)) * 0.5f;
            var tanHalf = MathF.Tan(halfAngle);
            var dist = radius / MathF.Max(0.15f, tanHalf);
            var maxDist = MathF.Min(Vector2.Distance(prev, curr), Vector2.Distance(next, curr)) * 0.42f;
            if (dist > maxDist)
            {
                dist = maxDist;
                radius = dist * tanHalf;
            }

            var t1 = curr + v1 * dist;
            var t2 = curr + v2 * dist;
            var c = curr + Vector2.Normalize(v1 + v2) * (radius / MathF.Max(0.15f, MathF.Sin(halfAngle)));
            var a1 = MathF.Atan2(t1.Y - c.Y, t1.X - c.X);
            var a2 = MathF.Atan2(t2.Y - c.Y, t2.X - c.X);
            var diff = a2 - a1;
            while (diff > MathF.PI) diff -= MathF.Tau;
            while (diff < -MathF.PI) diff += MathF.Tau;
            return (c, radius, a1, a1 + diff);
        }

        var c0 = ComputeCorner(p2, p0, p1, cornerRadius);
        var c1 = ComputeCorner(p0, p1, p2, cornerRadius);
        var c2 = ComputeCorner(p1, p2, p0, cornerRadius);

        draw.PathClear();
        draw.PathArcTo(c0.Center, c0.Radius, c0.StartAngle, c0.EndAngle, 8);
        draw.PathArcTo(c1.Center, c1.Radius, c1.StartAngle, c1.EndAngle, 8);
        draw.PathArcTo(c2.Center, c2.Radius, c2.StartAngle, c2.EndAngle, 8);
        draw.PathFillConvex(color);
    }

    private static void DrawArrowHead(ImDrawListPtr draw, uint colorValue, Vector2 tip, Vector2 direction, float unit, float length, float halfWidth)
    {
        var normalized = Vector2.Normalize(direction);
        var normal = new Vector2(-normalized.Y, normalized.X);
        var basePoint = tip - normalized * length * unit;
        FillRoundedTriangleAA(draw, colorValue, tip, basePoint + normal * halfWidth * unit, basePoint - normal * halfWidth * unit, 0.55f * unit);
    }

    private static void DrawModeLoop(ImDrawListPtr draw, Vector2 center, float unit, uint colorValue, bool single)
    {
        const int segments = 40;
        var stroke = MathF.Max(1.6f, 1.85f * unit);
        draw.PathClear();
        Vector2 firstPt = default;
        for (var i = 0; i <= segments; i++)
        {
            var radians = (6f + 252f * i / segments) * (MathF.PI / 180f);
            var point = center + new Vector2(MathF.Cos(radians) * 7.6f * unit, (0.2f + MathF.Sin(radians) * 7.0f) * unit);
            if (i == 0) firstPt = point;
            draw.PathLineTo(point);
        }

        draw.PathLineTo(center + new Vector2(5.2f * unit, -5.7f * unit));
        draw.PathStroke(colorValue, ImDrawFlags.None, stroke);
        DrawRoundCap(draw, firstPt, stroke, colorValue);
        DrawArrowHead(draw, colorValue, center + new Vector2(9.2f * unit, -5.0f * unit), new Vector2(1f, 0.18f), unit, 4.2f, 2.9f);

        if (single)
        {
            var top = center + new Vector2(0f, -2.7f * unit);
            var bottom = center + new Vector2(0f, 3.2f * unit);
            var serif = center + new Vector2(-1.8f * unit, -1.0f * unit);
            draw.PathClear();
            draw.PathLineTo(serif);
            draw.PathLineTo(top);
            draw.PathLineTo(bottom);
            draw.PathStroke(colorValue, ImDrawFlags.None, stroke);
            DrawRoundCap(draw, serif, stroke, colorValue);
            DrawRoundCap(draw, bottom, stroke, colorValue);
        }
    }

    private static void DrawCubic(ImDrawListPtr draw, Vector2 center, float unit, uint colorValue, Vector2 p0, Vector2 p1, Vector2 p2, Vector2 p3, float thickness)
    {
        var stroke = MathF.Max(1.6f, thickness * unit);
        var a0 = center + p0 * unit;
        draw.PathClear();
        draw.PathLineTo(a0);
        draw.PathBezierCubicCurveTo(center + p1 * unit, center + p2 * unit, center + p3 * unit, 24);
        draw.PathStroke(colorValue, ImDrawFlags.None, stroke);
        DrawRoundCap(draw, a0, stroke, colorValue);
    }

    private void DrawIcon(ImDrawListPtr draw, ModernIcon icon, Vector2 center, float buttonSize, float restButtonSize, float scale, Vector4 color, bool animating = false)
    {
        if (IsJokebear)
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
            JokebearSkinAssets.DrawDoodleIcon(draw, doodleIcon, center, buttonSize, scale, color, doodleIconAtlas: plugin.JokebearAssets.GetDoodleIconAtlas());
            return;
        }

        if (IsGpt)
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
        if (plugin.IconAtlas.TryDraw(
                draw,
                hdIcon,
                center,
                buttonSize * fillRatio,
                color,
                rotationRadians: 0f,
                useCrispVector: plugin.Config.UseVectorIconRenderer,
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

    private void DrawSpeaker(ImDrawListPtr draw, Vector2 center, float scale, Vector4 color, bool muted, float volumeRatio)
    {
        if (IsJokebear)
        {
            JokebearSkinAssets.DrawDoodleSpeaker(draw, center, scale, color, muted, volumeRatio);
            return;
        }

        if (IsGpt)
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
        if (plugin.IconAtlas.TryDraw(
                draw,
                hdIcon,
                center,
                19f * scale,
                color,
                rotationRadians: 0f,
                useCrispVector: plugin.Config.UseVectorIconRenderer,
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

    private float GetCurrentIconSharpness() =>
        VectorRenderTuning.Resolve(
            plugin.Config,
            IsDark,
            MathF.Round(plugin.Config.PrimaryFontSize * plugin.LayoutScale),
            frameViewportHeight).IconSharpness;

    private sealed class ButtonVisualState
    {
        public float Hover;
        public float Press;
        public float Pulse;
    }

    private sealed class EmptyScope : IDisposable
    {
        public static readonly EmptyScope Instance = new();
        public void Dispose() { }
    }

    private enum ModernIcon
    {
        Previous,
        Play,
        Pause,
        Next,
        Back,
        List,
        ModeCycle,
        ModeSingle,
        ModeRandom,
        ModeOrder,
        Lock,
        Unlock,
        Settings,
        Link,
        Close,
    }
}
