using BetterMusicControl.Core;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;

namespace BetterMusicControl.Windows;

internal sealed partial class MusicConfigWindow
{
    private void DrawPlayerTab(Configuration config)
    {
        Field("优先播放器");
        using (var combo = ImRaii.Combo("###PreferredPlayer", PlayerOption.GetDisplayName(config.PreferredPlayer)))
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

        var state = plugin.Current;
        if (!string.IsNullOrWhiteSpace(state.Error)) Hint(state.Error, ErrorColor);
        else if (state.HasSession) Hint($"当前曲目  ·  {state.Title}");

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
            Field("启动目标");
            var targetLabel = config.QuickLaunchPlayer == PlayerLauncher.AutoKey
                ? "自动选择" : PlayerLauncher.GetOptionLabel(config.QuickLaunchPlayer);
            using (var combo = ImRaii.Combo("###QuickLaunchPlayer", targetLabel))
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

            var autoStart = config.AutoLaunchPlayerOnStartup;
            if (ImGui.Checkbox("启用插件时自动启动播放器###AutoLaunchOnStartup", ref autoStart))
            {
                config.AutoLaunchPlayerOnStartup = autoStart;
                plugin.SaveConfig();
            }

            var resolved = plugin.ResolveQuickLaunchTarget();
            if (resolved.IsAvailable)
            {
                ImGui.TextColored(AccentGreen, $"可启动  ·  {resolved.DisplayName}");
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(resolved.ExecutablePath ?? resolved.ProtocolUri ?? string.Empty);
            }
            else
                ImGui.TextColored(WarnColor, $"未找到 {resolved.DisplayName}，请指定路径。");

            var custom = string.Equals(config.QuickLaunchPlayer, PlayerLauncher.CustomKey, StringComparison.OrdinalIgnoreCase);
            if (custom || ImGui.CollapsingHeader("启动路径###PlayerPaths"))
            {
                launchEditorShown = true;
                if (custom)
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
                    Field("程序路径");
                    if (ImGui.InputTextWithHint("###QuickLaunchCustomPath", @"填写播放器 .exe 路径", ref customExe, 512))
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
                    Field("启动参数");
                    if (ImGui.InputTextWithHint("###QuickLaunchCustomArgs", "可选，留空即可", ref customArgs, 256))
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
                    Field("自定义路径");
                    if (ImGui.InputTextWithHint(
                            $"###QuickLaunchOverridePath_{resolved.Key}",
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
            }

            if (ImGui.CollapsingHeader("启动测试与预览###LaunchTests"))
            {
                if (ImGui.Button("重新检测###RedetectQuickLaunch"))
                {
                    plugin.InvalidateQuickLaunchCache();
                }

                ImGui.SameLine();
                if (ImGui.Button("预览连接动画###PreviewConnectAnim"))
                {
                    plugin.PreviewConnectionAnimation();
                }

                using var disabled = ImRaii.Disabled(plugin.QuickLaunchInProgress);
                foreach (var item in plugin.ResolveAllQuickLaunchTargets())
                {
                    if (!item.IsAvailable) continue;
                    if (ImGui.Selectable($"启动 {item.DisplayName}###QLBtn_{item.Key}"))
                        _ = plugin.LaunchQuickPlayerAsync(item.Key);
                }
            }
        }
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
}
