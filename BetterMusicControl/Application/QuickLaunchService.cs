using BetterMusicControl.Core;

namespace BetterMusicControl;

internal sealed class QuickLaunchService(ApplicationHost host, PlaybackService playback) : IDisposable
{
    private readonly CancellationTokenSource quickLaunchCts = new();

    private int quickLaunchInProgress;
    private string quickLaunchStatus = string.Empty;
    private long quickLaunchStatusUntilTick;

    public bool QuickLaunchInProgress => Volatile.Read(ref quickLaunchInProgress) != 0;
    public string QuickLaunchStatus =>
        Environment.TickCount64 < Volatile.Read(ref quickLaunchStatusUntilTick)
            ? Volatile.Read(ref quickLaunchStatus)
            : string.Empty;

    internal CancellationToken GetSafeQuickLaunchToken()
    {
        if (host.IsDisposed())
        {
            return new CancellationToken(canceled: true);
        }

        try
        {
            return quickLaunchCts.Token;
        }
        catch (ObjectDisposedException)
        {
            return new CancellationToken(canceled: true);
        }
    }

    internal ResolvedLaunchTarget ResolveQuickLaunchTarget(string? overrideKey = null) =>
        PlayerLauncher.ResolveTarget(host.GetConfig(), overrideKey);

    internal IReadOnlyList<ResolvedLaunchTarget> ResolveAllQuickLaunchTargets() =>
        PlayerLauncher.ResolveAllTargets(host.GetConfig());

    public void InvalidateQuickLaunchCache() => PlayerLauncher.InvalidateCache();

