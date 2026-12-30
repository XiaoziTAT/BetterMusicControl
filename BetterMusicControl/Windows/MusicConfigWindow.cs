using System.Numerics;
using BetterMusicControl.Core;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;

namespace BetterMusicControl.Windows;

internal sealed class MusicConfigWindow : Window
{
    private static readonly Vector4 AccentGreen = new(0.10f, 0.78f, 0.46f, 1f);
    private static readonly Vector4 AccentStarlight = new(0.49f, 0.41f, 0.88f, 1f);
    private static readonly Vector4 AccentOcean = new(0.18f, 0.68f, 0.96f, 1f);
    private static readonly Vector4 AccentClaude = new(0.91f, 0.50f, 0.23f, 1f);
    private static readonly Vector4 AccentSilver = new(0.62f, 0.72f, 0.86f, 1f);
    private static readonly Vector4 AccentJokebear = new(0.95f, 0.42f, 0.58f, 1f);
    private static readonly Vector4 WarnColor = new(1f, 0.62f, 0.36f, 1f);
    private static readonly Vector4 ErrorColor = new(1f, 0.48f, 0.44f, 1f);

    private readonly Plugin plugin;
    private volatile IReadOnlyList<SystemFontEntry> systemFonts = [];
    private volatile bool systemFontsLoaded;
    private int systemFontScanInProgress;
    private string fontSearchFilter = string.Empty;
    private bool pendingColorSave;
    private string cachedSystemFontKey = string.Empty;
    private string? cachedSystemFontResolved;
    private string cachedCustomFontPath = string.Empty;
    private bool cachedCustomFontValid;
    private bool editingCustomFontPath;
    private string customFontPathBuffer = string.Empty;
    private bool editingQuickLaunchCustomPath;
    private string quickLaunchCustomPathBuffer = string.Empty;
    private bool editingQuickLaunchCustomArgs;
    private string quickLaunchOverrideTargetKey = string.Empty;
    private bool editingQuickLaunchOverridePath;
    private string quickLaunchOverridePathBuffer = string.Empty;
    private bool hasWindowRect;
    private bool collapsedThisFrame;
    private Vector2 lastWindowPos;
    private Vector2 lastWindowSize;

    public bool ContainsScreenPoint(Vector2 pt)
    {
        if (!IsOpen || !hasWindowRect || lastWindowSize.X <= 1f || lastWindowSize.Y <= 1f)
        {
            return false;
        }

        var height = collapsedThisFrame ? MathF.Max(26f, ImGui.GetFrameHeight() + 4f) : lastWindowSize.Y;
        return pt.X >= lastWindowPos.X
            && pt.X <= lastWindowPos.X + lastWindowSize.X
            && pt.Y >= lastWindowPos.Y
            && pt.Y <= lastWindowPos.Y + height;
    }

