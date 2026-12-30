using static BetterMusicControl.Services.QueuePlanning;
using System.Diagnostics;
using BetterMusicControl.Core;
using static BetterMusicControl.Core.PlayerSources;
using Windows.Media;
using Windows.Media.Control;

namespace BetterMusicControl.Services;

internal sealed class MediaTransport(SessionState state, PlaybackTimeline playbackTimeline,
    NetEaseCdpBridge cdpBridge, NetEaseQueueReader queueReader, QqMusicNativeAdapter qqMusicNative,
    KugouMusicNativeAdapter kugouNative, CancellationToken lifetime)
{
    private long timelineStartTicks;
    private long timelineEndTicks;
    private long timelineMinSeekTicks;
    private long timelineMaxSeekTicks;
    public void SetRange(GlobalSystemMediaTransportControlsSessionTimelineProperties timeline,
        TimelineProjection timelineProjection, TimelineProjection effectiveTimeline)
    {
        timelineStartTicks = timelineProjection.HasSeekableDuration ? timeline.StartTime.Ticks : 0;
        var effectiveDurationTicks = Math.Max(0, effectiveTimeline.Duration.Ticks);
        timelineEndTicks = effectiveDurationTicks > 0
            ? timelineStartTicks <= long.MaxValue - effectiveDurationTicks
                ? timelineStartTicks + effectiveDurationTicks
                : long.MaxValue
            : timeline.EndTime.Ticks;
        timelineMinSeekTicks = timeline.MinSeekTime.Ticks;
        timelineMaxSeekTicks = timeline.MaxSeekTime.Ticks;
    }

    public void SetNativeRange(TimeSpan duration)
    {
        timelineStartTicks = 0;
        timelineEndTicks = Math.Max(0L, duration.Ticks);
        timelineMinSeekTicks = 0;
        timelineMaxSeekTicks = timelineEndTicks;
    }

    public PlaybackModeFeedback ModeFeedback { get; } = new();

    private void ConfirmMode(string sourceId, string mode, int durationMs)
    {
        var current = Volatile.Read(ref state.Snapshot);
        if (!string.Equals(sourceId, current.SourceAppUserModelId, StringComparison.OrdinalIgnoreCase)) return;
        ModeFeedback.Set(sourceId, mode, Environment.TickCount64 + durationMs);
        Interlocked.CompareExchange(ref state.Snapshot, current with { PlaybackMode = mode }, current);
    }

    public async Task<bool> SetModeAsync(string mode, GlobalSystemMediaTransportControlsSession? session)
    {
        var normalized = (mode ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized is not ("cycle" or "single" or "random" or "order"))
        {
            return false;
        }

        var selected = session;
        var sourceId = selected?.SourceAppUserModelId ?? Volatile.Read(ref state.Snapshot).SourceAppUserModelId;
        if (selected is null && !IsKugouSource(sourceId) && !IsNetEaseSource(sourceId))
        {
            return false;
        }

        if (IsNetEaseSource(sourceId))
        {
            var modeOk = await cdpBridge.TrySetPlaybackModeAsync(normalized, lifetime).ConfigureAwait(true)
                || NetEaseSeekBridge.TrySetPlaybackMode(normalized);
            if (!modeOk)
            {
                return false;
            }

            ConfirmMode(sourceId, normalized, 1800);
            return true;
        }

        if (selected is not null && IsQqMusicSource(sourceId))
        {
            var ok = await Task.Run(() => qqMusicNative.TrySetPlaybackMode(normalized)).ConfigureAwait(true);
            if (!ok)
            {
                return false;
            }

            ConfirmMode(sourceId, normalized, 1800);
            return true;
        }

        if (IsKugouSource(sourceId))
        {
            var ok = await Task.Run(() => kugouNative.TrySetPlaybackMode(normalized)).ConfigureAwait(true);
            if (!ok)
            {
                return false;
            }

            ConfirmMode(sourceId, normalized, 1800);
            return true;
        }

        if (selected is null)
        {
            return false;
        }

        // Standard Windows SMTC repeat/shuffle control (QQ Music, Spotify, etc.).
        var accepted = await TrySetSmtcPlaybackModeAsync(selected, normalized);
        if (!accepted)
        {
            return false;
        }

        ConfirmMode(sourceId, normalized, 1500);
        return true;
    }

    private static async Task<bool> TrySetSmtcPlaybackModeAsync(
        GlobalSystemMediaTransportControlsSession selected,
        string mode)
    {
        var controls = selected.GetPlaybackInfo().Controls;
        var canRepeat = controls.IsRepeatEnabled;
        var canShuffle = controls.IsShuffleEnabled;

        switch (mode)
        {
            case "random":
            {
                var ok = await selected.TryChangeShuffleActiveAsync(true);
                if (!ok && canRepeat)
                {
                    // Player does not support shuffle; fall through to list repeat.
                    ok = await selected.TryChangeAutoRepeatModeAsync(MediaPlaybackAutoRepeatMode.List);
                }

                return ok;
            }

            case "single":
            {
                if (canShuffle)
                {
                    _ = await selected.TryChangeShuffleActiveAsync(false);
                }

                return await selected.TryChangeAutoRepeatModeAsync(MediaPlaybackAutoRepeatMode.Track);
            }

            case "order":
            {
                var shuffleOff = !canShuffle || await selected.TryChangeShuffleActiveAsync(false);
                var repeatOff = await selected.TryChangeAutoRepeatModeAsync(MediaPlaybackAutoRepeatMode.None);
                return repeatOff || (canShuffle && shuffleOff);
            }

            default: // "cycle"
            {
                if (canShuffle)
                {
                    _ = await selected.TryChangeShuffleActiveAsync(false);
                }

                return await selected.TryChangeAutoRepeatModeAsync(MediaPlaybackAutoRepeatMode.List);
            }
        }
    }

    internal static string ResolveSmtcPlaybackMode(GlobalSystemMediaTransportControlsSessionPlaybackInfo playback)
    {
        if (playback.IsShuffleActive == true)
        {
            return "random";
        }

        return playback.AutoRepeatMode switch
        {
            MediaPlaybackAutoRepeatMode.Track => "single",
            MediaPlaybackAutoRepeatMode.None => "order",
            MediaPlaybackAutoRepeatMode.List => "cycle",
            _ => "cycle",
        };
    }

    public async Task<bool> SeekAsync(TimeSpan relativePosition, GlobalSystemMediaTransportControlsSession? session)
    {
        var currentSnap = Volatile.Read(ref state.Snapshot);
        var sourceId = session?.SourceAppUserModelId ?? currentSnap.SourceAppUserModelId;
        if ((session is null && !(currentSnap.HasSession && IsKugouSource(sourceId)))
            || timelineEndTicks <= timelineStartTicks)
        {
            return false;
        }

        if (!TryGetTimelineDurationTicks(out var durationTicks))
        {
            return false;
        }

        var targetTicks = Math.Clamp(relativePosition.Ticks, 0, durationTicks);
        var target = TimeSpan.FromTicks(targetTicks);

        if (session is not null && IsQqMusicSource(sourceId))
        {
            var durationSpan = TimeSpan.FromTicks(durationTicks);
            var ok = await Task.Run(() => qqMusicNative.TrySeek(target, durationSpan)).ConfigureAwait(true);
            if (!ok)
            {
                return false;
            }

            var isPlayingNow = session.GetPlaybackInfo().PlaybackStatus
                == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            var nowTicks = playbackTimeline.RecordMutation(
                target,
                isPlayingNow,
                holdDurationMs: 1500,
                recordOverlaySeekUptime: true);
            Volatile.Write(ref state.Snapshot, Volatile.Read(ref state.Snapshot) with
            {
                Position = target,
                PositionSampledAtTick = nowTicks,
            });
            return true;
        }

        if (IsKugouSource(sourceId))
        {
            var durationSpan = TimeSpan.FromTicks(durationTicks);
            var ok = await Task.Run(() => kugouNative.TrySeek(target, durationSpan)).ConfigureAwait(true);
            if (!ok)
            {
                return false;
            }

            var isPlayingNow = session is not null
                ? session.GetPlaybackInfo().PlaybackStatus
                    == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing
                : currentSnap.IsPlaying;
            var nowTicks = playbackTimeline.RecordMutation(
                target,
                isPlayingNow,
                holdDurationMs: 1500,
                recordOverlaySeekUptime: true);
            Volatile.Write(ref state.Snapshot, Volatile.Read(ref state.Snapshot) with
            {
                Position = target,
                PositionSampledAtTick = nowTicks,
            });
            return true;
        }

        if (session is null)
        {
            return false;
        }

        // NetEase can return true from SMTC's TryChangePlaybackPositionAsync
        // while silently ignoring the request (its timeline is often all
        // zero). Prefer native CDP seek when available; fall back to the
        // orpheus:// protocol otherwise.
        if (IsNetEaseSource(session.SourceAppUserModelId))
        {
            var seekOk = await cdpBridge.TrySeekAsync(target, lifetime).ConfigureAwait(true)
                || NetEaseSeekBridge.TrySeek(target);
            if (seekOk)
            {
                var isPlayingNow = session.GetPlaybackInfo().PlaybackStatus
                    == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                var nowTicks = playbackTimeline.RecordMutation(
                    target,
                    isPlayingNow,
                    holdDurationMs: 1500,
                    recordOverlaySeekUptime: true);
                Volatile.Write(ref state.Snapshot, Volatile.Read(ref state.Snapshot) with
                {
                    Position = target,
                    PositionSampledAtTick = nowTicks,
                });
                return true;
            }

            // Never fall back to NetEase's dummy SMTC seek handler when
            // IsPlaybackPositionEnabled is false: it returns true without
            // moving audio and would permanently desync localPosition.
            if (!session.GetPlaybackInfo().Controls.IsPlaybackPositionEnabled)
            {
                return false;
            }
        }

        if (!MediaTimeline.TryResolveSeekPosition(
                TimeSpan.FromTicks(timelineStartTicks),
                TimeSpan.FromTicks(timelineEndTicks),
                relativePosition,
                out var absoluteTicks))
        {
            return false;
        }

        if (timelineMaxSeekTicks > timelineMinSeekTicks)
        {
            absoluteTicks = Math.Clamp(absoluteTicks, timelineMinSeekTicks, timelineMaxSeekTicks);
        }

        var effectiveTarget = TimeSpan.FromTicks(Math.Clamp(absoluteTicks - timelineStartTicks, 0L, durationTicks));
        var accepted = await session.TryChangePlaybackPositionAsync(absoluteTicks);
        if (accepted)
        {
            var isPlayingNow = session.GetPlaybackInfo().PlaybackStatus
                == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            var nowTicks = playbackTimeline.RecordMutation(
                effectiveTarget,
                isPlayingNow,
                holdDurationMs: 1500,
                recordOverlaySeekUptime: false);
            Volatile.Write(ref state.Snapshot, Volatile.Read(ref state.Snapshot) with
            {
                Position = effectiveTarget,
                PositionSampledAtTick = nowTicks,
            });
        }

        return accepted;
    }

    private bool TryGetTimelineDurationTicks(out long durationTicks)
    {
        var delta = (Int128)timelineEndTicks - timelineStartTicks;
        if (delta <= 0)
        {
            durationTicks = 0;
            return false;
        }

        durationTicks = delta > long.MaxValue ? long.MaxValue : (long)delta;
        return true;
    }
    public async Task<bool> ControlAsync(MediaControlKind command, GlobalSystemMediaTransportControlsSession? session)
    {
        if (session is null)
        {
            var currentSnap = Volatile.Read(ref state.Snapshot);
            if (!currentSnap.HasSession)
            {
                return false;
            }

            if (IsNetEaseSource(currentSnap.SourceAppUserModelId))
            {
                if (command == MediaControlKind.Pause)
                {
                    return true;
                }

                if (command is MediaControlKind.Play or MediaControlKind.PlayPause)
                {
                    if (await cdpBridge.TryResumeAsync(lifetime).ConfigureAwait(true))
                    {
                        return true;
                    }

                    var queue = queueReader.TryRead(null, null);
                    if (queue is { Items.Count: > 0 })
                    {
                        var firstId = queue.Items[Math.Clamp(queue.CurrentIndex, 0, queue.Items.Count - 1)].Id;
                        if (await cdpBridge.TryPlayTrackInCurrentListAsync(firstId, lifetime).ConfigureAwait(true)
                            == NetEaseCdpPlayResult.Succeeded)
                        {
                            return true;
                        }

                        return NetEaseSeekBridge.TryResume() || NetEaseSeekBridge.TryPlaySong(firstId);
                    }

                    return NetEaseSeekBridge.TryResume();
                }

                if (command is MediaControlKind.Next or MediaControlKind.Previous)
                {
                    var isNext = command == MediaControlKind.Next;
                    if (await cdpBridge.TryStepTrackAsync(isNext, lifetime).ConfigureAwait(true))
                    {
                        return true;
                    }

                    var queue = queueReader.TryRead(null, null);
                    if (queue is { Items.Count: > 0 })
                    {
                        var curIdx = queue.CurrentIndex >= 0 && queue.CurrentIndex < queue.Items.Count
                            ? queue.CurrentIndex
                            : 0;
                        var nextIdx = (curIdx + (isNext ? 1 : -1) + queue.Items.Count) % queue.Items.Count;
                        return NetEaseSeekBridge.TryPlaySong(queue.Items[nextIdx].Id);
                    }
                }

                return false;
            }

            if (!IsKugouSource(currentSnap.SourceAppUserModelId))
            {
                return false;
            }

            if ((command == MediaControlKind.Play && currentSnap.IsPlaying)
                || (command == MediaControlKind.Pause && !currentSnap.IsPlaying))
            {
                return true;
            }

            if (kugouNative.TryGetValidatedProcessId(out var nativeKugouPid)
                && KugouNativeWindow.TryControl(nativeKugouPid, command))
            {
                if (command is MediaControlKind.PlayPause or MediaControlKind.Play or MediaControlKind.Pause)
                {
                    var nextPlaying = command switch
                    {
                        MediaControlKind.Play => true,
                        MediaControlKind.Pause => false,
                        _ => !currentSnap.IsPlaying,
                    };
                    playbackTimeline.SetPlaying(nextPlaying);
                }

                return true;
            }

            return false;
        }

        var playback = session.GetPlaybackInfo();
        var controls = playback.Controls;
        var isPlaying = playback.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

        // QQ Music and KuGou expose a native foreground/background transport
        // window even where SMTC callbacks report enabled capabilities but
        // return false. Address the command to the player's own window rather
        // than sending synthetic keyboard input.
        if ((command == MediaControlKind.Play && isPlaying)
            || (command == MediaControlKind.Pause && !isPlaying))
        {
            if (IsQqMusicSource(session.SourceAppUserModelId)
                || IsKugouSource(session.SourceAppUserModelId))
            {
                return true;
            }
        }

        if (IsQqMusicSource(session.SourceAppUserModelId))
        {
            if (qqMusicNative.TryGetValidatedProcessId(out var qqPid)
                && QqMusicWindow.TryControl(qqPid, command))
            {
                return true;
            }
        }
        else if (IsKugouSource(session.SourceAppUserModelId))
        {
            if (kugouNative.TryGetValidatedProcessId(out var kugouPid)
                && KugouNativeWindow.TryControl(kugouPid, command))
            {
                return true;
            }
        }

        switch (command)
        {
            case MediaControlKind.PlayPause:
                return await TogglePlayPauseAsync(session, isPlaying, controls);

            case MediaControlKind.Play:
                if (isPlaying)
                {
                    return true;
                }

                if (controls.IsPlayEnabled && await session.TryPlayAsync())
                {
                    return true;
                }

                return controls.IsPlayPauseToggleEnabled && await session.TryTogglePlayPauseAsync();

            case MediaControlKind.Pause:
                if (!isPlaying)
                {
                    return true;
                }

                if (controls.IsPauseEnabled && await session.TryPauseAsync())
                {
                    return true;
                }

                return controls.IsPlayPauseToggleEnabled && await session.TryTogglePlayPauseAsync();

            case MediaControlKind.Next:
                return controls.IsNextEnabled && await session.TrySkipNextAsync();

            case MediaControlKind.Previous:
                return controls.IsPreviousEnabled && await session.TrySkipPreviousAsync();

            default:
                return false;
        }
    }
    private static async Task<bool> TogglePlayPauseAsync(
        GlobalSystemMediaTransportControlsSession session,
        bool isPlaying,
        GlobalSystemMediaTransportControlsSessionPlaybackControls controls)
    {
        if (isPlaying && controls.IsPauseEnabled && await session.TryPauseAsync())
        {
            return true;
        }

        if (!isPlaying && controls.IsPlayEnabled && await session.TryPlayAsync())
        {
            return true;
        }

        return controls.IsPlayPauseToggleEnabled && await session.TryTogglePlayPauseAsync();
    }
}
