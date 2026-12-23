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

internal sealed class MusicPlaylistWindow : Window
{
    private readonly Plugin plugin;
    private readonly Dictionary<int, float> rowHoverAnims = new();

    private bool stylePushed;
    private IDisposable? preDrawFontScope;
    private bool applySize = true;
    private bool applyPendingPos;
    private Vector2 pendingAnchorPos;
    private Vector2 pendingAnchorSize;
    private Vector2 pendingWindowDrag;
    private double openedAtTime;
    private bool prevLeftMouseDown;
    private bool prevRightMouseDown;
    private float scrollVisual;
    private float scrollHoverAnim;
    private float closeHoverAnim;
    private float locateHoverAnim;
    private float openAnim;
    private Vector2 lastWindowPos;
    private float lastAppliedConstraintScale = -1f;
    private float lastAppliedUiScale = -1f;
    private OverlayThemeStyle lastAppliedTheme = OverlayThemeStyle.Light;
    private string cachedBackdropPath = string.Empty;
    private bool cachedBackdropExists;
    private ISharedImmediateTexture? cachedBackdropTexture;
    private int lastDrawnFrame = -1;

    public bool SuppressedByGameState { get; set; }

    private bool IsGeminiAnime => plugin.Config.ThemeStyle == OverlayThemeStyle.GeminiAnime;
    private bool IsDeepSeekWhale => plugin.Config.ThemeStyle == OverlayThemeStyle.DeepSeekWhale;
    private bool IsClaude => plugin.Config.ThemeStyle == OverlayThemeStyle.ClaudeOjousama;
    private bool IsCustomTheme => plugin.Config.ThemeStyle is OverlayThemeStyle.Custom
        or OverlayThemeStyle.TransparentLyric
        or OverlayThemeStyle.NetEaseRed;
    private bool IsDark => plugin.Config.ThemeStyle == OverlayThemeStyle.Dark
        || IsDeepSeekWhale
        || (IsCustomTheme && IsDarkSurface(plugin.Config.CustomBackgroundColor));
    private Vector4 AccentColor => IsClaude
        ? (plugin.Config.UseCustomAccentInPreset ? plugin.Config.CustomAccentColor : ClaudeSkinAssets.Coral)
        : IsGeminiAnime
        ? (plugin.Config.UseCustomAccentInPreset ? plugin.Config.CustomAccentColor : GeminiSkinAssets.RoyalViolet)
        : (IsDeepSeekWhale
            ? (plugin.Config.UseCustomAccentInPreset ? plugin.Config.CustomAccentColor : DeepSeekSkinAssets.GlacierAqua)
            : ((IsCustomTheme || plugin.Config.UseCustomAccentInPreset)
                ? plugin.Config.CustomAccentColor
                : OverlayColorPresets.DefaultAccent));
    private Vector4 InkColor => IsClaude ? ClaudeSkinAssets.Cocoa : IsGeminiAnime
        ? GeminiSkinAssets.DeepIndigo
        : (IsDeepSeekWhale
            ? DeepSeekSkinAssets.FoamWhite
            : (IsCustomTheme
                ? plugin.Config.CustomPrimaryTextColor
                : (IsDark ? OverlayColorPresets.DarkInk : OverlayColorPresets.LightInk)));
    private Vector4 MutedColor => IsClaude ? ClaudeSkinAssets.Mocha : IsGeminiAnime
        ? GeminiSkinAssets.DustyViolet
        : (IsDeepSeekWhale
            ? DeepSeekSkinAssets.IceMist
            : (IsCustomTheme
                ? plugin.Config.CustomSecondaryTextColor
                : (IsDark ? OverlayColorPresets.DarkMuted : OverlayColorPresets.LightMuted)));

