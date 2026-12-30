using System.Diagnostics;
using BetterMusicControl.Core;

namespace BetterMusicControl;

internal sealed class PlaybackService(ApplicationHost host) : IPlaybackActions
{
    private long lastRefreshUs;
    public long RefreshMicroseconds => Volatile.Read(ref lastRefreshUs);
    private MediaSnapshot currentSnapshot = MediaSnapshot.Initial;
    private int generation;
    private long playPauseFeedbackUntil;
    private bool playPauseFeedbackValue;
    private long trackSwitchResetUntilTick;
    private long trackSwitchOriginSequence;
    private long trackSwitchOriginPosMs;
    private long trackSwitchNonce;
    private float optimisticVolumePercent = -1f;
    private long optimisticVolumeUntilTick;
    private int volumeFeedbackVersion;
    private readonly TaskCompletionSource firstRefreshCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task FirstRefresh => firstRefreshCompleted.Task;

    public void Stop()
    {
        Interlocked.Increment(ref generation);
        firstRefreshCompleted.TrySetResult();
    }

    public MediaSnapshot Current => Volatile.Read(ref currentSnapshot);
    public long TrackSwitchNonce => Volatile.Read(ref trackSwitchNonce);

    public bool IsTrackSwitchResetActive(MediaSnapshot state)
    {
        var until = Volatile.Read(ref trackSwitchResetUntilTick);
        if (until <= 0)
        {
            return false;
        }

        if (Environment.TickCount64 >= until)
        {
            Volatile.Write(ref trackSwitchResetUntilTick, 0L);
            return false;
        }

        var originKey = Volatile.Read(ref trackSwitchOriginSequence);
        return state.HasSession
            && state.PlaybackSequence == originKey;
    }

    private static string NextPlaybackMode(string mode) => mode switch
    {
        "cycle" => "single",
        "single" => "random",
        "random" => "order",
        _ => "cycle",
    };

    internal Task RefreshOnceAsync(CancellationToken token)
    {
        var options = new MediaRefreshOptions(
            host.GetConfig().PreferredPlayer,
            ThemeOptions.Cover,
            ShowAlbumArt: true,
            ShowCoverBackdrop: host.GetConfig().ShowCoverBackdrop);
        return RefreshCoreAsync(options, token, Volatile.Read(ref generation));
    }

    private async Task RefreshCoreAsync(MediaRefreshOptions options, CancellationToken token, int expectedGeneration)
    {
        try
        {
            var client = host.GetBackend();
            if (client is null || host.IsDisposed())
            {
                firstRefreshCompleted.TrySetResult();
                return;
            }

            var start = Stopwatch.GetTimestamp();
            var snapshot = await client.RefreshAsync(options, token).ConfigureAwait(false);
            Volatile.Write(ref lastRefreshUs, (long)Stopwatch.GetElapsedTime(start).TotalMicroseconds);
            token.ThrowIfCancellationRequested();
            if (host.IsDisposed() || expectedGeneration != Volatile.Read(ref generation)) return;
            if (Environment.TickCount64 < Volatile.Read(ref playPauseFeedbackUntil))
            {
                snapshot = snapshot with { IsPlaying = Volatile.Read(ref playPauseFeedbackValue) };
            }

            var optimisticVolume = Volatile.Read(ref optimisticVolumePercent);
            if (optimisticVolume >= 0f && Environment.TickCount64 < Volatile.Read(ref optimisticVolumeUntilTick) && snapshot.HasVolume)
            {
                if (MathF.Abs(snapshot.VolumePercent - optimisticVolume) <= 1.0f)
                {
                    Volatile.Write(ref optimisticVolumePercent, -1f);
                }
                else
                {
                    snapshot = snapshot with { VolumePercent = optimisticVolume, HasVolume = true };
                }
            }
            else if (optimisticVolume >= 0f)
            {
                Volatile.Write(ref optimisticVolumePercent, -1f);
            }
            var resetUntil = Volatile.Read(ref trackSwitchResetUntilTick);
            if (resetUntil > 0)
            {
                var originKey = Volatile.Read(ref trackSwitchOriginSequence);
                var freshKey = snapshot.PlaybackSequence;
                var originPosMs = Volatile.Read(ref trackSwitchOriginPosMs);
                var restartedSameTrack = freshKey == originKey
                    && originPosMs >= 1500
                    && snapshot.Position.TotalMilliseconds < 1500;
                if (!snapshot.HasSession
                    || freshKey != originKey
                    || restartedSameTrack
                    || Environment.TickCount64 >= resetUntil)
                {
                    Volatile.Write(ref trackSwitchResetUntilTick, 0L);
                }
            }

            if (!token.IsCancellationRequested && expectedGeneration == Volatile.Read(ref generation))
            {
                Volatile.Write(ref currentSnapshot, snapshot);
            }

            firstRefreshCompleted.TrySetResult();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            firstRefreshCompleted.TrySetResult();
            throw;
        }
        catch (Exception exception)
        {
            firstRefreshCompleted.TrySetResult();
            host.Log.Warning(exception, "Media refresh failed");
            if (expectedGeneration != Volatile.Read(ref generation))
            {
                return;
            }

            Volatile.Write(ref currentSnapshot, Volatile.Read(ref currentSnapshot) with
            {
                Error = "刷新失败: " + exception.Message,
            });
        }
    }

