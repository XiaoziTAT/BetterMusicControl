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
    private static readonly Vector4 WarnColor = new(1f, 0.62f, 0.36f, 1f);
    private static readonly Vector4 ErrorColor = new(1f, 0.48f, 0.44f, 1f);

    private readonly Plugin plugin;
    private IReadOnlyList<SystemFontEntry> systemFonts = [];
    private string fontSearchFilter = string.Empty;
    private bool pendingColorSave;
    private string cachedSystemFontKey = string.Empty;
    private string? cachedSystemFontResolved;
    private string cachedCustomFontPath = string.Empty;
    private bool cachedCustomFontValid;
    private Vector2 lastWindowPos;
    private Vector2 lastWindowSize;

    public bool ContainsScreenPoint(Vector2 pt) =>
        IsOpen
        && lastWindowSize.X > 1f
        && lastWindowSize.Y > 1f
        && pt.X >= lastWindowPos.X
        && pt.X <= lastWindowPos.X + lastWindowSize.X
        && pt.Y >= lastWindowPos.Y
        && pt.Y <= lastWindowPos.Y + lastWindowSize.Y;

    public MusicConfigWindow(Plugin plugin)
        : base("BetterMusicControl · 设置###BetterMusicControlConfig")
    {
        this.plugin = plugin;
        Size = new Vector2(520f, 520f);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(440f, 400f),
            MaximumSize = new Vector2(820f, 860f),
        };
    }

    public override void OnClose()
    {
        if (pendingColorSave)
        {
            pendingColorSave = false;
            plugin.SaveConfig();
        }
    }

    public override void Draw()
    {
        lastWindowPos = ImGui.GetWindowPos();
        lastWindowSize = ImGui.GetWindowSize();
        var config = plugin.Config;
        if (pendingColorSave && !ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            pendingColorSave = false;
            plugin.SaveConfig();
        }

        ImGui.TextColored(AccentGreen, "BetterMusicControl");
        ImGui.TextDisabled("游戏内迷你音乐播放器与实时桌面歌词");
        ImGui.Separator();
        ImGui.Spacing();

        using var tabBar = ImRaii.TabBar("##BetterMusicControlConfigTabs");
        if (!tabBar)
        {
            return;
        }

        using (var tab = ImRaii.TabItem("外观与配色###TabAppearance"))
        {
            if (tab)
            {
                ImGui.Spacing();
                DrawAppearanceTab(config);
            }
        }

        using (var tab = ImRaii.TabItem("字体与清晰度###TabFonts"))
        {
            if (tab)
            {
                ImGui.Spacing();
                DrawFontsTab(config);
            }
        }

        using (var tab = ImRaii.TabItem("窗口与隐藏###TabWindow"))
        {
            if (tab)
            {
                ImGui.Spacing();
                DrawWindowTab(config);
            }
        }

        using (var tab = ImRaii.TabItem("播放器与状态###TabPlayer"))
        {
            if (tab)
            {
                ImGui.Spacing();
                DrawPlayerTab(config);
            }
        }
    }

    private void DrawAppearanceTab(Configuration config)
    {
        ImGui.TextUnformatted("个性皮肤");

        var isLightSkin = config.ThemeStyle == OverlayThemeStyle.Light;
        var isDarkSkin = config.ThemeStyle == OverlayThemeStyle.Dark;
        var isGeminiSkin = config.ThemeStyle == OverlayThemeStyle.GeminiAnime;
        var isDeepSeekSkin = config.ThemeStyle == OverlayThemeStyle.DeepSeekWhale;
        var isClaudeSkin = config.ThemeStyle == OverlayThemeStyle.ClaudeOjousama;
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
        if (DrawSkinButton("星梦哈基米###SkinGemini", isGeminiSkin, AccentStarlight))
        {
            config.ApplyGeminiAnimePreset();
            ApplySkinChange();
        }

        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip("二次元星光贴纸皮肤：右侧破框 Q 版哈基米立绘、趴边挂件、流光渐变进度条与迷你星环黑胶。");
        }

        ImGui.SameLine();
        if (DrawSkinButton("深海鲸语###SkinDeepSeek", isDeepSeekSkin, AccentOcean))
        {
            config.ApplyDeepSeekWhalePreset();
            ApplySkinChange();
        }

        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip("二次元深海玻璃舱皮肤：通透深海蓝玻璃、动态海浪与上升水泡、波浪潮汐进度条、舱顶趴卧鲸鱼娘与迷你浮游黑胶。");
        }

        if (DrawSkinButton("极简透明歌词###SkinTransparent", isTransparentSkin))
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

        ImGui.SameLine();
        if (DrawSkinButton("自定义配色###SkinCustom", isCustomSkin))
        {
            config.ThemeStyle = OverlayThemeStyle.Custom;
            ApplySkinChange();
        }

        ImGui.SameLine();
        if (DrawSkinButton("小克小克###SkinClaude", isClaudeSkin, AccentClaude))
        {
            config.ApplyClaudeOjousamaPreset();
            ApplySkinChange();
        }

        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip("午后茶会：象牙白瓷卡片配蕾丝裙边和黑色领结，橙色花饰缓缓旋转，进度条换成橙金缎带。\n大小姐会趴在播放器顶上看书，收起成黑胶时就坐在唱片上喝茶。");
        }

        ImGui.Spacing();
        ImGui.TextUnformatted("透明度与卡片质感");

        var bgOpacityPct = config.BackgroundOpacity * 100f;
        if (ImGui.SliderFloat("背景不透明度###BgOpacity", ref bgOpacityPct, 0f, 100f, "%.0f%%"))
        {
            config.BackgroundOpacity = Math.Clamp(bgOpacityPct / 100f, 0f, 1f);
        }

        SaveAfterEdit();
        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip("调低至 0%–20% 并配合「字体与清晰度 → 文字阴影」，可实现极简透明桌面歌词效果。");
        }

        var showBackdrop = config.ShowCoverBackdrop;
        if (ImGui.Checkbox("叠加专辑封面氛围模糊底图###ShowBackdrop", ref showBackdrop))
        {
            config.ShowCoverBackdrop = showBackdrop;
            plugin.SaveConfig();
            plugin.RequestRefresh();
        }

        if (config.ShowCoverBackdrop)
        {
            var backdropPct = config.CoverBackdropOpacity * 100f;
            if (ImGui.SliderFloat("封面底图浓度###BackdropOpacity", ref backdropPct, 0f, 100f, "%.0f%%"))
            {
                config.CoverBackdropOpacity = Math.Clamp(backdropPct / 100f, 0f, 1f);
            }

            SaveAfterEdit();
        }

        var radius = config.CornerRadius;
        if (ImGui.SliderFloat("卡片圆角###CornerRadius", ref radius, 0f, 32f, "%.0f px"))
        {
            config.CornerRadius = Math.Clamp(radius, 0f, 32f);
        }

        SaveAfterEdit();

        var borderPct = config.BorderOpacity * 100f;
        if (ImGui.SliderFloat("边框与高光可见度###BorderOpacity", ref borderPct, 0f, 100f, "%.0f%%"))
        {
            config.BorderOpacity = Math.Clamp(borderPct / 100f, 0f, 1f);
        }

        SaveAfterEdit();

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        ImGui.TextUnformatted("颜色自定义");
        if (config.ThemeStyle != OverlayThemeStyle.Custom)
        {
            var useCustomAccent = config.UseCustomAccentInPreset;
            if (ImGui.Checkbox("在预设皮肤中也使用自定义强调色###UseCustomAccent", ref useCustomAccent))
            {
                config.UseCustomAccentInPreset = useCustomAccent;
                plugin.SaveConfig();
            }

            if (config.UseCustomAccentInPreset)
            {
                DrawColorPicker3("强调色（播放键 / 进度条 / 音量条）###PresetAccent", config.CustomAccentColor, c => config.CustomAccentColor = c);
            }

            ImGui.TextDisabled("切换到「自定义配色」后可自由调整背景色与文字颜色。");
        }
        else
        {
            DrawColorPicker3("背景底色###CustomBg", config.CustomBackgroundColor, c => config.CustomBackgroundColor = c);
            DrawColorPicker3("主文字颜色（歌名 / 主歌词）###CustomPrimaryText", config.CustomPrimaryTextColor, c => config.CustomPrimaryTextColor = c);
            DrawColorPicker3("副文字颜色（歌手 / 副信息）###CustomSecondaryText", config.CustomSecondaryTextColor, c => config.CustomSecondaryTextColor = c);
            DrawColorPicker3("强调色（播放键 / 进度条 / 音量条）###CustomAccent", config.CustomAccentColor, c => config.CustomAccentColor = c);
        }

        ImGui.Spacing();
        if (ImGui.Button("恢复默认外观###ResetAppearance"))
        {
            config.ResetAppearanceToDefault();
            ApplySkinChange();
        }
    }

    private void DrawFontsTab(Configuration config)
    {
        ImGui.TextUnformatted("字体设置");
        ImGui.TextDisabled(plugin.FontManager.StatusMessage);
        ImGui.Spacing();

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

            ImGui.InputTextWithHint("筛选系统字体###FontFilter", "输入关键词筛选（如 微软雅黑 / msyh / Noto / Kai）", ref fontSearchFilter, 64);

            using (var combo = ImRaii.Combo("选择系统字体###SystemFontFile", preview))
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
            if (ImGui.Button("刷新###RefreshSystemFonts"))
            {
                systemFonts = SystemFontCatalog.ScanInstalledFonts();
                cachedSystemFontKey = string.Empty;
            }

            if (!string.Equals(cachedSystemFontKey, config.SystemFontFile, StringComparison.OrdinalIgnoreCase))
            {
                cachedSystemFontKey = config.SystemFontFile;
                cachedSystemFontResolved = SystemFontCatalog.ResolveSystemFontPath(config.SystemFontFile);
            }

            if (cachedSystemFontResolved is null)
            {
                ImGui.TextColored(WarnColor, $"未在系统字体目录找到 {config.SystemFontFile}，将自动回退到思源黑体。");
            }
            else
            {
                ImGui.TextDisabled("字体文件：" + cachedSystemFontResolved);
            }
        }
        else if (config.FontSource == OverlayFontSource.CustomFile)
        {
            var customPath = config.CustomFontPath;
            if (ImGui.InputTextWithHint("字体文件完整路径###CustomFontPath", @"例如：C:\Windows\Fonts\msyh.ttc 或自定义 .ttf / .otf", ref customPath, 512))
            {
                // Keep raw input while typing so spaces inside directory names are not stripped mid-keystroke.
                config.CustomFontPath = customPath;
            }

            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                config.CustomFontPath = OverlayFontManager.NormalizeFontPath(config.CustomFontPath);
                RefreshCustomFontValidation(config.CustomFontPath);
                plugin.SaveConfig();
                plugin.RequestFontRebuild(immediate: true);
            }

            ImGui.SameLine();
            if (ImGui.Button("应用###ApplyCustomFont"))
            {
                config.CustomFontPath = OverlayFontManager.NormalizeFontPath(config.CustomFontPath);
                RefreshCustomFontValidation(config.CustomFontPath);
                plugin.SaveConfig();
                plugin.RequestFontRebuild(immediate: true, forceReload: true);
            }

            if (!string.Equals(cachedCustomFontPath, config.CustomFontPath, StringComparison.Ordinal))
            {
                RefreshCustomFontValidation(config.CustomFontPath);
            }

            if (string.IsNullOrWhiteSpace(config.CustomFontPath))
            {
                ImGui.TextDisabled("请输入本地 .ttf / .otf / .ttc 字体文件路径（缺失字形会自动回退到思源黑体）。");
            }
            else if (cachedCustomFontValid)
            {
                ImGui.TextColored(AccentGreen, "字体文件存在，可用于高清渲染。");
            }
            else
            {
                ImGui.TextColored(ErrorColor, "找不到有效的 .ttf / .otf / .ttc 字体文件，请检查路径是否正确。");
            }
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        ImGui.TextUnformatted("字号与整体缩放");

        var autoLayout = config.AutoLayoutSizing;
        if (ImGui.Checkbox("自动调整###AutoLayoutSizing", ref autoLayout))
        {
            config.AutoLayoutSizing = autoLayout;
            plugin.SaveConfig();
            if (autoLayout)
            {
                plugin.ApplyAdaptiveLayoutIfNeeded(force: true);
            }
        }

        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip("根据当前游戏分辨率、显示器 DPI 与 Dalamud 全局字体缩放倍率，\n自动计算并应用协调的界面缩放、主文字、副文字与播放列表字号；取消勾选即可恢复手动调节。");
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
            ImGui.TextDisabled(summary);
        }

        using (ImRaii.Disabled(config.AutoLayoutSizing))
        {
            var uiScalePct = config.UiScale * 100f;
            if (ImGui.SliderFloat("整体界面缩放###UiScale", ref uiScalePct, 75f, 160f, "%.0f%%"))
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

            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            {
                ImGui.SetTooltip("2K / 4K 显示器推荐适当调大（如 115%–135%），文字与图标会按目标像素 1:1 重新光栅化，绝不发虚。");
            }

            var primarySize = config.PrimaryFontSize;
            if (ImGui.SliderFloat("主文字字号（歌名 / 歌词）###PrimaryFontSize", ref primarySize, 13f, 36f, "%.0f px"))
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
            if (ImGui.SliderFloat("副文字字号（歌手 / 计时）###SecondaryFontSize", ref secondarySize, 10f, 24f, "%.0f px"))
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
            if (ImGui.SliderFloat("播放列表字号（自动调整行高与显示首数）###PlaylistFontSize", ref playlistSize, 11f, 26f, "%.0f px"))
            {
                config.PlaylistFontSize = Math.Clamp(MathF.Round(playlistSize), 11f, 26f);
                plugin.RequestFontRebuild();
            }

            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                plugin.SaveConfig();
                plugin.RequestFontRebuild(immediate: true);
            }

            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            {
                ImGui.SetTooltip("独立调节播放列表的歌名与歌手字号；调大时会自动加高每行空间并减少同屏曲目数，避免文字拥挤或重叠。");
            }

            var fontWeightPct = config.FontWeight * 100f;
            if (ImGui.SliderFloat("字体粗细###FontWeight", ref fontWeightPct, 0f, 100f, "%.0f%%"))
            {
                config.FontWeight = Math.Clamp(fontWeightPct / 100f, 0f, 1f);
                plugin.RequestFontRebuild();
            }

            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                plugin.SaveConfig();
                plugin.RequestFontRebuild(immediate: true);
            }

            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            {
                ImGui.SetTooltip("字体粗细会同时影响原生和矢量文字。自动适配时会根据字体来源、分辨率和字号自动选择合适值。");
            }
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        var useVectorMode = config.UseVectorTextRenderer;
        if (ImGui.Checkbox("高精度矢量超采样渲染模式###UseVectorSupersampling", ref useVectorMode))
        {
            config.UseVectorTextRenderer = useVectorMode;
            plugin.SaveConfig();
        }

        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip("开启主悬浮窗与播放列表的高精度矢量超采样文字渲染；矢量图标可单独开关。");
        }

        var useVectorIcons = config.UseVectorIconRenderer;
        if (ImGui.Checkbox("矢量图标渲染###UseVectorIcons", ref useVectorIcons))
        {
            config.UseVectorIconRenderer = useVectorIcons;
            plugin.SaveConfig();
        }
        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip("开启 1:1 高清矢量图标渲染；关闭后使用内置图标图集。");
        }

        if (config.UseVectorTextRenderer)
        {
            var autoTune = config.VectorRenderAutoTune;
            if (ImGui.Checkbox("智能调整###VectorAutoTune", ref autoTune))
            {
                config.VectorRenderAutoTune = autoTune;
                plugin.SaveConfig();
            }

            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip("开启后将根据当前屏幕分辨率、浅色/深色皮肤、背景不透明度与字号，\n自动计算最佳边缘锐度、图标清晰度与圆润描边厚度。");
            }

            if (config.FontSource == OverlayFontSource.GameAxis)
            {
                ImGui.TextColored(WarnColor, "提示：游戏内置字体（Axis）仅走卫月原生渲染；切换为思源黑体 / 系统字体 / 自定义字体即可启用矢量文字。");
            }

            if (config.VectorRenderAutoTune)
            {
                var previewTuning = VectorRenderTuning.Resolve(
                    config,
                    VectorRenderTuning.IsDarkThemeSurface(config),
                    MathF.Round(config.PrimaryFontSize * config.UiScale),
                    ImGui.GetMainViewport().Size.Y);
                ImGui.TextDisabled(previewTuning.Summary);
            }
            else
            {
                var sharpness = config.VectorTextSharpness;
                if (ImGui.SliderFloat("矢量边缘锐度###VectorSharpness", ref sharpness, 0.85f, 1.50f, "%.2f"))
                {
                    config.VectorTextSharpness = Math.Clamp(MathF.Round(sharpness, 2), 0.85f, 1.50f);
                }

                SaveAfterEdit();
                if (ImGui.IsItemHovered())
                {
                    ImGui.SetTooltip("同时作用于矢量文字与矢量图标；调高可让浅色背景或高分屏下的细笔画更扎实（默认 1.15）。");
                }

                if (config.FontSource != OverlayFontSource.GameAxis)
                {
                    var outlinePx = config.TextOutlineThickness;
                    if (ImGui.SliderFloat("真矢量圆润描边厚度###OutlineThickness", ref outlinePx, 0.00f, 3.00f, "%.2f px"))
                    {
                        config.TextOutlineThickness = Math.Clamp(MathF.Round(outlinePx, 2), 0f, 3f);
                    }

                    SaveAfterEdit();
                    if (ImGui.IsItemHovered())
                    {
                        ImGui.SetTooltip("拖到 0.00 px 关闭描边；透明桌面歌词推荐 1.20–2.00 px，卡片皮肤按需 0.00–1.00 px。");
                    }

                    if (config.TextOutlineThickness > 0.01f)
                    {
                        var autoColor = config.TextOutlineAutoColor;
                        if (ImGui.Checkbox("自动对比色描边（浅字配深边 / 深字配浅边）###OutlineAutoColor", ref autoColor))
                        {
                            config.TextOutlineAutoColor = autoColor;
                            plugin.SaveConfig();
                        }

                        if (!config.TextOutlineAutoColor)
                        {
                            var col = config.TextOutlineColor;
                            if (ImGui.ColorEdit4("自定义描边颜色###OutlineColor", ref col, ImGuiColorEditFlags.AlphaBar))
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

        ImGui.Spacing();
        ImGui.TextUnformatted("可读性增强");

        var textShadow = config.TextShadow;
        if (ImGui.Checkbox("开启文字柔和投影 / 外发光（低背景透明度时强烈推荐）###TextShadow", ref textShadow))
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
        if (ImGui.Button("恢复默认字体设置###ResetFonts"))
        {
            config.FontSource = OverlayFontSource.NotoSansCjkMedium;
            config.PrimaryFontSize = 21f;
            config.SecondaryFontSize = 14f;
            config.PlaylistFontSize = 15f;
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
        ImGui.TextUnformatted("显示模式");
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

            // Branch 1: 滚动歌词 (with exclusive sub-settings)
            var node1Y = ImGui.GetCursorScreenPos().Y + ImGui.GetFrameHeight() * 0.5f;
            treeDraw.AddLine(new Vector2(branchX, node1Y), new Vector2(branchX + 9f, node1Y), treeLineColor, 1.2f);
            if (ImGui.RadioButton("滚动歌词###LyricModeScrolling", config.LyricMode == OverlayLyricMode.Scrolling))
            {
                config.LyricMode = OverlayLyricMode.Scrolling;
                plugin.OverlayWindow.RequestSizeApply();
                plugin.SaveConfig();
            }

            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip("单行显示当前歌词，超出悬浮窗宽度时从右向左平滑滚动。");
            }

            if (config.LyricMode == OverlayLyricMode.Scrolling)
            {
                ImGui.Indent(18f);

                var autoLyricSpeed = config.AutoAdaptiveLyricSpeed;
                if (ImGui.Checkbox("歌词智能动态滚速###AutoAdaptiveLyricSpeed", ref autoLyricSpeed))
                {
                    config.AutoAdaptiveLyricSpeed = autoLyricSpeed;
                    plugin.SaveConfig();
                }

                if (ImGui.IsItemHovered())
                {
                    ImGui.SetTooltip(
                        "仅作用于滚动歌词模式：遇到较长歌词或悬浮窗较窄时，会根据当前歌词长度、窗口宽度、字体大小与该句时间轴时长自动调节滚动速度（并限制在人眼舒适阅读上限内），确保在切下一句前平稳看完。\n关闭则始终按下方固定速度循环滚动。");
                }

                var marqueeSpeed = config.MarqueeSpeed;
                var speedLabel = config.AutoAdaptiveLyricSpeed
                    ? "基础滚动速度###MarqueeSpeed"
                    : "长文本滚动速度###MarqueeSpeed";
                if (ImGui.SliderFloat(speedLabel, ref marqueeSpeed, 10f, 100f, "%.0f px/s"))
                {
                    config.MarqueeSpeed = Math.Clamp(marqueeSpeed, 10f, 100f);
                }

                if (ImGui.IsItemHovered() && config.AutoAdaptiveLyricSpeed)
                {
                    ImGui.SetTooltip("歌名/歌手名的循环滚速，同时作为滚动歌词智能动态调速的基准速度与偏快/偏慢偏好。");
                }

                SaveAfterEdit();

                var marqueeGap = config.MarqueeGap;
                if (ImGui.SliderFloat("滚动循环间距###MarqueeGap", ref marqueeGap, 12f, 100f, "%.0f px"))
                {
                    config.MarqueeGap = Math.Clamp(marqueeGap, 12f, 100f);
                }

                SaveAfterEdit();

                ImGui.Unindent(18f);
            }

            // Branch 2: 双排歌词 (mutually exclusive with 滚动歌词)
            var node2Y = ImGui.GetCursorScreenPos().Y + ImGui.GetFrameHeight() * 0.5f;
            treeDraw.AddLine(new Vector2(branchX, branchTopY), new Vector2(branchX, node2Y), treeLineColor, 1.2f);
            treeDraw.AddLine(new Vector2(branchX, node2Y), new Vector2(branchX + 9f, node2Y), treeLineColor, 1.2f);
            if (ImGui.RadioButton("双排歌词###LyricModeDoubleLine", config.LyricMode == OverlayLyricMode.DoubleLine))
            {
                config.LyricMode = OverlayLyricMode.DoubleLine;
                plugin.OverlayWindow.RequestSizeApply();
                plugin.SaveConfig();
            }

            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip("短歌词保持单行清晰展示；长歌词超出悬浮窗宽度时自动均衡拆分为上下两排，并微调字号与行距保持精致不臃肿。");
            }

            if (config.LyricMode == OverlayLyricMode.DoubleLine)
            {
                ImGui.Indent(18f);
                ImGui.TextDisabled("超出悬浮框宽度时自动均衡拆为两排展示（不滚动、自动微调字号与行距）。");
                ImGui.Unindent(18f);
            }

            ImGui.Unindent(20f);
        }
        if (config.IdleMode == OverlayIdleMode.MiniVinyl)
        {
            var dirLabel = config.MiniExpandDirection switch
            {
                MiniExpandDirection.Right => "向右展开",
                MiniExpandDirection.Left => "向左展开",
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

                    if (ImGui.Selectable("向右展开###DirRight", config.MiniExpandDirection == MiniExpandDirection.Right))
                    {
                        config.MiniExpandDirection = MiniExpandDirection.Right;
                        plugin.OverlayWindow.RequestSizeApply();
                        plugin.SaveConfig();
                    }

                    if (ImGui.Selectable("向左展开###DirLeft", config.MiniExpandDirection == MiniExpandDirection.Left))
                    {
                        config.MiniExpandDirection = MiniExpandDirection.Left;
                        plugin.OverlayWindow.RequestSizeApply();
                        plugin.SaveConfig();
                    }
                }
            }

            var miniVinylSize = config.MiniVinylSize;
            if (ImGui.SliderInt("紧凑状态黑胶大小###MiniVinylSize", ref miniVinylSize, 48, 240, "%d px"))
            {
                config.MiniVinylSize = Math.Clamp(miniVinylSize, 48, 240);
                plugin.OverlayWindow.RequestSizeApply();
            }

            SaveAfterEdit();
            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip("仅调整迷你模式收起时的黑胶唱片直径（最大 240 px）；展开后控制栏仍保持标准尺寸，并带平滑缩放衔接动画。");
            }

            var hoverDelay = config.MiniHoverDelayMs;
            if (ImGui.SliderInt("悬停防误触延迟###MiniHoverDelay", ref hoverDelay, 0, 400, "%d ms"))
            {
                config.MiniHoverDelayMs = Math.Clamp(hoverDelay, 0, 400);
            }

            SaveAfterEdit();
            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip("防止打本甩视角或鼠标偶尔划过黑胶时误弹出控制面板；设为 0 则立即展开。");
            }
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        ImGui.TextUnformatted("悬浮窗控制");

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
            ImGui.SetTooltip("未锁定时，按住左侧黑胶封面可拖动悬浮窗位置；拖动右下角角标可调整尺寸。\n在迷你模式下，开启锁定还会让界面保持在功能按键状态，移开鼠标不再收起为黑胶唱片。");
        }

        var width = config.WindowWidth;
        if (ImGui.SliderInt("悬浮窗宽度###WindowWidth", ref width, 400, 900))
        {
            config.WindowWidth = Math.Clamp(width, 400, 900);
            plugin.OverlayWindow.RequestSizeApply();
        }

        SaveAfterEdit();

        var height = config.WindowHeight;
        if (ImGui.SliderInt("悬浮窗高度###WindowHeight", ref height, 110, 220))
        {
            config.WindowHeight = Math.Clamp(height, 110, 220);
            plugin.OverlayWindow.RequestSizeApply();
        }

        SaveAfterEdit();

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        ImGui.TextUnformatted("分离式播放列表悬浮窗");

        var attachPlaylist = config.PlaylistAttachToOverlay;
        if (ImGui.Checkbox("打开时自动贴靠主播放器弹出###PlaylistAttach", ref attachPlaylist))
        {
            config.PlaylistAttachToOverlay = attachPlaylist;
            plugin.SaveConfig();
        }

        var closeOutside = config.PlaylistCloseOnOutsideClick;
        if (ImGui.Checkbox("点击窗口外部时自动关闭歌单###PlaylistCloseOutside", ref closeOutside))
        {
            config.PlaylistCloseOnOutsideClick = closeOutside;
            if (closeOutside)
            {
                plugin.PlaylistWindow.ArmOutsideClickGuard();
            }

            plugin.SaveConfig();
        }

        var plWidth = config.PlaylistWindowWidth;
        if (ImGui.SliderInt("歌单窗宽度###PlaylistWidth", ref plWidth, 220, 720))
        {
            config.PlaylistWindowWidth = Math.Clamp(plWidth, 220, 720);
            plugin.PlaylistWindow.RequestSizeApply();
        }

        SaveAfterEdit();

        var plHeight = config.PlaylistWindowHeight;
        if (ImGui.SliderInt("歌单窗高度###PlaylistHeight", ref plHeight, 200, 760))
        {
            config.PlaylistWindowHeight = Math.Clamp(plHeight, 200, 760);
            plugin.PlaylistWindow.RequestSizeApply();
        }

        SaveAfterEdit();

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        ImGui.TextUnformatted("游戏场景自动隐藏");

        var hideCutscene = config.HideInCutscene;
        if (ImGui.Checkbox("过场动画时自动隐藏###HideCutscene", ref hideCutscene))
        {
            config.HideInCutscene = hideCutscene;
            plugin.ApplyUiVisibilityHooks();
            plugin.SaveConfig();
        }

        var hideGpose = config.HideInGpose;
        if (ImGui.Checkbox("GPose 拍照时自动隐藏###HideGpose", ref hideGpose))
        {
            config.HideInGpose = hideGpose;
            plugin.ApplyUiVisibilityHooks();
            plugin.SaveConfig();
        }

        var hideGameUi = config.HideWhenGameUiHidden;
        if (ImGui.Checkbox("隐藏游戏界面（ScrollLock）时自动隐藏###HideGameUi", ref hideGameUi))
        {
            config.HideWhenGameUiHidden = hideGameUi;
            plugin.ApplyUiVisibilityHooks();
            plugin.SaveConfig();
        }

        var hideCombat = config.HideInCombat;
        if (ImGui.Checkbox("进入战斗时自动隐藏###HideCombat", ref hideCombat))
        {
            config.HideInCombat = hideCombat;
            plugin.SaveConfig();
        }
    }

    private void DrawPlayerTab(Configuration config)
    {
        ImGui.TextUnformatted("播放器与同步");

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
        if (ImGui.InputInt("兜底刷新间隔（毫秒）###RefreshMs", ref refreshMs, 100, 500))
        {
            config.RefreshIntervalMs = Math.Clamp(refreshMs, 250, 10_000);
            plugin.RequestRefresh();
        }

        SaveAfterEdit();

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        ImGui.TextUnformatted("一键启动播放器（待机黑胶按钮）");

        var quickLaunchEnabled = config.QuickLaunchEnabled;
        if (ImGui.Checkbox("启用一键启动播放器（未检测到媒体会话时，左侧黑胶变为启动按钮）###QuickLaunchEnabled", ref quickLaunchEnabled))
        {
            config.QuickLaunchEnabled = quickLaunchEnabled;
            plugin.SaveConfig();
        }

        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip("开启后，在未检测到媒体会话时，左侧黑胶唱片会变成带链接图标的一键启动按钮，点击即可在后台静默启动预设播放器并在连接后播放专属主题觉醒动画。\n关闭后，黑胶唱片恢复普通待机样式，且插件启动时不会自动启动任何播放器。");
        }

        if (config.QuickLaunchEnabled)
        {
            var treeDraw = ImGui.GetWindowDrawList();
            var treeLineColor = ImGui.GetColorU32(new Vector4(0.55f, 0.60f, 0.68f, 0.42f));
            var treeStart = ImGui.GetCursorScreenPos();
            var branchX = MathF.Round(treeStart.X + 8f);
            var branchTopY = treeStart.Y + 2f;

            ImGui.Indent(20f);

            // Branch 1: 预设播放器与路径检测
            var node1Y = ImGui.GetCursorScreenPos().Y + ImGui.GetFrameHeight() * 0.5f;
            treeDraw.AddLine(new Vector2(branchX, node1Y), new Vector2(branchX + 9f, node1Y), treeLineColor, 1.2f);

            using (var combo = ImRaii.Combo("预设默认播放器###QuickLaunchPlayer", PlayerLauncher.GetOptionLabel(config.QuickLaunchPlayer)))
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
                var customExe = config.QuickLaunchCustomPath;
                if (ImGui.InputTextWithHint("播放器程序路径 (.exe)###QuickLaunchCustomPath", @"例如：D:\App\MusicPlayer\player.exe", ref customExe, 512))
                {
                    config.QuickLaunchCustomPath = customExe;
                }

                if (ImGui.IsItemDeactivatedAfterEdit())
                {
                    config.QuickLaunchCustomPath = PlayerLauncher.NormalizeExecutablePath(config.QuickLaunchCustomPath);
                    plugin.SaveConfig();
                }

                var customArgs = config.QuickLaunchCustomArgs;
                if (ImGui.InputTextWithHint("启动参数（可选）###QuickLaunchCustomArgs", "留空即可；部分播放器支持如 --minimized", ref customArgs, 256))
                {
                    config.QuickLaunchCustomArgs = customArgs;
                }

                SaveAfterEdit();
            }
            else if (!string.Equals(resolved.Key, PlayerLauncher.CustomKey, StringComparison.OrdinalIgnoreCase))
            {
                config.QuickLaunchPlayerPaths.TryGetValue(resolved.Key, out var overridePath);
                overridePath ??= string.Empty;
                var editedOverride = overridePath;
                if (ImGui.InputTextWithHint(
                        $"手动指定 {resolved.DisplayName} 路径（可选）###QuickLaunchOverridePath",
                        "留空则自动从系统注册表与常见目录检测",
                        ref editedOverride,
                        512))
                {
                    if (string.IsNullOrWhiteSpace(editedOverride))
                    {
                        config.QuickLaunchPlayerPaths.Remove(resolved.Key);
                    }
                    else
                    {
                        config.QuickLaunchPlayerPaths[resolved.Key] = editedOverride;
                    }
                }

                if (ImGui.IsItemDeactivatedAfterEdit())
                {
                    if (config.QuickLaunchPlayerPaths.TryGetValue(resolved.Key, out var rawVal))
                    {
                        var norm = PlayerLauncher.NormalizeExecutablePath(rawVal);
                        if (string.IsNullOrWhiteSpace(norm))
                        {
                            config.QuickLaunchPlayerPaths.Remove(resolved.Key);
                        }
                        else
                        {
                            config.QuickLaunchPlayerPaths[resolved.Key] = norm;
                        }
                    }

                    plugin.InvalidateQuickLaunchCache();
                    plugin.SaveConfig();
                }
            }

            if (resolved.IsAvailable)
            {
                var locationDesc = !string.IsNullOrWhiteSpace(resolved.ExecutablePath)
                    ? resolved.ExecutablePath
                    : $"系统协议 ({resolved.ProtocolUri})";
                ImGui.TextColored(AccentGreen, $"就绪（{resolved.DisplayName}）：{locationDesc}");
            }
            else
            {
                ImGui.TextColored(WarnColor, $"未自动找到 {resolved.DisplayName} 安装路径，请在上方手动填写 .exe 路径。");
            }

            if (ImGui.Button("重新检测安装路径###RedetectQuickLaunch"))
            {
                plugin.InvalidateQuickLaunchCache();
            }

            ImGui.SameLine();
            if (ImGui.Button("预览当前皮肤连接动画###PreviewConnectAnim"))
            {
                plugin.PreviewConnectionAnimation();
            }

            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip("立即在主悬浮窗播放一次当前皮肤专属的「待机黑胶 → 连接觉醒」转场动画。");
            }

            // Direct one-click launch row for all detected players (consolidates former context-menu actions)
            var allTargets = plugin.ResolveAllQuickLaunchTargets();
            var availableTargets = allTargets.Where(t => t.IsAvailable).ToArray();
            if (availableTargets.Length > 0)
            {
                ImGui.TextDisabled("本机已检测到以下播放器（点击立即后台启动）：");
                var drawnAny = false;
                foreach (var item in availableTargets)
                {
                    if (drawnAny)
                    {
                        ImGui.SameLine();
                    }

                    drawnAny = true;
                    var isPreset = string.Equals(item.Key, resolved.Key, StringComparison.OrdinalIgnoreCase);
                    var label = (isPreset ? "★ 启动 " : "启动 ") + item.DisplayName + "###QLBtn_" + item.Key;
                    using (ImRaii.Disabled(plugin.QuickLaunchInProgress))
                    {
                        if (ImGui.Button(label))
                        {
                            _ = plugin.LaunchQuickPlayerAsync(item.Key);
                        }
                    }
                }
            }

            // Branch 2: 插件启动时自动后台启动
            var node2Y = ImGui.GetCursorScreenPos().Y + ImGui.GetFrameHeight() * 0.5f;
            treeDraw.AddLine(new Vector2(branchX, branchTopY), new Vector2(branchX, node2Y), treeLineColor, 1.2f);
            treeDraw.AddLine(new Vector2(branchX, node2Y), new Vector2(branchX + 9f, node2Y), treeLineColor, 1.2f);

            var autoStart = config.AutoLaunchPlayerOnStartup;
            if (ImGui.Checkbox("插件启动时未检测到运行中的播放器，自动在后台启动预设播放器###AutoLaunchOnStartup", ref autoStart))
            {
                config.AutoLaunchPlayerOnStartup = autoStart;
                plugin.SaveConfig();
            }

            if (ImGui.IsItemHovered())
            {
                ImGui.SetTooltip("勾选后，每次启动插件若未检测到任何运行中的音乐播放器或活跃媒体会话，将自动在后台静默启动上方预设的播放器（不抢占游戏焦点）。\n若电脑上已经打开了音乐播放器，则不会重复启动。");
            }

            ImGui.Unindent(20f);
        }
        else
        {
            ImGui.TextDisabled("已关闭：未检测到媒体会话时黑胶唱片不作为启动按钮，插件启动时也不会自动启动任何播放器。");
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        DrawWinRtDependencySection();

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        ImGui.TextUnformatted("快捷指令与实时状态");
        ImGui.TextDisabled("/music 或 /bmc（支持 playpause / next / prev / seek <秒> / lock / hide / config）");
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
            ImGui.TextDisabled("等待 Windows 媒体会话（请在播放器设置中开启 SMTC）…");
        }
    }

    private void DrawWinRtDependencySection()
    {
        ImGui.TextUnformatted("WinRT 运行库与云端下载源状态");

        var report = plugin.DependencyReport;
        if (report is null)
        {
            ImGui.TextDisabled("正在读取 WinRT 运行库状态…");
            plugin.RefreshDependencyReportAsync(forceDiskRehash: false);
            return;
        }

        DrawDependencyFileRow(report.WinRtRuntime);
        DrawDependencyFileRow(report.WindowsSdkNet);

        ImGui.TextDisabled("最近状态：" + report.LastActionSummary);
        if (!string.IsNullOrWhiteSpace(report.CacheDirectory))
        {
            ImGui.TextDisabled("缓存目录：" + report.CacheDirectory);
        }

        var busy = plugin.DependencyCheckInProgress;
        using (ImRaii.Disabled(busy))
        {
            if (ImGui.Button(busy ? "检查/下载中…###RecheckWinRt" : "重新校验本地文件###RecheckWinRt"))
            {
                plugin.RefreshDependencyReportAsync(forceDiskRehash: true);
            }

            ImGui.SameLine();
            if (ImGui.Button("修复 / 下载缺失运行库###RepairWinRt"))
            {
                plugin.RepairDependenciesAsync();
            }
        }

        ImGui.SameLine();
        var probing = plugin.SourceProbeInProgress;
        using (ImRaii.Disabled(probing))
        {
            if (ImGui.Button(probing ? "正在测速检测…###ProbeWinRtSources" : "检测下载源连通性###ProbeWinRtSources"))
            {
                plugin.ProbeDownloadSourcesAsync();
            }
        }

        ImGui.SameLine();
        if (ImGui.Button("打开缓存目录###OpenWinRtDir"))
        {
            plugin.OpenDependencyCacheFolder();
        }

        var probeResults = plugin.SourceProbeResults;
        if (probeResults is { Count: > 0 })
        {
            ImGui.Spacing();
            var ts = plugin.SourceProbeTimestamp;
            ImGui.TextDisabled(string.IsNullOrEmpty(ts) ? "下载源连通性检测结果：" : $"下载源连通性检测结果（{ts}）：");
            foreach (var item in probeResults)
            {
                var statusCol = item.Reachable
                    ? AccentGreen
                    : (item.HashMatched == false ? WarnColor : ErrorColor);
                var statusTag = item.Reachable ? "[通畅]" : "[不可用]";
                ImGui.TextColored(statusCol, $"  {statusTag} {item.Name}（{item.LatencyMs} ms）— {item.Detail}");
                if (ImGui.IsItemHovered())
                {
                    ImGui.SetTooltip("检测地址：" + item.Url);
                }
            }
        }
        else if (!probing)
        {
            ImGui.TextDisabled("点击「检测下载源连通性」可实时测试主下载源与各 GitHub 备用源是否通畅及哈希是否匹配。");
        }
    }

    private static void DrawDependencyFileRow(EmbeddedDependencies.DependencyFileStatus file)
    {
        var sizeText = file.ExpectedBytes >= 1024 * 1024
            ? $"{file.ExpectedBytes / (1024.0 * 1024.0):F2} MB"
            : $"{file.ExpectedBytes / 1024.0:F0} KB";

        var col = file.VerifiedOnDisk ? AccentGreen : (file.LoadedInMemory ? WarnColor : ErrorColor);
        var stateTag = file.VerifiedOnDisk
            ? (file.LoadedInMemory ? "[已就绪 · 已加载]" : "[本地校验通过]")
            : (file.LoadedInMemory ? "[仅内存中 · 建议修复缓存]" : "[缺失 / 校验失败]");

        ImGui.TextColored(col, $"  {stateTag} {file.FileName}（{sizeText}）— {file.SourceLabel}");
        if (ImGui.IsItemHovered())
        {
            var pathLine = string.IsNullOrWhiteSpace(file.VerifiedPath)
                ? "本地路径：未在缓存或插件目录找到"
                : "本地路径：" + file.VerifiedPath;
            var memLine = file.LoadedInMemory ? "内存状态：已加载至 Default ALC" : "内存状态：尚未加载";
            ImGui.SetTooltip($"{pathLine}\n{memLine}\n内置 SHA-256：{file.ExpectedSha256Hex}");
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
            // ColorEdit3(NoInputs) edits inside a popup, so IsItemDeactivatedAfterEdit()
            // never fires on the swatch button; defer saving until mouse release or close.
            pendingColorSave = true;
        }
    }

    private void RefreshCustomFontValidation(string path)
    {
        cachedCustomFontPath = path ?? string.Empty;
        cachedCustomFontValid = OverlayFontManager.IsValidFontFile(cachedCustomFontPath);
    }

    private void EnsureSystemFontsLoaded()
    {
        if (systemFonts.Count == 0)
        {
            systemFonts = SystemFontCatalog.ScanInstalledFonts();
        }
    }

    private void SaveAfterEdit()
    {
        if (ImGui.IsItemDeactivatedAfterEdit())
        {
            plugin.SaveConfig();
        }
    }
}