    private (float Side, float Top, float Bottom) GetOverflowPadding(float scale) => plugin.Config.ThemeStyle switch
    {
        OverlayThemeStyle.GeminiAnime => (6f * scale, 52f * scale, 6f * scale),
        OverlayThemeStyle.DeepSeekWhale => (6f * scale, 66f * scale, 6f * scale),
        OverlayThemeStyle.ClaudeOjousama => (6f * scale, 70f * scale, 6f * scale),
        _ => (0f, 0f, 0f),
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
        scrollVisual = plugin.PlaylistScrollOffset;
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

    public void SyncScrollVisual(int offset) => scrollVisual = offset;

    public override bool DrawConditions() => !SuppressedByGameState && plugin.PlaylistOpen;

    public override void PreDraw()
    {
        var currentFrame = ImGui.GetFrameCount();
        if (lastDrawnFrame >= 0 && currentFrame - lastDrawnFrame > 1)
        {
            pendingWindowDrag = Vector2.Zero;
            ArmOutsideClickGuard();
        }

        var scale = plugin.LayoutScale;
        ApplyConstraints();
        ApplyWindowSizeAndPositionBeforeBegin(scale);
        preDrawFontScope = PushFont(plugin.FontManager.SmallFont);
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
    }

    public override void OnClose()
    {
        if (plugin.PlaylistOpen)
        {
            plugin.ClosePlaylistPanel();
        }
    }

    public override void Draw()
    {
        lastDrawnFrame = ImGui.GetFrameCount();
        var config = plugin.Config;
        var scale = plugin.LayoutScale;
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
        openAnim = Math.Clamp(openAnim + deltaTime / 0.18f, 0f, 1f);

        DrawSurface(cardPos, cardSize, scale);
        DrawContent(cardPos, cardSize, scale, deltaTime);
        DrawScaleLockedResizeGrip(winPos, winSize, scale);

        if (IsGeminiAnime)
        {
            var draw = ImGui.GetWindowDrawList();
            var time = (float)ImGui.GetTime();
            var bob = MathF.Sin(time * 2.6f) * 1.4f * scale;
            var peekW = Math.Clamp(cardSize.X * 0.16f, 48f * scale, 62f * scale);
            var peekBottomCenter = new Vector2(cardPos.X + cardSize.X - 66f * scale, cardPos.Y + 12f * scale + bob);
            plugin.SkinAssets.TryDrawChibiPeek(draw, peekBottomCenter, peekW, openAnim);
            GeminiSkinAssets.DrawTopBadgePill(
                draw,
                new Vector2(cardPos.X + 64f * scale, cardPos.Y),
                scale,
                openAnim,
                time,
                plugin.Current.HasSession && plugin.Current.IsPlaying,
                "PLAYLIST");
        }
        else if (IsDeepSeekWhale)
        {
            var draw = ImGui.GetWindowDrawList();
            var time = (float)ImGui.GetTime();
            var bob = MathF.Sin(time * 2.2f) * 1.3f * scale;
            var loungeW = Math.Clamp(cardSize.X * 0.26f, 82f * scale, 92f * scale);
            var loungeBottom = new Vector2(cardPos.X + cardSize.X - 68f * scale, cardPos.Y + 7f * scale + bob);
            plugin.DeepSeekAssets.TryDrawLoungingChibi(draw, loungeBottom, loungeW, openAnim);
            DeepSeekSkinAssets.DrawOceanBadgePill(
                draw,
                new Vector2(cardPos.X + 66f * scale, cardPos.Y),
                scale,
                openAnim,
                time,
                plugin.Current.HasSession && plugin.Current.IsPlaying,
                "DEEPSEEK");
        }
        else if (IsClaude)
        {
            var draw = ImGui.GetWindowDrawList();
            var time = (float)ImGui.GetTime();
            var bob = MathF.Sin(time * 2.0f) * 1.2f * scale;
            var loungeW = Math.Clamp(cardSize.X * 0.26f, 84f * scale, 96f * scale);
            var loungeBottom = new Vector2(cardPos.X + cardSize.X - 70f * scale, cardPos.Y + 8f * scale + bob);
            plugin.ClaudeAssets.TryDrawLoungingChibi(draw, loungeBottom, loungeW, openAnim);
            ClaudeSkinAssets.DrawBadgePill(
                draw,
                new Vector2(cardPos.X + 70f * scale, cardPos.Y),
                scale,
                openAnim,
                time,
                plugin.Current.HasSession && plugin.Current.IsPlaying,
                "PLAYLIST");
        }

        if (config.PlaylistCloseOnOutsideClick)
        {
            var leftNow = IsVirtualKeyDown(VkLButton);
            var rightNow = IsVirtualKeyDown(VkRButton);
            var hwClicked = IsCurrentProcessForeground()
                && ((leftNow && !prevLeftMouseDown) || (rightNow && !prevRightMouseDown));
            prevLeftMouseDown = leftNow;
            prevRightMouseDown = rightNow;

            var imguiClicked = ImGui.IsMouseClicked(ImGuiMouseButton.Left)
                || ImGui.IsMouseClicked(ImGuiMouseButton.Right);

            if ((imguiClicked || hwClicked)
                && ImGui.GetTime() - openedAtTime > 0.25
                && pendingWindowDrag == Vector2.Zero)
            {
                var mouse = ImGui.GetIO().MousePos;
                if (float.IsFinite(mouse.X) && float.IsFinite(mouse.Y) && mouse.X > -1e5f && mouse.Y > -1e5f)
                {
                    var insideCard = mouse.X >= cardPos.X && mouse.X <= cardPos.X + cardSize.X
                        && mouse.Y >= cardPos.Y && mouse.Y <= cardPos.Y + cardSize.Y;
                    // Also allow clicking the bottom-right resize grip without closing the playlist.
                    var gripMargin = 18f * scale;
                    var insideGrip = mouse.X >= winPos.X + winSize.X - gripMargin && mouse.X <= winPos.X + winSize.X + 2f
                        && mouse.Y >= winPos.Y + winSize.Y - gripMargin && mouse.Y <= winPos.Y + winSize.Y + 2f;
                    var insideOverlay = plugin.OverlayWindow.ContainsScreenPoint(mouse);
                    var insideConfig = plugin.ConfigWindow.ContainsScreenPoint(mouse);
                    if (!insideCard && !insideGrip && !insideOverlay && !insideConfig)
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
        if (MathF.Abs(constraintScale - lastAppliedConstraintScale) < 0.0001f
            && MathF.Abs(uiScale - lastAppliedUiScale) < 0.0001f
            && theme == lastAppliedTheme)
        {
            return;
        }

        lastAppliedConstraintScale = constraintScale;
        lastAppliedUiScale = uiScale;
        lastAppliedTheme = theme;
        var (padSide, padTop, padBot) = GetOverflowPadding(uiScale);
        var extra = new Vector2(padSide * 2f, padTop + padBot);
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = (new Vector2(280f * uiScale, 200f * uiScale) + extra) / constraintScale,
            MaximumSize = (new Vector2(720f * uiScale, 760f * uiScale) + extra) / constraintScale,
        };
    }

    private void ApplyWindowSizeAndPositionBeforeBegin(float scale)
    {
        var (padSide, padTop, padBot) = GetOverflowPadding(scale);
        var targetSize = new Vector2(
            Math.Clamp(plugin.Config.PlaylistWindowWidth, 280, 720) * scale + padSide * 2f,
            Math.Clamp(plugin.Config.PlaylistWindowHeight, 200, 760) * scale + padTop + padBot);

        if (applySize)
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

            var clampedX = Math.Clamp(desiredX, vpMin.X + 8f, MathF.Max(vpMin.X + 8f, vpMax.X - targetSize.X - 8f));
            var clampedY = Math.Clamp(desiredY, vpMin.Y + 8f, MathF.Max(vpMin.Y + 8f, vpMax.Y - targetSize.Y - 8f));
            lastWindowPos = new Vector2(MathF.Round(clampedX), MathF.Round(clampedY));
            ImGui.SetNextWindowPos(lastWindowPos, ImGuiCond.Always);
        }
    }

    private void PersistWindowGeometry(float scale)
    {
        if (applySize || !ImGui.IsMouseReleased(ImGuiMouseButton.Left))
        {
            return;
        }

        var safeScale = MathF.Max(scale, 0.01f);
        var (padSide, padTop, padBot) = GetOverflowPadding(scale);
        var logical = (ImGui.GetWindowSize() - new Vector2(padSide * 2f, padTop + padBot)) / safeScale;
        var width = Math.Clamp((int)MathF.Round(logical.X), 280, 720);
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
        var padX = 16f * scale;
        var left = cardPos.X + padX;
        var right = cardPos.X + cardSize.X - padX;

        var headerFont = plugin.FontManager.PlaylistHeaderFont ?? plugin.FontManager.TitleFont;
        var titleFont = plugin.FontManager.PlaylistTitleFont ?? plugin.FontManager.BodyFont;
        var subFont = plugin.FontManager.PlaylistSubFont ?? plugin.FontManager.SmallFont;

        float headerTitleH, bodyFontH, smallFontH;
        using (PushFont(headerFont))
        {
            headerTitleH = headerFont is { Available: true } ? ImGui.GetFontSize() : plugin.FontManager.PlaylistHeaderSizePx;
        }

        using (PushFont(titleFont))
        {
            bodyFontH = titleFont is { Available: true } ? ImGui.GetFontSize() : plugin.FontManager.PlaylistTitleSizePx;
        }

        float locateTextW, idxColW;
        using (PushFont(subFont))
        {
            smallFontH = subFont is { Available: true } ? ImGui.GetFontSize() : plugin.FontManager.PlaylistSubSizePx;
            var subScale = smallFontH / MathF.Max(1f, ImGui.GetFontSize());
            locateTextW = ImGui.CalcTextSize("定位当前").X * subScale;
            idxColW = MathF.Max(28f * scale, ImGui.CalcTextSize("9999").X * subScale + 12f * scale);
        }

        var headerGap = MathF.Max(4f * scale, smallFontH * 0.28f);
        var headerTopPad = MathF.Max(9f * scale, headerTitleH * 0.36f);
        var headerBottomPad = MathF.Max(9f * scale, smallFontH * 0.50f);
        var headerHeight = MathF.Max(48f * scale, headerTopPad + headerTitleH + headerGap + smallFontH + headerBottomPad);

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
        var hasLocate = playlist is not null && playlist.CurrentIndex >= 0 && playlist.Items.Count > 0;
        var locateWidth = MathF.Max(64f * scale, locateTextW + 18f * scale);
        var locateHeight = MathF.Max(24f * scale, smallFontH + 10f * scale);
        var locatePos = new Vector2(closePos.X - locateWidth - 8f * scale, cardPos.Y + (headerHeight - locateHeight) * 0.5f);

        // Header drag region (keeps buttons clickable)
        var dragRight = hasLocate ? locatePos.X - 6f * scale : closePos.X - 6f * scale;
        if (dragRight > left + 16f)
        {
            ImGui.SetCursorScreenPos(new Vector2(cardPos.X, cardPos.Y));
            ImGui.InvisibleButton("##DetachedPlaylistDrag", new Vector2(dragRight - cardPos.X, headerHeight));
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
        using (PushFont(headerFont))
        {
            var fSize = headerTitleH;
            var titleMaxX = MathF.Max(left + 10f, dragRight - 4f * scale);
            draw.PushClipRect(new Vector2(left, titleTop - 2f), new Vector2(titleMaxX, titleTop + fSize + 4f), true);
            DrawCrispText(draw, ImGui.GetFont(), fSize, new Vector2(left, titleTop), ImGui.GetColorU32(InkColor), "播放列表");
            draw.PopClipRect();
        }

        if (playlist is not null)
        {
            var subtitle = plugin.PlaylistBusy
                ? "正在切换歌曲…"
                : !string.IsNullOrWhiteSpace(plugin.PlaylistError)
                    ? plugin.PlaylistError
                    : string.IsNullOrWhiteSpace(playlist.PlaylistName)
                        ? $"共 {playlist.Items.Count} 首"
                        : $"{playlist.PlaylistName} · {playlist.Items.Count} 首";
            var subColor = !plugin.PlaylistBusy && !string.IsNullOrWhiteSpace(plugin.PlaylistError)
                ? new Vector4(0.92f, 0.36f, 0.30f, 1f)
                : MutedColor;
            using (PushFont(subFont))
            {
                var fSize = smallFontH;
                var subMaxX = MathF.Max(left + 10f, dragRight - 4f * scale);
                var subTop = titleBottom + headerGap;
                draw.PushClipRect(new Vector2(left, subTop - 1f), new Vector2(subMaxX, subTop + fSize + 4f), true);
                DrawCrispText(draw, ImGui.GetFont(), fSize, new Vector2(left, subTop), ImGui.GetColorU32(subColor), subtitle);
                draw.PopClipRect();
            }
        }

        // Locate current track button
        if (hasLocate && playlist is not null)
        {
            ImGui.SetCursorScreenPos(locatePos);
            var locateClicked = ImGui.InvisibleButton("##PlaylistLocateCurrent", new Vector2(locateWidth, locateHeight));
            var locateHovered = ImGui.IsItemHovered();
            locateHoverAnim = ExpApproach(locateHoverAnim, locateHovered ? 1f : 0f, 18f, deltaTime);

            var accent = AccentColor;
            var pillBg = new Vector4(accent.X, accent.Y, accent.Z, (IsDark ? 0.18f : 0.12f) + locateHoverAnim * 0.14f);
            draw.AddRectFilled(locatePos, locatePos + new Vector2(locateWidth, locateHeight), ImGui.GetColorU32(pillBg), locateHeight * 0.5f);
            using (PushFont(subFont))
            {
                var label = "定位当前";
                var subScale = smallFontH / MathF.Max(1f, ImGui.GetFontSize());
                var textSize = ImGui.CalcTextSize(label) * subScale;
                var textPos = locatePos + (new Vector2(locateWidth, locateHeight) - textSize) * 0.5f;
                DrawCrispText(draw, ImGui.GetFont(), smallFontH, textPos, ImGui.GetColorU32(accent), label);
            }

            if (locateClicked)
            {
                var listHeight = MathF.Max(1f, (cardPos.Y + cardSize.Y - 14f * scale) - (cardPos.Y + headerHeight + 8f * scale));
                var visibleRows = Math.Max(1, (int)MathF.Floor(listHeight / dynamicRowHeight));
                var maxOffset = Math.Max(0, playlist.Items.Count - visibleRows);
                plugin.PlaylistScrollOffset = Math.Clamp(playlist.CurrentIndex - visibleRows / 2, 0, maxOffset);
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
            ImGui.GetMainViewport().Size.Y).IconSharpness;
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
            using (PushFont(titleFont))
            {
                DrawCrispText(draw, ImGui.GetFont(), bodyFontH, new Vector2(rowLeft + 2f * scale, listTop + 6f * scale), ImGui.GetColorU32(MutedColor), message);
            }

            draw.PopClipRect();
        }

        if (plugin.PlaylistLoading && playlist is null)
        {
            DrawMessage("正在读取播放列表…");
            return;
        }

        if (playlist is null)
        {
            DrawMessage(string.IsNullOrWhiteSpace(plugin.PlaylistError) ? "暂无播放列表数据" : plugin.PlaylistError);
            return;
        }

        var items = playlist.Items;
        if (items.Count == 0)
        {
            DrawMessage("播放列表为空");
            return;
        }

        var listHeight2 = listBottom - listTop;
        if (listHeight2 < 32f * scale)
        {
            return;
        }

        var rowHeight2 = dynamicRowHeight;
        var visibleRows2 = Math.Max(1, (int)MathF.Floor(listHeight2 / rowHeight2));
        var maxOffset2 = Math.Max(0, items.Count - visibleRows2);
        plugin.PlaylistScrollOffset = Math.Clamp(plugin.PlaylistScrollOffset, 0, maxOffset2);
        scrollVisual = ExpApproach(scrollVisual, plugin.PlaylistScrollOffset, 16f, deltaTime);

        if (ImGui.IsMouseHoveringRect(new Vector2(rowLeft, listTop), new Vector2(right, listBottom)))
        {
            var wheel = ImGui.GetIO().MouseWheel;
            if (MathF.Abs(wheel) > 0.01f)
            {
                var step = (int)MathF.Round(wheel * 2f);
                if (step == 0)
                {
                    step = wheel > 0 ? 1 : -1;
                }

                plugin.PlaylistScrollOffset = Math.Clamp(plugin.PlaylistScrollOffset - step, 0, maxOffset2);
            }
        }

        var accentCol = AccentColor;
        draw.PushClipRect(new Vector2(rowLeft, listTop), new Vector2(rowRight, listBottom), true);
        for (var row = 0; row < visibleRows2; row++)
        {
            var index = plugin.PlaylistScrollOffset + row;
            if (index >= items.Count)
            {
                break;
            }

            var rowTop = listTop + row * rowHeight2;
            var rowMin = new Vector2(rowLeft, rowTop);
            var rowMax = new Vector2(rowRight, rowTop + rowCardHeight);
            var item = items[index];
            var isCurrent = index == playlist.CurrentIndex;

            ImGui.SetCursorScreenPos(rowMin);
            using (ImRaii.Disabled(plugin.PlaylistBusy))
            {
                if (ImGui.InvisibleButton($"##DetachedPlaylistRow_{row}", new Vector2(MathF.Max(1f, rowMax.X - rowMin.X), rowCardHeight)))
                {
                    _ = plugin.PlayPlaylistItemAsync(item.Id);
                }
            }

            var hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
            rowHoverAnims.TryGetValue(row, out var prevHover);
            var hoverAmt = ExpApproach(prevHover, hovered ? 1f : 0f, 18f, deltaTime);
            rowHoverAnims[row] = hoverAmt;

            if (isCurrent)
            {
                draw.AddRectFilled(
                    rowMin,
                    rowMax,
                    ImGui.GetColorU32(new Vector4(accentCol.X, accentCol.Y, accentCol.Z, (IsDark ? 0.22f : 0.14f) + hoverAmt * 0.06f)),
                    9f * scale);
            }
            else if (hoverAmt > 0.01f)
            {
                var hoverBg = IsDark
                    ? new Vector4(1f, 1f, 1f, 0.08f * hoverAmt)
                    : new Vector4(0.10f, 0.14f, 0.22f, 0.065f * hoverAmt);
                draw.AddRectFilled(rowMin, rowMax, ImGui.GetColorU32(hoverBg), 9f * scale);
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
                        ImGui.GetColorU32(GeminiSkinAssets.Periwinkle),
                        ImGui.GetColorU32(GeminiSkinAssets.StarGold),
                        1.0f * scale,
                        (float)ImGui.GetTime() * 0.45f);
                }
                else if (IsClaude)
                {
                    draw.AddCircleFilled(dotCenter, (5.0f + dotPulse * 2.2f) * scale, ImGui.GetColorU32(new Vector4(ClaudeSkinAssets.Peach.X, ClaudeSkinAssets.Peach.Y, ClaudeSkinAssets.Peach.Z, 0.30f * (1f - dotPulse * 0.5f))), 20);
                    ClaudeSkinAssets.DrawSpark(
                        draw,
                        dotCenter,
                        5.4f * scale,
                        (float)ImGui.GetTime() * 0.6f,
                        ImGui.GetColorU32(ClaudeSkinAssets.Coral),
                        0.30f,
                        ImGui.GetColorU32(ClaudeSkinAssets.Gold));
                }
                else if (IsDeepSeekWhale)
                {
                    draw.AddCircle(dotCenter, (4.2f + dotPulse * 2.4f) * scale, ImGui.GetColorU32(new Vector4(DeepSeekSkinAssets.SkyPulse.X, DeepSeekSkinAssets.SkyPulse.Y, DeepSeekSkinAssets.SkyPulse.Z, 0.45f * (1f - dotPulse * 0.5f))), 20, 1.1f * scale);
                    DeepSeekSkinAssets.DrawOceanBubble(draw, dotCenter, 3.8f * scale, 0.96f, filledCore: true);
                }
                else
                {
                    draw.AddCircleFilled(dotCenter, (3.2f + dotPulse * 1.5f) * scale, ImGui.GetColorU32(new Vector4(accentCol.X, accentCol.Y, accentCol.Z, 0.26f * (1f - dotPulse * 0.45f))), 20);
                    draw.AddCircleFilled(dotCenter, 3.0f * scale, ImGui.GetColorU32(accentCol), 20);
                }
            }
            else
            {
                using (PushFont(subFont))
                {
                    var idxText = (index + 1).ToString();
                    var subScale = smallFontH / MathF.Max(1f, ImGui.GetFontSize());
                    var idxSize = ImGui.CalcTextSize(idxText) * subScale;
                    var idxPos = new Vector2(
                        rowLeft + idxColW * 0.46f - idxSize.X * 0.5f,
                        rowTop + (rowCardHeight - idxSize.Y) * 0.5f);
                    DrawCrispText(draw, ImGui.GetFont(), smallFontH, idxPos, ImGui.GetColorU32(new Vector4(MutedColor.X, MutedColor.Y, MutedColor.Z, 0.72f)), idxText);
                }
            }

            var laneMaxX = rowRight - 8f * scale;
            var rowContentH = bodyFontH + rowLineGap + smallFontH;
            var rowTextTop = rowTop + MathF.Max(2f * scale, (rowCardHeight - rowContentH) * 0.5f);
            draw.PushClipRect(new Vector2(textX, rowTop), new Vector2(MathF.Max(textX + 1f, laneMaxX), rowMax.Y), true);
            using (PushFont(titleFont))
            {
                var titleCol = isCurrent ? accentCol : InkColor;
                DrawCrispText(draw, ImGui.GetFont(), bodyFontH, new Vector2(textX, rowTextTop), ImGui.GetColorU32(titleCol), item.Title);
            }

            using (PushFont(subFont))
            {
                DrawCrispText(draw, ImGui.GetFont(), smallFontH, new Vector2(textX, rowTextTop + bodyFontH + rowLineGap), ImGui.GetColorU32(MutedColor), item.Artist);
            }

            draw.PopClipRect();
        }

        draw.PopClipRect();

        // Scrollbar
        var trackHeight = MathF.Max(1f, listBottom - listTop);
        var scrollTrack = IsDark ? new Vector4(1f, 1f, 1f, 0.10f) : new Vector4(0.10f, 0.14f, 0.20f, 0.09f);
        draw.AddRectFilled(new Vector2(scrollX, listTop), new Vector2(scrollX + scrollWidth, listBottom), ImGui.GetColorU32(scrollTrack), 2.5f * scale);

        if (maxOffset2 > 0)
        {
            var thumbHeight = MathF.Max(24f * scale, trackHeight * visibleRows2 / items.Count);
            var thumbTop = listTop + (trackHeight - thumbHeight) * Math.Clamp(scrollVisual / maxOffset2, 0f, 1f);
            ImGui.SetCursorScreenPos(new Vector2(scrollX - 5f * scale, listTop));
            ImGui.InvisibleButton("##DetachedPlaylistScroll", new Vector2(16f * scale, trackHeight));
            var scrollHovered = ImGui.IsItemHovered();
            var scrollActive = ImGui.IsItemActive();
            if (scrollActive)
            {
                var ratio = Math.Clamp((ImGui.GetIO().MousePos.Y - listTop) / MathF.Max(1f, trackHeight), 0f, 1f);
                var usable = MathF.Max(1f, trackHeight - thumbHeight);
                var thumbStart = Math.Clamp(ratio * trackHeight - thumbHeight * 0.5f, 0f, usable);
                plugin.PlaylistScrollOffset = (int)MathF.Round(thumbStart / usable * maxOffset2);
                scrollVisual = plugin.PlaylistScrollOffset;
            }

            scrollHoverAnim = ExpApproach(scrollHoverAnim, (scrollHovered || scrollActive) ? 1f : 0f, 16f, deltaTime);
            var thumbColor = IsDark
                ? new Vector4(0.86f, 0.90f, 0.96f, 0.36f + scrollHoverAnim * 0.36f)
                : new Vector4(0.20f, 0.24f, 0.30f, 0.48f + scrollHoverAnim * 0.30f);
            draw.AddRectFilled(new Vector2(scrollX, thumbTop), new Vector2(scrollX + scrollWidth, thumbTop + thumbHeight), ImGui.GetColorU32(thumbColor), 2.5f * scale);
        }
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

    private void DrawCrispText(ImDrawListPtr draw, ImFontPtr font, float fontSize, Vector2 pos, uint color, string text)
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
        }
        else
        {
            draw.AddText(font, renderSize, snapped, color, text);
        }
    }

    private static IDisposable PushFont(IFontHandle? handle) =>
        handle is { Available: true } ? handle.Push() : EmptyScope.Instance;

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
