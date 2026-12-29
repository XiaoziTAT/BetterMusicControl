using System.Numerics;
using System.Runtime.InteropServices;
using BetterMusicControl.Core;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;

namespace BetterMusicControl.Windows;

internal sealed class MusicPlaylistWindow : Window, IDisposable
{
    private const float MinSidebarLogicalWidth = 130f;
    private const float MaxSidebarLogicalWidth = 360f;
    private const float MinRightLogicalWidth = 220f;

    private static readonly string[] CachedRowNumbers = Enumerable.Range(1, 512).Select(static n => n.ToString()).ToArray();

    private readonly record struct RowAnimKey(int Index, string Id);
    private readonly record struct SidebarAnimKey(bool IsCreated, int Index, string Id);

    private readonly Plugin plugin;
    private readonly Dictionary<RowAnimKey, float> rowHoverAnims = [];
    private readonly Dictionary<RowAnimKey, float> rowSelectAnims = [];
    private readonly Dictionary<SidebarAnimKey, float> sidebarHoverAnims = [];
    private readonly Dictionary<SidebarAnimKey, float> sidebarSelectAnims = [];
    private readonly Dictionary<string, ISharedImmediateTexture> playlistCoverTextures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, double> missingCoverRetryAt = new(StringComparer.OrdinalIgnoreCase);

    private float currentQueueHoverAnim;
    private float currentQueueSelectAnim;
    private float frameViewportHeight = 1080f;
    private string frameResolvedFontPath = string.Empty;
    private int cachedCreatedCount = -1;
    private string cachedCreatedHeader = "创建的歌单  0";
    private int cachedSubscribedCount = -1;
    private string cachedSubscribedHeader = "收藏的歌单  0";

    private bool stylePushed;
    private IDisposable? preDrawFontScope;
    private IFontHandle? preDrawFontHandle;
    private bool applySize = true;
    private int cachedMetricsAtlasVersion = -1;
    private float cachedMetricsGlobalScale = -1f;
    private float cachedMetricsUiScale = -1f;
    private OverlayFontSource cachedMetricsFontSource = (OverlayFontSource)(-1);
    private int cachedMetricsHeaderReqPx = -1;
    private int cachedMetricsTitleReqPx = -1;
    private int cachedMetricsSubReqPx = -1;
    private float cachedHeaderTitleH;
    private float cachedBodyFontH;
    private float cachedSmallFontH;
    private float cachedLocateTextW;
    private float cachedPlayAllTextW;
    private float cachedUnavailableTextW;
    private float cachedIdxColW;
    private readonly Dictionary<string, Vector2> cachedSubTextSizes = [];
    private bool cachedSubBusy;
    private bool cachedSubLoading;
    private bool cachedSubBrowsing;
    private string cachedSubError = string.Empty;
    private string? cachedSubPlaylistName;
    private int cachedSubCount = -1;
    private string cachedSubtitleText = string.Empty;
    private bool applyPendingPos;
    private Vector2 pendingAnchorPos;
    private Vector2 pendingAnchorSize;
    private Vector2 pendingWindowDrag;
    private double openedAtTime;
    private bool prevLeftMouseDown;
    private bool prevRightMouseDown;
    private float playlistScrollPx;
    private float playlistScrollVisualPx;
    private int pendingScrollToRow = -1;
    private bool snapScrollToPendingRow;
    private float scrollHoverAnim;
    private bool listScrollDragging;
    private float closeHoverAnim;
    private float locateHoverAnim;
    private float playAllHoverAnim;
    private float sidebarToggleHoverAnim;
    private float sidebarAnim;
    private float sidebarLogicalWidth = 192f;
    private float lastAppliedSidebarPx;
    private bool sidebarExpandLeft = true;
    private bool createdGroupExpanded = true;
    private bool subscribedGroupExpanded;
    private float createdGroupAnim = 1f;
    private float subscribedGroupAnim;
    private float sidebarScrollOffset;
    private float sidebarScrollVisual;
    private float sidebarScrollHoverAnim;
    private bool sidebarScrollDragging;
    private float splitterHoverAnim;
    private bool splitterDragging;
    private bool justFinishedSplitterDrag;
    private double lastCoverProbeTime = -10.0;
    private float openAnim;
    private Vector2 lastWindowPos;
    private float lastAppliedConstraintScale = -1f;
    private float lastAppliedUiScale = -1f;
    private OverlayThemeStyle lastAppliedTheme = OverlayThemeStyle.Light;
    private bool lastAppliedHasSidebar;
    private bool lastAppliedSidebarMinOpen;
    private string cachedBackdropPath = string.Empty;
    private bool cachedBackdropExists;
    private ISharedImmediateTexture? cachedBackdropTexture;
    private int lastDrawnFrame = -1;

    private bool HasSidebar => Plugin.SupportsUserPlaylists(plugin.Current.SourceAppUserModelId);