    public async Task<bool> LaunchQuickPlayerAsync(string? overrideTargetKey = null, bool isStartupAutoLaunch = false)
    {
        if (host.IsDisposed() || !host.GetConfig().QuickLaunchEnabled)
        {
            return false;
        }

        if (Interlocked.CompareExchange(ref quickLaunchInProgress, 1, 0) != 0)
        {
            return false;
        }

        var token = GetSafeQuickLaunchToken();
        try
        {
            var resolved = PlayerLauncher.ResolveTarget(host.GetConfig(), overrideTargetKey);
            Volatile.Write(ref quickLaunchStatus, $"正在启动 {resolved.DisplayName}…");
            Volatile.Write(ref quickLaunchStatusUntilTick, Environment.TickCount64 + 14_000);

            var result = await PlayerLauncher.LaunchInBackgroundAsync(
                host.GetConfig(),
                overrideTargetKey,
                logInfo: msg => host.Log.Information(msg),
                logWarn: msg => host.Log.Warning(msg),
                onRefreshHint: host.RequestRefresh,
                cancellationToken: token).ConfigureAwait(false);

            if (!result.Success)
            {
                Volatile.Write(ref quickLaunchStatusUntilTick, 0L);
                host.ChatError("BetterMusicControl: " + result.Message);
                return false;
            }

            var launchedDisplayName = result.TargetDisplayName ?? resolved.DisplayName;
            Volatile.Write(ref quickLaunchStatus, $"正在连接 {launchedDisplayName}…");
            Volatile.Write(ref quickLaunchStatusUntilTick, Environment.TickCount64 + 17_000);

            if (isStartupAutoLaunch)
            {
                host.Chat($"BetterMusicControl: 未检测到运行中的音乐播放器，已在后台自动启动 {launchedDisplayName}。");
            }
            else
            {
                host.Chat("BetterMusicControl: " + result.Message);
            }

            // Wait for the launched player to publish its SMTC or native session while pulsing refreshes.
            // For KuGou, cold launch restores the last track paused without registering Windows SMTC
            // until playback begins; automatically send Play once KuGou's UI finishes initializing so
            // it immediately begins playing and binds SMTC + kgplayer.dll cleanly.
            var targetKey = result.TargetKey ?? resolved.Key;
            var targetProcessName = result.TargetProcessName ?? resolved.ProcessName;
            var isKugouTarget = string.Equals(targetKey, "kugou", StringComparison.OrdinalIgnoreCase)
                || string.Equals(targetProcessName, "KuGou", StringComparison.OrdinalIgnoreCase);
            var autoPlayAttempts = 0;
            long nextAutoPlayTick = 0;
            var waitUntil = Environment.TickCount64 + 16_000;
            while (!host.IsDisposed() && !token.IsCancellationRequested && Environment.TickCount64 < waitUntil)
            {
                var snap = playback.Current;
                if (snap.HasSession)
                {
                    if (!isKugouTarget || snap.IsPlaying || autoPlayAttempts >= 3)
                    {
                        break;
                    }

                    var nowTick = Environment.TickCount64;
                    if (nextAutoPlayTick == 0)
                    {
                        // Give KuGou's freshly opened kugou_ui ~1.2s to finish binding its footer bar.
                        nextAutoPlayTick = nowTick + 1_200;
                        Volatile.Write(ref quickLaunchStatus, "酷狗已启动，正在自动开始播放…");
                        Volatile.Write(ref quickLaunchStatusUntilTick, nowTick + 10_000);
                    }
                    else if (nowTick >= nextAutoPlayTick)
                    {
                        autoPlayAttempts++;
                        try
                        {
                            var client = host.GetBackend();
                            if (client is not null && !host.IsDisposed() && await client.ControlAsync(MediaControlKind.Play).ConfigureAwait(false))
                            {
                                host.RequestRefresh();
                                await Task.Delay(1_400, token).ConfigureAwait(false);
                                host.RequestRefresh();
                                await Task.Delay(500, token).ConfigureAwait(false);
                                if (playback.Current.IsPlaying)
                                {
                                    break;
                                }
                            }
                        }
                        catch
                        {
                        }

                        nextAutoPlayTick = Environment.TickCount64 + 1_500;
                        continue;
                    }
                }

                await Task.Delay(400, token).ConfigureAwait(false);
                host.RequestRefresh();
            }

            Volatile.Write(ref quickLaunchStatusUntilTick, 0L);
            return true;
        }
        catch (OperationCanceledException)
        {
            Volatile.Write(ref quickLaunchStatusUntilTick, 0L);
            return false;
        }
        catch (Exception ex)
        {
            Volatile.Write(ref quickLaunchStatusUntilTick, 0L);
            host.Log.Warning(ex, "Quick launch player failed");
            host.ChatError("BetterMusicControl: 启动播放器失败 — " + ex.Message);
            return false;
        }
        finally
        {
            Volatile.Write(ref quickLaunchInProgress, 0);
        }
    }

    internal async Task RunStartupAutoLaunchCheckAsync(CancellationToken token)
    {
        try
        {
            // Wait for the initial SMTC poll so we never launch a duplicate player
            // when a Windows media session is already active at plugin startup.
            await Task.WhenAny(playback.FirstRefresh, Task.Delay(2_200, token)).ConfigureAwait(false);
            await Task.Delay(250, token).ConfigureAwait(false);

            if (host.IsDisposed()
                || token.IsCancellationRequested
                || !host.GetConfig().QuickLaunchEnabled
                || !host.GetConfig().AutoLaunchPlayerOnStartup)
            {
                return;
            }

            if (playback.Current.HasSession)
            {
                host.Log.Information("[QuickLaunch] Startup auto-launch skipped: active media session already detected.");
                return;
            }

            if (PlayerLauncher.IsAnyKnownPlayerRunning(host.GetConfig()))
            {
                host.Log.Information("[QuickLaunch] Startup auto-launch skipped: music player process already running.");
                return;
            }

            await LaunchQuickPlayerAsync(overrideTargetKey: null, isStartupAutoLaunch: true).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            host.Log.Warning(ex, "[QuickLaunch] Startup auto-launch check failed");
        }
    }

    public void Dispose()
    {
        try { quickLaunchCts.Cancel(); }
        finally { quickLaunchCts.Dispose(); }
    }
}