    public async Task ExecuteMediaCommandAsync(MediaControlKind command)
    {
        var client = host.GetBackend();
        if (client is null || host.IsDisposed())
        {
            return;
        }

        var optimistic = command is MediaControlKind.PlayPause or MediaControlKind.Play or MediaControlKind.Pause;
        var isTrackSwitch = command is MediaControlKind.Next or MediaControlKind.Previous;
        if (optimistic)
        {
            ApplyOptimisticPlaybackState(command);
        }
        else if (isTrackSwitch)
        {
            BeginOptimisticTrackSwitch();
        }

        try
        {
            if (await client.ControlAsync(command))
            {
                host.RequestRefresh();
            }
            else
            {
                if (optimistic)
                {
                    ClearOptimisticPlaybackState();
                    host.RequestRefresh();
                }
                else if (isTrackSwitch)
                {
                    CancelOptimisticTrackSwitch();
                }

                host.ChatError("更好的音乐控制界面: 当前播放器未接受该媒体控制命令。");
            }
        }
        catch (Exception exception)
        {
            if (optimistic)
            {
                ClearOptimisticPlaybackState();
                host.RequestRefresh();
            }
            else if (isTrackSwitch)
            {
                CancelOptimisticTrackSwitch();
            }

            host.ChatError("更好的音乐控制界面命令失败: " + exception.Message);
        }
    }

    public async Task CyclePlaybackModeAsync()
    {
        var client = host.GetBackend();
        if (client is null || host.IsDisposed())
        {
            return;
        }

        var before = Volatile.Read(ref currentSnapshot);
        if (!before.HasSession || string.IsNullOrEmpty(before.PlaybackMode))
        {
            return;
        }

        var next = NextPlaybackMode(before.PlaybackMode);
        Volatile.Write(ref currentSnapshot, before with { PlaybackMode = next });
        try
        {
            if (await client.SetPlaybackModeAsync(next))
            {
                host.RequestRefresh();
                return;
            }

            var current = Volatile.Read(ref currentSnapshot);
            if (current.PlaybackSequence == before.PlaybackSequence && string.Equals(current.PlaybackMode, next, StringComparison.Ordinal))
            {
                Interlocked.CompareExchange(ref currentSnapshot, current with { PlaybackMode = before.PlaybackMode }, current);
            }

            host.ChatError("更好的音乐控制界面: 当前播放器未接受播放模式切换。");
        }
        catch (Exception exception)
        {
            var current = Volatile.Read(ref currentSnapshot);
            if (current.PlaybackSequence == before.PlaybackSequence && string.Equals(current.PlaybackMode, next, StringComparison.Ordinal))
            {
                Interlocked.CompareExchange(ref currentSnapshot, current with { PlaybackMode = before.PlaybackMode }, current);
            }

            host.ChatError("更好的音乐控制界面切换播放模式失败: " + exception.Message);
        }
    }

    public async Task SeekToAsync(TimeSpan position)
    {
        var client = host.GetBackend();
        if (client is null || host.IsDisposed())
        {
            return;
        }

        CancelOptimisticTrackSwitch();
        var before = Volatile.Read(ref currentSnapshot);
        var clamped = before.Duration > TimeSpan.Zero
            ? TimeSpan.FromTicks(Math.Clamp(position.Ticks, 0, before.Duration.Ticks))
            : position < TimeSpan.Zero
                ? TimeSpan.Zero
                : position;
        if (before.HasSession && before.Duration > TimeSpan.Zero)
        {
            Volatile.Write(ref currentSnapshot, before with
            {
                Position = clamped,
                PositionSampledAtTick = Environment.TickCount64,
            });
        }

        try
        {
            if (await client.SeekAsync(clamped).ConfigureAwait(false))
            {
                host.RequestRefresh();
            }
            else
            {
                host.RequestRefresh();
                host.ChatError("更好的音乐控制界面: 当前播放器不支持进度跳转。");
            }
        }
        catch (Exception exception)
        {
            host.RequestRefresh();
            host.ChatError("更好的音乐控制界面跳转失败: " + exception.Message);
        }
    }

