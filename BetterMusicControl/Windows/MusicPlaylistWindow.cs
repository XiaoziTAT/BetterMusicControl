using System.Numerics;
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
    private bool applySize = true;
    private bool applyPendingPos;
    private Vector2 pendingAnchorPos;
    private Vector2 pendingAnchorSize;
    private Vector2 pendingWindowDrag;
    private double openedAtTime;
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

    public bool SuppressedByGameState { get; set; }

    private bool IsGeminiAnime => plugin.Config.ThemeStyle == OverlayThemeStyle.GeminiAnime;
    private bool IsDeepSeekWhale => plugin.Config.ThemeStyle == OverlayThemeStyle.DeepSeekWhale;
    private bool IsCustomTheme => plugin.Config.ThemeStyle is OverlayThemeStyle.Custom
        or OverlayThemeStyle.TransparentLyric
        or OverlayThemeStyle.NetEaseRed;
    private bool IsDark => plugin.Config.ThemeStyle == OverlayThemeStyle.Dark
        || IsDeepSeekWhale
        || (IsCustomTheme && IsDarkSurface(plugin.Config.CustomBackgroundColor));
    private Vector4 AccentColor => IsGeminiAnime
        ? (plugin.Config.UseCustomAccentInPreset ? plugin.Config.CustomAccentColor : GeminiSkinAssets.RoyalViolet)
        : (IsDeepSeekWhale
            ? (plugin.Config.UseCustomAccentInPreset ? plugin.Config.CustomAccentColor : DeepSeekSkinAssets.GlacierAqua)
            : ((IsCustomTheme || plugin.Config.UseCustomAccentInPreset)
                ? plugin.Config.CustomAccentColor
                : OverlayColorPresets.DefaultAccent));
    private Vector4 InkColor => IsGeminiAnime
        ? GeminiSkinAssets.DeepIndigo
        : (IsDeepSeekWhale
            ? DeepSeekSkinAssets.FoamWhite
            : (IsCustomTheme
                ? plugin.Config.CustomPrimaryTextColor
                : (IsDark ? OverlayColorPresets.DarkInk : OverlayColorPresets.LightInk)));
    private Vector4 MutedColor => IsGeminiAnime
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
        openedAtTime = ImGui.GetTime();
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

    public void SyncScrollVisual(int offset) => scrollVisual = offset;

    public override bool DrawConditions() => !SuppressedByGameState && plugin.PlaylistOpen;

    public override void PreDraw()
    {
        var scale = plugin.LayoutScale;
        ApplyConstraints();
        ApplyWindowSizeAndPositionBeforeBegin(scale);
        var accent = AccentColor;
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, Math.Clamp(plugin.Config.CornerRadius, 8f, 26f) * scale);
        ImGui.PushStyleColor(ImGuiCol.ResizeGrip, new Vector4(accent.X, accent.Y, accent.Z, 0.55f));
        ImGui.PushStyleColor(ImGuiCol.ResizeGripHovered, new Vector4(accent.X, accent.Y, accent.Z, 0.85f));
        ImGui.PushStyleColor(ImGuiCol.ResizeGripActive, new Vector4(accent.X, accent.Y, accent.Z, 1f));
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
        var config = plugin.Config;
        var scale = plugin.LayoutScale;
        ImGui.SetWindowFontScale(1f);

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

        if (config.PlaylistCloseOnOutsideClick
            && ImGui.GetTime() - openedAtTime > 0.25
            && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            var mouse = ImGui.GetIO().MousePos;
            // Include full window bounds (including ResizeGrip in breakout skins) so resizing doesn't close playlist.
            var insideSelf = mouse.X >= winPos.X && mouse.X <= winPos.X + winSize.X
                && mouse.Y >= winPos.Y && mouse.Y <= winPos.Y + winSize.Y;
            var insideOverlay = plugin.OverlayWindow.ContainsScreenPoint(mouse);
            if (!insideSelf && !insideOverlay)
            {
                plugin.ClosePlaylistPanel();
                return;
            }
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
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(8f * scale, 6f * scale));
        ImGui.SetTooltip(text);
        ImGui.PopStyleVar();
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

        float headerTitleH, bodyFontH, smallFontH;
        using (PushFont(plugin.FontManager.TitleFont))
        {
            headerTitleH = ImGui.GetFontSize();
        }

        using (PushFont(plugin.FontManager.BodyFont))
        {
            bodyFontH = ImGui.GetFontSize();
        }

        float locateTextW, idxColW;
        using (PushFont(plugin.FontManager.SmallFont))
        {
            smallFontH = ImGui.GetFontSize();
            locateTextW = ImGui.CalcTextSize("定位当前").X;
            idxColW = MathF.Max(26f * scale, ImGui.CalcTextSize("999").X + 10f * scale);
        }

        var headerGap = MathF.Max(3f * scale, smallFontH * 0.20f);
        var headerHeight = MathF.Max(46f * scale, 10f * scale + headerTitleH + headerGap + smallFontH + 8f * scale);
        var rowLineGap = MathF.Max(3f * scale, smallFontH * 0.22f);
        var dynamicRowHeight = MathF.Max(40f * scale, bodyFontH + rowLineGap + smallFontH + 12f * scale);

        var closeSize = 24f * scale;
        var closePos = new Vector2(right - closeSize, cardPos.Y + (headerHeight - closeSize) * 0.5f);

        var playlist = plugin.Playlist;
        var hasLocate = playlist is not null && playlist.CurrentIndex >= 0 && playlist.Items.Count > 0;
        var locateWidth = MathF.Max(62f * scale, locateTextW + 16f * scale);
        var locateHeight = MathF.Max(22f * scale, smallFontH + 8f * scale);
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
        var titleTop = cardPos.Y + 8f * scale;
        var titleBottom = titleTop + headerTitleH;
        using (PushFont(plugin.FontManager.TitleFont))
        {
            var fSize = ImGui.GetFontSize();
            DrawCrispText(draw, ImGui.GetFont(), fSize, new Vector2(left, titleTop), ImGui.GetColorU32(InkColor), "播放列表");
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
            using (PushFont(plugin.FontManager.SmallFont))
            {
                var fSize = ImGui.GetFontSize();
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
            using (PushFont(plugin.FontManager.SmallFont))
            {
                var label = "定位当前";
                var textSize = ImGui.CalcTextSize(label);
                var textPos = locatePos + (new Vector2(locateWidth, locateHeight) - textSize) * 0.5f;
                DrawCrispText(draw, ImGui.GetFont(), ImGui.GetFontSize(), textPos, ImGui.GetColorU32(accent), label);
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

        plugin.IconAtlas.TryDraw(draw, HdIcon.Close, closeCenter, closeSize * 0.66f, InkColor);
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
            using (PushFont(plugin.FontManager.BodyFont))
            {
                DrawCrispText(draw, ImGui.GetFont(), ImGui.GetFontSize(), new Vector2(rowLeft + 2f * scale, listTop + 6f * scale), ImGui.GetColorU32(MutedColor), message);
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
            var rowMax = new Vector2(rowRight, rowTop + rowHeight2 - 2f * scale);
            var item = items[index];
            var isCurrent = index == playlist.CurrentIndex;

            ImGui.SetCursorScreenPos(rowMin);
            using (ImRaii.Disabled(plugin.PlaylistBusy))
            {
                if (ImGui.InvisibleButton($"##DetachedPlaylistRow_{row}", new Vector2(MathF.Max(1f, rowMax.X - rowMin.X), rowHeight2 - 2f * scale)))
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
                var dotCenter = new Vector2(rowLeft + idxColW * 0.46f, rowTop + (rowHeight2 - 2f * scale) * 0.5f);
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
                using (PushFont(plugin.FontManager.SmallFont))
                {
                    var idxText = (index + 1).ToString();
                    var idxSize = ImGui.CalcTextSize(idxText);
                    var idxPos = new Vector2(
                        rowLeft + idxColW * 0.46f - idxSize.X * 0.5f,
                        rowTop + (rowHeight2 - 2f * scale - idxSize.Y) * 0.5f);
                    DrawCrispText(draw, ImGui.GetFont(), ImGui.GetFontSize(), idxPos, ImGui.GetColorU32(new Vector4(MutedColor.X, MutedColor.Y, MutedColor.Z, 0.72f)), idxText);
                }
            }

            var laneMaxX = rowRight - 8f * scale;
            var rowContentH = bodyFontH + rowLineGap + smallFontH;
            var rowTextTop = rowTop + MathF.Max(2f * scale, (rowHeight2 - 2f * scale - rowContentH) * 0.5f);
            draw.PushClipRect(new Vector2(textX, rowTop), new Vector2(MathF.Max(textX + 1f, laneMaxX), rowMax.Y), true);
            using (PushFont(plugin.FontManager.BodyFont))
            {
                var fSize = ImGui.GetFontSize();
                var titleCol = isCurrent ? accentCol : InkColor;
                DrawCrispText(draw, ImGui.GetFont(), fSize, new Vector2(textX, rowTextTop), ImGui.GetColorU32(titleCol), item.Title);
            }

            using (PushFont(plugin.FontManager.SmallFont))
            {
                var fSize = ImGui.GetFontSize();
                DrawCrispText(draw, ImGui.GetFont(), fSize, new Vector2(textX, rowTextTop + bodyFontH + rowLineGap), ImGui.GetColorU32(MutedColor), item.Artist);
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

    private void DrawCrispText(ImDrawListPtr draw, ImFontPtr font, float fontSize, Vector2 pos, uint color, string text)
    {
        var snapped = new Vector2(MathF.Round(pos.X), MathF.Round(pos.Y));
        if (plugin.Config.TextShadow)
        {
            var sourceAlpha = ((color >> 24) & 0xFFu) / 255f;
            var shadowAlpha = sourceAlpha * plugin.Config.TextShadowOpacity;
            if (shadowAlpha > 0.01f)
            {
                var shadowColor = ImGui.GetColorU32(new Vector4(0f, 0f, 0f, shadowAlpha));
                draw.AddText(font, fontSize, snapped + new Vector2(1f, 1f), shadowColor, text);
            }
        }

        draw.AddText(font, fontSize, snapped, color, text);
    }

    private static IDisposable PushFont(IFontHandle? handle) =>
        handle is { Available: true } ? handle.Push() : EmptyScope.Instance;

    private static float ExpApproach(float current, float target, float speed, float dt) =>
        MathF.Abs(target - current) < 0.0005f
            ? target
            : current + (target - current) * (1f - MathF.Exp(-speed * dt));

    private sealed class EmptyScope : IDisposable
    {
        public static readonly EmptyScope Instance = new();
        public void Dispose() { }
    }
}
