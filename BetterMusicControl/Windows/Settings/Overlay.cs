using BetterMusicControl.Core;
using Dalamud.Bindings.ImGui;

namespace BetterMusicControl.Windows;

internal sealed partial class MusicConfigWindow
{
    private static readonly string[] IdleModes = ["滚动歌词", "双排歌词", "迷你黑胶"];
    private static readonly string[] ScrollModes = ["平衡", "舒缓", "紧凑", "手动"];
    private static readonly string[] Directions = ["自动", "向右", "向左"];

    private void DrawWindowTab(Configuration config)
    {
        var mode = config.IdleMode == OverlayIdleMode.MiniVinyl ? 2 : (int)config.LyricMode;
        if (Choice("待机显示", "###IdleMode", mode, IdleModes, out var next))
        {
            config.IdleMode = next == 2 ? OverlayIdleMode.MiniVinyl : OverlayIdleMode.Lyrics;
            if (next != 2) config.LyricMode = (OverlayLyricMode)next;
            plugin.OverlayWindow.OnIdleModeChanged();
            plugin.OverlayWindow.RequestSizeApply();
            plugin.SaveConfig();
        }

        if (next == 0)
        {
            if (Choice("歌词滚速", "###ScrollMode", (int)config.Scroll, ScrollModes, out var speed))
            {
                config.Scroll = (ScrollMode)speed;
                plugin.SaveConfig();
            }

            if (config.Scroll == ScrollMode.Manual)
            {
                var marqueeSpeed = config.MarqueeSpeed;
                Field("滚速");
                if (ImGui.SliderFloat("###MarqueeSpeed", ref marqueeSpeed, 10f, 100f, "%.0f px/s"))
                {
                    config.MarqueeSpeed = Math.Clamp(marqueeSpeed, 10f, 100f);
                }

                SaveAfterEdit();

                var marqueeGap = config.MarqueeGap;
                Field("循环间距");
                if (ImGui.SliderFloat("###MarqueeGap", ref marqueeGap, 12f, 100f, "%.0f px"))
                {
                    config.MarqueeGap = Math.Clamp(marqueeGap, 12f, 100f);
                }

                SaveAfterEdit();
            }
            else
            {
                Hint("长句会分段显示。");
            }
        }
        else if (next == 2)
        {
            if (Choice("展开方向", "###MiniExpandDir", (int)config.MiniExpandDirection, Directions, out var dir))
            {
                config.MiniExpandDirection = (MiniExpandDirection)dir;
                plugin.OverlayWindow.RequestSizeApply();
                plugin.SaveConfig();
            }

            var miniVinylSize = config.MiniVinylSize;
            Field("黑胶大小");
            if (ImGui.SliderInt("###MiniVinylSize", ref miniVinylSize, 48, 240, "%d px"))
            {
                config.MiniVinylSize = Math.Clamp(miniVinylSize, 48, 240);
                plugin.OverlayWindow.RequestSizeApply(prewarmFonts: false);
            }

            SaveAfterEdit();

            var hoverDelay = config.MiniHoverDelayMs;
            Field("悬停延迟");
            if (ImGui.SliderInt("###MiniHoverDelay", ref hoverDelay, 0, 400, "%d ms"))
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

        if (ImGui.GetContentRegionAvail().X >= ImGui.GetFontSize() * 19) ImGui.SameLine();
        var locked = config.OverlayLocked;
        if (ImGui.Checkbox("锁定位置与尺寸###OverlayLocked", ref locked))
        {
            config.OverlayLocked = locked;
            plugin.OverlayWindow.ApplyOptions();
            plugin.SaveConfig();
        }

        if (ImGui.IsItemHovered())
        {
            DrawingPrimitives.SetTooltip(config, "拖动黑胶可移动，拖动右下角可调整大小。锁定后迷你模式保持展开。", useOverlayFontScale: false);
        }

        ImGui.Spacing();
        if (ImGui.CollapsingHeader("悬浮窗尺寸###OverlayBounds"))
        {
            var width = config.WindowWidth;
            Field("悬浮窗宽度");
            if (ImGui.SliderInt("###WindowWidth", ref width, 400, 900))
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
            Field("悬浮窗高度");
            if (ImGui.SliderInt("###WindowHeight", ref height, 110, 220))
            {
                config.WindowHeight = Math.Clamp(height, 110, 220);
                plugin.OverlayWindow.RequestSizeApply(prewarmFonts: false);
            }

            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                plugin.OverlayWindow.RequestFontPrewarm();
                plugin.SaveConfig();
            }
        }

        if (ImGui.CollapsingHeader("歌单窗口###PlaylistSettings"))
        {
            var attachPlaylist = config.PlaylistAttachToOverlay;
            if (ImGui.Checkbox("歌单贴靠主窗###PlaylistAttach", ref attachPlaylist))
            {
                config.PlaylistAttachToOverlay = attachPlaylist;
                plugin.SaveConfig();
            }

            var closeOutside = config.PlaylistCloseOnOutsideClick;
            if (ImGui.Checkbox("点击外部关闭歌单###PlaylistCloseOutside", ref closeOutside))
            {
                config.PlaylistCloseOnOutsideClick = closeOutside;
                if (closeOutside)
                {
                    plugin.PlaylistWindow.ArmOutsideClickGuard();
                }

                plugin.SaveConfig();
            }

            var plWidth = config.PlaylistWindowWidth;
            Field("歌单宽度");
            if (ImGui.SliderInt("###PlaylistWidth", ref plWidth, 220, 720))
            {
                config.PlaylistWindowWidth = Math.Clamp(plWidth, 220, 720);
                plugin.PlaylistWindow.RequestSizeApply();
            }

            SaveAfterEdit();

            var plHeight = config.PlaylistWindowHeight;
            Field("歌单高度");
            if (ImGui.SliderInt("###PlaylistHeight", ref plHeight, 200, 760))
            {
                config.PlaylistWindowHeight = Math.Clamp(plHeight, 200, 760);
                plugin.PlaylistWindow.RequestSizeApply();
            }

            SaveAfterEdit();
        }

        if (ImGui.CollapsingHeader("自动隐藏###AutoHide"))
        {
            var hideCutscene = config.HideInCutscene;
            if (ImGui.Checkbox("过场动画隐藏###HideCutscene", ref hideCutscene))
            {
                config.HideInCutscene = hideCutscene;
                plugin.ApplyUiVisibilityHooks();
                plugin.SaveConfig();
            }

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

            var hideCombat = config.HideInCombat;
            if (ImGui.Checkbox("战斗中隐藏###HideCombat", ref hideCombat))
            {
                config.HideInCombat = hideCombat;
                plugin.SaveConfig();
            }
        }
    }
}
