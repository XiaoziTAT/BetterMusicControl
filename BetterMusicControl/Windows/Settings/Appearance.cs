using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace BetterMusicControl.Windows;

internal sealed partial class MusicConfigWindow
{
    private static readonly string[] Themes =
        ["浅色磨砂", "暗夜黑胶", "自定义", "星梦哈基米", "深海鲸语", "透明歌词", "网易云红黑", "小克小克", "银翼星咏", "自嘲熊绘本"];

    private void DrawAppearanceTab(Configuration config)
    {
        if (Choice("主题", "###Theme", (int)config.ThemeStyle, Themes, out var theme))
        {
            switch ((OverlayThemeStyle)theme)
            {
                case OverlayThemeStyle.Light: config.ApplyLightPreset(); break;
                case OverlayThemeStyle.Dark: config.ApplyDarkPreset(); break;
                case OverlayThemeStyle.Custom: config.ThemeStyle = OverlayThemeStyle.Custom; break;
                case OverlayThemeStyle.GeminiAnime: config.ApplyGeminiAnimePreset(); break;
                case OverlayThemeStyle.DeepSeekWhale: config.ApplyDeepSeekWhalePreset(); break;
                case OverlayThemeStyle.TransparentLyric: config.ApplyTransparentLyricPreset(); break;
                case OverlayThemeStyle.NetEaseRed: config.ApplyNetEaseRedPreset(); break;
                case OverlayThemeStyle.ClaudeOjousama: config.ApplyClaudeOjousamaPreset(); break;
                case OverlayThemeStyle.GptDragon: config.ApplyGptDragonPreset(); break;
                case OverlayThemeStyle.Jokebear: config.ApplyJokebearPreset(); break;
            }
            ApplySkinChange();
        }

        var bgOpacityPct = config.BackgroundOpacity * 100f;
        Field("背景不透明度");
        if (ImGui.SliderFloat("###BgOpacity", ref bgOpacityPct, 0f, 100f, "%.0f%%"))
        {
            config.BackgroundOpacity = Math.Clamp(bgOpacityPct / 100f, 0f, 1f);
        }

        SaveAfterEdit();

        var showBackdrop = config.ShowCoverBackdrop;
        if (ImGui.Checkbox("封面模糊背景###ShowBackdrop", ref showBackdrop))
        {
            config.ShowCoverBackdrop = showBackdrop;
            plugin.SaveConfig();
            plugin.RequestRefresh();
        }

        if (config.ShowCoverBackdrop)
        {
            var backdropPct = config.CoverBackdropOpacity * 100f;
            Field("背景不透明度");
            if (ImGui.SliderFloat("###BackdropOpacity", ref backdropPct, 0f, 100f, "%.0f%%"))
            {
                config.CoverBackdropOpacity = Math.Clamp(backdropPct / 100f, 0f, 1f);
            }

            SaveAfterEdit();
        }
        ImGui.Spacing();
        if (config.ThemeStyle == OverlayThemeStyle.Custom)
        {
            DrawColorPicker3("背景色###CustomBg", config.CustomBackgroundColor, c => config.CustomBackgroundColor = c);
            DrawColorPicker3("主文字###CustomPrimaryText", config.CustomPrimaryTextColor, c => config.CustomPrimaryTextColor = c);
            DrawColorPicker3("副文字###CustomSecondaryText", config.CustomSecondaryTextColor, c => config.CustomSecondaryTextColor = c);
            DrawColorPicker3("强调色###CustomAccent", config.CustomAccentColor, c => config.CustomAccentColor = c);
        }
        else if (ImGui.CollapsingHeader("主题配色###AccentOptions"))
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

        if (ImGui.CollapsingHeader("圆角与边框###CardOptions"))
        {
            var radius = config.CornerRadius;
            Field("圆角");
            if (ImGui.SliderFloat("###CornerRadius", ref radius, 0f, 32f, "%.0f px"))
            {
                config.CornerRadius = Math.Clamp(radius, 0f, 32f);
            }

            SaveAfterEdit();

            var borderPct = config.BorderOpacity * 100f;
            Field("边框可见度");
            if (ImGui.SliderFloat("###BorderOpacity", ref borderPct, 0f, 100f, "%.0f%%"))
            {
                config.BorderOpacity = Math.Clamp(borderPct / 100f, 0f, 1f);
            }

            SaveAfterEdit();
        }

        ImGui.Spacing();
        if (ImGui.Button("恢复默认外观###ResetAppearance"))
        {
            config.ResetAppearanceToDefault();
            ApplySkinChange();
        }
    }

    private void ApplySkinChange()
    {
        plugin.SaveConfig();
        plugin.OverlayWindow.RequestSizeApply();
        plugin.PlaylistWindow.RequestSizeApply();
        plugin.RequestRefresh();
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
}
