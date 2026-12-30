using System.Diagnostics;
using BetterMusicControl.Core;

namespace BetterMusicControl;

internal sealed class PlaybackService(ApplicationHost host) : IPlaybackActions
{
    private long lastRefreshUs;
    public long RefreshMicroseconds => Volatile.Read(ref lastRefreshUs);
    private MediaSnapshot currentSnapshot = MediaSnapshot.Initial;
    private int generation;
    private PlaybackFeedback? playbackFeedback;
    private long trackSwitchResetUntilTick;
    private long trackSwitchOriginSequence;
    private long trackSwitchOriginPosMs;
    private long trackSwitchNonce;
    private VolumeFeedback? volumeFeedback;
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
            var now = Environment.TickCount64;
            var play = Volatile.Read(ref playbackFeedback);
            if (play is not null && play.AppliesTo(snapshot, now))
                snapshot = snapshot with { IsPlaying = play.IsPlaying };

            var volume = Volatile.Read(ref volumeFeedback);
            if (volume is not null)
            {
                if (volume.AppliesTo(snapshot, now))
                    snapshot = snapshot with { VolumePercent = volume.Target };
                else
                    Interlocked.CompareExchange(ref volumeFeedback, null, volume);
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
        var pending = optimistic ? ApplyOptimisticPlaybackState(command) : null;
        if (isTrackSwitch)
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
                    Interlocked.CompareExchange(ref playbackFeedback, null, pending);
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
                Interlocked.CompareExchange(ref playbackFeedback, null, pending);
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
        Interlocked.CompareExchange(ref currentSnapshot, before with { PlaybackMode = next }, before);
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
            Interlocked.CompareExchange(ref currentSnapshot, before with
            {
                Position = clamped,
                PositionSampledAtTick = Environment.TickCount64,
            }, before);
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
        var before = Current;
        var pending = new VolumeFeedback(before.SourceAppUserModelId, target, Environment.TickCount64 + 1800);
        Volatile.Write(ref volumeFeedback, pending);
        if (before.HasSession)
            Interlocked.CompareExchange(ref currentSnapshot, before with { VolumePercent = target, HasVolume = true }, before);

        try
        {
            if (!await client.SetVolumeAsync(target).ConfigureAwait(false))
                RollbackVolume(before, pending, "音量控制失败，未找到可控制的音频会话。");
        }
        catch (Exception exception)
        {
            RollbackVolume(before, pending, "音量控制失败，" + exception.Message);
        }
        host.RequestRefresh();
    }

    private void RollbackVolume(MediaSnapshot before, VolumeFeedback pending, string message)
    {
        var current = Current;
        if (!ReferenceEquals(Interlocked.CompareExchange(ref volumeFeedback, null, pending), pending)
            || !pending.SamePlayer(current) || host.IsDisposed()) return;

        Interlocked.CompareExchange(ref currentSnapshot, current with
        {
            VolumePercent = before.VolumePercent,
            HasVolume = before.HasVolume,
        }, current);
        host.ChatError(message);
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

    internal PlaybackFeedback? ApplyOptimisticPlaybackState(MediaControlKind command)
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
            return null;
        }

        var nowTick = Environment.TickCount64;
        var pending = new PlaybackFeedback(current.PlaybackSequence, target.Value, nowTick + 800);
        Volatile.Write(ref playbackFeedback, pending);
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

            Interlocked.CompareExchange(ref currentSnapshot, current with
            {
                IsPlaying = target.Value,
                Position = position,
                PositionSampledAtTick = nowTick,
            }, current);
        }
        return pending;
    }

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