    public async Task SetVolumeAsync(float volumePercent)
    {
        var client = host.GetBackend();
        if (client is null || host.IsDisposed())
        {
            return;
        }

        var target = Math.Clamp(volumePercent, 0f, 100f);
        var requestVersion = Interlocked.Increment(ref volumeFeedbackVersion);
        var before = Volatile.Read(ref currentSnapshot);
        Volatile.Write(ref optimisticVolumeUntilTick, Environment.TickCount64 + 1800);
        Volatile.Write(ref optimisticVolumePercent, target);
        if (before.HasSession)
        {
            Volatile.Write(ref currentSnapshot, before with { VolumePercent = target, HasVolume = true });
        }

        try
        {
            if (await client.SetVolumeAsync(target).ConfigureAwait(false))
            {
                host.RequestRefresh();
            }
            else
            {
                if (requestVersion == Volatile.Read(ref volumeFeedbackVersion))
                {
                    Volatile.Write(ref optimisticVolumePercent, -1f);
                    var current = Current;
                    if (current.SourceAppUserModelId == before.SourceAppUserModelId)
                        Interlocked.CompareExchange(ref currentSnapshot, current with
                        {
                            VolumePercent = before.VolumePercent,
                            HasVolume = before.HasVolume,
                        }, current);
                    host.ChatError("音量控制失败：未找到可控制的音频会话。");
                }

                host.RequestRefresh();
            }
        }
        catch (Exception exception)
        {
            if (requestVersion == Volatile.Read(ref volumeFeedbackVersion))
            {
                Volatile.Write(ref optimisticVolumePercent, -1f);
                Volatile.Write(ref currentSnapshot, Volatile.Read(ref currentSnapshot) with
                {
                    VolumePercent = before.VolumePercent,
                    HasVolume = before.HasVolume,
                });
                host.ChatError("音量控制失败：" + exception.Message);
            }

            host.RequestRefresh();
        }
    }
    public async Task SetMutedAsync(bool muted)
    {
        var client = host.GetBackend();
        if (client is null || host.IsDisposed())
        {
            return;
        }

        try
        {
            if (await client.SetMutedAsync(muted))
            {
                host.RequestRefresh();
            }
            else
            {
                host.ChatError("更好的音乐控制界面: 未找到可静音的播放器音频会话。");
            }
        }
        catch (Exception exception)
        {
            host.ChatError("更好的音乐控制界面静音切换失败: " + exception.Message);
        }
    }

    internal void ApplyOptimisticPlaybackState(MediaControlKind command)
    {
        var current = Volatile.Read(ref currentSnapshot);
        bool? target = command switch
        {
            MediaControlKind.PlayPause => !current.IsPlaying,
            MediaControlKind.Play => true,
            MediaControlKind.Pause => false,
            _ => null,
        };
        if (target is null)
        {
            return;
        }

        var nowTick = Environment.TickCount64;
        Volatile.Write(ref playPauseFeedbackValue, target.Value);
        Volatile.Write(ref playPauseFeedbackUntil, nowTick + 800);
        if (current.IsPlaying != target.Value)
        {
            var position = current.Position;
            if (current.IsPlaying && !target.Value && current.PositionSampledAtTick > 0 && current.Duration > TimeSpan.Zero)
            {
                // Freeze position at its smoothly advanced point so clicking Pause does not snap backward.
                var elapsedMs = Math.Clamp(nowTick - current.PositionSampledAtTick, 0L, host.GetConfig().RefreshIntervalMs + 1500L);
                var advanced = position + TimeSpan.FromMilliseconds(elapsedMs);
                position = advanced > current.Duration ? current.Duration : advanced;
            }

            Volatile.Write(ref currentSnapshot, current with
            {
                IsPlaying = target.Value,
                Position = position,
                PositionSampledAtTick = nowTick,
            });
        }
    }

    private void ClearOptimisticPlaybackState() =>
        Volatile.Write(ref playPauseFeedbackUntil, 0L);



    internal void BeginOptimisticTrackSwitch()
    {
        var current = Volatile.Read(ref currentSnapshot);
        if (!current.HasSession)
        {
            return;
        }

        Volatile.Write(ref trackSwitchOriginSequence, current.PlaybackSequence);
        Volatile.Write(ref trackSwitchOriginPosMs, (long)Math.Max(0.0, current.Position.TotalMilliseconds));
        Volatile.Write(ref trackSwitchResetUntilTick, Environment.TickCount64 + 2200L);
        Interlocked.Increment(ref trackSwitchNonce);
    }

    internal void CancelOptimisticTrackSwitch() =>
        Volatile.Write(ref trackSwitchResetUntilTick, 0L);
}
