using System.Numerics;
using BetterMusicControl.Core;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;

namespace BetterMusicControl.Windows;

internal sealed partial class MusicConfigWindow
{
    private static readonly string[] SizingModes = ["智能适配", "仅适配字号", "手动调整"];
    private static readonly string[] EdgeModes = ["自动均衡", "自动柔和", "自动清晰", "手动调整"];

    private void DrawFontsTab(Configuration config)
    {
        var sizingChanged = Choice("字号适配", "###Sizing", (int)config.Sizing, SizingModes, out var sizing);
        if (sizingChanged)
        {
            config.SetSizing((SizingMode)sizing);
            plugin.SaveConfig();
            plugin.ApplyAdaptiveLayoutIfNeeded(force: true);
        }

        if (config.Sizing != SizingMode.Manual)
        {
            Hint(config.Sizing == SizingMode.Adaptive
                ? "根据显示环境调整窗口与字号。"
                : "固定窗口比例，自动调整字号和字重。");
            Hint(plugin.LastAdaptiveLayoutSummary);
        }

        ImGui.Spacing();
        var manualEdgesSelected = false;
        var vectorText = config.UseVectorTextRenderer && config.FontSource != OverlayFontSource.GameAxis;
        if (vectorText || config.UseVectorIconRenderer)
        {
            if (Choice("渲染锐度", "###Edges", (int)config.Edges, EdgeModes, out var edges))
            {
                config.Edges = (EdgeMode)edges;
                manualEdgesSelected = config.Edges == EdgeMode.Manual;
                plugin.SaveConfig();
            }
        }

        DrawFontSource(config);
        ImGui.Spacing();
        if (config.Sizing == SizingMode.Manual)
        {
            if (sizingChanged || manualEdgesSelected) ImGui.SetNextItemOpen(sizingChanged);
            if (ImGui.CollapsingHeader("字号与缩放###ManualSizeOptions"))
                DrawManualSizes(config);
        }
        else if (ImGui.CollapsingHeader("阅读偏好###ReadingOptions"))
        {
            var reading = config.ReadingScale * 100f;
            Field("文字大小");
            if (ImGui.SliderFloat("###ReadingScale", ref reading, 85, 120, "%.0f%%"))
                config.ReadingScale = Math.Clamp(MathF.Round(reading) / 100f, .85f, 1.2f);
            SaveAfterEdit();
            Hint("100% 为推荐字号，实际大小受可用空间限制。");
        }

        if ((vectorText || config.UseVectorIconRenderer) && config.Edges == EdgeMode.Manual)
        {
            if (manualEdgesSelected || sizingChanged) ImGui.SetNextItemOpen(manualEdgesSelected);
            if (ImGui.CollapsingHeader(vectorText ? "锐度与描边###ManualEdgeOptions" : "图标锐度###ManualEdgeOptions"))
                DrawManualEdges(config, vectorText);
        }

        if (ImGui.CollapsingHeader("矢量渲染与投影###RenderingOptions"))
            DrawRenderingOptions(config);

        ImGui.Spacing();
        if (ImGui.Button("恢复默认字体设置###ResetFonts"))
        {
            config.FontSource = OverlayFontSource.NotoSansCjkMedium;
            config.PrimaryFontSize = 21f;
            config.SecondaryFontSize = 14f;
            config.PlaylistFontSize = 15f;
            config.FontWeight = 0.66f;
            config.UiScale = 1.0f;
            config.SetSizing(SizingMode.Adaptive);
            config.ReadingScale = 1;
            config.UseVectorTextRenderer = true;
            config.UseVectorIconRenderer = true;
            config.Edges = EdgeMode.Balanced;
            config.VectorTextSharpness = 1.15f;
            config.TextOutlineThickness = config.ThemeStyle == OverlayThemeStyle.TransparentLyric ? 1.50f : 0.0f;
            config.TextOutlineAutoColor = true;
            config.TextOutlineColor = new Vector4(0.04f, 0.05f, 0.08f, 0.92f);
            config.TextShadow = config.ThemeStyle == OverlayThemeStyle.TransparentLyric;
            config.TextShadowOpacity = 0.55f;
            plugin.SaveConfig();
            plugin.ApplyAdaptiveLayoutIfNeeded(force: true);
        }
    }