    public bool SuppressedByGameState { get; set; }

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
        OverlayThemeStyle.TransparentLyric => plugin.Config.UseCustomAccentInPreset ? plugin.Config.CustomAccentColor : OverlayColorPresets.DefaultAccent,
        OverlayThemeStyle.Custom => plugin.Config.CustomAccentColor,
        _ => plugin.Config.UseCustomAccentInPreset ? plugin.Config.CustomAccentColor : OverlayColorPresets.DefaultAccent,
    };
    private Vector4 InkColor => IsJokebear ? JokebearSkinAssets.InkBlack : IsGpt ? GptSkinAssets.MirrorSilver : IsClaude ? ClaudeSkinAssets.Cocoa : IsGeminiAnime
        ? GeminiSkinAssets.DeepIndigo
        : (IsDeepSeekWhale
            ? DeepSeekSkinAssets.FoamWhite
            : (IsCustomTheme
                ? plugin.Config.CustomPrimaryTextColor
                : (IsDark ? OverlayColorPresets.DarkInk : OverlayColorPresets.LightInk)));
    private Vector4 MutedColor => IsJokebear ? JokebearSkinAssets.PencilGray : IsGpt ? GptSkinAssets.SilverMist : IsClaude ? ClaudeSkinAssets.Mocha : IsGeminiAnime
        ? GeminiSkinAssets.DustyViolet
        : (IsDeepSeekWhale
            ? DeepSeekSkinAssets.IceMist
            : (IsCustomTheme
                ? plugin.Config.CustomSecondaryTextColor
                : (IsDark ? OverlayColorPresets.DarkMuted : OverlayColorPresets.LightMuted)));

    // Keep Top padding at 0 so the playlist window's transparent rooftop area
    // never overlaps the main overlay's bottom seek bar and eats mouse clicks.
    // Rooftop stickers/badges are drawn with PushClipRectFullScreen() instead.
    private (float Side, float Top, float Bottom) GetOverflowPadding(float scale) => plugin.Config.ThemeStyle switch
    {
        OverlayThemeStyle.GeminiAnime => (6f * scale, 0f, 6f * scale),
        OverlayThemeStyle.DeepSeekWhale => (6f * scale, 0f, 6f * scale),
        OverlayThemeStyle.ClaudeOjousama => (6f * scale, 0f, 6f * scale),
        OverlayThemeStyle.GptDragon => (6f * scale, 0f, 6f * scale),
        OverlayThemeStyle.Jokebear => (8f * scale, 0f, 8f * scale),
        _ => (0f, 0f, 0f),
    };

    private float GetRooftopVisualHeight(float scale) => plugin.Config.ThemeStyle switch
    {
        OverlayThemeStyle.GeminiAnime => 52f * scale,
        OverlayThemeStyle.DeepSeekWhale => 66f * scale,
        OverlayThemeStyle.ClaudeOjousama => 70f * scale,
        OverlayThemeStyle.GptDragon => 112f * scale,
        OverlayThemeStyle.Jokebear => 74f * scale,
        _ => 0f,
    };

    private static bool IsDarkSurface(Vector4 color) =>
        (color.X * 0.2126f + color.Y * 0.7152f + color.Z * 0.0722f) < 0.52f;

    public MusicPlaylistWindow(Plugin plugin)
        : base("BetterMusicControl · 播放列表###BetterMusicControlPlaylist", GetBaseFlags())
    {
        this.plugin = plugin;
        RespectCloseHotkey = true;
    }

    public void RequestSizeApply() => applySize = true;

    public void OnOpened(Vector2 overlayPos, Vector2 overlaySize)
    {
        ArmOutsideClickGuard();
        openAnim = 0f;
        rowHoverAnims.Clear();
        rowSelectAnims.Clear();
        sidebarHoverAnims.Clear();
        sidebarSelectAnims.Clear();
        playlistScrollPx = 0f;
        playlistScrollVisualPx = 0f;
        pendingScrollToRow = Math.Max(0, plugin.PlaylistScrollOffset);
        snapScrollToPendingRow = true;
        createdGroupAnim = createdGroupExpanded ? 1f : 0f;
        subscribedGroupAnim = subscribedGroupExpanded ? 1f : 0f;
        sidebarLogicalWidth = Math.Clamp(plugin.Config.PlaylistSidebarWidth, (int)MinSidebarLogicalWidth, (int)MaxSidebarLogicalWidth);
        sidebarAnim = (HasSidebar && plugin.Config.PlaylistSidebarOpen) ? 1f : 0f;
        lastAppliedSidebarPx = HasSidebar ? MathF.Round(sidebarLogicalWidth * plugin.LayoutScale * sidebarAnim) : 0f;
        splitterDragging = false;
        justFinishedSplitterDrag = false;
        sidebarScrollDragging = false;
        listScrollDragging = false;
        lastCoverProbeTime = -10.0;
        applySize = true;

        if (plugin.Config.PlaylistAttachToOverlay && overlaySize.X > 1f && overlaySize.Y > 1f)
        {
            pendingAnchorPos = overlayPos;
            pendingAnchorSize = overlaySize;
            applyPendingPos = true;
        }
    }

    public void ArmOutsideClickGuard()
    {
        openedAtTime = ImGui.GetTime();
        prevLeftMouseDown = IsVirtualKeyDown(VkLButton);
        prevRightMouseDown = IsVirtualKeyDown(VkRButton);
    }

    public void SyncScrollVisual(int offset)
    {
        pendingScrollToRow = Math.Max(0, offset);
        snapScrollToPendingRow = true;
    }

    public override bool DrawConditions() => !SuppressedByGameState && plugin.PlaylistOpen;

    public override void PreDraw()
    {
        var currentFrame = ImGui.GetFrameCount();
        if (lastDrawnFrame >= 0 && currentFrame - lastDrawnFrame > 1)
        {
            pendingWindowDrag = Vector2.Zero;
            splitterDragging = false;
            sidebarScrollDragging = false;
            listScrollDragging = false;
            ArmOutsideClickGuard();
        }

        // Advance sidebarAnim before computing window width/position so outer window
        // geometry and inner sidebar layout animate in exact 0-frame lockstep.
        var preDt = Math.Clamp(ImGui.GetIO().DeltaTime, 0f, 0.05f);
        var sidebarTarget = (HasSidebar && plugin.Config.PlaylistSidebarOpen) ? 1f : 0f;
        sidebarAnim = ExpApproach(sidebarAnim, sidebarTarget, 18f, preDt);

        var scale = plugin.LayoutScale;
        ApplyConstraints();
        ApplyWindowSizeAndPositionBeforeBegin(scale);
        var baseFont = plugin.FontManager.PlaylistSubFont ?? plugin.FontManager.SmallFont;
        preDrawFontHandle = baseFont is { Available: true } ? baseFont : null;
        preDrawFontScope = PushFont(preDrawFontHandle);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, Math.Clamp(plugin.Config.CornerRadius, 8f, 26f) * scale);
        // Hide ImGui's font-scale-dependent native grip; we render a crisp scale-locked grip in Draw().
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

    public override void OnClose()
    {
        ReleaseCachedTextures();
        if (plugin.PlaylistOpen)
        {
            plugin.ClosePlaylistPanel();
        }
    }

    public void Dispose()
    {
        ReleaseCachedTextures();
    }

    private void ReleaseCachedTextures()
    {
        playlistCoverTextures.Clear();
        cachedBackdropTexture = null;
        cachedBackdropPath = string.Empty;
        cachedBackdropExists = false;
    }

    public override void Draw()
    {
        lastDrawnFrame = ImGui.GetFrameCount();
        var config = plugin.Config;
        var scale = plugin.LayoutScale;
        frameViewportHeight = ImGui.GetMainViewport().Size.Y;
        frameResolvedFontPath = config.UseVectorTextRenderer && config.FontSource != OverlayFontSource.GameAxis
            ? plugin.VectorTextCache.ResolveFontPath(config)
            : string.Empty;
        ImGui.SetWindowFontScale(config.FontSource == OverlayFontSource.GameAxis
            ? 1f / MathF.Max(ImGuiHelpers.GlobalScale, 0.01f)
            : 1f);

        lastWindowPos = ImGui.GetWindowPos();
        var winPos = ImGui.GetCursorScreenPos();
        var winSize = ImGui.GetContentRegionAvail();
        var (padSide, padTop, padBot) = GetOverflowPadding(scale);
        var cardPos = winPos + new Vector2(padSide, padTop);
        var cardSize = winSize - new Vector2(padSide * 2f, padTop + padBot);
        if (cardSize.X < 60f || cardSize.Y < 60f)
        {
            return;
        }

        var deltaTime = Math.Clamp(ImGui.GetIO().DeltaTime, 0f, 0.05f);
        openAnim = Math.Clamp(openAnim + deltaTime / 0.20f, 0f, 1f);
        var openEased = EaseOutCubic(openAnim);
        var openLiftY = (1f - openEased) * 6f * scale;
        var animatedCardPos = cardPos + new Vector2(0f, openLiftY);

        var rootDraw = ImGui.GetWindowDrawList();
        var vtxStart = rootDraw.VtxBuffer.Size;
        DrawSurface(animatedCardPos, cardSize, scale);
        DrawContent(animatedCardPos, cardSize, scale, deltaTime);
        DrawScaleLockedResizeGrip(winPos + new Vector2(0f, openLiftY), winSize, scale);

        if (IsGeminiAnime || IsDeepSeekWhale || IsClaude || IsGpt || IsJokebear)
        {
            var draw = rootDraw;
            var time = (float)ImGui.GetTime();
            draw.PushClipRectFullScreen();
            try
            {
                if (IsGeminiAnime)
                {
                    var bob = MathF.Sin(time * 2.6f) * 1.4f * scale;
                    var peekW = Math.Clamp(cardSize.X * 0.16f, 48f * scale, 62f * scale);
                    var peekBottomCenter = new Vector2(animatedCardPos.X + cardSize.X - 66f * scale, animatedCardPos.Y + 12f * scale + bob);
                    plugin.SkinAssets.TryDrawChibiPeek(draw, peekBottomCenter, peekW, 1f);
                    GeminiSkinAssets.DrawTopBadgePill(
                        draw,
                        new Vector2(animatedCardPos.X + 64f * scale, animatedCardPos.Y),
                        scale,
                        1f,
                        time,
                        plugin.Current.HasSession && plugin.Current.IsPlaying,
                        "PLAYLIST");
                }
                else if (IsDeepSeekWhale)
                {
                    var bob = MathF.Sin(time * 2.2f) * 1.3f * scale;
                    var loungeW = Math.Clamp(cardSize.X * 0.26f, 82f * scale, 92f * scale);
                    var loungeBottom = new Vector2(animatedCardPos.X + cardSize.X - 68f * scale, animatedCardPos.Y + 7f * scale + bob);
                    plugin.DeepSeekAssets.TryDrawLoungingChibi(draw, loungeBottom, loungeW, 1f);
                    DeepSeekSkinAssets.DrawOceanBadgePill(
                        draw,
                        new Vector2(animatedCardPos.X + 66f * scale, animatedCardPos.Y),
                        scale,
                        1f,
                        time,
                        plugin.Current.HasSession && plugin.Current.IsPlaying,
                        "DEEPSEEK");
                }
                else if (IsClaude)
                {
                    var bob = MathF.Sin(time * 2.0f) * 1.2f * scale;
                    var loungeW = Math.Clamp(cardSize.X * 0.26f, 84f * scale, 96f * scale);
                    var loungeBottom = new Vector2(animatedCardPos.X + cardSize.X - 70f * scale, animatedCardPos.Y + 8f * scale + bob);
                    plugin.ClaudeAssets.TryDrawLoungingChibi(draw, loungeBottom, loungeW, 1f);
                    ClaudeSkinAssets.DrawBadgePill(
                        draw,
                        new Vector2(animatedCardPos.X + 70f * scale, animatedCardPos.Y),
                        scale,
                        1f,
                        time,
                        plugin.Current.HasSession && plugin.Current.IsPlaying,
                        "PLAYLIST");
                }
                else if (IsGpt)
                {
                    plugin.GptAssets.DrawPlaylistChibi(
                        draw,
                        animatedCardPos,
                        cardSize,
                        scale,
                        time,
                        plugin.Current.HasSession && plugin.Current.IsPlaying);
                }
                else if (IsJokebear)
                {
                    plugin.JokebearAssets.DrawPlaylistBears(
                        draw,
                        animatedCardPos,
                        cardSize,
                        scale,
                        time,
                        plugin.Current.HasSession && plugin.Current.IsPlaying);
                }
            }
            finally
            {
                draw.PopClipRect();
            }
        }

        if (openEased < 0.999f)
        {
            ApplyLayerAlpha(rootDraw, vtxStart, openEased);
        }

        if (config.PlaylistCloseOnOutsideClick)
        {
            var leftNow = IsVirtualKeyDown(VkLButton);
            var rightNow = IsVirtualKeyDown(VkRButton);
            var hwEdge = (leftNow && !prevLeftMouseDown) || (rightNow && !prevRightMouseDown);
            var hwClicked = hwEdge && IsCurrentProcessForeground();
            prevLeftMouseDown = leftNow;
            prevRightMouseDown = rightNow;

            var imguiClicked = ImGui.IsMouseClicked(ImGuiMouseButton.Left)
                || ImGui.IsMouseClicked(ImGuiMouseButton.Right);
            var anyPopupOpen = ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel);

            if ((imguiClicked || hwClicked)
                && !anyPopupOpen
                && ImGui.GetTime() - openedAtTime > 0.25
                && pendingWindowDrag == Vector2.Zero
                && !splitterDragging
                && !sidebarScrollDragging
                && !listScrollDragging)
            {
                var mouse = ImGui.GetIO().MousePos;
                if (float.IsFinite(mouse.X) && float.IsFinite(mouse.Y) && mouse.X > -1e5f && mouse.Y > -1e5f)
                {
                    var insideWindow = mouse.X >= winPos.X - 4f && mouse.X <= winPos.X + winSize.X + 4f
                        && mouse.Y >= winPos.Y - 4f && mouse.Y <= winPos.Y + winSize.Y + 4f;
                    var insideCard = mouse.X >= cardPos.X && mouse.X <= cardPos.X + cardSize.X
                        && mouse.Y >= cardPos.Y && mouse.Y <= cardPos.Y + cardSize.Y;
                    // Also allow clicking the bottom-right resize grip and themed outer resize borders without closing.
                    var gripMargin = 18f * scale;
                    var insideGrip = mouse.X >= winPos.X + winSize.X - gripMargin && mouse.X <= winPos.X + winSize.X + 2f
                        && mouse.Y >= winPos.Y + winSize.Y - gripMargin && mouse.Y <= winPos.Y + winSize.Y + 2f;
                    var insideOverlay = plugin.OverlayWindow.ContainsScreenPoint(mouse);
                    var insideConfig = plugin.ConfigWindow.ContainsScreenPoint(mouse);
                    if (!insideWindow && !insideCard && !insideGrip && !insideOverlay && !insideConfig)
                    {
                        plugin.ClosePlaylistPanel();
                        return;
                    }
                }
            }
        }
        else
        {
            prevLeftMouseDown = false;
            prevRightMouseDown = false;
        }

        PersistWindowGeometry(scale);
    }

    private static ImGuiWindowFlags GetBaseFlags() =>
        ImGuiWindowFlags.NoTitleBar
        | ImGuiWindowFlags.NoScrollbar
        | ImGuiWindowFlags.NoScrollWithMouse
        | ImGuiWindowFlags.NoBackground
        | ImGuiWindowFlags.NoDocking;

    private void ApplyConstraints()
    {
        var constraintScale = MathF.Max(ImGuiHelpers.GlobalScale, 0.01f);
        var uiScale = plugin.LayoutScale;
        var theme = plugin.Config.ThemeStyle;
        var hasSidebar = HasSidebar;
        var sidebarMinOpen = hasSidebar && plugin.Config.PlaylistSidebarOpen && sidebarAnim >= 0.99f;
        if (MathF.Abs(constraintScale - lastAppliedConstraintScale) < 0.0001f
            && MathF.Abs(uiScale - lastAppliedUiScale) < 0.0001f
            && theme == lastAppliedTheme
            && hasSidebar == lastAppliedHasSidebar
            && sidebarMinOpen == lastAppliedSidebarMinOpen)
        {
            return;
        }

        lastAppliedConstraintScale = constraintScale;
        lastAppliedUiScale = uiScale;
        lastAppliedTheme = theme;
        lastAppliedHasSidebar = hasSidebar;
        lastAppliedSidebarMinOpen = sidebarMinOpen;
        var (padSide, padTop, padBot) = GetOverflowPadding(uiScale);
        var extra = new Vector2(padSide * 2f, padTop + padBot);
        var minSidebarW = sidebarMinOpen ? MinSidebarLogicalWidth * uiScale : 0f;
        var maxExtraW = hasSidebar ? MaxSidebarLogicalWidth * uiScale : 0f;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = (new Vector2(MinRightLogicalWidth * uiScale + minSidebarW, 200f * uiScale) + extra) / constraintScale,
            MaximumSize = (new Vector2(720f * uiScale + maxExtraW, 760f * uiScale) + extra) / constraintScale,
        };
    }

    private void ApplyWindowSizeAndPositionBeforeBegin(float scale)
    {
        if (!splitterDragging)
        {
            sidebarLogicalWidth = Math.Clamp(plugin.Config.PlaylistSidebarWidth, (int)MinSidebarLogicalWidth, (int)MaxSidebarLogicalWidth);
        }

        var (padSide, padTop, padBot) = GetOverflowPadding(scale);
        var sidebarPx = HasSidebar ? MathF.Round(sidebarLogicalWidth * scale * sidebarAnim) : 0f;
        var targetSize = new Vector2(
            Math.Clamp(plugin.Config.PlaylistWindowWidth, (int)MinRightLogicalWidth, 720) * scale + sidebarPx + padSide * 2f,
            Math.Clamp(plugin.Config.PlaylistWindowHeight, 200, 760) * scale + padTop + padBot);

        var sidebarDelta = sidebarPx - lastAppliedSidebarPx;
        var sidebarAnimating = MathF.Abs(sidebarDelta) >= 0.5f;
        lastAppliedSidebarPx = sidebarPx;

        if (applySize || sidebarAnimating)
        {
            ImGui.SetNextWindowSize(targetSize, ImGuiCond.Always);
            applySize = false;
        }
        else
        {
            ImGui.SetNextWindowSize(targetSize, ImGuiCond.FirstUseEver);
        }

        if (pendingWindowDrag != Vector2.Zero)
        {
            lastWindowPos += pendingWindowDrag;
            ImGui.SetNextWindowPos(lastWindowPos, ImGuiCond.Always);
            pendingWindowDrag = Vector2.Zero;
            return;
        }

        if (sidebarAnimating && !applyPendingPos && lastWindowPos != Vector2.Zero)
        {
            var viewport = ImGui.GetMainViewport();
            var vpMin = viewport.WorkPos;
            var vpMax = vpMin + viewport.WorkSize;
            if (sidebarExpandLeft)
            {
                lastWindowPos.X -= sidebarDelta;
            }

            var maxX = MathF.Max(vpMin.X + 8f, vpMax.X - targetSize.X - 8f);
            lastWindowPos.X = MathF.Round(Math.Clamp(lastWindowPos.X, vpMin.X + 8f, maxX));
            ImGui.SetNextWindowPos(lastWindowPos, ImGuiCond.Always);
            return;
        }

        if (applyPendingPos)
        {
            applyPendingPos = false;
            var viewport = ImGui.GetMainViewport();
            var vpMin = viewport.WorkPos;
            var vpMax = vpMin + viewport.WorkSize;
            var gap = 8f * scale;

            // Default below main overlay card; flip above full overlay (clearing rooftop ornaments) if near bottom.
            var desiredY = pendingAnchorPos.Y + pendingAnchorSize.Y + gap - padTop;
            if (desiredY + targetSize.Y > vpMax.Y - 8f)
            {
                var fullTop = MathF.Min(pendingAnchorPos.Y, plugin.OverlayWindow.LastFullWindowRect.Pos.Y);
                desiredY = fullTop - targetSize.Y - gap;
            }

            // Align left edge with overlay (or right edge if overlay is on right half).
            var overlayCenterX = pendingAnchorPos.X + pendingAnchorSize.X * 0.5f;
            var vpCenterX = vpMin.X + viewport.WorkSize.X * 0.5f;
            var desiredX = overlayCenterX > vpCenterX
                ? pendingAnchorPos.X + pendingAnchorSize.X - targetSize.X + padSide
                : pendingAnchorPos.X - padSide;

            var minTopY = vpMin.Y + MathF.Max(8f, GetRooftopVisualHeight(scale));
            var clampedX = Math.Clamp(desiredX, vpMin.X + 8f, MathF.Max(vpMin.X + 8f, vpMax.X - targetSize.X - 8f));
            var clampedY = Math.Clamp(desiredY, minTopY, MathF.Max(minTopY, vpMax.Y - targetSize.Y - 8f));
            lastWindowPos = new Vector2(MathF.Round(clampedX), MathF.Round(clampedY));
            ImGui.SetNextWindowPos(lastWindowPos, ImGuiCond.Always);
        }
    }

    private void PersistWindowGeometry(float scale)
    {
        if (splitterDragging || justFinishedSplitterDrag)
        {
            justFinishedSplitterDrag = false;
            return;
        }

        if (applySize || !ImGui.IsMouseReleased(ImGuiMouseButton.Left))
        {
            return;
        }

        if (HasSidebar && sidebarAnim > 0.02f && sidebarAnim < 0.98f)
        {
            return;
        }

        var safeScale = MathF.Max(scale, 0.01f);
        var (padSide, padTop, padBot) = GetOverflowPadding(scale);
        var logical = (ImGui.GetWindowSize() - new Vector2(padSide * 2f + lastAppliedSidebarPx, padTop + padBot)) / safeScale;
        var width = Math.Clamp((int)MathF.Round(logical.X), (int)MinRightLogicalWidth, 720);
        var height = Math.Clamp((int)MathF.Round(logical.Y), 200, 760);
        if (Math.Abs(plugin.Config.PlaylistWindowWidth - width) < 2
            && Math.Abs(plugin.Config.PlaylistWindowHeight - height) < 2)
        {
            return;
        }

        plugin.Config.PlaylistWindowWidth = width;
        plugin.Config.PlaylistWindowHeight = height;
        plugin.SaveConfig();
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

    private void DrawSurface(Vector2 pos, Vector2 size, float scale)
    {
        var config = plugin.Config;
        var radius = Math.Clamp(config.CornerRadius, 8f, 26f) * scale;
        var draw = ImGui.GetWindowDrawList();
        var end = pos + size;
        var darkSurface = IsDark;

        // Soft backdrop when enabled (cached per path so no per-frame File.Exists / GetFromFile on UI thread)
        var backdropPath = config.ShowCoverBackdrop ? (plugin.Current.BlurredCoverPath ?? string.Empty) : string.Empty;
        if (!string.Equals(backdropPath, cachedBackdropPath, StringComparison.Ordinal))
        {
            cachedBackdropPath = backdropPath;
            cachedBackdropExists = backdropPath.Length > 0 && File.Exists(backdropPath);
            cachedBackdropTexture = cachedBackdropExists
                ? plugin.TextureProvider.GetFromFile(backdropPath)
                : null;
        }

        if (cachedBackdropTexture is not null && config.CoverBackdropOpacity > 0.005f)
        {
            try
            {
                var tex = cachedBackdropTexture.GetWrapOrDefault();
                if (tex != null)
                {
                    var strength = config.CoverBackdropOpacity * 0.65f;
                    draw.AddImageRounded(
                        tex.Handle,
                        pos,
                        end,
                        Vector2.Zero,
                        Vector2.One,
                        ImGui.GetColorU32(new Vector4(1f, 1f, 1f, Math.Clamp(strength, 0f, 1f))),
                        radius);
                }
            }
            catch
            {
            }
        }

        if (IsGeminiAnime)
        {
            var bgOpacityGemini = MathF.Max(config.BackgroundOpacity, 0.86f);
            var borderOpacityGemini = MathF.Max(config.BorderOpacity, 0.65f);
            GeminiSkinAssets.DrawStarlightCardSurface(
                draw,
                pos,
                size,
                radius,
                bgOpacityGemini,
                borderOpacityGemini,
                scale,
                hoverEased: 0.25f,
                time: (float)ImGui.GetTime(),
                isPlaylist: true);
            return;
        }

        if (IsClaude)
        {
            ClaudeSkinAssets.DrawTeaPartyCard(
                draw,
                pos,
                size,
                radius,
                MathF.Max(config.BackgroundOpacity, 0.88f),
                MathF.Max(config.BorderOpacity, 0.65f),
                scale,
                hoverEased: 0.25f,
                time: (float)ImGui.GetTime(),
                activity: plugin.Current.HasSession && plugin.Current.IsPlaying ? 1f : 0.2f,
                isPlaylist: true);
            return;
        }

        if (IsJokebear)
        {
            JokebearSkinAssets.DrawDoodleWindowCard(
                draw,
                pos,
                size,
                radius,
                MathF.Max(config.BackgroundOpacity, 0.92f),
                MathF.Max(config.BorderOpacity, 0.85f),
                scale,
                hoverEased: 0.25f,
                time: (float)ImGui.GetTime(),
                activity: plugin.Current.HasSession && plugin.Current.IsPlaying ? 1f : 0.2f,
                isPlaylist: true,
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
                MathF.Max(config.BackgroundOpacity, 0.88f),
                MathF.Max(config.BorderOpacity, 0.72f),
                scale,
                hoverEased: 0.25f,
                time: (float)ImGui.GetTime(),
                activity: plugin.Current.HasSession && plugin.Current.IsPlaying ? 1f : 0.2f,
                isPlaylist: true,
                magicCircleTexture: plugin.GptAssets.GetMagicCircleTexture());
            return;
        }

        if (IsDeepSeekWhale)
        {
            var bgOpacityOcean = MathF.Max(config.BackgroundOpacity, 0.82f);
            var borderOpacityOcean = MathF.Max(config.BorderOpacity, 0.65f);
            DeepSeekSkinAssets.DrawOceanAquariumCard(
                draw,
                pos,
                size,
                radius,
                bgOpacityOcean,
                borderOpacityOcean,
                scale,
                hoverEased: 0.25f,
                time: (float)ImGui.GetTime(),
                activity: plugin.Current.HasSession && plugin.Current.IsPlaying ? 1f : 0.2f,
                isPlaylist: true);
            return;
        }

        // Ensure playlist remains legible even when main overlay uses very low background opacity
        var bgOpacity = MathF.Max(config.BackgroundOpacity, 0.72f);
        Vector4 fill;
        if (IsCustomTheme)
        {
            var c = config.CustomBackgroundColor;
            fill = new Vector4(c.X, c.Y, c.Z, bgOpacity);
        }
        else if (darkSurface)
        {
            fill = new Vector4(0.092f, 0.104f, 0.138f, bgOpacity);
        }
        else
        {
            fill = new Vector4(0.972f, 0.978f, 0.988f, MathF.Max(bgOpacity, 0.90f));
        }

        draw.AddRectFilled(pos, end, ImGui.GetColorU32(fill), radius);

        var borderOpacity = MathF.Max(config.BorderOpacity, 0.35f);
        var borderColor = darkSurface
            ? new Vector4(0.88f, 0.93f, 1f, 0.16f * borderOpacity)
            : new Vector4(0.16f, 0.20f, 0.27f, 0.14f * borderOpacity);
        draw.AddRect(
            pos + new Vector2(0.5f * scale),
            end - new Vector2(0.5f * scale),
            ImGui.GetColorU32(borderColor),
            radius,
            ImDrawFlags.None,
            1.1f * scale);
    }

    private void DrawContent(Vector2 cardPos, Vector2 cardSize, float scale, float deltaTime)
    {
        var draw = ImGui.GetWindowDrawList();
        var hasSidebar = HasSidebar;
        var maxVisualSidebar = MathF.Max(0f, cardSize.X - 180f * scale);
        var sidebarWidth = hasSidebar
            ? MathF.Min(maxVisualSidebar, MathF.Round(sidebarLogicalWidth * scale * sidebarAnim))
            : 0f;
        var mainOriginX = cardPos.X + sidebarWidth;
        var padX = 16f * scale;
        var left = mainOriginX + padX;
        var right = cardPos.X + cardSize.X - padX;

        var headerFont = plugin.FontManager.PlaylistHeaderFont ?? plugin.FontManager.TitleFont;
        var titleFont = plugin.FontManager.PlaylistTitleFont ?? plugin.FontManager.BodyFont;
        var subFont = plugin.FontManager.PlaylistSubFont ?? plugin.FontManager.SmallFont;

        var atlasVersion = plugin.FontManager.AtlasVersion;
        var globalScale = ImGuiHelpers.GlobalScale;
        var fontSource = plugin.Config.FontSource;
        var headerReqPx = plugin.FontManager.PlaylistHeaderSizePx;
        var titleReqPx = plugin.FontManager.PlaylistTitleSizePx;
        var subReqPx = plugin.FontManager.PlaylistSubSizePx;
        if (cachedMetricsAtlasVersion != atlasVersion
            || MathF.Abs(cachedMetricsGlobalScale - globalScale) > 0.0005f
            || MathF.Abs(cachedMetricsUiScale - scale) > 0.0005f
            || cachedMetricsFontSource != fontSource
            || cachedMetricsHeaderReqPx != headerReqPx
            || cachedMetricsTitleReqPx != titleReqPx
            || cachedMetricsSubReqPx != subReqPx)
        {
            var allReady = headerFont is { Available: true } && titleFont is { Available: true } && subFont is { Available: true };
            if (fontSource == OverlayFontSource.GameAxis)
            {
                using (PushFontIfDifferent(headerFont))
                {
                    cachedHeaderTitleH = headerFont is { Available: true } ? ImGui.GetFontSize() : headerReqPx;
                }

                using (PushFontIfDifferent(titleFont))
                {
                    cachedBodyFontH = titleFont is { Available: true } ? ImGui.GetFontSize() : titleReqPx;
                }
            }
            else
            {
                cachedHeaderTitleH = headerReqPx;
                cachedBodyFontH = titleReqPx;
            }

            using (PushFontIfDifferent(subFont))
            {
                cachedSmallFontH = subFont is { Available: true } ? ImGui.GetFontSize() : subReqPx;
                var subScale = cachedSmallFontH / MathF.Max(1f, ImGui.GetFontSize());
                cachedLocateTextW = ImGui.CalcTextSize("定位当前").X * subScale;
                cachedPlayAllTextW = ImGui.CalcTextSize("播放全部").X * subScale;
                cachedUnavailableTextW = ImGui.CalcTextSize("不可播放").X * subScale;
                cachedIdxColW = MathF.Max(28f * scale, ImGui.CalcTextSize("9999").X * subScale + 12f * scale);
                cachedSubTextSizes.Clear();
            }

            if (allReady)
            {
                cachedMetricsAtlasVersion = atlasVersion;
                cachedMetricsGlobalScale = globalScale;
                cachedMetricsUiScale = scale;
                cachedMetricsFontSource = fontSource;
                cachedMetricsHeaderReqPx = headerReqPx;
                cachedMetricsTitleReqPx = titleReqPx;
                cachedMetricsSubReqPx = subReqPx;
            }
        }

        var headerTitleH = cachedHeaderTitleH;
        var bodyFontH = cachedBodyFontH;
        var smallFontH = cachedSmallFontH;
        var locateTextW = cachedLocateTextW;
        var playAllTextW = cachedPlayAllTextW;
        var idxColW = cachedIdxColW;

        var headerGap = MathF.Max(4f * scale, smallFontH * 0.28f);
        var headerTopPad = MathF.Max(9f * scale, headerTitleH * 0.36f) + (IsJokebear ? 16f * scale : 0f);
        var headerBottomPad = MathF.Max(9f * scale, smallFontH * 0.50f);
        var headerHeight = MathF.Max(48f * scale, headerTopPad + headerTitleH + headerGap + smallFontH + headerBottomPad);

        if (sidebarWidth >= 4f)
        {
            DrawUserPlaylistsSidebar(
                draw,
                cardPos,
                new Vector2(sidebarWidth, cardSize.Y),
                headerHeight,
                titleFont,
                subFont,
                bodyFontH,
                smallFontH,
                scale,
                deltaTime,
                Math.Clamp(sidebarAnim, 0f, 1f));

            // Interactive vertical splitter between left playlist sidebar and right track list
            var dividerX = cardPos.X + sidebarWidth;
            var alpha = Math.Clamp(sidebarAnim, 0f, 1f);
            var canDragSplitter = hasSidebar && sidebarAnim > 0.96f;
            var splitterHovered = false;
            var splitterActive = false;

            if (canDragSplitter)
            {
                var hitHalfW = 4.5f * scale;
                var hitTop = cardPos.Y + 8f * scale;
                var hitHeight = MathF.Max(16f, cardSize.Y - 16f * scale);
                ImGui.SetCursorScreenPos(new Vector2(dividerX - hitHalfW, hitTop));
                ImGui.InvisibleButton("##PlaylistSidebarSplitter", new Vector2(hitHalfW * 2f, hitHeight));
                splitterHovered = ImGui.IsItemHovered();
                splitterActive = ImGui.IsItemActive();

                if (splitterHovered || splitterActive)
                {
                    ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeEw);
                }

                if (splitterActive)
                {
                    splitterDragging = true;
                    var safeScale = MathF.Max(scale, 0.01f);
                    var minLeftPx = MinSidebarLogicalWidth * scale;
                    var minRightPx = MinRightLogicalWidth * scale;
                    var maxLeftPx = MathF.Max(minLeftPx, MathF.Min(MaxSidebarLogicalWidth * scale, cardSize.X - minRightPx));
                    var newLeftPx = Math.Clamp(ImGui.GetIO().MousePos.X - cardPos.X, minLeftPx, maxLeftPx);
                    var newSidebarLogical = Math.Clamp(newLeftPx / safeScale, MinSidebarLogicalWidth, MaxSidebarLogicalWidth);
                    var newRightLogical = Math.Clamp((cardSize.X - newLeftPx) / safeScale, MinRightLogicalWidth, 720f);
                    sidebarLogicalWidth = newSidebarLogical;
                    plugin.Config.PlaylistSidebarWidth = (int)MathF.Round(newSidebarLogical);
                    plugin.Config.PlaylistWindowWidth = (int)MathF.Round(newRightLogical);
                    lastAppliedSidebarPx = MathF.Round(sidebarLogicalWidth * scale * sidebarAnim);
                }
                else if (splitterDragging)
                {
                    splitterDragging = false;
                    justFinishedSplitterDrag = true;
                    plugin.SaveConfig();
                }
            }
            else
            {
                splitterDragging = false;
            }

            splitterHoverAnim = ExpApproach(splitterHoverAnim, (splitterHovered || splitterActive) ? 1f : 0f, 18f, deltaTime);
            var baseSepCol = IsDark
                ? new Vector4(1f, 1f, 1f, 0.09f * alpha)
                : new Vector4(0.10f, 0.14f, 0.20f, 0.10f * alpha);
            var accent = AccentColor;
            var sepCol = Vector4.Lerp(baseSepCol, new Vector4(accent.X, accent.Y, accent.Z, 0.62f * alpha), splitterHoverAnim);
            var sepThickness = 1f + splitterHoverAnim * 1.2f * scale;
            draw.AddLine(
                new Vector2(dividerX - 0.5f, cardPos.Y + 10f * scale),
                new Vector2(dividerX - 0.5f, cardPos.Y + cardSize.Y - 10f * scale),
                ImGui.GetColorU32(sepCol),
                sepThickness);

            if (splitterHoverAnim > 0.02f)
            {
                var handleH = 26f * scale;
                var handleW = 3f * scale;
                var midY = cardPos.Y + cardSize.Y * 0.5f;
                draw.AddRectFilled(
                    new Vector2(dividerX - handleW * 0.5f - 0.5f, midY - handleH * 0.5f),
                    new Vector2(dividerX + handleW * 0.5f - 0.5f, midY + handleH * 0.5f),
                    ImGui.GetColorU32(new Vector4(accent.X, accent.Y, accent.Z, 0.85f * splitterHoverAnim * alpha)),
                    handleW * 0.5f);
            }
        }
        else
        {
            splitterDragging = false;
            sidebarScrollDragging = false;
        }

        // Generous dynamic vertical spacing so larger playlist fonts never overlap and
        // cleanly reduce the number of visible songs to preserve comfortable visual rhythm.
        var rowLineGap = MathF.Max(4f * scale, MathF.Round(smallFontH * 0.32f));
        var rowVertPad = MathF.Max(12f * scale, MathF.Round((bodyFontH + smallFontH) * 0.42f));
        var rowSpacing = MathF.Max(3f * scale, MathF.Round(bodyFontH * 0.16f));
        var dynamicRowHeight = MathF.Max(42f * scale, bodyFontH + rowLineGap + smallFontH + rowVertPad + rowSpacing);
        var rowCardHeight = MathF.Max(28f * scale, dynamicRowHeight - rowSpacing);

        var closeSize = Math.Clamp(MathF.Max(24f * scale, headerTitleH * 1.15f), 22f * scale, 34f * scale);
        var closePos = new Vector2(right - closeSize, cardPos.Y + (headerHeight - closeSize) * 0.5f);

        var playlist = plugin.Playlist;
        var browsingUserPlaylist = !string.IsNullOrEmpty(plugin.SelectedUserPlaylistId);
        var hasPlayAll = browsingUserPlaylist
            && playlist is not null
            && playlist.Items.Count > 0
            && Plugin.CanPlaySelectedUserPlaylist(plugin.Current.SourceAppUserModelId);
        var hasLocate = !browsingUserPlaylist && playlist is not null && playlist.CurrentIndex >= 0 && playlist.Items.Count > 0;
        var actionPillTextW = hasPlayAll ? playAllTextW : locateTextW;
        var actionPillWidth = MathF.Max(64f * scale, actionPillTextW + 18f * scale);
        var actionPillHeight = MathF.Max(24f * scale, smallFontH + 10f * scale);
        var actionPillPos = new Vector2(closePos.X - actionPillWidth - 8f * scale, cardPos.Y + (headerHeight - actionPillHeight) * 0.5f);
        var hasActionPill = hasPlayAll || hasLocate;

        // Collapsible sidebar toggle button (clean click toggle without tooltip)
        var titleLeft = left;
        var dragLeft = mainOriginX;
        if (hasSidebar)
        {
            var toggleSize = Math.Clamp(MathF.Max(24f * scale, headerTitleH * 1.10f), 22f * scale, 32f * scale);
            var togglePos = new Vector2(left - 2f * scale, cardPos.Y + headerTopPad + (headerTitleH - toggleSize) * 0.5f);
            ImGui.SetCursorScreenPos(togglePos);
            var toggleClicked = ImGui.InvisibleButton("##PlaylistSidebarToggle", new Vector2(toggleSize, toggleSize));
            var toggleHovered = ImGui.IsItemHovered();
            sidebarToggleHoverAnim = ExpApproach(sidebarToggleHoverAnim, toggleHovered ? 1f : 0f, 18f, deltaTime);

            var toggleCenter = togglePos + new Vector2(toggleSize * 0.5f);
            if (sidebarToggleHoverAnim > 0.01f)
            {
                var hoverBg = IsDark
                    ? new Vector4(1f, 1f, 1f, 0.12f * sidebarToggleHoverAnim)
                    : new Vector4(0.12f, 0.16f, 0.22f, 0.09f * sidebarToggleHoverAnim);
                draw.AddRectFilled(togglePos, togglePos + new Vector2(toggleSize), ImGui.GetColorU32(hoverBg), 6f * scale);
            }

            DrawSidebarToggleIcon(draw, toggleCenter, toggleSize * 0.62f, scale, plugin.Config.PlaylistSidebarOpen);

            if (toggleClicked)
            {
                var nextOpen = !plugin.Config.PlaylistSidebarOpen;
                if (nextOpen)
                {
                    var vp = ImGui.GetMainViewport();
                    sidebarExpandLeft = (lastWindowPos.X - vp.WorkPos.X) >= (sidebarLogicalWidth * scale + 12f);
                }

                plugin.Config.PlaylistSidebarOpen = nextOpen;
                plugin.SaveConfig();
            }

            titleLeft = togglePos.X + toggleSize + 8f * scale;
            dragLeft = titleLeft - 2f * scale;
        }

        // Header drag region (keeps buttons clickable)
        var dragRight = hasActionPill ? actionPillPos.X - 6f * scale : closePos.X - 6f * scale;
        if (dragRight > dragLeft + 16f)
        {
            ImGui.SetCursorScreenPos(new Vector2(dragLeft, cardPos.Y));
            ImGui.InvisibleButton("##DetachedPlaylistDrag", new Vector2(dragRight - dragLeft, headerHeight));
            if (ImGui.IsItemActive())
            {
                pendingWindowDrag += ImGui.GetIO().MouseDelta;
            }

            if (ImGui.IsItemHovered())
            {
                ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeAll);
            }
        }

        // Header title & subtitle
        var titleTop = cardPos.Y + headerTopPad;
        var titleBottom = titleTop + headerTitleH;
        var headerTitleText = browsingUserPlaylist && !string.IsNullOrWhiteSpace(plugin.SelectedUserPlaylistName)
            ? plugin.SelectedUserPlaylistName
            : "播放列表";
        {
            var fSize = headerTitleH;
            var titleMaxX = MathF.Max(titleLeft + 10f, dragRight - 4f * scale);
            draw.PushClipRect(new Vector2(titleLeft, titleTop - 4f), new Vector2(titleMaxX, titleTop + fSize + 6f), true);
            try
            {
                DrawCrispText(
                    draw,
                    headerFont,
                    fSize,
                    new Vector2(titleLeft, titleTop),
                    ImGui.GetColorU32(InkColor),
                    headerTitleText,
                    bold: true,
                    fadeClipRightX: titleMaxX);
            }
            finally
            {
                draw.PopClipRect();
            }
        }

        var curSubBusy = plugin.PlaylistBusy;
        var curSubLoading = plugin.PlaylistLoading;
        var curSubError = plugin.PlaylistError ?? string.Empty;
        var curSubName = playlist?.PlaylistName;
        var curSubCount = playlist?.Items.Count ?? -1;
        if (curSubBusy != cachedSubBusy
            || curSubLoading != cachedSubLoading
            || browsingUserPlaylist != cachedSubBrowsing
            || curSubCount != cachedSubCount
            || !string.Equals(curSubError, cachedSubError, StringComparison.Ordinal)
            || !string.Equals(curSubName, cachedSubPlaylistName, StringComparison.Ordinal))
        {
            cachedSubBusy = curSubBusy;
            cachedSubLoading = curSubLoading;
            cachedSubBrowsing = browsingUserPlaylist;
            cachedSubError = curSubError;
            cachedSubPlaylistName = curSubName;
            cachedSubCount = curSubCount;
            cachedSubtitleText = curSubBusy
                ? "正在切换歌曲…"
                : curSubLoading
                    ? (browsingUserPlaylist ? "正在加载歌单歌曲…" : "正在读取播放列表…")
                    : !string.IsNullOrWhiteSpace(curSubError)
                        ? curSubError
                        : playlist is null
                            ? string.Empty
                            : browsingUserPlaylist
                                ? $"共 {curSubCount} 首 · 点击歌曲播放"
                                : string.IsNullOrWhiteSpace(curSubName)
                                    ? $"共 {curSubCount} 首"
                                    : $"{curSubName} · {curSubCount} 首";
        }

        var subtitle = cachedSubtitleText;
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            var subColor = !plugin.PlaylistBusy && !plugin.PlaylistLoading && !string.IsNullOrWhiteSpace(plugin.PlaylistError)
                ? new Vector4(0.92f, 0.36f, 0.30f, 1f)
                : MutedColor;
            var fSize = smallFontH;
            var subMaxX = MathF.Max(left + 10f, dragRight - 4f * scale);
            var subTop = titleBottom + headerGap;
            DrawCrispText(
                draw,
                subFont,
                fSize,
                new Vector2(left, subTop),
                ColorPack.Rgba(subColor),
                subtitle,
                fadeClipRightX: subMaxX);
        }

        // Play-all button (when browsing a user playlist) OR Locate current track button (when viewing live playback queue)
        if (hasPlayAll)
        {
            ImGui.SetCursorScreenPos(actionPillPos);
            var playAllDisabled = plugin.PlaylistBusy;
            if (playAllDisabled)
            {
                ImGui.BeginDisabled();
            }

            var playAllClicked = ImGui.InvisibleButton("##PlaylistPlayAll", new Vector2(actionPillWidth, actionPillHeight));
            if (playAllDisabled)
            {
                ImGui.EndDisabled();
            }

            var playAllHovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
            playAllHoverAnim = ExpApproach(playAllHoverAnim, playAllHovered ? 1f : 0f, 18f, deltaTime);

            var accent = AccentColor;
            draw.AddRectFilled(actionPillPos, actionPillPos + new Vector2(actionPillWidth, actionPillHeight), ColorPack.Rgba(accent, (IsDark ? 0.22f : 0.14f) + playAllHoverAnim * 0.16f), actionPillHeight * 0.5f);
            DrawCrispCenteredText(draw, subFont, smallFontH, actionPillPos, new Vector2(actionPillWidth, actionPillHeight), ColorPack.Rgba(accent), "播放全部", bold: true);

            if (playAllClicked)
            {
                _ = plugin.PlaySelectedUserPlaylistAsync();
            }
        }
        else if (hasLocate && playlist is not null)
        {
            ImGui.SetCursorScreenPos(actionPillPos);
            var locateClicked = ImGui.InvisibleButton("##PlaylistLocateCurrent", new Vector2(actionPillWidth, actionPillHeight));
            var locateHovered = ImGui.IsItemHovered();
            locateHoverAnim = ExpApproach(locateHoverAnim, locateHovered ? 1f : 0f, 18f, deltaTime);

            var accent = AccentColor;
            var pillBg = new Vector4(accent.X, accent.Y, accent.Z, (IsDark ? 0.18f : 0.12f) + locateHoverAnim * 0.14f);
            draw.AddRectFilled(actionPillPos, actionPillPos + new Vector2(actionPillWidth, actionPillHeight), ImGui.GetColorU32(pillBg), actionPillHeight * 0.5f);
            DrawCrispCenteredText(draw, subFont, smallFontH, actionPillPos, new Vector2(actionPillWidth, actionPillHeight), ImGui.GetColorU32(accent), "定位当前", bold: true);

            if (locateClicked)
            {
                var listHeight = MathF.Max(1f, (cardPos.Y + cardSize.Y - 14f * scale) - (cardPos.Y + headerHeight + 8f * scale));
                var visibleRows = Math.Max(1, (int)MathF.Floor(listHeight / dynamicRowHeight));
                var maxOffset = Math.Max(0, playlist.Items.Count - visibleRows);
                var targetRow = Math.Clamp(playlist.CurrentIndex - visibleRows / 2, 0, maxOffset);
                plugin.PlaylistScrollOffset = targetRow;
                pendingScrollToRow = targetRow;
                snapScrollToPendingRow = false;
            }
        }

        // Close button
        ImGui.SetCursorScreenPos(closePos);
        var closeClicked = ImGui.InvisibleButton("##DetachedPlaylistClose", new Vector2(closeSize, closeSize));
        var closeHovered = ImGui.IsItemHovered();
        closeHoverAnim = ExpApproach(closeHoverAnim, closeHovered ? 1f : 0f, 18f, deltaTime);
        var closeCenter = closePos + new Vector2(closeSize * 0.5f);
        if (closeHoverAnim > 0.01f)
        {
            var hoverBg = IsDark
                ? new Vector4(1f, 1f, 1f, 0.12f * closeHoverAnim)
                : new Vector4(0.12f, 0.16f, 0.22f, 0.09f * closeHoverAnim);
            draw.AddCircleFilled(closeCenter, closeSize * 0.5f, ImGui.GetColorU32(hoverBg), 28);
        }

        var iconSharp = VectorRenderTuning.Resolve(
            plugin.Config,
            IsDark,
            MathF.Round(plugin.Config.PrimaryFontSize * scale),
            frameViewportHeight).IconSharpness;
        plugin.IconAtlas.TryDraw(
            draw,
            HdIcon.Close,
            closeCenter,
            closeSize * 0.66f,
            InkColor,
            rotationRadians: 0f,
            useCrispVector: plugin.Config.UseVectorIconRenderer,
            sharpness: iconSharp);
        if (closeHovered)
        {
            SetPaddedTooltip("关闭播放列表");
        }

        if (closeClicked)
        {
            listScrollDragging = false;
            plugin.ClosePlaylistPanel();
            return;
        }

        // Subtle header divider
        var dividerY = cardPos.Y + headerHeight + 2f * scale;
        var dividerColor = IsDark ? new Vector4(1f, 1f, 1f, 0.09f) : new Vector4(0.10f, 0.14f, 0.20f, 0.09f);
        draw.AddLine(new Vector2(left, dividerY), new Vector2(right, dividerY), ImGui.GetColorU32(dividerColor), 1f);

        var listTop = dividerY + 8f * scale;
        var listBottom = cardPos.Y + cardSize.Y - 14f * scale;
        var scrollWidth = 5f * scale;
        var scrollX = right - scrollWidth;
        var rowLeft = left;
        var rowRight = scrollX - 9f * scale;

        void DrawMessage(string message)
        {
            draw.PushClipRect(new Vector2(rowLeft, listTop), new Vector2(right, MathF.Max(listTop + 1f, listBottom)), true);
            try
            {
                DrawCrispText(draw, titleFont, bodyFontH, new Vector2(rowLeft + 2f * scale, listTop + 6f * scale), ImGui.GetColorU32(MutedColor), message);
            }
            finally
            {
                draw.PopClipRect();
            }
        }

        if (plugin.PlaylistLoading && playlist is null)
        {
            listScrollDragging = false;
            DrawMessage(browsingUserPlaylist ? "正在读取歌单歌曲…" : "正在读取播放列表…");
            return;
        }

        if (playlist is null)
        {
            listScrollDragging = false;
            DrawMessage(string.IsNullOrWhiteSpace(plugin.PlaylistError) ? "暂无播放列表数据" : plugin.PlaylistError);
            return;
        }

        var items = playlist.Items;
        if (items.Count == 0)
        {
            listScrollDragging = false;
            DrawMessage(browsingUserPlaylist ? "该歌单暂无歌曲" : "播放列表为空");
            return;
        }

        var listHeight2 = listBottom - listTop;
        if (listHeight2 < 32f * scale)
        {
            listScrollDragging = false;
            return;
        }

        var rowHeight2 = dynamicRowHeight;
        var totalListHeight = items.Count * rowHeight2;
        var maxScrollPx = MathF.Max(0f, totalListHeight - listHeight2);
        var visibleRows2 = Math.Max(1, (int)MathF.Floor(listHeight2 / rowHeight2));

        if (pendingScrollToRow >= 0)
        {
            playlistScrollPx = Math.Clamp(pendingScrollToRow * rowHeight2, 0f, maxScrollPx);
            if (snapScrollToPendingRow)
            {
                playlistScrollVisualPx = playlistScrollPx;
            }

            pendingScrollToRow = -1;
            snapScrollToPendingRow = false;
        }

        playlistScrollPx = Math.Clamp(playlistScrollPx, 0f, maxScrollPx);
        playlistScrollVisualPx = Math.Clamp(playlistScrollVisualPx, 0f, maxScrollPx + listHeight2);

        if (ImGui.IsMouseHoveringRect(new Vector2(rowLeft, listTop), new Vector2(right, listBottom)))
        {
            var wheel = ImGui.GetIO().MouseWheel;
            if (MathF.Abs(wheel) > 0.01f)
            {
                playlistScrollPx = Math.Clamp(playlistScrollPx - wheel * rowHeight2 * 2.15f, 0f, maxScrollPx);
            }
        }

        playlistScrollVisualPx = ExpApproach(playlistScrollVisualPx, playlistScrollPx, 18f, deltaTime);
        plugin.PlaylistScrollOffset = Math.Clamp((int)MathF.Round(playlistScrollPx / MathF.Max(1f, rowHeight2)), 0, Math.Max(0, items.Count - visibleRows2));
        var listScrolling = MathF.Abs(playlistScrollPx - playlistScrollVisualPx) > 0.15f || openAnim < 0.999f;

        if (rowHoverAnims.Count > 240)
        {
            rowHoverAnims.Clear();
        }

        if (rowSelectAnims.Count > 240)
        {
            rowSelectAnims.Clear();
        }

        var firstIndex = Math.Clamp((int)MathF.Floor(playlistScrollVisualPx / rowHeight2), 0, Math.Max(0, items.Count - 1));
        var lastIndex = Math.Clamp((int)MathF.Ceiling((playlistScrollVisualPx + listHeight2) / rowHeight2), firstIndex, items.Count - 1);

        var accentCol = AccentColor;
        var accentColU32 = ColorPack.Rgba(accentCol);
        var inkColU32 = ColorPack.Rgba(InkColor);
        var mutedColU32 = ColorPack.Rgba(MutedColor);
        var mutedIdxColU32 = ColorPack.Rgba(MutedColor, 0.72f);
        var unavailableColU32 = ColorPack.Rgba(0.92f, 0.34f, 0.30f, 1f);
        var playlistBusy = plugin.PlaylistBusy;
        var darkList = IsDark;
        draw.PushClipRect(new Vector2(rowLeft, listTop), new Vector2(rowRight, listBottom), true);
        try
        {
            for (var index = firstIndex; index <= lastIndex; index++)
            {
                var rowTop = listTop + index * rowHeight2 - playlistScrollVisualPx;
                if (rowTop + rowCardHeight < listTop - 2f || rowTop > listBottom + 2f)
                {
                    continue;
                }

                var item = items[index];
                if (item is null)
                {
                    continue;
                }

                var itemId = item.Id ?? string.Empty;
                var itemTitle = item.Title ?? string.Empty;
                var itemArtist = item.Artist ?? string.Empty;
                var rowMin = new Vector2(rowLeft, rowTop);
                var rowMax = new Vector2(rowRight, rowTop + rowCardHeight);
                var rowKey = new RowAnimKey(index, itemId);
                var isCurrent = index == playlist.CurrentIndex;

                // Clamp interactive button hitbox strictly to the visible viewport so partially
                // clipped rows never steal clicks outside the scrollable list area.
                var hitTop = MathF.Max(rowMin.Y, listTop);
                var hitBot = MathF.Min(rowMax.Y, listBottom);
                var hovered = false;
                if (hitBot > hitTop + 1f)
                {
                    ImGui.SetCursorScreenPos(new Vector2(rowMin.X, hitTop));
                    ImGui.PushID(index);
                    var rowDisabled = playlistBusy || item.IsPlayable == false;
                    if (rowDisabled)
                    {
                        ImGui.BeginDisabled();
                    }

                    if (ImGui.InvisibleButton("##DetachedPlaylistRow", new Vector2(MathF.Max(1f, rowMax.X - rowMin.X), hitBot - hitTop))
                        && item.IsPlayable != false)
                    {
                        _ = plugin.PlayPlaylistItemAsync(itemId);
                    }

                    if (rowDisabled)
                    {
                        ImGui.EndDisabled();
                    }

                    ImGui.PopID();
                    hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
                }

                rowHoverAnims.TryGetValue(rowKey, out var prevHover);
                var hoverAmt = ExpApproach(prevHover, hovered ? 1f : 0f, 18f, deltaTime);
                rowHoverAnims[rowKey] = hoverAmt;

                rowSelectAnims.TryGetValue(rowKey, out var prevSelect);
                var selectAmt = ExpApproach(prevSelect, isCurrent ? 1f : 0f, 16f, deltaTime);
                rowSelectAnims[rowKey] = selectAmt;

                if (selectAmt > 0.01f)
                {
                    draw.AddRectFilled(
                        rowMin,
                        rowMax,
                        ColorPack.Rgba(accentCol, ((darkList ? 0.22f : 0.14f) + hoverAmt * 0.06f) * selectAmt),
                        9f * scale);
                }

                if (hoverAmt > 0.01f && selectAmt < 0.99f)
                {
                    var hoverU32 = darkList
                        ? ColorPack.Rgba(1f, 1f, 1f, 0.08f * hoverAmt * (1f - selectAmt))
                        : ColorPack.Rgba(0.10f, 0.14f, 0.22f, 0.065f * hoverAmt * (1f - selectAmt));
                    draw.AddRectFilled(rowMin, rowMax, hoverU32, 9f * scale);
                }

                var textX = rowLeft + idxColW;
                if (isCurrent)
                {
                    var dotPulse = 0.5f + 0.5f * MathF.Sin((float)ImGui.GetTime() * 3.4f);
                    var dotCenter = new Vector2(rowLeft + idxColW * 0.46f, rowTop + rowCardHeight * 0.5f);
                    if (IsGeminiAnime)
                    {
                        GeminiSkinAssets.DrawFourPointStar(
                            draw,
                            dotCenter,
                            (5.2f + dotPulse * 1.4f) * scale,
                            ColorPack.Rgba(GeminiSkinAssets.Periwinkle),
                            ColorPack.Rgba(GeminiSkinAssets.StarGold),
                            1.0f * scale,
                            (float)ImGui.GetTime() * 0.45f);
                    }
                    else if (IsClaude)
                    {
                        draw.AddCircleFilled(dotCenter, (5.0f + dotPulse * 2.2f) * scale, ColorPack.Rgba(ClaudeSkinAssets.Peach, 0.30f * (1f - dotPulse * 0.5f)), 16);
                        ClaudeSkinAssets.DrawSpark(
                            draw,
                            dotCenter,
                            5.4f * scale,
                            (float)ImGui.GetTime() * 0.6f,
                            ColorPack.Rgba(ClaudeSkinAssets.Coral),
                            0.30f,
                            ColorPack.Rgba(ClaudeSkinAssets.Gold));
                    }
                    else if (IsJokebear)
                    {
                        var heartSize = (4.2f + dotPulse * 1.1f) * scale;
                        JokebearSkinAssets.DrawDoodleHeart(
                            draw,
                            dotCenter,
                            heartSize,
                            ColorPack.Rgba(JokebearSkinAssets.BlushCoral, 0.96f),
                            ColorPack.Rgba(JokebearSkinAssets.InkBlack, 0.92f),
                            1.15f * scale);
                    }
                    else if (IsGpt)
                    {
                        draw.AddCircleFilled(dotCenter, (5.2f + dotPulse * 2.2f) * scale, ColorPack.Rgba(GptSkinAssets.IceAstralGlow, 0.26f * (1f - dotPulse * 0.45f)), 16);
                        GptSkinAssets.DrawOpenAiKnot(
                            draw,
                            dotCenter,
                            5.4f * scale,
                            (float)ImGui.GetTime() * 0.65f,
                            ColorPack.Rgba(GptSkinAssets.MirrorSilver),
                            MathF.Max(0.85f, 0.95f * scale),
                            ColorPack.Rgba(GptSkinAssets.IceAstralGlow));
                    }
                    else if (IsDeepSeekWhale)
                    {
                        draw.AddCircle(dotCenter, (4.2f + dotPulse * 2.4f) * scale, ColorPack.Rgba(DeepSeekSkinAssets.SkyPulse, 0.45f * (1f - dotPulse * 0.5f)), 16, 1.1f * scale);
                        DeepSeekSkinAssets.DrawOceanBubble(draw, dotCenter, 3.8f * scale, 0.96f, filledCore: true);
                    }
                    else
                    {
                        draw.AddCircleFilled(dotCenter, (3.2f + dotPulse * 1.5f) * scale, ColorPack.Rgba(accentCol, 0.26f * (1f - dotPulse * 0.45f)), 16);
                        draw.AddCircleFilled(dotCenter, 3.0f * scale, accentColU32, 16);
                    }
                }
                else
                {
                    // Render row indices via native ImGui font + pre-cached strings so scrolling
                    // through hundreds of songs never pollutes the 256-entry VectorTextCache LRU.
                    var idxText = (uint)index < (uint)CachedRowNumbers.Length
                        ? CachedRowNumbers[index]
                        : (index + 1).ToString();
                    DrawCrispCenteredText(
                        draw,
                        subFont,
                        smallFontH,
                        new Vector2(rowLeft, rowTop),
                        new Vector2(idxColW * 0.92f, rowCardHeight),
                        mutedIdxColU32,
                        idxText,
                        allowSubpixelY: listScrolling && !splitterDragging,
                        allowVector: false);
                }

                var laneMaxX = rowRight - 8f * scale;
                // Keep the availability badge in its own right-hand column. The
                // vector/fallback font paths can have different measured advances,
                // so reserving the column prevents long titles and the badge from
                // painting over each other or outside the card.
                var unavailableColumnWidth = item.IsPlayable == false
                    ? MathF.Max(72f * scale, smallFontH * 4.5f + 8f * scale)
                    : 0f;
                var textMaxX = MathF.Max(textX + 1f, laneMaxX - unavailableColumnWidth);
                var rowContentH = bodyFontH + rowLineGap + smallFontH;
                var rowTextTop = rowTop + MathF.Max(2f * scale, (rowCardHeight - rowContentH) * 0.5f);
                var titleColU32 = item.IsPlayable == false
                    ? unavailableColU32
                    : isCurrent ? accentColU32 : inkColU32;
                // Outer list PushClipRect already clips vertically; DrawCrispText clips horizontally
                // via UV clamping on VectorText hits and pushes a clip rect only on fallback,
                // preserving identical clipping while avoiding ~24 per-row draw-call splits/frame.
                DrawCrispText(
                    draw,
                    titleFont,
                    bodyFontH,
                    new Vector2(textX, rowTextTop),
                    titleColU32,
                    itemTitle,
                    bold: true,
                    allowSubpixelY: listScrolling && !splitterDragging,
                    fadeClipRightX: textMaxX);

                DrawCrispText(
                    draw,
                    subFont,
                    smallFontH,
                    new Vector2(textX, rowTextTop + bodyFontH + rowLineGap),
                    mutedColU32,
                    itemArtist,
                    allowSubpixelY: listScrolling && !splitterDragging,
                    fadeClipRightX: textMaxX);

                if (item.IsPlayable == false)
                {
                    var unavailableText = "不可播放";
                    var unavailableWidth = cachedUnavailableTextW;

                    var badgeLeft = MathF.Max(textMaxX + 2f * scale, laneMaxX - unavailableWidth);
                    draw.PushClipRect(
                        new Vector2(textMaxX, MathF.Max(rowTop, listTop)),
                        new Vector2(laneMaxX, MathF.Min(rowMax.Y, listBottom)),
                        true);
                    try
                    {
                        DrawCrispText(
                            draw,
                            subFont,
                            smallFontH,
                            new Vector2(badgeLeft, rowTextTop + bodyFontH + rowLineGap),
                            unavailableColU32,
                            unavailableText,
                            allowSubpixelY: listScrolling && !splitterDragging);
                    }
                    finally
                    {
                        draw.PopClipRect();
                    }

                    if (hovered)
                    {
                        SetPaddedTooltip(string.IsNullOrWhiteSpace(item.AvailabilityReason)
                            ? "这首歌当前没有可用音源"
                            : item.AvailabilityReason);
                    }
                }
            }
        }
        finally
        {
            draw.PopClipRect();
        }

        // Scrollbar (continuous pixel space)
        var trackHeight = MathF.Max(1f, listBottom - listTop);
        var scrollTrack = IsDark ? new Vector4(1f, 1f, 1f, 0.10f) : new Vector4(0.10f, 0.14f, 0.20f, 0.09f);
        draw.AddRectFilled(new Vector2(scrollX, listTop), new Vector2(scrollX + scrollWidth, listBottom), ImGui.GetColorU32(scrollTrack), 2.5f * scale);

        if (maxScrollPx > 1f)
        {
            var thumbHeight = MathF.Max(24f * scale, trackHeight * listHeight2 / MathF.Max(listHeight2, totalListHeight));
            var thumbTop = listTop + (trackHeight - thumbHeight) * Math.Clamp(playlistScrollVisualPx / maxScrollPx, 0f, 1f);
            ImGui.SetCursorScreenPos(new Vector2(scrollX - 5f * scale, listTop));
            ImGui.InvisibleButton("##DetachedPlaylistScroll", new Vector2(16f * scale, trackHeight));
            var scrollHovered = ImGui.IsItemHovered();
            var scrollActive = ImGui.IsItemActive();
            listScrollDragging = scrollActive;
            if (scrollActive)
            {
                var ratio = Math.Clamp((ImGui.GetIO().MousePos.Y - listTop) / MathF.Max(1f, trackHeight), 0f, 1f);
                var usable = MathF.Max(1f, trackHeight - thumbHeight);
                var thumbStart = Math.Clamp(ratio * trackHeight - thumbHeight * 0.5f, 0f, usable);
                playlistScrollPx = Math.Clamp(thumbStart / usable * maxScrollPx, 0f, maxScrollPx);
                playlistScrollVisualPx = playlistScrollPx;
                thumbTop = listTop + thumbStart;
            }

            scrollHoverAnim = ExpApproach(scrollHoverAnim, (scrollHovered || scrollActive) ? 1f : 0f, 16f, deltaTime);
            var thumbColor = IsDark
                ? new Vector4(0.86f, 0.90f, 0.96f, 0.36f + scrollHoverAnim * 0.36f)
                : new Vector4(0.20f, 0.24f, 0.30f, 0.48f + scrollHoverAnim * 0.30f);
            draw.AddRectFilled(new Vector2(scrollX, thumbTop), new Vector2(scrollX + scrollWidth, thumbTop + thumbHeight), ImGui.GetColorU32(thumbColor), 2.5f * scale);
        }
        else
        {
            listScrollDragging = false;
        }
    }

    private void DrawSidebarToggleIcon(ImDrawListPtr draw, Vector2 center, float size, float scale, bool open)
    {
        var halfW = MathF.Round(size * 0.54f);
        var halfH = MathF.Round(size * 0.44f);
        var min = new Vector2(MathF.Round(center.X - halfW), MathF.Round(center.Y - halfH));
        var max = new Vector2(MathF.Round(center.X + halfW), MathF.Round(center.Y + halfH));
        var splitX = MathF.Round(min.X + (max.X - min.X) * 0.34f);
        var rounding = MathF.Max(2f, 2.6f * scale);
        var stroke = MathF.Max(1.25f, 1.45f * scale);

        if (open)
        {
            var accent = AccentColor;
            draw.AddRectFilled(
                min + new Vector2(stroke * 0.5f),
                new Vector2(splitX, max.Y - stroke * 0.5f),
                ImGui.GetColorU32(new Vector4(accent.X, accent.Y, accent.Z, 0.42f)),
                MathF.Max(1f, rounding - 0.5f),
                ImDrawFlags.RoundCornersLeft);
        }

        var col = ImGui.GetColorU32(open ? AccentColor : InkColor);
        draw.AddRect(min, max, col, rounding, ImDrawFlags.None, stroke);
        draw.AddLine(new Vector2(splitX, min.Y + 0.5f), new Vector2(splitX, max.Y - 0.5f), col, stroke);
    }

    private void DrawUserPlaylistsSidebar(
        ImDrawListPtr draw,
        Vector2 cardPos,
        Vector2 sidebarSize,
        float headerHeight,
        IFontHandle? titleFont,
        IFontHandle? subFont,
        float bodyFontH,
        float smallFontH,
        float scale,
        float deltaTime,
        float alpha)
    {
        var sbMin = cardPos;
        var sbMax = cardPos + sidebarSize;

        // Subtle tinted surface (the interactive vertical divider is rendered by the splitter in DrawContent)
        var tintBg = IsDark
            ? new Vector4(0f, 0f, 0f, 0.14f * alpha)
            : new Vector4(0.10f, 0.14f, 0.22f, 0.035f * alpha);
        var cornerR = Math.Clamp(plugin.Config.CornerRadius, 8f, 26f) * scale;
        draw.AddRectFilled(sbMin, sbMax, ImGui.GetColorU32(tintBg), cornerR, ImDrawFlags.RoundCornersLeft);

        if (sidebarSize.X < 48f * scale)
        {
            sidebarScrollDragging = false;
            return;
        }

        draw.PushClipRect(sbMin + new Vector2(1f, 1f), sbMax - new Vector2(2f, 1f), true);
        try
        {
        var padX = 10f * scale;
        var innerLeft = sbMin.X + padX;
        var scrollW = 4.5f * scale;
        var scrollX = sbMax.X - 13f * scale;
        var itemRight = scrollX - 6f * scale;
        var topY = sbMin.Y + MathF.Max(14f * scale, headerHeight * 0.28f);
        var bottomY = sbMax.Y - 12f * scale;
        var viewH = MathF.Max(1f, bottomY - topY);

        var data = plugin.UserPlaylists;

        // Smooth animated expand/collapse for sidebar groups (full native FPS)
        createdGroupAnim = ExpApproach(createdGroupAnim, createdGroupExpanded ? 1f : 0f, 16f, deltaTime);
        subscribedGroupAnim = ExpApproach(subscribedGroupAnim, subscribedGroupExpanded ? 1f : 0f, 16f, deltaTime);

        // Build structured heights (Current Queue + collapsible Created & Subscribed groups)
        var groupH = MathF.Max(26f * scale, smallFontH + 12f * scale);
        var thumbSize = MathF.Round(Math.Clamp(MathF.Max(26f * scale, bodyFontH * 1.65f), 24f * scale, 36f * scale));
        var rowH = MathF.Max(thumbSize + 10f * scale, bodyFontH + 16f * scale);
        var rowGap = 3f * scale;
        var rowStep = rowH + rowGap;

        var currentQueueH = rowStep + 4f * scale;
        var createdFullH = (data?.Created.Count ?? 0) * rowStep;
        var createdVisibleH = createdFullH * createdGroupAnim;
        var subscribedFullH = (data?.Subscribed.Count ?? 0) * rowStep;
        var subscribedVisibleH = subscribedFullH * subscribedGroupAnim;

        var totalH = currentQueueH;
        if (data is not null)
        {
            totalH += groupH + createdVisibleH;
            if (data.Subscribed.Count > 0)
            {
                totalH += groupH + 4f * scale + subscribedVisibleH;
            }
        }

        var maxScroll = MathF.Max(0f, totalH - viewH);
        sidebarScrollOffset = Math.Clamp(sidebarScrollOffset, 0f, maxScroll);
        sidebarScrollVisual = Math.Clamp(sidebarScrollVisual, 0f, maxScroll + viewH);

        if (ImGui.IsMouseHoveringRect(new Vector2(sbMin.X, topY), new Vector2(sbMax.X - 5f * scale, bottomY)))
        {
            var wheel = ImGui.GetIO().MouseWheel;
            if (MathF.Abs(wheel) > 0.01f)
            {
                sidebarScrollOffset = Math.Clamp(sidebarScrollOffset - wheel * rowH * 1.85f, 0f, maxScroll);
            }
        }

        sidebarScrollVisual = ExpApproach(sidebarScrollVisual, sidebarScrollOffset, 18f, deltaTime);
        var sidebarMoving = MathF.Abs(sidebarScrollOffset - sidebarScrollVisual) > 0.15f
            || (createdGroupAnim > 0.005f && createdGroupAnim < 0.995f)
            || (subscribedGroupAnim > 0.005f && subscribedGroupAnim < 0.995f)
            || openAnim < 0.999f;

        var accent = AccentColor;
        var selectedPlaylistId = plugin.SelectedUserPlaylistId;
        var now = ImGui.GetTime();
        var canProbeMissingCovers = now - lastCoverProbeTime >= 0.30;
        const int maxCoverProbesPerFrame = 2;
        var coverProbesThisFrame = 0;
        var probedMissingCover = false;
        var y = topY - sidebarScrollVisual;

        draw.PushClipRect(new Vector2(sbMin.X + 2f, topY), new Vector2(itemRight + 2f * scale, bottomY), true);
        try
        {

        // 1. Pinned "当前播放" row
        {
            var rowTop = y;
            y += currentQueueH;
            if (rowTop + currentQueueH >= topY - 4f && rowTop <= bottomY + 4f)
            {
                var cardMin = new Vector2(innerLeft, rowTop);
                var cardMax = new Vector2(itemRight, rowTop + rowH);
                var isSelected = string.IsNullOrEmpty(selectedPlaylistId);

                var hitTop = MathF.Max(cardMin.Y, topY);
                var hitBot = MathF.Min(cardMax.Y, bottomY);
                var clicked = false;
                var hovered = false;
                if (hitBot > hitTop + 1f)
                {
                    ImGui.SetCursorScreenPos(new Vector2(cardMin.X, hitTop));
                    clicked = ImGui.InvisibleButton("##SbCurrentQueue", new Vector2(MathF.Max(1f, cardMax.X - cardMin.X), hitBot - hitTop));
                    hovered = ImGui.IsItemHovered();
                }

                var nextHover = ExpApproach(currentQueueHoverAnim, hovered ? 1f : 0f, 18f, deltaTime);
                currentQueueHoverAnim = nextHover;

                var selAmt = ExpApproach(currentQueueSelectAnim, isSelected ? 1f : 0f, 18f, deltaTime);
                currentQueueSelectAnim = selAmt;

                if (selAmt > 0.01f)
                {
                    var selBg = new Vector4(accent.X, accent.Y, accent.Z, (IsDark ? 0.22f : 0.14f) * selAmt * alpha);
                    draw.AddRectFilled(cardMin, cardMax, ImGui.GetColorU32(selBg), 8f * scale);
                }

                if (nextHover > 0.01f && selAmt < 0.99f)
                {
                    var hovBg = IsDark
                        ? new Vector4(1f, 1f, 1f, 0.09f * nextHover * (1f - selAmt) * alpha)
                        : new Vector4(0.10f, 0.14f, 0.22f, 0.065f * nextHover * (1f - selAmt) * alpha);
                    draw.AddRectFilled(cardMin, cardMax, ImGui.GetColorU32(hovBg), 8f * scale);
                }

                var thumbMin = new Vector2(cardMin.X + 5f * scale, cardMin.Y + (rowH - thumbSize) * 0.5f);
                var thumbMax = thumbMin + new Vector2(thumbSize);
                var thumbRounding = 5.5f * scale;
                var tileBg = new Vector4(accent.X, accent.Y, accent.Z, (0.16f + 0.12f * selAmt) * alpha);
                draw.AddRectFilled(thumbMin, thumbMax, ImGui.GetColorU32(tileBg), thumbRounding);

                var barCol = ImGui.GetColorU32(new Vector4(accent.X, accent.Y, accent.Z, 0.94f * alpha));
                var cx = (thumbMin.X + thumbMax.X) * 0.5f;
                var baseBottom = thumbMax.Y - thumbSize * 0.26f;
                var barW = MathF.Max(2f, thumbSize * 0.11f);
                var barGap = thumbSize * 0.22f;
                var playing = plugin.Current.HasSession && plugin.Current.IsPlaying;
                var t = (float)now;
                var h1 = thumbSize * (playing ? 0.22f + 0.20f * (0.5f + 0.5f * MathF.Sin(t * 5.2f)) : 0.26f);
                var h2 = thumbSize * (playing ? 0.26f + 0.24f * (0.5f + 0.5f * MathF.Sin(t * 6.1f + 1.4f)) : 0.44f);
                var h3 = thumbSize * (playing ? 0.20f + 0.22f * (0.5f + 0.5f * MathF.Sin(t * 4.8f + 2.8f)) : 0.34f);
                draw.AddRectFilled(new Vector2(cx - barGap - barW * 0.5f, baseBottom - h1), new Vector2(cx - barGap + barW * 0.5f, baseBottom), barCol, barW * 0.5f);
                draw.AddRectFilled(new Vector2(cx - barW * 0.5f, baseBottom - h2), new Vector2(cx + barW * 0.5f, baseBottom), barCol, barW * 0.5f);
                draw.AddRectFilled(new Vector2(cx + barGap - barW * 0.5f, baseBottom - h3), new Vector2(cx + barGap + barW * 0.5f, baseBottom), barCol, barW * 0.5f);

                var textLeft = thumbMax.X + 8f * scale;
                var textClipRight = MathF.Max(textLeft + 8f, cardMax.X - 4f * scale);
                var textCol = isSelected
                    ? ImGui.GetColorU32(new Vector4(accent.X, accent.Y, accent.Z, alpha))
                    : ImGui.GetColorU32(new Vector4(InkColor.X, InkColor.Y, InkColor.Z, alpha));
                {
                    var labelFontSize = MathF.Round(MathF.Max(12f * scale, smallFontH));
                    var textY = cardMin.Y + (rowH - labelFontSize) * 0.5f;
                    draw.PushClipRect(new Vector2(textLeft, MathF.Max(cardMin.Y, topY)), new Vector2(textClipRight, MathF.Min(cardMax.Y, bottomY)), true);
                    try
                    {
                        DrawCrispText(
                            draw,
                            subFont,
                            labelFontSize,
                            new Vector2(textLeft, textY),
                            textCol,
                            "当前播放",
                            allowSubpixelY: sidebarMoving && !splitterDragging,
                            fadeClipRightX: textClipRight);
                    }
                    finally
                    {
                        draw.PopClipRect();
                    }
                }

                if (clicked && (!isSelected || !string.IsNullOrWhiteSpace(plugin.PlaylistError)))
                {
                    plugin.SelectCurrentQueueView();
                }

                var qSepY = cardMax.Y + 3.5f * scale;
                var qSepCol = IsDark ? new Vector4(1f, 1f, 1f, 0.08f * alpha) : new Vector4(0.10f, 0.14f, 0.20f, 0.08f * alpha);
                draw.AddLine(new Vector2(innerLeft + 4f * scale, qSepY), new Vector2(itemRight - 4f * scale, qSepY), ImGui.GetColorU32(qSepCol), 1f);
            }
        }

        void DrawPlaylistGroup(
            string groupId,
            string headerLabel,
            IReadOnlyList<UserPlaylistEntry> entries,
            bool isCreatedGroup,
            float groupAnim,
            float visibleGroupH,
            float topExtraPad)
        {
            var hdrTop = y + topExtraPad;
            y = hdrTop + groupH;

            if (hdrTop + groupH >= topY - 4f && hdrTop <= bottomY + 4f)
            {
                var hitTop = MathF.Max(hdrTop, topY);
                var hitBot = MathF.Min(hdrTop + groupH, bottomY);
                if (hitBot > hitTop + 1f)
                {
                    ImGui.SetCursorScreenPos(new Vector2(innerLeft, hitTop));
                    if (ImGui.InvisibleButton(groupId, new Vector2(MathF.Max(10f, itemRight - innerLeft), hitBot - hitTop)))
                    {
                        if (isCreatedGroup)
                        {
                            createdGroupExpanded = !createdGroupExpanded;
                        }
                        else
                        {
                            subscribedGroupExpanded = !subscribedGroupExpanded;
                        }
                    }
                }

                var hdrCol = ImGui.GetColorU32(new Vector4(MutedColor.X, MutedColor.Y, MutedColor.Z, 0.92f * alpha));
                {
                    var textY = hdrTop + (groupH - smallFontH) * 0.5f;
                    DrawCrispText(draw, subFont, smallFontH, new Vector2(innerLeft + 2f * scale, textY), hdrCol, headerLabel, allowSubpixelY: sidebarMoving && !splitterDragging);
                }

                // Smoothly rotating chevron (0 rad = right '>', pi/2 rad = down 'v')
                var chevCenter = new Vector2(itemRight - 6f * scale, hdrTop + groupH * 0.5f);
                var cs = 3.2f * scale;
                var angle = groupAnim * (MathF.PI * 0.5f);
                var cosA = MathF.Cos(angle);
                var sinA = MathF.Sin(angle);
                Vector2 RotChev(float lx, float ly) => chevCenter + new Vector2(lx * cosA - ly * sinA, lx * sinA + ly * cosA);
                var p0 = RotChev(-cs * 0.45f, -cs);
                var p1 = RotChev(cs * 0.55f, 0f);
                var p2 = RotChev(-cs * 0.45f, cs);
                draw.AddLine(p0, p1, hdrCol, 1.3f * scale);
                draw.AddLine(p1, p2, hdrCol, 1.3f * scale);
            }

            var groupStartY = y;
            var groupEndY = groupStartY + visibleGroupH;
            y = groupEndY;

            if (visibleGroupH < 1f || groupAnim <= 0.01f || groupEndY < topY - 4f || groupStartY > bottomY + 4f)
            {
                return;
            }

            var clipMinY = MathF.Max(topY, groupStartY);
            var clipMaxY = MathF.Min(bottomY, groupEndY);
            if (clipMaxY <= clipMinY + 0.5f)
            {
                return;
            }

            if (sidebarHoverAnims.Count > 320)
            {
                sidebarHoverAnims.Clear();
            }

            if (sidebarSelectAnims.Count > 320)
            {
                sidebarSelectAnims.Clear();
            }

            var itemAlpha = alpha * Math.Clamp(groupAnim * 1.25f, 0f, 1f);
            draw.PushClipRect(new Vector2(sbMin.X + 2f, clipMinY), new Vector2(itemRight + 2f * scale, clipMaxY), true);
            try
            {
            for (var idx = 0; idx < entries.Count; idx++)
            {
                var rowTop = groupStartY + idx * rowStep;
                if (rowTop > clipMaxY + 4f)
                {
                    break;
                }

                if (rowTop + rowStep < clipMinY - 4f)
                {
                    continue;
                }

                var entry = entries[idx];
                if (entry is null)
                {
                    continue;
                }

                var entryId = entry.Id ?? string.Empty;
                var entryName = entry.Name ?? string.Empty;
                var animKey = new SidebarAnimKey(isCreatedGroup, idx, entryId);
                var plMin = new Vector2(innerLeft, rowTop);
                var plMax = new Vector2(itemRight, rowTop + rowH);
                var isPlSelected = entryId.Length > 0 && string.Equals(selectedPlaylistId, entryId, StringComparison.Ordinal);

                var hitTop = MathF.Max(plMin.Y, clipMinY);
                var hitBot = MathF.Min(plMax.Y, clipMaxY);
                var plClicked = false;
                var plHovered = false;
                if (hitBot > hitTop + 1f && groupAnim > 0.35f)
                {
                    ImGui.SetCursorScreenPos(new Vector2(plMin.X, hitTop));
                    ImGui.PushID((isCreatedGroup ? 100_000 : 200_000) + idx);
                    plClicked = ImGui.InvisibleButton("##SbPl", new Vector2(MathF.Max(1f, plMax.X - plMin.X), hitBot - hitTop));
                    ImGui.PopID();
                    plHovered = ImGui.IsItemHovered();
                }

                sidebarHoverAnims.TryGetValue(animKey, out var prevPlHover);
                var nextPlHover = ExpApproach(prevPlHover, plHovered ? 1f : 0f, 18f, deltaTime);
                sidebarHoverAnims[animKey] = nextPlHover;

                sidebarSelectAnims.TryGetValue(animKey, out var prevPlSel);
                var plSelAmt = ExpApproach(prevPlSel, isPlSelected ? 1f : 0f, 18f, deltaTime);
                sidebarSelectAnims[animKey] = plSelAmt;

                if (plSelAmt > 0.01f)
                {
                    draw.AddRectFilled(plMin, plMax, ColorPack.Rgba(accent, (IsDark ? 0.22f : 0.14f) * plSelAmt * itemAlpha), 8f * scale);
                }

                if (nextPlHover > 0.01f && plSelAmt < 0.99f)
                {
                    var hovCol = IsDark
                        ? ColorPack.Rgba(1f, 1f, 1f, 0.09f * nextPlHover * (1f - plSelAmt) * itemAlpha)
                        : ColorPack.Rgba(0.10f, 0.14f, 0.22f, 0.065f * nextPlHover * (1f - plSelAmt) * itemAlpha);
                    draw.AddRectFilled(plMin, plMax, hovCol, 8f * scale);
                }

                var plThumbMin = new Vector2(plMin.X + 5f * scale, plMin.Y + (rowH - thumbSize) * 0.5f);
                var plThumbMax = plThumbMin + new Vector2(thumbSize);
                var plThumbRounding = 5.5f * scale;
                var drewCover = false;

                if (!string.IsNullOrEmpty(entry.LocalCoverPath))
                {
                    if (!playlistCoverTextures.TryGetValue(entry.LocalCoverPath, out var texHandle)
                        && coverProbesThisFrame < maxCoverProbesPerFrame
                        && canProbeMissingCovers
                        && (!missingCoverRetryAt.TryGetValue(entry.LocalCoverPath, out var retryAt) || now >= retryAt))
                    {
                        coverProbesThisFrame++;
                        if (File.Exists(entry.LocalCoverPath))
                        {
                            missingCoverRetryAt.Remove(entry.LocalCoverPath);
                            if (playlistCoverTextures.Count > 300)
                            {
                                playlistCoverTextures.Clear();
                            }

                            texHandle = plugin.TextureProvider.GetFromFile(entry.LocalCoverPath);
                            playlistCoverTextures[entry.LocalCoverPath] = texHandle;
                        }
                        else
                        {
                            probedMissingCover = true;
                            if (missingCoverRetryAt.Count > 512)
                            {
                                missingCoverRetryAt.Clear();
                            }

                            // Per-path 2.5s backoff prevents missing files from starving valid covers below them.
                            missingCoverRetryAt[entry.LocalCoverPath] = now + 2.5;
                        }
                    }

                    if (texHandle is not null)
                    {
                        try
                        {
                            var wrap = texHandle.GetWrapOrDefault();
                            if (wrap is not null)
                            {
                                draw.AddImageRounded(
                                    wrap.Handle,
                                    plThumbMin,
                                    plThumbMax,
                                    Vector2.Zero,
                                    Vector2.One,
                                    ColorPack.Rgba(1f, 1f, 1f, itemAlpha),
                                    plThumbRounding);
                                drewCover = true;
                            }
                        }
                        catch
                        {
                        }
                    }
                }

                if (!drewCover)
                {
                    draw.AddRectFilled(plThumbMin, plThumbMax, ColorPack.Rgba(accent, (IsDark ? 0.24f : 0.16f) * itemAlpha), plThumbRounding);
                }

                if (entry.IsPrivate)
                {
                    draw.AddRectFilled(plThumbMin, plThumbMax, ColorPack.Rgba(0f, 0f, 0f, 0.42f * itemAlpha), plThumbRounding);
                    DrawTinyLockIcon(draw, (plThumbMin + plThumbMax) * 0.5f, thumbSize * 0.44f, itemAlpha);
                }
                else if (entry.IsLiked)
                {
                    var hc = new Vector2(plThumbMax.X - 4.5f * scale, plThumbMax.Y - 4.5f * scale);
                    draw.AddCircleFilled(hc, 4.5f * scale, ColorPack.Rgba(0.92f, 0.24f, 0.28f, 0.92f * itemAlpha), 12);
                }

                var plTextLeft = plThumbMax.X + 8f * scale;
                var plClipRight = MathF.Max(plTextLeft + 8f, plMax.X - 4f * scale);
                var plTextCol = isPlSelected
                    ? ColorPack.Rgba(accent, itemAlpha)
                    : ColorPack.Rgba(InkColor, itemAlpha);
                {
                    var labelFontSize = MathF.Round(MathF.Max(12f * scale, smallFontH));
                    var textY = plMin.Y + (rowH - labelFontSize) * 0.5f;
                    // Always render the full un-truncated playlist name with a hardware soft right-edge
                    // fade so dragging the splitter never invalidates VectorTextCache keys or flashes
                    // back to the ImGui bitmap fallback font.
                    DrawCrispText(
                        draw,
                        subFont,
                        labelFontSize,
                        new Vector2(plTextLeft, textY),
                        plTextCol,
                        entryName,
                        allowSubpixelY: sidebarMoving && !splitterDragging,
                        fadeClipRightX: plClipRight);
                }

                if (plClicked && entryId.Length > 0 && (!isPlSelected || !string.IsNullOrWhiteSpace(plugin.PlaylistError)))
                {
                    plugin.BrowseUserPlaylist(entryId, entryName);
                }
            }
            }
            finally
            {
                draw.PopClipRect();
            }
        }

        if (data is not null)
        {
            if (cachedCreatedCount != data.Created.Count)
            {
                cachedCreatedCount = data.Created.Count;
                cachedCreatedHeader = $"创建的歌单  {cachedCreatedCount}";
            }

            DrawPlaylistGroup("##SbGroup_Created", cachedCreatedHeader, data.Created, true, createdGroupAnim, createdVisibleH, 0f);
            if (data.Subscribed.Count > 0)
            {
                if (cachedSubscribedCount != data.Subscribed.Count)
                {
                    cachedSubscribedCount = data.Subscribed.Count;
                    cachedSubscribedHeader = $"收藏的歌单  {cachedSubscribedCount}";
                }

                DrawPlaylistGroup("##SbGroup_Subscribed", cachedSubscribedHeader, data.Subscribed, false, subscribedGroupAnim, subscribedVisibleH, 4f * scale);
            }
        }

        if (probedMissingCover)
        {
            lastCoverProbeTime = now;
        }

        if (data is null)
        {
            var statusMsg = plugin.UserPlaylistsLoading
                ? "正在读取歌单…"
                : $"未读取到{plugin.Current.SourceDisplayName}歌单";
            DrawCrispText(draw, subFont, smallFontH, new Vector2(innerLeft + 2f * scale, y + 6f * scale), ImGui.GetColorU32(MutedColor), statusMsg, allowSubpixelY: sidebarMoving && !splitterDragging);
        }
        }
        finally
        {
            draw.PopClipRect();
        }

        // Interactive scrollbar for sidebar (supports both click-on-track and drag-thumb)
        if (maxScroll > 1f)
        {
            var sbTrackCol = IsDark
                ? new Vector4(1f, 1f, 1f, 0.08f * alpha)
                : new Vector4(0.10f, 0.14f, 0.20f, 0.08f * alpha);
            draw.AddRectFilled(
                new Vector2(scrollX, topY),
                new Vector2(scrollX + scrollW, bottomY),
                ImGui.GetColorU32(sbTrackCol),
                scrollW * 0.5f);

            var thumbH = MathF.Max(22f * scale, viewH * viewH / MathF.Max(viewH, totalH));
            var thumbY = topY + (viewH - thumbH) * Math.Clamp(sidebarScrollVisual / maxScroll, 0f, 1f);

            ImGui.SetCursorScreenPos(new Vector2(scrollX - 4f * scale, topY));
            ImGui.InvisibleButton("##SidebarPlaylistScroll", new Vector2(scrollW + 7f * scale, viewH));
            var sbScrollHovered = ImGui.IsItemHovered();
            var sbScrollActive = ImGui.IsItemActive();
            sidebarScrollDragging = sbScrollActive;

            if (sbScrollActive)
            {
                var ratio = Math.Clamp((ImGui.GetIO().MousePos.Y - topY) / MathF.Max(1f, viewH), 0f, 1f);
                var usable = MathF.Max(1f, viewH - thumbH);
                var thumbStart = Math.Clamp(ratio * viewH - thumbH * 0.5f, 0f, usable);
                sidebarScrollOffset = Math.Clamp(thumbStart / usable * maxScroll, 0f, maxScroll);
                sidebarScrollVisual = sidebarScrollOffset;
                thumbY = topY + thumbStart;
            }

            sidebarScrollHoverAnim = ExpApproach(sidebarScrollHoverAnim, (sbScrollHovered || sbScrollActive) ? 1f : 0f, 16f, deltaTime);
            var sbThumbCol = IsDark
                ? new Vector4(0.86f, 0.90f, 0.96f, (0.34f + sidebarScrollHoverAnim * 0.38f) * alpha)
                : new Vector4(0.20f, 0.24f, 0.30f, (0.44f + sidebarScrollHoverAnim * 0.32f) * alpha);
            draw.AddRectFilled(
                new Vector2(scrollX, thumbY),
                new Vector2(scrollX + scrollW, thumbY + thumbH),
                ImGui.GetColorU32(sbThumbCol),
                scrollW * 0.5f);
        }
        else
        {
            sidebarScrollDragging = false;
        }
        }
        finally
        {
            draw.PopClipRect();
        }
    }

    private static void DrawTinyLockIcon(ImDrawListPtr draw, Vector2 center, float size, float alpha)
    {
        var col = ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.94f * alpha));
        var bodyW = size * 0.78f;
        var bodyH = size * 0.54f;
        var bodyMin = new Vector2(center.X - bodyW * 0.5f, center.Y - bodyH * 0.15f);
        var bodyMax = new Vector2(center.X + bodyW * 0.5f, bodyMin.Y + bodyH);
        draw.AddRectFilled(bodyMin, bodyMax, col, MathF.Max(1.2f, size * 0.14f));

        var arcR = bodyW * 0.30f;
        var arcCenter = new Vector2(center.X, bodyMin.Y);
        draw.PathClear();
        draw.PathArcTo(arcCenter, arcR, MathF.PI, MathF.Tau, 12);
        draw.PathStroke(col, ImDrawFlags.None, MathF.Max(1.2f, size * 0.14f));
    }

    private void DrawScaleLockedResizeGrip(Vector2 winPos, Vector2 winSize, float scale)
    {
        var draw = ImGui.GetWindowDrawList();
        var corner = winPos + winSize - new Vector2(3f * scale, 3f * scale);
        var gripSize = 11f * scale;
        var mouse = ImGui.GetIO().MousePos;
        var hovered = mouse.X >= corner.X - gripSize * 1.4f && mouse.X <= corner.X + 4f * scale
            && mouse.Y >= corner.Y - gripSize * 1.4f && mouse.Y <= corner.Y + 4f * scale;
        var accent = AccentColor;
        var alpha = hovered ? 0.88f : 0.52f;
        draw.AddTriangleFilled(
            new Vector2(corner.X, corner.Y - gripSize),
            corner,
            new Vector2(corner.X - gripSize, corner.Y),
            ImGui.GetColorU32(new Vector4(accent.X, accent.Y, accent.Z, alpha)));
    }

    private void DrawCrispCenteredText(
        ImDrawListPtr draw,
        IFontHandle? fallbackFont,
        float fontSize,
        Vector2 boxPos,
        Vector2 boxSize,
        uint color,
        string text,
        bool bold = false,
        bool allowSubpixelY = false,
        bool allowVector = true)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        var roundedSize = MathF.Max(1f, MathF.Round(fontSize));
        if (allowVector
            && TryGetVectorTextEntry(text, roundedSize, color, bold, out var vecEntry, out var alpha)
            && vecEntry is not null)
        {
            var drawX = MathF.Round(boxPos.X + (boxSize.X - vecEntry.AdvanceWidth) * 0.5f) - vecEntry.PadPx;
            var rawY = boxPos.Y + (boxSize.Y - roundedSize) * 0.5f - vecEntry.TopTrimPx;
            var drawY = (allowSubpixelY ? rawY : MathF.Round(rawY)) - vecEntry.PadPx;
            var tint = ColorPack.Rgba(1f, 1f, 1f, alpha);
            draw.AddImage(
                vecEntry.Texture.Handle,
                new Vector2(drawX, drawY),
                new Vector2(drawX + vecEntry.Width, drawY + vecEntry.Height),
                Vector2.Zero,
                Vector2.One,
                tint);
            return;
        }

        // Fast path for non-vector native text (e.g. playlist row indices 1..N) when the active
        // PreDraw font already matches the requested size: zero FontHandle.Push allocation and
        // cached CalcTextSize lookup.
        if (!bold
            && fallbackFont is not null
            && ReferenceEquals(fallbackFont, preDrawFontHandle)
            && MathF.Abs(roundedSize - cachedSmallFontH) < 0.51f)
        {
            if (!cachedSubTextSizes.TryGetValue(text, out var cachedSize))
            {
                if (cachedSubTextSizes.Count >= 512)
                {
                    cachedSubTextSizes.Clear();
                }

                var subScale = roundedSize / MathF.Max(1f, ImGui.GetFontSize());
                cachedSize = ImGui.CalcTextSize(text) * subScale;
                cachedSubTextSizes[text] = cachedSize;
            }

            var fastPos = boxPos + (boxSize - cachedSize) * 0.5f;
            DrawCrispTextWithCurrentFont(draw, ImGui.GetFont(), roundedSize, fastPos, color, text, bold: false, allowSubpixelY, exactReady: true);
            return;
        }

        var exactFont = plugin.FontManager.GetCachedFont(roundedSize, preferMediumFallback: bold);
        var exactReady = exactFont is not null && (ReferenceEquals(exactFont, preDrawFontHandle) || exactFont.Available);
        var targetFont = exactReady ? exactFont : fallbackFont;
        using var scope = PushFontIfDifferent(targetFont);
        var scale = roundedSize / MathF.Max(1f, ImGui.GetFontSize());
        var textSize = ImGui.CalcTextSize(text) * scale;
        var textPos = boxPos + (boxSize - textSize) * 0.5f;
        DrawCrispTextWithCurrentFont(draw, ImGui.GetFont(), roundedSize, textPos, color, text, bold, allowSubpixelY, exactReady);
    }

    private void DrawCrispText(
        ImDrawListPtr draw,
        IFontHandle? fallbackFont,
        float fontSize,
        Vector2 pos,
        uint color,
        string text,
        bool bold = false,
        bool allowSubpixelY = false,
        float? fadeClipRightX = null)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        var roundedSize = MathF.Max(1f, MathF.Round(fontSize));
        if (TryGetVectorTextEntry(text, roundedSize, color, bold, out var vecEntry, out var alpha) && vecEntry is not null)
        {
            var snappedX = MathF.Round(pos.X);
            var drawX = snappedX - vecEntry.PadPx;
            var rawY = pos.Y - vecEntry.TopTrimPx;
            var drawY = (allowSubpixelY ? rawY : MathF.Round(rawY)) - vecEntry.PadPx;
            var tint = ColorPack.Rgba(1f, 1f, 1f, alpha);

            if (fadeClipRightX is { } clipRight
                && snappedX + vecEntry.AdvanceWidth > clipRight + 0.5f)
            {
                if (clipRight <= snappedX + 1f)
                {
                    return;
                }

                if (clipRight > snappedX + 8f)
                {
                    DrawVectorImageSoftClipRight(draw, vecEntry, drawX, drawY, snappedX, clipRight, tint);
                    return;
                }

                // Narrow lane (1..8px): hard-clip instead of falling through to an unclipped full-width draw.
                draw.PushClipRect(
                    new Vector2(snappedX - 1f, drawY),
                    new Vector2(clipRight, drawY + vecEntry.Height),
                    true);
                try
                {
                    draw.AddImage(
                        vecEntry.Texture.Handle,
                        new Vector2(drawX, drawY),
                        new Vector2(drawX + vecEntry.Width, drawY + vecEntry.Height),
                        Vector2.Zero,
                        Vector2.One,
                        tint);
                }
                finally
                {
                    draw.PopClipRect();
                }

                return;
            }

            draw.AddImage(
                vecEntry.Texture.Handle,
                new Vector2(drawX, drawY),
                new Vector2(drawX + vecEntry.Width, drawY + vecEntry.Height),
                Vector2.Zero,
                Vector2.One,
                tint);
            return;
        }

        var exactFont = plugin.FontManager.GetCachedFont(roundedSize, preferMediumFallback: bold);
        var exactReady = exactFont is not null && (ReferenceEquals(exactFont, preDrawFontHandle) || exactFont.Available);
        using var scope = PushFontIfDifferent(exactReady ? exactFont : fallbackFont);
        if (fadeClipRightX is { } fallbackClipRight)
        {
            draw.PushClipRect(
                new Vector2(pos.X - 1f, pos.Y - 3f),
                new Vector2(MathF.Max(pos.X + 1f, fallbackClipRight), pos.Y + roundedSize + 6f),
                true);
            try
            {
                DrawCrispTextWithCurrentFont(draw, ImGui.GetFont(), roundedSize, pos, color, text, bold, allowSubpixelY, exactReady);
            }
            finally
            {
                draw.PopClipRect();
            }
        }
        else
        {
            DrawCrispTextWithCurrentFont(draw, ImGui.GetFont(), roundedSize, pos, color, text, bold, allowSubpixelY, exactReady);
        }
    }

    private static unsafe void DrawVectorImageSoftClipRight(
        ImDrawListPtr draw,
        VectorTextEntry vecEntry,
        float drawX,
        float drawY,
        float textLeftX,
        float clipRightX,
        uint tint)
    {
        var texW = MathF.Max(1f, vecEntry.Width);
        var drawBottom = drawY + vecEntry.Height;
        var laneW = MathF.Max(1f, clipRightX - textLeftX);
        var fadeW = Math.Clamp(laneW * 0.22f, 10f, 20f);
        var fadeStartX = MathF.Max(textLeftX, clipRightX - fadeW);

        var uSplit = Math.Clamp((fadeStartX - drawX) / texW, 0f, 1f);
        var uEnd = Math.Clamp((clipRightX - drawX) / texW, uSplit, 1f);

        if (fadeStartX > drawX + 0.5f && uSplit > 0f)
        {
            draw.AddImage(
                vecEntry.Texture.Handle,
                new Vector2(drawX, drawY),
                new Vector2(fadeStartX, drawBottom),
                new Vector2(0f, 0f),
                new Vector2(uSplit, 1f),
                tint);
        }

        if (clipRightX > fadeStartX + 0.5f && uEnd > uSplit)
        {
            var vtxStart = draw.VtxBuffer.Size;
            draw.AddImage(
                vecEntry.Texture.Handle,
                new Vector2(fadeStartX, drawY),
                new Vector2(clipRightX, drawBottom),
                new Vector2(uSplit, 0f),
                new Vector2(uEnd, 1f),
                tint);

            var data = draw.VtxBuffer.Data;
            var count = draw.VtxBuffer.Size;
            if (data != null)
            {
                for (var i = Math.Max(0, vtxStart); i < count; i++)
                {
                    if (data[i].Pos.X >= clipRightX - 0.5f)
                    {
                        data[i].Col &= 0x00FFFFFFu;
                    }
                }
            }
        }
    }

    private bool TryGetVectorTextEntry(
        string text,
        float roundedSize,
        uint color,
        bool bold,
        out VectorTextEntry? entry,
        out float alpha)
    {
        entry = null;
        alpha = ((color >> 24) & 0xFFu) / 255f;
        if (!plugin.Config.UseVectorTextRenderer
            || plugin.Config.FontSource == OverlayFontSource.GameAxis
            || alpha <= 0.005f)
        {
            return false;
        }

        // Dear ImGui packs uint color in ABGR order (R in low byte).
        var r = color & 0xFFu;
        var g = (color >> 8) & 0xFFu;
        var b = (color >> 16) & 0xFFu;
        var fillRgb = (r << 16) | (g << 8) | b;

        var tuning = VectorRenderTuning.Resolve(
            plugin.Config,
            IsDark,
            roundedSize,
            frameViewportHeight);

        // Playlist sits on an opaque/frosted card, so keep small list text razor-sharp
        // with zero outline bloat while honoring the user's sharpness and optional drop shadow.
        var shadowHundredths = plugin.Config.TextShadow
            ? (int)MathF.Round(Math.Clamp(plugin.Config.TextShadowOpacity, 0.1f, 1f) * 100f)
            : 0;

        var spec = new VectorTextSpec(
            text,
            plugin.Config.FontSource,
            frameResolvedFontPath,
            (int)roundedSize,
            bold,
            fillRgb,
            0,
            0u,
            shadowHundredths,
            (int)MathF.Round(tuning.TextSharpness * 100f),
            (int)MathF.Round(plugin.Config.FontWeight * 100f),
            tuning.Supersampling);

        return plugin.VectorTextCache.TryGetOrQueue(spec, out entry);
    }

    private void DrawCrispTextWithCurrentFont(
        ImDrawListPtr draw,
        ImFontPtr activeFont,
        float fontSize,
        Vector2 pos,
        uint color,
        string text,
        bool bold,
        bool allowSubpixelY,
        bool exactReady)
    {
        var snapped = new Vector2(MathF.Round(pos.X), allowSubpixelY ? pos.Y : MathF.Round(pos.Y));
        var currentSize = MathF.Max(1f, ImGui.GetFontSize());
        var useNative = exactReady || MathF.Abs(fontSize - currentSize) < 0.01f;
        var renderSize = useNative ? fontSize : fontSize * (activeFont.FontSize / currentSize);
        var fontWeight = Math.Clamp(plugin.Config.FontWeight, 0f, 1f);
        var weightOffset = plugin.Config.FontSource == OverlayFontSource.GameAxis
            ? (bold ? 1f : 0f)
            : Math.Clamp((fontWeight - 0.45f) * 0.70f, 0f, 0.38f);
        if (plugin.Config.TextShadow)
        {
            var sourceAlpha = ((color >> 24) & 0xFFu) / 255f;
            var shadowAlpha = sourceAlpha * plugin.Config.TextShadowOpacity;
            if (shadowAlpha > 0.01f)
            {
                var shadowColor = ColorPack.Rgba(0f, 0f, 0f, shadowAlpha);
                if (useNative)
                {
                    draw.AddText(snapped + new Vector2(1f, 1f), shadowColor, text);
                }
                else
                {
                    draw.AddText(activeFont, renderSize, snapped + new Vector2(1f, 1f), shadowColor, text);
                }
            }
        }

        if (useNative)
        {
            draw.AddText(snapped, color, text);
            if (weightOffset > 0.01f)
            {
                draw.AddText(new Vector2(snapped.X + weightOffset, snapped.Y), color, text);
            }
        }
        else
        {
            draw.AddText(activeFont, renderSize, snapped, color, text);
            if (weightOffset > 0.01f)
            {
                draw.AddText(activeFont, renderSize, new Vector2(snapped.X + weightOffset, snapped.Y), color, text);
            }
        }
    }

    private IDisposable PushFontIfDifferent(IFontHandle? handle) =>
        handle is { Available: true } && !ReferenceEquals(handle, preDrawFontHandle)
            ? handle.Push()
            : EmptyScope.Instance;

    private static IDisposable PushFont(IFontHandle? handle) =>
        handle is { Available: true } ? handle.Push() : EmptyScope.Instance;

    private static float EaseOutCubic(float t)
    {
        var inv = 1f - Math.Clamp(t, 0f, 1f);
        return 1f - inv * inv * inv;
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

    private static float ExpApproach(float current, float target, float speed, float dt) =>
        MathF.Abs(target - current) < 0.0005f
            ? target
            : current + (target - current) * (1f - MathF.Exp(-speed * dt));

    private const int VkLButton = 0x01;
    private const int VkRButton = 0x02;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint processId);

    private static bool IsVirtualKeyDown(int vKey) => (GetAsyncKeyState(vKey) & 0x8000) != 0;

    private static bool IsCurrentProcessForeground()
    {
        var fg = GetForegroundWindow();
        if (fg == 0)
        {
            return false;
        }

        _ = GetWindowThreadProcessId(fg, out var pid);
        return pid == (uint)Environment.ProcessId;
    }

    private sealed class EmptyScope : IDisposable
    {
        public static readonly EmptyScope Instance = new();
        public void Dispose() { }
    }
}
