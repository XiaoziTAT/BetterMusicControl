using BetterMusicControl.Core;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;

namespace BetterMusicControl.Windows;

internal sealed partial class MusicConfigWindow
{
    private void DrawAdvancedTab(Configuration config)
    {
        var refreshMs = config.RefreshIntervalMs;
        Field("刷新间隔");
        if (ImGui.InputInt("###RefreshMs", ref refreshMs, 100, 500))
        {
            config.RefreshIntervalMs = Math.Clamp(refreshMs, 250, 10_000);
            plugin.RequestRefresh();
        }

        SaveAfterEdit();
        Hint("毫秒。数值越小，刷新越频繁，也更占资源。");
        ImGui.Spacing();
        if (ImGui.CollapsingHeader("WinRT 运行库与修复###Dependencies"))
            DrawWinRtDependencySection();

        if (ImGui.CollapsingHeader("开发者诊断###MusicDiagnostics"))
        {
            var snapshot = plugin.Current;
            var summary = DiagnosticSummary.Format(snapshot, plugin.RefreshMicroseconds,
                plugin.LastDrawMicroseconds, plugin.VectorTextCache.CachedCount, plugin.IconAtlas.CachedCount);
            if (ImGui.Button("复制脱敏诊断摘要")) ImGui.SetClipboardText(summary);
            Hint(summary);
            Hint($"当前 ID  {snapshot.SongId}");
            Hint($"原始歌手  {snapshot.OriginalArtist}");
            Hint($"显示歌手  {snapshot.Artist}");
            Hint($"矢量文字  {(config.UseVectorTextRenderer ? "开" : "关")}    矢量图标  {(config.UseVectorIconRenderer ? "开" : "关")}");
            Hint("复制内容不含曲名、ID、歌手、歌词、路径或错误原文。");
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
                Hint($"{statusTag} {item.Name} ({item.LatencyMs} ms) {item.Detail}", statusCol);
                if (ImGui.IsItemHovered())
                {
                    DrawingPrimitives.SetTooltip(plugin.Config, item.Url, useOverlayFontScale: false);
                }
            }
        }
    }

    private void DrawDependencyFileRow(EmbeddedDependencies.DependencyFileStatus file)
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
                ? "未找到路径"
                : "路径\n" + file.VerifiedPath;
            DrawingPrimitives.SetTooltip(plugin.Config, $"{pathLine}\nSHA-256\n{file.ExpectedSha256Hex}", useOverlayFontScale: false);
        }
    }
}