    private void DrawManualSizes(Configuration config)
    {
        var uiScalePct = config.UiScale * 100f;
        Field("界面缩放");
        if (ImGui.SliderFloat("###UiScale", ref uiScalePct, 75f, 160f, "%.0f%%"))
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
        Field("主字号");
        if (ImGui.SliderFloat("###PrimaryFontSize", ref primarySize, 13f, 36f, "%.0f px"))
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
        Field("副字号");
        if (ImGui.SliderFloat("###SecondaryFontSize", ref secondarySize, 10f, 24f, "%.0f px"))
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
        Field("歌单字号");
        if (ImGui.SliderFloat("###PlaylistFontSize", ref playlistSize, 11f, 26f, "%.0f px"))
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
        Field("字重");
        if (ImGui.SliderFloat("###FontWeight", ref fontWeightPct, 0f, 100f, "%.0f%%"))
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

    private void DrawManualEdges(Configuration config, bool vectorText)
    {
        var sharpness = config.VectorTextSharpness;
        Field("边缘锐度");
        if (ImGui.SliderFloat("###VectorSharpness", ref sharpness, 0.85f, 1.50f, "%.2f"))
        {
            config.VectorTextSharpness = Math.Clamp(MathF.Round(sharpness, 2), 0.85f, 1.50f);
        }

        SaveAfterEdit();

        if (vectorText)
        {
            var outlinePx = config.TextOutlineThickness;
            Field("描边厚度");
            if (ImGui.SliderFloat("###OutlineThickness", ref outlinePx, 0.00f, 3.00f, "%.2f px"))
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

    private void DrawRenderingOptions(Configuration config)
    {
        var useVectorMode = config.UseVectorTextRenderer;
        if (ImGui.Checkbox("矢量文字###UseVectorSupersampling", ref useVectorMode))
        {
            config.UseVectorTextRenderer = useVectorMode;
            plugin.SaveConfig();
        }

        var useVectorIcons = config.UseVectorIconRenderer;
        if (ImGui.Checkbox("矢量图标###UseVectorIcons", ref useVectorIcons))
        {
            config.UseVectorIconRenderer = useVectorIcons;
            plugin.SaveConfig();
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
            Field("投影浓度");
            if (ImGui.SliderFloat("###TextShadowOpacity", ref shadowPct, 10f, 100f, "%.0f%%"))
            {
                config.TextShadowOpacity = Math.Clamp(shadowPct / 100f, 0.1f, 1f);
            }

            SaveAfterEdit();
        }
    }

    private void DrawFontSource(Configuration config)
    {
        Field("字体来源");
        using (var combo = ImRaii.Combo("###FontSource", SystemFontCatalog.GetFontSourceLabel(config.FontSource)))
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

            Field("筛选");
            ImGui.InputTextWithHint("###FontFilter", "搜索字体名或文件名", ref fontSearchFilter, 64);

            Field("系统字体");
            using (var combo = ImRaii.Combo("###SystemFontFile", preview))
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
            fontEditorShown = true;
            if (!editingCustomFontPath)
            {
                customFontPathBuffer = config.CustomFontPath ?? string.Empty;
            }

            var customPath = customFontPathBuffer;
            Field("字体路径");
            if (ImGui.InputTextWithHint("###CustomFontPath", @"支持 .ttf / .otf / .ttc", ref customPath, 512))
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
        if (config.UseVectorTextRenderer && config.FontSource == OverlayFontSource.GameAxis)
            Hint("游戏内置字体不支持矢量文字。可选择思源黑体或系统字体。");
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
}