    public MusicConfigWindow(Plugin plugin)
        : base("BetterMusicControl · 设置###BetterMusicControlConfig")
    {
        this.plugin = plugin;
        Size = new Vector2(500f, 480f);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(420f, 360f),
            MaximumSize = new Vector2(820f, 860f),
        };
    }

    public override void PreDraw()
    {
        collapsedThisFrame = true;
    }

    public override void OnClose()
    {
        hasWindowRect = false;
        collapsedThisFrame = false;
        CommitPendingCustomFontEdit();
        CommitPendingQuickLaunchEdits();
        if (pendingColorSave)
        {
            pendingColorSave = false;
            plugin.SaveConfig();
        }
    }

    public override void Draw()
    {
        hasWindowRect = true;
        collapsedThisFrame = false;
        lastWindowPos = ImGui.GetWindowPos();
        lastWindowSize = ImGui.GetWindowSize();
        var config = plugin.Config;
        if (pendingColorSave && !ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            pendingColorSave = false;
            plugin.SaveConfig();
        }

        using var tabBar = ImRaii.TabBar("##BetterMusicControlConfigTabs");
        if (!tabBar)
        {
            return;
        }

        var fontsTabOpen = false;
        var playerTabOpen = false;

        using (var tab = ImRaii.TabItem("外观###TabAppearance"))
        {
            if (tab)
            {
                ImGui.Spacing();
                DrawAppearanceTab(config);
            }
        }

        using (var tab = ImRaii.TabItem("字体###TabFonts"))
        {
            if (tab)
            {
                fontsTabOpen = true;
                ImGui.Spacing();
                DrawFontsTab(config);
            }
        }

        using (var tab = ImRaii.TabItem("窗口###TabWindow"))
        {
            if (tab)
            {
                ImGui.Spacing();
                DrawWindowTab(config);
            }
        }

        using (var tab = ImRaii.TabItem("播放器###TabPlayer"))
        {
            if (tab)
            {
                playerTabOpen = true;
                ImGui.Spacing();
                DrawPlayerTab(config);
            }
        }

        if (!fontsTabOpen && editingCustomFontPath)
        {
            CommitPendingCustomFontEdit();
        }

        if (!playerTabOpen && (editingQuickLaunchCustomPath || editingQuickLaunchOverridePath || editingQuickLaunchCustomArgs))
        {
            CommitPendingQuickLaunchEdits();
        }
    }

    private void DrawAppearanceTab(Configuration config)
    {
        var isLightSkin = config.ThemeStyle == OverlayThemeStyle.Light;
        var isDarkSkin = config.ThemeStyle == OverlayThemeStyle.Dark;
        var isGeminiSkin = config.ThemeStyle == OverlayThemeStyle.GeminiAnime;
        var isDeepSeekSkin = config.ThemeStyle == OverlayThemeStyle.DeepSeekWhale;
        var isClaudeSkin = config.ThemeStyle == OverlayThemeStyle.ClaudeOjousama;
        var isGptSkin = config.ThemeStyle == OverlayThemeStyle.GptDragon;
        var isJokebearSkin = config.ThemeStyle == OverlayThemeStyle.Jokebear;
        var isTransparentSkin = config.ThemeStyle == OverlayThemeStyle.TransparentLyric;
        var isNetEaseSkin = config.ThemeStyle == OverlayThemeStyle.NetEaseRed;
        var isCustomSkin = config.ThemeStyle == OverlayThemeStyle.Custom;

        if (DrawSkinButton("浅色磨砂###SkinLight", isLightSkin))
        {
            config.ApplyLightPreset();
            ApplySkinChange();
        }

        ImGui.SameLine();
        if (DrawSkinButton("暗夜黑胶###SkinDark", isDarkSkin))
        {
            config.ApplyDarkPreset();
            ApplySkinChange();
        }

        ImGui.SameLine();
        if (DrawSkinButton("透明歌词###SkinTransparent", isTransparentSkin))
        {
            config.ApplyTransparentLyricPreset();
            ApplySkinChange();
        }

        ImGui.SameLine();
        if (DrawSkinButton("网易云红黑###SkinNetEase", isNetEaseSkin))
        {
            config.ApplyNetEaseRedPreset();
            ApplySkinChange();
        }

        if (DrawSkinButton("星梦哈基米###SkinGemini", isGeminiSkin, AccentStarlight))
        {
            config.ApplyGeminiAnimePreset();
            ApplySkinChange();
        }

        ImGui.SameLine();
        if (DrawSkinButton("深海鲸语###SkinDeepSeek", isDeepSeekSkin, AccentOcean))
        {
            config.ApplyDeepSeekWhalePreset();
            ApplySkinChange();
        }

        ImGui.SameLine();
        if (DrawSkinButton("小克小克###SkinClaude", isClaudeSkin, AccentClaude))
        {
            config.ApplyClaudeOjousamaPreset();
            ApplySkinChange();
        }

        ImGui.SameLine();
        if (DrawSkinButton("银翼星咏###SkinGpt", isGptSkin, AccentSilver))
        {
            config.ApplyGptDragonPreset();
            ApplySkinChange();
        }

        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip("亮银魔法白龙主题：成年白龙娘银翼龙尾环抱悬浮窗，全套定制秘银符文图标。");
        }

        if (DrawSkinButton("自嘲熊绘本###SkinJokebear", isJokebearSkin, AccentJokebear))
        {
            config.ApplyJokebearPreset();
            ApplySkinChange();
        }

        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip("自嘲熊简笔画手账主题：复古马卡龙视窗 + 全套重绘熊耳简笔画按键，歌词/控制/迷你/歌单 5 种不同姿态自嘲熊！");
        }

        ImGui.SameLine();
        if (DrawSkinButton("自定义###SkinCustom", isCustomSkin))
        {
            config.ThemeStyle = OverlayThemeStyle.Custom;
            ApplySkinChange();
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        var bgOpacityPct = config.BackgroundOpacity * 100f;
        if (ImGui.SliderFloat("背景不透明度###BgOpacity", ref bgOpacityPct, 0f, 100f, "%.0f%%"))
        {
            config.BackgroundOpacity = Math.Clamp(bgOpacityPct / 100f, 0f, 1f);
        }

        SaveAfterEdit();

        var showBackdrop = config.ShowCoverBackdrop;
        if (ImGui.Checkbox("封面模糊底图###ShowBackdrop", ref showBackdrop))
        {
            config.ShowCoverBackdrop = showBackdrop;
            plugin.SaveConfig();
            plugin.RequestRefresh();
        }

        if (config.ShowCoverBackdrop)
        {
            var backdropPct = config.CoverBackdropOpacity * 100f;
            if (ImGui.SliderFloat("底图浓度###BackdropOpacity", ref backdropPct, 0f, 100f, "%.0f%%"))
            {
                config.CoverBackdropOpacity = Math.Clamp(backdropPct / 100f, 0f, 1f);
            }

            SaveAfterEdit();
        }

        var radius = config.CornerRadius;
        if (ImGui.SliderFloat("圆角###CornerRadius", ref radius, 0f, 32f, "%.0f px"))
        {
            config.CornerRadius = Math.Clamp(radius, 0f, 32f);
        }

        SaveAfterEdit();

        var borderPct = config.BorderOpacity * 100f;
        if (ImGui.SliderFloat("边框可见度###BorderOpacity", ref borderPct, 0f, 100f, "%.0f%%"))
        {
            config.BorderOpacity = Math.Clamp(borderPct / 100f, 0f, 1f);
        }

        SaveAfterEdit();

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        if (config.ThemeStyle != OverlayThemeStyle.Custom)
        {
            var useCustomAccent = config.UseCustomAccentInPreset;
            if (ImGui.Checkbox("自定义强调色###UseCustomAccent", ref useCustomAccent))
            {
                config.UseCustomAccentInPreset = useCustomAccent;
                plugin.SaveConfig();
            }

            if (config.UseCustomAccentInPreset)
            {
                DrawColorPicker3("强调色###PresetAccent", config.CustomAccentColor, c => config.CustomAccentColor = c);
            }
        }
        else
        {
            DrawColorPicker3("背景色###CustomBg", config.CustomBackgroundColor, c => config.CustomBackgroundColor = c);
            DrawColorPicker3("主文字###CustomPrimaryText", config.CustomPrimaryTextColor, c => config.CustomPrimaryTextColor = c);
            DrawColorPicker3("副文字###CustomSecondaryText", config.CustomSecondaryTextColor, c => config.CustomSecondaryTextColor = c);
            DrawColorPicker3("强调色###CustomAccent", config.CustomAccentColor, c => config.CustomAccentColor = c);
        }

        ImGui.Spacing();
        if (ImGui.Button("恢复默认###ResetAppearance"))
        {
            config.ResetAppearanceToDefault();
            ApplySkinChange();
        }
    }

    private void DrawFontsTab(Configuration config)
    {
        using (var combo = ImRaii.Combo("字体来源###FontSource", SystemFontCatalog.GetFontSourceLabel(config.FontSource)))
        {
            if (combo)
            {
                foreach (var source in Enum.GetValues<OverlayFontSource>())
                {
                    var selected = config.FontSource == source;
                    if (ImGui.Selectable(SystemFontCatalog.GetFontSourceLabel(source), selected))
                    {
                        config.FontSource = source;
                        plugin.SaveConfig();
                        plugin.RequestFontRebuild(immediate: true);
                    }
                }
            }
        }

        if (config.FontSource == OverlayFontSource.SystemFont)
        {
            EnsureSystemFontsLoaded();

            var currentEntry = systemFonts.FirstOrDefault(e =>
                string.Equals(e.FileName, config.SystemFontFile, StringComparison.OrdinalIgnoreCase));
            var preview = currentEntry?.DisplayName ?? config.SystemFontFile;

            ImGui.InputTextWithHint("筛选###FontFilter", "搜索字体名或文件名", ref fontSearchFilter, 64);

            using (var combo = ImRaii.Combo("系统字体###SystemFontFile", preview))
            {
                if (combo)
                {
                    foreach (var entry in systemFonts)
                    {
                        if (!string.IsNullOrWhiteSpace(fontSearchFilter)
                            && !entry.DisplayName.Contains(fontSearchFilter, StringComparison.OrdinalIgnoreCase)
                            && !entry.FileName.Contains(fontSearchFilter, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var selected = string.Equals(entry.FileName, config.SystemFontFile, StringComparison.OrdinalIgnoreCase);
                        if (ImGui.Selectable(entry.DisplayName + "###SysFont_" + entry.FileName, selected))
                        {
                            config.SystemFontFile = entry.FileName;
                            plugin.SaveConfig();
                            plugin.RequestFontRebuild(immediate: true);
                        }
                    }
                }
            }

            ImGui.SameLine();
            var scanningFonts = Volatile.Read(ref systemFontScanInProgress) != 0;
            using (ImRaii.Disabled(scanningFonts))
            {
                if (ImGui.Button(scanningFonts ? "扫描中…###RefreshSystemFonts" : "刷新###RefreshSystemFonts"))
                {
                    TriggerSystemFontScanAsync();
                    cachedSystemFontKey = string.Empty;
                }
            }

            if (!string.Equals(cachedSystemFontKey, config.SystemFontFile, StringComparison.OrdinalIgnoreCase))
            {
                cachedSystemFontKey = config.SystemFontFile;
                cachedSystemFontResolved = SystemFontCatalog.ResolveSystemFontPath(config.SystemFontFile);
            }

            if (cachedSystemFontResolved is null)
            {
                ImGui.TextColored(WarnColor, $"未找到 {config.SystemFontFile}，已回退到思源黑体。");
            }
        }
        else if (config.FontSource == OverlayFontSource.CustomFile)
        {
            if (!editingCustomFontPath)
            {
                customFontPathBuffer = config.CustomFontPath ?? string.Empty;
            }

            var customPath = customFontPathBuffer;
            if (ImGui.InputTextWithHint("字体路径###CustomFontPath", @"支持 .ttf / .otf / .ttc", ref customPath, 512))
            {
                customFontPathBuffer = customPath;
                editingCustomFontPath = true;
            }

            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                CommitPendingCustomFontEdit();
            }
            else if (editingCustomFontPath && !ImGui.IsItemActive())
            {
                CommitPendingCustomFontEdit();
            }

            ImGui.SameLine();
            if (ImGui.Button("应用###ApplyCustomFont"))
            {
                editingCustomFontPath = false;
                config.CustomFontPath = OverlayFontManager.NormalizeFontPath(customFontPathBuffer);
                RefreshCustomFontValidation(config.CustomFontPath);
                plugin.SaveConfig();
                plugin.RequestFontRebuild(immediate: true, forceReload: true);
            }

            if (!string.Equals(cachedCustomFontPath, config.CustomFontPath, StringComparison.Ordinal))
            {
                RefreshCustomFontValidation(config.CustomFontPath);
            }

            if (!string.IsNullOrWhiteSpace(config.CustomFontPath) && !cachedCustomFontValid)
            {
                ImGui.TextColored(ErrorColor, "无效的字体文件路径。");
            }
        }

        if (!plugin.FontManager.IsReady || plugin.FontManager.StatusMessage.Contains("失败", StringComparison.Ordinal))
        {
            ImGui.TextDisabled(plugin.FontManager.StatusMessage);
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        var autoLayout = config.AutoLayoutSizing;
        if (ImGui.Checkbox("自动适配字号###AutoLayoutSizing", ref autoLayout))
        {
            config.AutoLayoutSizing = autoLayout;
            plugin.SaveConfig();
            if (autoLayout)
            {
                plugin.ApplyAdaptiveLayoutIfNeeded(force: true);
            }
        }

        if (config.AutoLayoutSizing)
        {
            var summary = string.IsNullOrEmpty(plugin.LastAdaptiveLayoutSummary)
                ? AdaptiveLayoutEngine.Compute(
                    ImGui.GetMainViewport().Size,
                    ImGuiHelpers.GlobalScale,
                    config.ThemeStyle,
                    config.FontSource,
                    config.FontSource == OverlayFontSource.SystemFont
                        ? config.SystemFontFile
                        : config.FontSource == OverlayFontSource.CustomFile
                            ? config.CustomFontPath
                            : config.FontSource.ToString()).Summary
                : plugin.LastAdaptiveLayoutSummary;
            ImGui.SameLine();
            ImGui.TextDisabled(summary);
        }

        using (ImRaii.Disabled(config.AutoLayoutSizing))
        {
            var uiScalePct = config.UiScale * 100f;
            if (ImGui.SliderFloat("界面缩放###UiScale", ref uiScalePct, 75f, 160f, "%.0f%%"))
            {
                config.UiScale = Math.Clamp(MathF.Round(uiScalePct) / 100f, 0.75f, 1.60f);
                plugin.OverlayWindow.RequestSizeApply();
                plugin.PlaylistWindow.RequestSizeApply();
                plugin.RequestFontRebuild();
            }

            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                plugin.SaveConfig();
                plugin.RequestFontRebuild(immediate: true);
            }

            var primarySize = config.PrimaryFontSize;
            if (ImGui.SliderFloat("主字号###PrimaryFontSize", ref primarySize, 13f, 36f, "%.0f px"))
            {
                config.PrimaryFontSize = Math.Clamp(MathF.Round(primarySize), 13f, 36f);
                plugin.RequestFontRebuild();
            }

            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                plugin.SaveConfig();
                plugin.RequestFontRebuild(immediate: true);
            }

            var secondarySize = config.SecondaryFontSize;
            if (ImGui.SliderFloat("副字号###SecondaryFontSize", ref secondarySize, 10f, 24f, "%.0f px"))
            {
                config.SecondaryFontSize = Math.Clamp(MathF.Round(secondarySize), 10f, 24f);
                plugin.RequestFontRebuild();
            }

            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                plugin.SaveConfig();
                plugin.RequestFontRebuild(immediate: true);
            }

            var playlistSize = config.PlaylistFontSize;
            if (ImGui.SliderFloat("歌单字号###PlaylistFontSize", ref playlistSize, 11f, 26f, "%.0f px"))
            {
                config.PlaylistFontSize = Math.Clamp(MathF.Round(playlistSize), 11f, 26f);
                plugin.RequestFontRebuild();
            }

            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                plugin.SaveConfig();
                plugin.RequestFontRebuild(immediate: true);
            }

            var fontWeightPct = config.FontWeight * 100f;
            if (ImGui.SliderFloat("字重###FontWeight", ref fontWeightPct, 0f, 100f, "%.0f%%"))
            {
                config.FontWeight = Math.Clamp(fontWeightPct / 100f, 0f, 1f);
                plugin.RequestFontRebuild();
            }

            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                plugin.SaveConfig();
                plugin.RequestFontRebuild(immediate: true);
            }
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        var useVectorMode = config.UseVectorTextRenderer;
        if (ImGui.Checkbox("矢量文字###UseVectorSupersampling", ref useVectorMode))
        {
            config.UseVectorTextRenderer = useVectorMode;
            plugin.SaveConfig();
        }

        ImGui.SameLine();
        var useVectorIcons = config.UseVectorIconRenderer;
        if (ImGui.Checkbox("矢量图标###UseVectorIcons", ref useVectorIcons))
        {
            config.UseVectorIconRenderer = useVectorIcons;
            plugin.SaveConfig();
        }

        if (config.UseVectorTextRenderer)
        {
            var autoTune = config.VectorRenderAutoTune;
            if (ImGui.Checkbox("自动锐度###VectorAutoTune", ref autoTune))
            {
                config.VectorRenderAutoTune = autoTune;
                plugin.SaveConfig();
            }

            if (config.FontSource == OverlayFontSource.GameAxis)
            {
                ImGui.TextColored(WarnColor, "游戏内置字体不支持矢量文字，请切换思源黑体或系统字体。");
            }

            if (config.VectorRenderAutoTune)
            {
                var previewTuning = VectorRenderTuning.Resolve(
                    config,
                    VectorRenderTuning.IsDarkThemeSurface(config),
                    MathF.Round(config.PrimaryFontSize * config.UiScale),
                    ImGui.GetMainViewport().Size.Y,
                    includeSummary: true);
                ImGui.SameLine();
                ImGui.TextDisabled(previewTuning.Summary);
            }
            else
            {
                var sharpness = config.VectorTextSharpness;
                if (ImGui.SliderFloat("边缘锐度###VectorSharpness", ref sharpness, 0.85f, 1.50f, "%.2f"))
                {
                    config.VectorTextSharpness = Math.Clamp(MathF.Round(sharpness, 2), 0.85f, 1.50f);
                }

                SaveAfterEdit();

                if (config.FontSource != OverlayFontSource.GameAxis)
                {
                    var outlinePx = config.TextOutlineThickness;
                    if (ImGui.SliderFloat("描边厚度###OutlineThickness", ref outlinePx, 0.00f, 3.00f, "%.2f px"))
                    {
                        config.TextOutlineThickness = Math.Clamp(MathF.Round(outlinePx, 2), 0f, 3f);
                    }

                    SaveAfterEdit();

                    if (config.TextOutlineThickness > 0.01f)
                    {
                        var autoColor = config.TextOutlineAutoColor;
                        if (ImGui.Checkbox("自动描边色###OutlineAutoColor", ref autoColor))
                        {
                            config.TextOutlineAutoColor = autoColor;
                            plugin.SaveConfig();
                        }

                        if (!config.TextOutlineAutoColor)
                        {
                            var col = config.TextOutlineColor;
                            if (ImGui.ColorEdit4("描边颜色###OutlineColor", ref col, ImGuiColorEditFlags.AlphaBar))
                            {
                                config.TextOutlineColor = col;
                                pendingColorSave = true;
                            }

                            SaveAfterEdit();
                        }
                    }
                }
            }
        }

        var textShadow = config.TextShadow;
        if (ImGui.Checkbox("文字投影###TextShadow", ref textShadow))
        {
            config.TextShadow = textShadow;
            plugin.SaveConfig();
        }

        if (config.TextShadow)
        {
            var shadowPct = config.TextShadowOpacity * 100f;
            if (ImGui.SliderFloat("投影浓度###TextShadowOpacity", ref shadowPct, 10f, 100f, "%.0f%%"))
            {
                config.TextShadowOpacity = Math.Clamp(shadowPct / 100f, 0.1f, 1f);
            }

            SaveAfterEdit();
        }

        ImGui.Spacing();
        if (ImGui.Button("恢复默认###ResetFonts"))
        {
            config.FontSource = OverlayFontSource.NotoSansCjkMedium;
            config.PrimaryFontSize = 21f;
            config.SecondaryFontSize = 14f;
            config.PlaylistFontSize = 15f;
            config.FontWeight = 0.66f;
            config.UiScale = 1.0f;
            config.AutoLayoutSizing = false;
            config.UseVectorTextRenderer = true;
            config.UseVectorIconRenderer = true;
            config.VectorRenderAutoTune = true;
            config.VectorTextSharpness = 1.15f;
            config.TextOutlineThickness = config.ThemeStyle == OverlayThemeStyle.TransparentLyric ? 1.50f : 0.0f;
            config.TextOutlineAutoColor = true;
            config.TextOutlineColor = new Vector4(0.04f, 0.05f, 0.08f, 0.92f);
            config.TextShadow = config.ThemeStyle == OverlayThemeStyle.TransparentLyric;
            config.TextShadowOpacity = 0.55f;
            plugin.SaveConfig();
            plugin.OverlayWindow.RequestSizeApply();
            plugin.PlaylistWindow.RequestSizeApply();
            plugin.RequestFontRebuild(immediate: true);
        }
    }

    private void DrawWindowTab(Configuration config)
    {
        if (ImGui.RadioButton("歌词模式###IdleLyrics", config.IdleMode == OverlayIdleMode.Lyrics))
        {
            config.IdleMode = OverlayIdleMode.Lyrics;
            plugin.OverlayWindow.OnIdleModeChanged();
            plugin.SaveConfig();
        }

        ImGui.SameLine();
        if (ImGui.RadioButton("迷你模式###IdleMiniVinyl", config.IdleMode == OverlayIdleMode.MiniVinyl))
        {
            config.IdleMode = OverlayIdleMode.MiniVinyl;
            plugin.OverlayWindow.OnIdleModeChanged();
            plugin.SaveConfig();
        }

        if (config.IdleMode == OverlayIdleMode.Lyrics)
        {
            var treeDraw = ImGui.GetWindowDrawList();
            var treeLineColor = ImGui.GetColorU32(new Vector4(0.55f, 0.60f, 0.68f, 0.42f));
            var treeStart = ImGui.GetCursorScreenPos();
            var branchX = MathF.Round(treeStart.X + 8f);
            var branchTopY = treeStart.Y + 2f;

            ImGui.Indent(20f);

            var node1Y = ImGui.GetCursorScreenPos().Y + ImGui.GetFrameHeight() * 0.5f;
            treeDraw.AddLine(new Vector2(branchX, node1Y), new Vector2(branchX + 9f, node1Y), treeLineColor, 1.2f);
            if (ImGui.RadioButton("滚动歌词###LyricModeScrolling", config.LyricMode == OverlayLyricMode.Scrolling))
            {
                config.LyricMode = OverlayLyricMode.Scrolling;
                plugin.OverlayWindow.RequestSizeApply();
                plugin.SaveConfig();
            }

            if (config.LyricMode == OverlayLyricMode.Scrolling)
            {
                ImGui.Indent(18f);

                var autoLyricSpeed = config.AutoAdaptiveLyricSpeed;
                if (ImGui.Checkbox("智能滚速###AutoAdaptiveLyricSpeed", ref autoLyricSpeed))
                {
                    config.AutoAdaptiveLyricSpeed = autoLyricSpeed;
                    plugin.SaveConfig();
                }

                var marqueeSpeed = config.MarqueeSpeed;
                if (ImGui.SliderFloat("滚速###MarqueeSpeed", ref marqueeSpeed, 10f, 100f, "%.0f px/s"))
                {
                    config.MarqueeSpeed = Math.Clamp(marqueeSpeed, 10f, 100f);
                }

                SaveAfterEdit();

                var marqueeGap = config.MarqueeGap;
                if (ImGui.SliderFloat("循环间距###MarqueeGap", ref marqueeGap, 12f, 100f, "%.0f px"))
                {
                    config.MarqueeGap = Math.Clamp(marqueeGap, 12f, 100f);
                }

                SaveAfterEdit();

                ImGui.Unindent(18f);
            }

            var node2Y = ImGui.GetCursorScreenPos().Y + ImGui.GetFrameHeight() * 0.5f;
            treeDraw.AddLine(new Vector2(branchX, branchTopY), new Vector2(branchX, node2Y), treeLineColor, 1.2f);
            treeDraw.AddLine(new Vector2(branchX, node2Y), new Vector2(branchX + 9f, node2Y), treeLineColor, 1.2f);
            if (ImGui.RadioButton("双排歌词###LyricModeDoubleLine", config.LyricMode == OverlayLyricMode.DoubleLine))
            {
                config.LyricMode = OverlayLyricMode.DoubleLine;
                plugin.OverlayWindow.RequestSizeApply();
                plugin.SaveConfig();
            }

            ImGui.Unindent(20f);
        }

        if (config.IdleMode == OverlayIdleMode.MiniVinyl)
        {
            var dirLabel = config.MiniExpandDirection switch
            {
                MiniExpandDirection.Right => "向右",
                MiniExpandDirection.Left => "向左",
                _ => "自动",
            };
            using (var combo = ImRaii.Combo("展开方向###MiniExpandDir", dirLabel))
            {
                if (combo)
                {
                    if (ImGui.Selectable("自动###DirAuto", config.MiniExpandDirection == MiniExpandDirection.Auto))
                    {
                        config.MiniExpandDirection = MiniExpandDirection.Auto;
                        plugin.OverlayWindow.RequestSizeApply();
                        plugin.SaveConfig();
                    }

                    if (ImGui.Selectable("向右###DirRight", config.MiniExpandDirection == MiniExpandDirection.Right))
                    {
                        config.MiniExpandDirection = MiniExpandDirection.Right;
                        plugin.OverlayWindow.RequestSizeApply();
                        plugin.SaveConfig();
                    }

                    if (ImGui.Selectable("向左###DirLeft", config.MiniExpandDirection == MiniExpandDirection.Left))
                    {
                        config.MiniExpandDirection = MiniExpandDirection.Left;
                        plugin.OverlayWindow.RequestSizeApply();
                        plugin.SaveConfig();
                    }
                }
            }

            var miniVinylSize = config.MiniVinylSize;
            if (ImGui.SliderInt("黑胶大小###MiniVinylSize", ref miniVinylSize, 48, 240, "%d px"))
            {
                config.MiniVinylSize = Math.Clamp(miniVinylSize, 48, 240);
                plugin.OverlayWindow.RequestSizeApply(prewarmFonts: false);
            }

            SaveAfterEdit();

            var hoverDelay = config.MiniHoverDelayMs;
            if (ImGui.SliderInt("悬停延迟###MiniHoverDelay", ref hoverDelay, 0, 400, "%d ms"))
            {
                config.MiniHoverDelayMs = Math.Clamp(hoverDelay, 0, 400);
            }

            SaveAfterEdit();
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        var overlayEnabled = config.OverlayEnabled;
        if (ImGui.Checkbox("显示悬浮窗###OverlayEnabled", ref overlayEnabled))
        {
            plugin.SetOverlayVisible(overlayEnabled);
        }

        ImGui.SameLine();
        var locked = config.OverlayLocked;
        if (ImGui.Checkbox("锁定位置与尺寸###OverlayLocked", ref locked))
        {
            config.OverlayLocked = locked;
            plugin.OverlayWindow.ApplyOptions();
            plugin.SaveConfig();
        }

        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip("未锁定时拖动黑胶移动位置，拖动右下角调整尺寸；迷你模式锁定后保持展开。");
        }

        var width = config.WindowWidth;
        if (ImGui.SliderInt("悬浮窗宽度###WindowWidth", ref width, 400, 900))
        {
            config.WindowWidth = Math.Clamp(width, 400, 900);
            plugin.OverlayWindow.RequestSizeApply(prewarmFonts: false);
        }

        if (ImGui.IsItemDeactivatedAfterEdit())
        {
            plugin.OverlayWindow.RequestFontPrewarm();
            plugin.SaveConfig();
        }

        var height = config.WindowHeight;
        if (ImGui.SliderInt("悬浮窗高度###WindowHeight", ref height, 110, 220))
        {
            config.WindowHeight = Math.Clamp(height, 110, 220);
            plugin.OverlayWindow.RequestSizeApply(prewarmFonts: false);
        }

        if (ImGui.IsItemDeactivatedAfterEdit())
        {
            plugin.OverlayWindow.RequestFontPrewarm();
            plugin.SaveConfig();
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        var attachPlaylist = config.PlaylistAttachToOverlay;
        if (ImGui.Checkbox("歌单贴靠主窗###PlaylistAttach", ref attachPlaylist))
        {
            config.PlaylistAttachToOverlay = attachPlaylist;
            plugin.SaveConfig();
        }

        ImGui.SameLine();
        var closeOutside = config.PlaylistCloseOnOutsideClick;
        if (ImGui.Checkbox("点外部关闭歌单###PlaylistCloseOutside", ref closeOutside))
        {
            config.PlaylistCloseOnOutsideClick = closeOutside;
            if (closeOutside)
            {
                plugin.PlaylistWindow.ArmOutsideClickGuard();
            }

            plugin.SaveConfig();
        }

        var plWidth = config.PlaylistWindowWidth;
        if (ImGui.SliderInt("歌单宽度###PlaylistWidth", ref plWidth, 220, 720))
        {
            config.PlaylistWindowWidth = Math.Clamp(plWidth, 220, 720);
            plugin.PlaylistWindow.RequestSizeApply();
        }

        SaveAfterEdit();

        var plHeight = config.PlaylistWindowHeight;
        if (ImGui.SliderInt("歌单高度###PlaylistHeight", ref plHeight, 200, 760))
        {
            config.PlaylistWindowHeight = Math.Clamp(plHeight, 200, 760);
            plugin.PlaylistWindow.RequestSizeApply();
        }

        SaveAfterEdit();

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        var hideCutscene = config.HideInCutscene;
        if (ImGui.Checkbox("过场动画隐藏###HideCutscene", ref hideCutscene))
        {
            config.HideInCutscene = hideCutscene;
            plugin.ApplyUiVisibilityHooks();
            plugin.SaveConfig();
        }

        ImGui.SameLine(200f * ImGuiHelpers.GlobalScale);
        var hideGpose = config.HideInGpose;
        if (ImGui.Checkbox("GPose 时隐藏###HideGpose", ref hideGpose))
        {
            config.HideInGpose = hideGpose;
            plugin.ApplyUiVisibilityHooks();
            plugin.SaveConfig();
        }

        var hideGameUi = config.HideWhenGameUiHidden;
        if (ImGui.Checkbox("隐藏游戏界面时隐藏###HideGameUi", ref hideGameUi))
        {
            config.HideWhenGameUiHidden = hideGameUi;
            plugin.ApplyUiVisibilityHooks();
            plugin.SaveConfig();
        }

        ImGui.SameLine(200f * ImGuiHelpers.GlobalScale);
        var hideCombat = config.HideInCombat;
        if (ImGui.Checkbox("战斗中隐藏###HideCombat", ref hideCombat))
        {
            config.HideInCombat = hideCombat;
            plugin.SaveConfig();
        }
    }

    private void DrawPlayerTab(Configuration config)
    {
        using (var combo = ImRaii.Combo("优先播放器###PreferredPlayer", PlayerOption.GetDisplayName(config.PreferredPlayer)))
        {
            if (combo)
            {
                foreach (var option in PlayerOption.All)
                {
                    if (!ImGui.Selectable(option.DisplayName, string.Equals(config.PreferredPlayer, option.Key, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    config.PreferredPlayer = option.Key;
                    plugin.SaveConfig();
                    plugin.RequestRefresh();
                }
            }
        }

        var refreshMs = config.RefreshIntervalMs;
        if (ImGui.InputInt("刷新间隔 (ms)###RefreshMs", ref refreshMs, 100, 500))
        {
            config.RefreshIntervalMs = Math.Clamp(refreshMs, 250, 10_000);
            plugin.RequestRefresh();
        }

        SaveAfterEdit();

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        var quickLaunchEnabled = config.QuickLaunchEnabled;
        if (ImGui.Checkbox("待机一键启动###QuickLaunchEnabled", ref quickLaunchEnabled))
        {
            config.QuickLaunchEnabled = quickLaunchEnabled;
            plugin.SaveConfig();
        }

        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip("未检测到播放器时，点击左侧黑胶可后台启动。");
        }

        if (config.QuickLaunchEnabled)
        {
            var treeDraw = ImGui.GetWindowDrawList();
            var treeLineColor = ImGui.GetColorU32(new Vector4(0.55f, 0.60f, 0.68f, 0.42f));
            var treeStart = ImGui.GetCursorScreenPos();
            var branchX = MathF.Round(treeStart.X + 8f);
            var branchTopY = treeStart.Y + 2f;

            ImGui.Indent(20f);

            var node1Y = ImGui.GetCursorScreenPos().Y + ImGui.GetFrameHeight() * 0.5f;
            treeDraw.AddLine(new Vector2(branchX, node1Y), new Vector2(branchX + 9f, node1Y), treeLineColor, 1.2f);

            using (var combo = ImRaii.Combo("默认播放器###QuickLaunchPlayer", PlayerLauncher.GetOptionLabel(config.QuickLaunchPlayer)))
            {
                if (combo)
                {
                    if (ImGui.Selectable(
                            PlayerLauncher.GetOptionLabel(PlayerLauncher.AutoKey) + "###QLOpt_auto",
                            string.Equals(config.QuickLaunchPlayer, PlayerLauncher.AutoKey, StringComparison.OrdinalIgnoreCase)))
                    {
                        config.QuickLaunchPlayer = PlayerLauncher.AutoKey;
                        plugin.SaveConfig();
                    }

                    foreach (var preset in PlayerLauncher.BuiltInPresets)
                    {
                        var selected = string.Equals(config.QuickLaunchPlayer, preset.Key, StringComparison.OrdinalIgnoreCase);
                        if (ImGui.Selectable(preset.DisplayName + "###QLOpt_" + preset.Key, selected))
                        {
                            config.QuickLaunchPlayer = preset.Key;
                            plugin.SaveConfig();
                        }
                    }

                    if (ImGui.Selectable(
                            PlayerLauncher.GetOptionLabel(PlayerLauncher.CustomKey) + "###QLOpt_custom",
                            string.Equals(config.QuickLaunchPlayer, PlayerLauncher.CustomKey, StringComparison.OrdinalIgnoreCase)))
                    {
                        config.QuickLaunchPlayer = PlayerLauncher.CustomKey;
                        plugin.SaveConfig();
                    }
                }
            }

            var resolved = plugin.ResolveQuickLaunchTarget();
            if (string.Equals(config.QuickLaunchPlayer, PlayerLauncher.CustomKey, StringComparison.OrdinalIgnoreCase))
            {
                if (editingQuickLaunchOverridePath)
                {
                    CommitPendingQuickLaunchEdits();
                }

                if (!editingQuickLaunchCustomPath)
                {
                    quickLaunchCustomPathBuffer = config.QuickLaunchCustomPath ?? string.Empty;
                }

                var customExe = quickLaunchCustomPathBuffer;
                if (ImGui.InputTextWithHint("程序路径###QuickLaunchCustomPath", @"填写播放器 .exe 路径", ref customExe, 512))
                {
                    quickLaunchCustomPathBuffer = customExe;
                    editingQuickLaunchCustomPath = true;
                }

                if (ImGui.IsItemDeactivatedAfterEdit())
                {
                    editingQuickLaunchCustomPath = false;
                    config.QuickLaunchCustomPath = PlayerLauncher.NormalizeExecutablePath(quickLaunchCustomPathBuffer);
                    plugin.SaveConfig();
                }
                else if (editingQuickLaunchCustomPath && !ImGui.IsItemActive())
                {
                    CommitPendingQuickLaunchEdits();
                }

                var customArgs = config.QuickLaunchCustomArgs;
                if (ImGui.InputTextWithHint("启动参数###QuickLaunchCustomArgs", "可选，留空即可", ref customArgs, 256))
                {
                    config.QuickLaunchCustomArgs = customArgs;
                    editingQuickLaunchCustomArgs = true;
                }

                if (ImGui.IsItemDeactivatedAfterEdit())
                {
                    editingQuickLaunchCustomArgs = false;
                    config.QuickLaunchCustomArgs = config.QuickLaunchCustomArgs?.Trim() ?? string.Empty;
                    plugin.SaveConfig();
                }
            }
            else if (!string.Equals(resolved.Key, PlayerLauncher.CustomKey, StringComparison.OrdinalIgnoreCase))
            {
                if (editingQuickLaunchCustomPath || editingQuickLaunchCustomArgs)
                {
                    CommitPendingQuickLaunchEdits();
                }

                if (!string.Equals(quickLaunchOverrideTargetKey, resolved.Key, StringComparison.OrdinalIgnoreCase))
                {
                    if (editingQuickLaunchOverridePath)
                    {
                        CommitPendingQuickLaunchEdits();
                    }

                    quickLaunchOverrideTargetKey = resolved.Key;
                    config.QuickLaunchPlayerPaths.TryGetValue(resolved.Key, out var currentOverride);
                    quickLaunchOverridePathBuffer = currentOverride ?? string.Empty;
                }
                else if (!editingQuickLaunchOverridePath)
                {
                    config.QuickLaunchPlayerPaths.TryGetValue(resolved.Key, out var currentOverride);
                    quickLaunchOverridePathBuffer = currentOverride ?? string.Empty;
                }

                var editedOverride = quickLaunchOverridePathBuffer;
                if (ImGui.InputTextWithHint(
                        $"自定义路径###QuickLaunchOverridePath_{resolved.Key}",
                        "留空自动检测",
                        ref editedOverride,
                        512))
                {
                    quickLaunchOverridePathBuffer = editedOverride;
                    editingQuickLaunchOverridePath = true;
                }

                if (ImGui.IsItemDeactivatedAfterEdit())
                {
                    editingQuickLaunchOverridePath = false;
                    SetQuickLaunchOverridePathCopyOnWrite(config, resolved.Key, quickLaunchOverridePathBuffer);
                    plugin.InvalidateQuickLaunchCache();
                    plugin.SaveConfig();
                }
                else if (editingQuickLaunchOverridePath && !ImGui.IsItemActive())
                {
                    CommitPendingQuickLaunchEdits();
                }
            }

            if (resolved.IsAvailable)
            {
                var locationDesc = !string.IsNullOrWhiteSpace(resolved.ExecutablePath)
                    ? resolved.ExecutablePath
                    : resolved.ProtocolUri ?? string.Empty;
                ImGui.TextColored(AccentGreen, $"{resolved.DisplayName}：{locationDesc}");
            }
            else
            {
                ImGui.TextColored(WarnColor, $"未找到 {resolved.DisplayName}，请填写路径。");
            }

            if (ImGui.Button("重新检测###RedetectQuickLaunch"))
            {
                plugin.InvalidateQuickLaunchCache();
            }

            ImGui.SameLine();
            if (ImGui.Button("预览连接动画###PreviewConnectAnim"))
            {
                plugin.PreviewConnectionAnimation();
            }

            var allTargets = plugin.ResolveAllQuickLaunchTargets();
            var availableTargets = allTargets.Where(t => t.IsAvailable).ToArray();
            if (availableTargets.Length > 0)
            {
                var drawnAny = false;
                foreach (var item in availableTargets)
                {
                    if (drawnAny)
                    {
                        ImGui.SameLine();
                    }

                    drawnAny = true;
                    var isPreset = string.Equals(item.Key, resolved.Key, StringComparison.OrdinalIgnoreCase);
                    var label = (isPreset ? "★ " : string.Empty) + item.DisplayName + "###QLBtn_" + item.Key;
                    using (ImRaii.Disabled(plugin.QuickLaunchInProgress))
                    {
                        if (ImGui.Button(label))
                        {
                            _ = plugin.LaunchQuickPlayerAsync(item.Key);
                        }
                    }

                    if (ImGui.IsItemHovered())
                    {
                        ImGui.SetTooltip("后台启动 " + item.DisplayName);
                    }
                }
            }

            var node2Y = ImGui.GetCursorScreenPos().Y + ImGui.GetFrameHeight() * 0.5f;
            treeDraw.AddLine(new Vector2(branchX, branchTopY), new Vector2(branchX, node2Y), treeLineColor, 1.2f);
            treeDraw.AddLine(new Vector2(branchX, node2Y), new Vector2(branchX + 9f, node2Y), treeLineColor, 1.2f);

            var autoStart = config.AutoLaunchPlayerOnStartup;
            if (ImGui.Checkbox("启动插件时自动拉起###AutoLaunchOnStartup", ref autoStart))
            {
                config.AutoLaunchPlayerOnStartup = autoStart;
                plugin.SaveConfig();
            }

            ImGui.Unindent(20f);
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        DrawWinRtDependencySection();

        if (ImGui.CollapsingHeader("开发者诊断###MusicDiagnostics"))
        {
            var snapshot = plugin.Current;
            var summary = DiagnosticSummary.Format(snapshot, plugin.RefreshMicroseconds,
                plugin.LastDrawMicroseconds, plugin.VectorTextCache.CachedCount, plugin.IconAtlas.CachedCount);
            ImGui.TextUnformatted(summary);
            ImGui.TextUnformatted($"当前 ID  {snapshot.SongId}");
            ImGui.TextUnformatted($"原始歌手  {snapshot.OriginalArtist}");
            ImGui.TextUnformatted($"显示歌手  {snapshot.Artist}");
            ImGui.TextUnformatted($"矢量文字  {config.UseVectorTextRenderer}    矢量图标  {config.UseVectorIconRenderer}");
            if (ImGui.Button("复制脱敏诊断摘要")) ImGui.SetClipboardText(summary);
            ImGui.TextDisabled("摘要不含曲名、歌曲 ID、歌手、歌词、路径和错误原文。");
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        var state = plugin.Current;
        if (!string.IsNullOrWhiteSpace(state.Error))
        {
            ImGui.TextColored(ErrorColor, state.Error);
        }
        else if (state.HasSession)
        {
            var title = string.IsNullOrWhiteSpace(state.Title) ? "未知曲目" : state.Title;
            ImGui.TextColored(AccentGreen, $"已连接：{state.SourceDisplayName} · {title}");
        }
        else
        {
            ImGui.TextDisabled("未检测到播放器");
        }

        ImGui.TextDisabled("指令：/music 或 /bmc");
        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip("playpause / next / prev / seek <秒> / lock / hide / config");
        }
    }

    private void DrawWinRtDependencySection()
    {
        var report = plugin.DependencyReport;
        if (report is null)
        {
            ImGui.TextDisabled("正在读取 WinRT 运行库…");
            plugin.RefreshDependencyReportAsync(forceDiskRehash: false);
            return;
        }

        DrawDependencyFileRow(report.WinRtRuntime);
        DrawDependencyFileRow(report.WindowsSdkNet);

        var busy = plugin.DependencyCheckInProgress;
        if (busy || !report.WinRtRuntime.VerifiedOnDisk || !report.WindowsSdkNet.VerifiedOnDisk)
        {
            ImGui.TextDisabled(report.LastActionSummary);
        }

        using (ImRaii.Disabled(busy))
        {
            if (ImGui.Button(busy ? "处理中…###RecheckWinRt" : "重新校验###RecheckWinRt"))
            {
                plugin.RefreshDependencyReportAsync(forceDiskRehash: true);
            }

            ImGui.SameLine();
            if (ImGui.Button("修复下载###RepairWinRt"))
            {
                plugin.RepairDependenciesAsync();
            }
        }

        ImGui.SameLine();
        var probing = plugin.SourceProbeInProgress;
        using (ImRaii.Disabled(probing))
        {
            if (ImGui.Button(probing ? "测速中…###ProbeWinRtSources" : "下载源测速###ProbeWinRtSources"))
            {
                plugin.ProbeDownloadSourcesAsync();
            }
        }

        ImGui.SameLine();
        if (ImGui.Button("打开目录###OpenWinRtDir"))
        {
            plugin.OpenDependencyCacheFolder();
        }

        var probeResults = plugin.SourceProbeResults;
        if (probeResults is { Count: > 0 })
        {
            ImGui.Spacing();
            foreach (var item in probeResults)
            {
                var statusCol = item.Reachable
                    ? AccentGreen
                    : (item.HashMatched == false ? WarnColor : ErrorColor);
                var statusTag = item.Reachable ? "[通畅]" : "[不可用]";
                ImGui.TextColored(statusCol, $"{statusTag} {item.Name} ({item.LatencyMs} ms) {item.Detail}");
                if (ImGui.IsItemHovered())
                {
                    ImGui.SetTooltip(item.Url);
                }
            }
        }
    }

    private static void DrawDependencyFileRow(EmbeddedDependencies.DependencyFileStatus file)
    {
        var sizeText = file.ExpectedBytes >= 1024 * 1024
            ? $"{file.ExpectedBytes / (1024.0 * 1024.0):F2} MB"
            : $"{file.ExpectedBytes / 1024.0:F0} KB";

        var col = file.VerifiedOnDisk ? AccentGreen : (file.LoadedInMemory ? WarnColor : ErrorColor);
        var stateTag = file.VerifiedOnDisk
            ? (file.LoadedInMemory ? "[已加载]" : "[已就绪]")
            : (file.LoadedInMemory ? "[仅内存]" : "[缺失]");

        ImGui.TextColored(col, $"{stateTag} {file.FileName} ({sizeText})");
        if (ImGui.IsItemHovered())
        {
            var pathLine = string.IsNullOrWhiteSpace(file.VerifiedPath)
                ? "路径：未找到"
                : "路径：" + file.VerifiedPath;
            ImGui.SetTooltip($"{pathLine}\nSHA-256：{file.ExpectedSha256Hex}");
        }
    }

    private void ApplySkinChange()
    {
        plugin.SaveConfig();
        plugin.OverlayWindow.RequestSizeApply();
        plugin.PlaylistWindow.RequestSizeApply();
        plugin.RequestRefresh();
    }

    private static bool DrawSkinButton(string label, bool active, Vector4? activeColor = null)
    {
        if (!active)
        {
            return ImGui.Button(label);
        }

        var col = activeColor ?? AccentGreen;
        using var bg = ImRaii.PushColor(ImGuiCol.Button, new Vector4(col.X, col.Y, col.Z, 0.86f));
        using var hover = ImRaii.PushColor(ImGuiCol.ButtonHovered, new Vector4(col.X, col.Y, col.Z, 0.95f));
        using var pressed = ImRaii.PushColor(ImGuiCol.ButtonActive, col);
        return ImGui.Button(label);
    }

    private void DrawColorPicker3(string label, Vector4 current, Action<Vector4> apply)
    {
        var rgb = new Vector3(current.X, current.Y, current.Z);
        if (ImGui.ColorEdit3(label, ref rgb, ImGuiColorEditFlags.NoInputs))
        {
            apply(new Vector4(rgb.X, rgb.Y, rgb.Z, 1f));
            pendingColorSave = true;
        }
    }

    private void RefreshCustomFontValidation(string? path)
    {
        cachedCustomFontPath = path ?? string.Empty;
        cachedCustomFontValid = OverlayFontManager.IsValidFontFile(cachedCustomFontPath);
    }

    private void EnsureSystemFontsLoaded()
    {
        if (!systemFontsLoaded)
        {
            TriggerSystemFontScanAsync();
        }
    }

    private void TriggerSystemFontScanAsync()
    {
        if (Interlocked.CompareExchange(ref systemFontScanInProgress, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                var scanned = SystemFontCatalog.ScanInstalledFonts();
                systemFonts = scanned;
            }
            catch
            {
            }
            finally
            {
                systemFontsLoaded = true;
                Interlocked.Exchange(ref systemFontScanInProgress, 0);
            }
        });
    }

    private void CommitPendingCustomFontEdit()
    {
        if (!editingCustomFontPath)
        {
            return;
        }

        editingCustomFontPath = false;
        var config = plugin.Config;
        config.CustomFontPath = OverlayFontManager.NormalizeFontPath(customFontPathBuffer);
        RefreshCustomFontValidation(config.CustomFontPath);
        plugin.SaveConfig();
        plugin.RequestFontRebuild(immediate: true);
    }

    private void CommitPendingQuickLaunchEdits()
    {
        var config = plugin.Config;
        var changed = false;

        if (editingQuickLaunchCustomPath)
        {
            editingQuickLaunchCustomPath = false;
            config.QuickLaunchCustomPath = PlayerLauncher.NormalizeExecutablePath(quickLaunchCustomPathBuffer);
            changed = true;
        }

        if (editingQuickLaunchCustomArgs)
        {
            editingQuickLaunchCustomArgs = false;
            config.QuickLaunchCustomArgs = config.QuickLaunchCustomArgs?.Trim() ?? string.Empty;
            changed = true;
        }

        if (editingQuickLaunchOverridePath)
        {
            editingQuickLaunchOverridePath = false;
            if (!string.IsNullOrWhiteSpace(quickLaunchOverrideTargetKey))
            {
                SetQuickLaunchOverridePathCopyOnWrite(config, quickLaunchOverrideTargetKey, quickLaunchOverridePathBuffer);
                plugin.InvalidateQuickLaunchCache();
                changed = true;
            }
        }

        if (changed)
        {
            plugin.SaveConfig();
        }
    }

    private static void SetQuickLaunchOverridePathCopyOnWrite(Configuration config, string targetKey, string rawValue)
    {
        var next = new Dictionary<string, string>(config.QuickLaunchPlayerPaths, StringComparer.OrdinalIgnoreCase);
        var norm = PlayerLauncher.NormalizeExecutablePath(rawValue);
        if (string.IsNullOrWhiteSpace(norm))
        {
            next.Remove(targetKey);
        }
        else
        {
            next[targetKey] = norm;
        }

        config.QuickLaunchPlayerPaths = next;
    }

    private void SaveAfterEdit()
    {
        if (ImGui.IsItemDeactivatedAfterEdit())
        {
            plugin.SaveConfig();
        }
    }
}
