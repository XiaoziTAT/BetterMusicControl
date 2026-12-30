using static BetterMusicControl.Services.QueuePlanning;
using System.Diagnostics;
using BetterMusicControl.Core;
using static BetterMusicControl.Core.PlayerSources;
using Windows.Media;
using Windows.Media.Control;

namespace BetterMusicControl.Services;

/// <summary>
/// Sole owner of the WinRT media-session objects. Every operation is marshalled
/// to one dedicated message-loop thread because GSMTC objects are thread-bound;
/// the semaphore additionally keeps refresh/control operations in order. The UI
/// only reads the immutable Current snapshot.
/// </summary>
internal sealed class MediaSessionController : IDisposable
{
    private readonly ArtworkCache artwork;
    private readonly AudioVolumeController audioVolume = new();
    private readonly LyricsProvider lyrics = new();
    private readonly NetEasePlaybackLogReader playbackLog = new();
    private readonly NetEaseCdpBridge cdpBridge = new();
    private readonly NetEaseQueueReader queueReader = new();

    private readonly QqMusicNativeAdapter qqMusicNative = new();
    private readonly KugouMusicNativeAdapter kugouNative = new();

    private readonly KugouQueueReader kugouQueueReader;
    private readonly WinRtDispatcher dispatcher = new();
    private readonly SemaphoreSlim gate = new(1, 1);

    private readonly CancellationTokenSource disposeCts = new();
    private readonly SessionHistory history;

    private readonly PlaybackTimeline playbackTimeline;

    private GlobalSystemMediaTransportControlsSessionManager? manager;
    private GlobalSystemMediaTransportControlsSession? session;
    private readonly SessionEventMonitor events;

    private readonly PlaybackIdentity identity = new();
    private readonly SessionState state = new();
    internal PlaylistPlayback Playlists { get; }
    private long timelineStartTicks;
    private long timelineEndTicks;
    private long timelineMinSeekTicks;
    private long timelineMaxSeekTicks;

    private string smtcPauseTrackKey = string.Empty;
    private bool smtcObservedPausedOnTrack;
    private DateTimeOffset smtcPausedLastUpdatedTime;
    private DateTimeOffset smtcLastResumeUtc;
    private readonly NetEaseRecordingResolver netEase;
    private readonly TrackResolver tracks;

    private readonly ArtworkResolver covers;
    private string pendingPlaybackMode = string.Empty;
    private long pendingPlaybackModeUntilTicks;

    public MediaSessionController(ArtworkCache artwork)
    {
        this.artwork = artwork;
        playbackTimeline = new(lyrics, playbackLog);
        events = new(disposeCts.Token, RefreshAsync);

        covers = new(artwork, lyrics);
        netEase = new(queueReader, lyrics);

        kugouQueueReader = new KugouQueueReader(artwork.CacheDirectory);
        tracks = new(netEase, kugouQueueReader, lyrics);
        history = new(artwork.CacheDirectory);
        var queueSession = new QueueSession(action => dispatcher.InvokeAsync(action), WaitGateForCommandAsync,
            () => gate.Release(), () => session?.SourceAppUserModelId, SeekOnWinRtThreadUnlockedAsync, ControlCoreAsync);
        Playlists = new(artwork.CacheDirectory, disposeCts.Token, queueSession, state, playbackTimeline, history,
            queueReader, playbackLog, cdpBridge, qqMusicNative, kugouNative, kugouQueueReader);
        playbackLog.Initialize();
    }

    public MediaSnapshot Current => Volatile.Read(ref state.Snapshot);

    public Task RefreshAsync(MediaRefreshOptions options, CancellationToken token) =>
        dispatcher.InvokeAsync(() => RefreshOnWinRtThreadAsync(options, token));

    public Task<bool> ControlAsync(MediaControlKind command) =>
        dispatcher.InvokeAsync(() => ControlOnWinRtThreadAsync(command));

    public Task<bool> SeekAsync(TimeSpan relativePosition) =>
        dispatcher.InvokeAsync(() => SeekOnWinRtThreadAsync(relativePosition));

    public Task<bool> SetPlaybackModeAsync(string mode) =>
        dispatcher.InvokeAsync(() => SetPlaybackModeOnWinRtThreadAsync(mode));

    public Task<bool> SetVolumeAsync(float volumePercent) =>
        dispatcher.InvokeAsync(() => SetVolumeOnWinRtThreadAsync(volumePercent));

    public Task<bool> SetMutedAsync(bool muted) =>
        dispatcher.InvokeAsync(() => SetMutedOnWinRtThreadAsync(muted));

    private int disposed;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        try
        {
            disposeCts.Cancel();
        }
        catch
        {
        }

        Playlists.CancelPending();

        // Drain the WinRT dispatcher and detach SMTC event handlers BEFORE disposing
        // collaborator services (cdpBridge, qqMusicNative, kugouNative, lyrics, etc.),
        // so in-flight WinRT operations never hit ObjectDisposedException or NullReferenceException.
        var detachedOnDispatcher = false;
        try
        {
            detachedOnDispatcher = dispatcher.InvokeAsync(async () =>
            {
                var gateTaken = false;
                try
                {
                    gateTaken = await gate.WaitAsync(TimeSpan.FromMilliseconds(450));
                }
                catch
                {
                }

                try
                {
                    events.DetachSessionEvents();
                    if (gateTaken)
                    {
                        session = null;
                        manager = null;
                    }
                }
                finally
                {
                    if (gateTaken)
                    {
                        gate.Release();
                    }
                }
            }).Wait(600);
        }
        catch
        {
        }

        if (!detachedOnDispatcher)
        {
            events.DetachSessionEvents();
        }

        dispatcher.Dispose();
        events.DetachSessionEvents();

        Playlists.Dispose();

        audioVolume.Dispose();
        cdpBridge.Dispose();

        qqMusicNative.Dispose();
        kugouNative.Dispose();
        lyrics.Dispose();
        try
        {
            disposeCts.Dispose();
        }
        catch
        {
        }
    }

    private long nextEmptyManagerResetTick;
    private long nextNetEaseDiagCheckTick;
    private bool cachedNetEaseRunningDiag;
    private bool cachedNetEaseQueueEmptyDiag;

    public void SetSessionChangedCallback(Action? callback) => events.SetSessionChangedCallback(callback);

    private async Task<bool> WaitGateForCommandAsync()
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            return false;
        }

        try
        {
            await gate.WaitAsync(disposeCts.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            return false;
        }

        if (Volatile.Read(ref disposed) != 0)
        {
            gate.Release();
            return false;
        }

        return true;
    }

    private async Task<bool> SetPlaybackModeOnWinRtThreadAsync(string mode)
    {
        if (!await WaitGateForCommandAsync())
        {
            return false;
        }

        try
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
                var modeOk = await cdpBridge.TrySetPlaybackModeAsync(normalized, disposeCts.Token).ConfigureAwait(true)
                    || NetEaseSeekBridge.TrySetPlaybackMode(normalized);
                if (!modeOk)
                {
                    return false;
                }

                pendingPlaybackMode = normalized;
                pendingPlaybackModeUntilTicks = Environment.TickCount64 + 1800;
                Volatile.Write(ref state.Snapshot, Volatile.Read(ref state.Snapshot) with
                {
                    PlaybackMode = normalized,
                });
                return true;
            }

            if (selected is not null && IsQqMusicSource(sourceId))
            {
                var ok = await Task.Run(() => qqMusicNative.TrySetPlaybackMode(normalized)).ConfigureAwait(true);
                if (!ok)
                {
                    return false;
                }

                pendingPlaybackMode = normalized;
                pendingPlaybackModeUntilTicks = Environment.TickCount64 + 1800;
                Volatile.Write(ref state.Snapshot, Volatile.Read(ref state.Snapshot) with
                {
                    PlaybackMode = normalized,
                });
                return true;
            }

            if (IsKugouSource(sourceId))
            {
                var ok = await Task.Run(() => kugouNative.TrySetPlaybackMode(normalized)).ConfigureAwait(true);
                if (!ok)
                {
                    return false;
                }

                pendingPlaybackMode = normalized;
                pendingPlaybackModeUntilTicks = Environment.TickCount64 + 1800;
                Volatile.Write(ref state.Snapshot, Volatile.Read(ref state.Snapshot) with
                {
                    PlaybackMode = normalized,
                });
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

            pendingPlaybackMode = normalized;
            pendingPlaybackModeUntilTicks = Environment.TickCount64 + 1500;
            Volatile.Write(ref state.Snapshot, Volatile.Read(ref state.Snapshot) with
            {
                PlaybackMode = normalized,
            });
            return true;
        }
        finally
        {
            gate.Release();
        }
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

    private static string ResolveSmtcPlaybackMode(GlobalSystemMediaTransportControlsSessionPlaybackInfo playback)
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

    private async Task RefreshOnWinRtThreadAsync(MediaRefreshOptions options, CancellationToken token)
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            return;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, disposeCts.Token);
        var effectiveToken = linked.Token;
        await gate.WaitAsync(effectiveToken);
        try
        {
            if (Volatile.Read(ref disposed) != 0)
            {
                return;
            }

            await RefreshCoreAsync(options, effectiveToken);
        }
        catch (OperationCanceledException) when (effectiveToken.IsCancellationRequested)
        {
            if (token.IsCancellationRequested)
            {
                throw;
            }
        }
        catch (Exception exception)
        {
            try
            {
                File.WriteAllText(
                    Path.Combine(artwork.CacheDirectory, "last-refresh-error.log"),
                    $"[{DateTime.Now:O}] {exception}");
            }
            catch
            {
            }

            // Keep the previous track visible, but make the failure visible in
            // both the settings status line and the overlay tooltip.
            Volatile.Write(ref state.Snapshot, Volatile.Read(ref state.Snapshot) with
            {
                Error = "刷新失败: " + exception.Message,
            });
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<bool> ControlOnWinRtThreadAsync(MediaControlKind command)
    {
        if (!await WaitGateForCommandAsync())
        {
            return false;
        }

        try
        {
            return await ControlCoreAsync(command);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<bool> SeekOnWinRtThreadAsync(TimeSpan relativePosition)
    {
        if (!await WaitGateForCommandAsync())
        {
            return false;
        }

        try
        {
            return await SeekOnWinRtThreadUnlockedAsync(relativePosition);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<bool> SetVolumeOnWinRtThreadAsync(float volumePercent)
    {
        if (!await WaitGateForCommandAsync())
        {
            return false;
        }

        try
        {
            var snapshot = Volatile.Read(ref state.Snapshot);
            return snapshot.HasSession
                && audioVolume.SetVolume(snapshot.SourceAppUserModelId, volumePercent);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<bool> SetMutedOnWinRtThreadAsync(bool muted)
    {
        if (!await WaitGateForCommandAsync())
        {
            return false;
        }

        try
        {
            var snapshot = Volatile.Read(ref state.Snapshot);
            return snapshot.HasSession
                && audioVolume.SetMuted(snapshot.SourceAppUserModelId, muted);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<bool> SeekOnWinRtThreadUnlockedAsync(TimeSpan relativePosition)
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
            var seekOk = await cdpBridge.TrySeekAsync(target, disposeCts.Token).ConfigureAwait(true)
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

    private async Task RefreshCoreAsync(MediaRefreshOptions options, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        events.SetOptions(options);
        var refreshTimelineEpoch = playbackTimeline.Epoch;

        var preference = PlayerOptions.Normalize(options.PreferredPlayer);
        var currentSnapSource = Volatile.Read(ref state.Snapshot).SourceAppUserModelId;
        var shouldPollNetEaseLog = preference is PlayerOptions.Auto or PlayerOptions.Current or "netease"
            && (string.IsNullOrEmpty(currentSnapSource) || IsNetEaseSource(currentSnapSource));
        var externalEvents = shouldPollNetEaseLog ? playbackLog.Poll() : default;
        manager ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask(token);

        var sessions = manager.GetSessions();
        var netEaseHoldUntil = Playlists.ReplacementDeadline;
        GlobalSystemMediaTransportControlsSession? heldNetEaseSession = null;
        if (netEaseHoldUntil > 0)
        {
            var holdNow = Environment.TickCount64;
            if (holdNow >= netEaseHoldUntil)
            {
                Playlists.ExpireReplacement(netEaseHoldUntil);
                netEaseHoldUntil = 0;
            }
            else if (preference is PlayerOptions.Auto or PlayerOptions.Current or "netease"
                && IsNetEaseSource(currentSnapSource))
            {
                for (var i = 0; i < sessions.Count; i++)
                {
                    if (IsNetEaseSource(sessions[i].SourceAppUserModelId))
                    {
                        heldNetEaseSession = sessions[i];
                        break;
                    }
                }

                if (heldNetEaseSession is null)
                {
                    return;
                }
            }
        }

        if (sessions.Count == 0)
        {
            events.DetachSessionEvents();
            session = null;
            // Re-request SessionManager periodically (every 8s) instead of every 500ms
            // to discover newly registered players without hammering WinRT IPC while idle.
            var nowIdle = Environment.TickCount64;
            if (nowIdle >= nextEmptyManagerResetTick)
            {
                manager = null;
                nextEmptyManagerResetTick = nowIdle + 8_000;
            }

            // NetEase does not publish a Windows SMTC session on cold launch
            // (until playback starts) or when its playingList is empty. Keep
            // NetEase connected natively (like KuGou) as long as cloudmusic.exe
            // is running and SMTC is not explicitly disabled, so the user can
            // press Play or open any of their playlists without disconnecting.
            if (preference is PlayerOptions.Auto or PlayerOptions.Current or "netease"
                && TryRefreshNativeNetEaseSession(options, token))
            {
                return;
            }

            // KuGou does not publish a Windows SMTC session on cold launch until
            // audio actually starts playing. Connect via KuGou's native reader /
            // restored state right away so one-click launch connects immediately.
            if (preference is PlayerOptions.Auto or PlayerOptions.Current or "kugou"
                && TryRefreshNativeKugouSession(options, token, refreshTimelineEpoch))
            {
                return;
            }

            ResetNoSessionState();
            Volatile.Write(ref state.Snapshot, new MediaSnapshot
            {
                Error = BuildNoSessionDiagnostic(options.PreferredPlayer),
            });
            return;
        }

        var currentSession = manager.GetCurrentSession();
        GlobalSystemMediaTransportControlsSession? selected = heldNetEaseSession;

        if (selected is null && preference is not (PlayerOptions.Auto or PlayerOptions.Current))
        {
            if (currentSession is not null
                && MediaSessionSelection.MatchesPreferredPlayer(currentSession.SourceAppUserModelId, preference))
            {
                selected = currentSession;
            }
            else
            {
                for (var i = 0; i < sessions.Count; i++)
                {
                    if (MediaSessionSelection.MatchesPreferredPlayer(sessions[i].SourceAppUserModelId, preference))
                    {
                        selected = sessions[i];
                        break;
                    }
                }
            }

            if (selected is null
                && preference == "netease"
                && TryRefreshNativeNetEaseSession(options, token))
            {
                events.DetachSessionEvents();
                session = null;
                return;
            }

            if (selected is null
                && preference == "kugou"
                && TryRefreshNativeKugouSession(options, token, refreshTimelineEpoch))
            {
                events.DetachSessionEvents();
                session = null;
                return;
            }
        }

        // Use Windows' current session object itself whenever possible. Several
        // browser windows/tabs can share one AUMID, so treating every equal-ID
        // session as "current" would pick the wrong one. The pure selector is
        // only used when no current object exists or no preferred player matched.
        if (selected is null && currentSession is not null)
        {
            selected = currentSession;
        }

        if (selected is null)
        {
            var candidates = new SessionCandidate[sessions.Count];
            var exactCurrentIndex = -1;
            if (currentSession is not null)
            {
                for (var i = 0; i < sessions.Count; i++)
                {
                    if (Equals(sessions[i], currentSession))
                    {
                        exactCurrentIndex = i;
                        break;
                    }
                }
            }

            for (var i = 0; i < sessions.Count; i++)
            {
                candidates[i] = new SessionCandidate(
                    sessions[i].SourceAppUserModelId,
                    i == exactCurrentIndex);
            }

            var selectedIndex = MediaSessionSelection.ChooseSessionIndex(candidates, preference);
            if (selectedIndex >= 0)
            {
                selected = sessions[selectedIndex];
            }
        }

        if (selected is null)
        {
            events.DetachSessionEvents();
            session = null;
            ResetNoSessionState();
            Volatile.Write(ref state.Snapshot, new MediaSnapshot { Error = "未选中媒体会话。" });
            return;
        }

        session = selected;
        events.AttachSessionEvents(session);
        var sourceId = session.SourceAppUserModelId ?? string.Empty;
        var isNetEase = IsNetEaseSource(sourceId);
        if (isNetEase && !shouldPollNetEaseLog) externalEvents = playbackLog.Poll();
        var revision = events.Revision;
        if (IsNetEaseSource(sourceId) && !IsNetEaseSource(currentSnapSource))
        {
            cdpBridge.InvalidateNegativeCache();
        }
        var isQqMusic = IsQqMusicSource(sourceId);
        var isKugou = IsKugouSource(sourceId);
        QqMusicNativeSnapshot? qqNativeSnapshot = null;
        KugouNativeSnapshot? kugouSnapshot = null;
        if (isQqMusic && qqMusicNative.TryRead(out var qqRead))
        {
            qqNativeSnapshot = qqRead;
        }

        if (isKugou && kugouNative.TryRead(out var kugouRead))
        {
            kugouSnapshot = kugouRead;
        }

        var properties = await session.TryGetMediaPropertiesAsync().AsTask(token);
        token.ThrowIfCancellationRequested();
        var playback = session.GetPlaybackInfo();
        var controls = playback.Controls;
        var timeline = session.GetTimelineProperties();
        var isPlaying = playback.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
        if (isKugou
            && playback.PlaybackStatus is not (GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing
                or GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused)
            && kugouSnapshot is { InferredIsPlaying: { } inferredPlaying })
        {
            isPlaying = inferredPlaying;
        }
        var title = properties.Title ?? string.Empty;
        var artist = properties.Artist?.Trim() ?? string.Empty;
        if (artist.Length == 0 && !isQqMusic && !IsNetEaseSource(sourceId))
        {
            artist = properties.AlbumArtist?.Trim() ?? string.Empty;
        }
        if (netEaseHoldUntil > 0
            && IsNetEaseSource(sourceId)
            && string.IsNullOrWhiteSpace(title))
        {
            return;
        }

        if (kugouSnapshot is { Caption.Length: > 0 } kugouMetadata)
        {
            KugouMetadata.FillFromCaption(kugouMetadata.Caption, ref title, ref artist);
        }

        var externalTrackKey = sourceId + "\u001f" + title + "\u001f" + artist;

        var smtcTimelinePreResume = false;
        if (!IsNetEaseSource(sourceId))
        {
            if (!string.Equals(externalTrackKey, smtcPauseTrackKey, StringComparison.Ordinal))
            {
                smtcPauseTrackKey = externalTrackKey;
                smtcObservedPausedOnTrack = false;
                smtcPausedLastUpdatedTime = default;
                smtcLastResumeUtc = default;
            }

            if (!isPlaying)
            {
                smtcObservedPausedOnTrack = true;
                smtcLastResumeUtc = default;
                if (timeline.LastUpdatedTime.Year >= 2020)
                {
                    smtcPausedLastUpdatedTime = timeline.LastUpdatedTime;
                }
            }
            else
            {
                if (smtcObservedPausedOnTrack)
                {
                    smtcObservedPausedOnTrack = false;
                    smtcLastResumeUtc = DateTimeOffset.UtcNow;
                }

                if (smtcPausedLastUpdatedTime != default || smtcLastResumeUtc != default)
                {
                    var hasFreshPostResumeUpdate = timeline.LastUpdatedTime.Year >= 2020
                        && timeline.LastUpdatedTime != smtcPausedLastUpdatedTime
                        && (smtcLastResumeUtc == default
                            || timeline.LastUpdatedTime >= smtcLastResumeUtc - TimeSpan.FromMilliseconds(250));
                    if (hasFreshPostResumeUpdate)
                    {
                        smtcPausedLastUpdatedTime = default;
                        smtcLastResumeUtc = default;
                    }
                    else
                    {
                        smtcTimelinePreResume = true;
                    }
                }
            }
        }

        var rawTimelinePos = timeline.Position;
        if (!IsNetEaseSource(sourceId)
            && isPlaying
            && !smtcTimelinePreResume
            && timeline.EndTime > timeline.StartTime
            && timeline.LastUpdatedTime.Year >= 2020)
        {
            var elapsedSinceUpdate = DateTimeOffset.UtcNow - timeline.LastUpdatedTime;
            if (elapsedSinceUpdate > TimeSpan.Zero && elapsedSinceUpdate < TimeSpan.FromHours(6))
            {
                rawTimelinePos += elapsedSinceUpdate;
            }
        }

        var timelineProjection = MediaTimeline.Project(timeline.StartTime, timeline.EndTime, rawTimelinePos);

        var resolved = tracks.Resolve(sourceId, title, artist, properties.AlbumTitle, properties.AlbumArtist,
            timelineProjection.Duration, revision, isNetEase ? playbackLog.TrackedSongId : "", qqNativeSnapshot, kugouSnapshot);
        var songIdForSnapshot = resolved.SongId;
        var lyricSongId = resolved.NetEaseLyricId;
        var displayArtist = resolved.DisplayArtist;
        var qqResult = resolved.QqResult;
        var awaitingDetail = resolved.AwaitingDetail;
        var playbackSequence = identity.Observe(sourceId, songIdForSnapshot, title, artist, properties.AlbumTitle ?? "",
            isNetEase && externalEvents.Start is { } start && start.SongId == songIdForSnapshot);
        var effectiveTimeline = playbackTimeline.Resolve(
            playbackSequence,
            sourceId,
            title,
            artist,
            lyricSongId,
            isPlaying,
            timelineProjection,
            timeline.LastUpdatedTime,
            externalEvents,
            refreshTimelineEpoch,
            smtcTimelinePreResume,
            qqResult);
        if (kugouSnapshot is { DurationMilliseconds: > 0 } kugouTimeline)
        {
            // KuGou's SMTC timeline is all zeros; its native song object is the
            // authoritative clock (100 ns position, millisecond duration).
            var position = kugouTimeline.Position;
            playbackTimeline.ApplyNative(ref position, kugouTimeline.Duration, ref isPlaying, true, refreshTimelineEpoch);
            effectiveTimeline = new TimelineProjection(position, kugouTimeline.Duration, true);
        }

        timelineStartTicks = timelineProjection.HasSeekableDuration ? timeline.StartTime.Ticks : 0;
        var effectiveDurationTicks = Math.Max(0, effectiveTimeline.Duration.Ticks);
        timelineEndTicks = effectiveDurationTicks > 0
            ? timelineStartTicks <= long.MaxValue - effectiveDurationTicks
                ? timelineStartTicks + effectiveDurationTicks
                : long.MaxValue
            : timeline.EndTime.Ticks;
        timelineMinSeekTicks = timeline.MinSeekTime.Ticks;
        timelineMaxSeekTicks = timeline.MaxSeekTime.Ticks;

        // Record non-NetEase tracks into the session history playlist so QQ Music
        // and other SMTC players can also open the playlist panel and jump back.
        if (!IsNetEaseSource(sourceId) && !string.IsNullOrWhiteSpace(title))
        {
            history.Record(sourceId, title, displayArtist);
        }

        var volumeState = audioVolume.GetVolume(sourceId);
        var playbackMode = string.Empty;
        if (IsNetEaseSource(sourceId))
        {
            // Default to "cycle" when no mode-change line has been logged yet
            // so the NetEase playback-mode button is never erroneously disabled.
            playbackMode = playbackLog.CurrentMode.Length > 0 ? playbackLog.CurrentMode : "cycle";
        }
        else if (isQqMusic && qqNativeSnapshot.HasValue)
        {
            playbackMode = qqMusicNative.PlaybackMode;
        }
        else if (isKugou && kugouSnapshot.HasValue)
        {
            playbackMode = kugouNative.PlaybackMode;
        }
        else if (controls.IsRepeatEnabled
                 || controls.IsShuffleEnabled
                 || playback.AutoRepeatMode.HasValue
                 || playback.IsShuffleActive.HasValue)
        {
            playbackMode = ResolveSmtcPlaybackMode(playback);
        }

        if (playbackMode.Length > 0 && pendingPlaybackMode.Length > 0)
        {
            if (string.Equals(playbackMode, pendingPlaybackMode, StringComparison.Ordinal))
            {
                pendingPlaybackMode = string.Empty;
            }
            else if (Environment.TickCount64 < pendingPlaybackModeUntilTicks)
            {
                playbackMode = pendingPlaybackMode;
            }
            else
            {
                pendingPlaybackMode = string.Empty;
            }
        }

        var (coverPath, blurredPath, accent, coverOrigin, coverHit) = await covers.ResolveAsync(options, properties, resolved, revision, token);

        var previousCoverPath = Volatile.Read(ref state.Snapshot).CoverPath;
        token.ThrowIfCancellationRequested();

        var (finalPosition, finalIsPlaying) = playbackTimeline.ForPublication(effectiveTimeline, isPlaying, refreshTimelineEpoch);

        var lyricState = awaitingDetail ? new LyricsProvider.LyricLineState(string.Empty, -1, default, default)
            : qqResult?.LineAt(finalPosition, effectiveTimeline.Duration)
            ?? lyrics.GetCurrentLineState(title, artist, finalPosition, effectiveTimeline.Duration, lyricSongId);

        Volatile.Write(ref state.Snapshot, new MediaSnapshot
        {
            HasSession = true,
            SourceAppUserModelId = sourceId,
            SourceDisplayName = MediaSessionSelection.GetSourceDisplayName(sourceId),
            SongId = songIdForSnapshot,
            OriginalArtist = artist,
            PlaybackSequence = playbackSequence,
            Title = title,
            Artist = displayArtist,
            AlbumTitle = properties.AlbumTitle ?? string.Empty,
            IsPlaying = finalIsPlaying,
            CanPlayPause = controls.IsPlayPauseToggleEnabled
                || (playback.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing
                    ? controls.IsPauseEnabled
                    : controls.IsPlayEnabled)
                || qqNativeSnapshot.HasValue
                || kugouSnapshot.HasValue,
            CanNext = controls.IsNextEnabled || qqNativeSnapshot.HasValue || kugouSnapshot.HasValue,
            CanPrevious = controls.IsPreviousEnabled || qqNativeSnapshot.HasValue || kugouSnapshot.HasValue,
            CanSeek = effectiveTimeline.Duration > TimeSpan.Zero
                && (IsNetEaseSource(sourceId)
                    || (isQqMusic && qqMusicNative.IsAttached)
                    || (isKugou && kugouNative.CanSeek)
                    || controls.IsPlaybackPositionEnabled),
            Position = finalPosition,
            Duration = effectiveTimeline.Duration,
            PositionSampledAtTick = Environment.TickCount64,
            CoverOrigin = coverOrigin,
            CoverCacheHit = coverHit,
            LyricOrigin = qqResult?.LyricOrigin ?? (lyricSongId.Length > 0 ? MediaOrigin.NetEase : MediaOrigin.MetadataSearch),
            CoverPath = coverPath,
            BlurredCoverPath = blurredPath,
            CoverAccent = accent,
            LyricText = lyricState.Text,
            LyricLineIndex = lyricState.LineIndex,
            LyricLineStartSeconds = lyricState.StartTime.TotalSeconds,
            LyricLineDurationSeconds = lyricState.Duration.TotalSeconds,
            NextLyricText = lyricState.NextText,
            NextLyricLineIndex = lyricState.NextLineIndex,
            NextLyricStartSeconds = lyricState.NextStartTime.TotalSeconds,
            NextLyricDurationSeconds = lyricState.NextDuration.TotalSeconds,
            PlaybackMode = playbackMode,
            VolumePercent = volumeState?.Percent ?? 0f,
            HasVolume = volumeState.HasValue,
            IsMuted = volumeState?.IsMuted ?? false,
            Error = string.Empty,
        });
        artwork.TrimIfNeeded(coverPath, previousCoverPath);
    }

    private bool TryRefreshNativeNetEaseSession(MediaRefreshOptions options, CancellationToken token)
    {
        lyrics.StopQq();
        token.ThrowIfCancellationRequested();
        var now = Environment.TickCount64;
        if (now >= Volatile.Read(ref nextNetEaseDiagCheckTick))
        {
            var procs = Process.GetProcessesByName("cloudmusic");
            var hasNetEase = procs.Length > 0;
            foreach (var p in procs)
            {
                p.Dispose();
            }

            var queueEmpty = hasNetEase && queueReader.IsQueueFileEmptyFast();
            if (hasNetEase)
            {
                playbackLog.Poll();
            }

            Volatile.Write(ref cachedNetEaseRunningDiag, hasNetEase);
            Volatile.Write(ref cachedNetEaseQueueEmptyDiag, queueEmpty);
            Volatile.Write(ref nextNetEaseDiagCheckTick, now + 3_000);
        }

        if (!Volatile.Read(ref cachedNetEaseRunningDiag))
        {
            return false;
        }

        // Only surface the "SMTC disabled" warning when NetEase's own log
        // explicitly confirms SMTC enable=0.
        if (playbackLog.SmtcEnabled == false)
        {
            return false;
        }

        const string sourceId = "cloudmusic.exe";
        var queueSnapshot = queueReader.TryRead(null, null);
        var hasQueue = queueSnapshot is { Items.Count: > 0 };
        PlaylistItem? standbyItem = null;
        if (hasQueue && queueSnapshot is not null)
        {
            var idx = queueSnapshot.CurrentIndex >= 0 && queueSnapshot.CurrentIndex < queueSnapshot.Items.Count
                ? queueSnapshot.CurrentIndex
                : 0;
            standbyItem = queueSnapshot.Items[idx];
        }

        var title = !string.IsNullOrWhiteSpace(standbyItem?.Title) ? standbyItem!.Title : "网易云音乐";
        var artist = !string.IsNullOrWhiteSpace(standbyItem?.Artist)
            ? standbyItem!.Artist
            : (hasQueue ? "已就绪 · 点击播放继续" : "已就绪 · 点击歌单选歌");

        var volumeState = audioVolume.GetVolume(sourceId);
        var playbackMode = playbackLog.CurrentMode.Length > 0 ? playbackLog.CurrentMode : "cycle";
        if (Environment.TickCount64 < pendingPlaybackModeUntilTicks && !string.IsNullOrWhiteSpace(pendingPlaybackMode))
        {
            playbackMode = pendingPlaybackMode;
        }

        timelineStartTicks = 0;
        timelineEndTicks = 0;
        timelineMinSeekTicks = 0;
        timelineMaxSeekTicks = 0;

        var prev = Volatile.Read(ref state.Snapshot);
        var sameTrack = IsNetEaseSource(prev.SourceAppUserModelId) && prev.Title == title && prev.Artist == artist
            && standbyItem?.Id == netEase.CachedId;
        var coverPath = sameTrack ? prev.CoverPath : string.Empty;
        var blurredPath = sameTrack ? prev.BlurredCoverPath : string.Empty;
        var accent = sameTrack ? prev.CoverAccent : default;

        Volatile.Write(ref state.Snapshot, new MediaSnapshot
        {
            HasSession = true,
            SourceAppUserModelId = sourceId,
            SourceDisplayName = "网易云音乐",
            SongId = standbyItem?.Id ?? string.Empty,
            OriginalArtist = artist,
            PlaybackSequence = identity.Observe(sourceId, standbyItem?.Id ?? "", title, artist, ""),
            Title = title,
            Artist = artist,
            AlbumTitle = string.Empty,
            IsPlaying = false,
            CanPlayPause = hasQueue,
            CanNext = hasQueue,
            CanPrevious = hasQueue,
            CanSeek = false,
            HasVolume = volumeState.HasValue,
            VolumePercent = volumeState?.Percent ?? 0f,
            IsMuted = volumeState?.IsMuted ?? false,
            PlaybackMode = playbackMode,
            CoverOrigin = sameTrack ? prev.CoverOrigin : MediaOrigin.Unknown,
            CoverCacheHit = coverPath.Length > 0,
            CoverPath = coverPath,
            BlurredCoverPath = blurredPath,
            CoverAccent = accent,
            Position = TimeSpan.Zero,
            Duration = TimeSpan.Zero,
            PositionSampledAtTick = Environment.TickCount64,
            Error = string.Empty,
        });
        return true;
    }

    private void ResetNoSessionState()
    {
        identity.Disconnect();
        lyrics.StopQq();
        timelineStartTicks = 0;
        timelineEndTicks = 0;
        timelineMinSeekTicks = 0;
        timelineMaxSeekTicks = 0;
        playbackTimeline.Reset();

        smtcPauseTrackKey = string.Empty;
        smtcObservedPausedOnTrack = false;
        smtcPausedLastUpdatedTime = default;
        smtcLastResumeUtc = default;
        netEase.Reset();
        covers.Reset();
    }

    private bool TryRefreshNativeKugouSession(MediaRefreshOptions options, CancellationToken token, long refreshTimelineEpoch)
    {
        lyrics.StopQq();
        token.ThrowIfCancellationRequested();
        const string sourceId = "KuGou.exe";

        var hasLive = kugouNative.TryRead(out var liveSnapshot);
        KugouRestoredTrackState restored = default;
        var hasRestored = false;
        if (!hasLive)
        {
            if (!kugouNative.TryGetValidatedProcessId(out var pid)
                || !KugouNativeWindow.HasMainWindow(pid))
            {
                return false;
            }

            hasRestored = kugouQueueReader.TryReadRestoredTrackState(out restored);
        }

        var title = string.Empty;
        var artist = string.Empty;
        if (hasLive && !string.IsNullOrWhiteSpace(liveSnapshot.Caption))
        {
            KugouMetadata.FillFromCaption(liveSnapshot.Caption, ref title, ref artist);
        }

        if (string.IsNullOrWhiteSpace(title) && hasRestored)
        {
            title = restored.Title;
            artist = restored.Artist;
        }

        var activeMixSongId = hasLive && liveSnapshot.MixSongId > 0
            ? liveSnapshot.MixSongId
            : (hasRestored ? restored.MixSongId : 0u);
        var hasTrackMeta = kugouQueueReader.TryReadTrackMetadata(
            activeMixSongId > 0 ? activeMixSongId : null,
            title,
            artist,
            out var trackMeta);
        if (string.IsNullOrWhiteSpace(title) && hasTrackMeta)
        {
            title = trackMeta.Title;
        }

        if (string.IsNullOrWhiteSpace(title))
        {
            title = "酷狗音乐";
        }

        var displayArtist = tracks.ResolveDisplayArtist(
            sourceId,
            title,
            artist,
            string.Empty,
            qqResult: null,
            kugouSnapshot: hasLive ? liveSnapshot : null);
        if (hasTrackMeta && TrackResolver.IsEnrichedArtist(trackMeta.Artist, displayArtist))
        {
            displayArtist = trackMeta.Artist;
        }

        var duration = hasLive && liveSnapshot.DurationMilliseconds > 0
            ? liveSnapshot.Duration
            : hasRestored && restored.DurationMilliseconds > 0
                ? TimeSpan.FromMilliseconds(restored.DurationMilliseconds)
                : hasTrackMeta && trackMeta.DurationMilliseconds > 0
                    ? TimeSpan.FromMilliseconds(trackMeta.DurationMilliseconds)
                    : TimeSpan.Zero;

        var position = hasLive
            ? liveSnapshot.Position
            : hasRestored && restored.PositionMilliseconds > 0
                ? TimeSpan.FromMilliseconds(restored.PositionMilliseconds)
                : TimeSpan.Zero;
        if (duration > TimeSpan.Zero && position > duration)
        {
            position = duration;
        }

        var isPlaying = hasLive && (liveSnapshot.InferredIsPlaying ?? false);
        playbackTimeline.ApplyNative(ref position, duration, ref isPlaying, hasLive, refreshTimelineEpoch);

        timelineStartTicks = 0;
        timelineEndTicks = Math.Max(0L, duration.Ticks);
        timelineMinSeekTicks = 0;
        timelineMaxSeekTicks = timelineEndTicks;

        netEase.Reset();

        var fileHash = hasTrackMeta && !string.IsNullOrWhiteSpace(trackMeta.FileHash)
            ? trackMeta.FileHash
            : hasRestored ? restored.FileHash : string.Empty;
        var isInstrumental = hasTrackMeta && trackMeta.IsInstrumental;

        if (!string.Equals(title, "酷狗音乐", StringComparison.Ordinal))
        {
            lyrics.Request(
                title,
                artist,
                knownDuration: duration,
                preferKugou: true,
                kugouFileHash: fileHash,
                isConfirmedInstrumental: isInstrumental);
        }

        var lyricState = !string.Equals(title, "酷狗音乐", StringComparison.Ordinal)
            ? lyrics.GetCurrentLineState(title, artist, position, duration)
            : new LyricsProvider.LyricLineState(string.Empty, -1, TimeSpan.Zero, TimeSpan.Zero);

        var coverUrl = hasTrackMeta && !string.IsNullOrWhiteSpace(trackMeta.AlbumCoverUrl)
            ? trackMeta.AlbumCoverUrl
            : hasRestored ? restored.AlbumCoverUrl : string.Empty;
        var coverPath = string.Empty;
        if (options.NeedsCover && !string.IsNullOrWhiteSpace(coverUrl))
        {
            var resolvedCover = NativePlaylistCoverCache.ResolveUrl(coverUrl, artwork.CacheDirectory);
            if (!string.IsNullOrEmpty(resolvedCover) && File.Exists(resolvedCover))
            {
                coverPath = resolvedCover;
            }
        }

        var accent = options.NeedsAccent
            ? artwork.GetAccent(coverPath, MediaTheme.CoverFallback)
            : default;
        var blurredPath = options.NeedsBackdrop && coverPath.Length > 0
            ? artwork.GetBlurredBackdrop(coverPath)
            : string.Empty;

        var playbackMode = kugouNative.PlaybackMode;
        if (playbackMode.Length > 0 && pendingPlaybackMode.Length > 0)
        {
            if (string.Equals(playbackMode, pendingPlaybackMode, StringComparison.Ordinal))
            {
                pendingPlaybackMode = string.Empty;
            }
            else if (Environment.TickCount64 < pendingPlaybackModeUntilTicks)
            {
                playbackMode = pendingPlaybackMode;
            }
            else
            {
                pendingPlaybackMode = string.Empty;
            }
        }

        var volumeState = audioVolume.GetVolume(sourceId);
        var previousCoverPath = Volatile.Read(ref state.Snapshot).CoverPath;
        var activeId = activeMixSongId > 0 ? activeMixSongId.ToString(System.Globalization.CultureInfo.InvariantCulture) : "";
        Volatile.Write(ref state.Snapshot, new MediaSnapshot
        {
            HasSession = true,
            SourceAppUserModelId = sourceId,
            SourceDisplayName = MediaSessionSelection.GetSourceDisplayName(sourceId),
            SongId = activeId,
            OriginalArtist = artist,
            PlaybackSequence = identity.Observe(sourceId, activeId, title, artist, ""),
            Title = title,
            Artist = displayArtist,
            AlbumTitle = string.Empty,
            IsPlaying = isPlaying,
            CanPlayPause = true,
            CanNext = true,
            CanPrevious = true,
            CanSeek = hasLive && duration > TimeSpan.Zero && kugouNative.CanSeek,
            Position = position,
            Duration = duration,
            PositionSampledAtTick = Environment.TickCount64,
            CoverOrigin = coverPath.Length > 0 ? MediaOrigin.Kugou : MediaOrigin.Unknown,
            LyricOrigin = MediaOrigin.MetadataSearch,
            CoverPath = coverPath,
            BlurredCoverPath = blurredPath,
            CoverAccent = accent,
            LyricText = lyricState.Text,
            LyricLineIndex = lyricState.LineIndex,
            LyricLineStartSeconds = lyricState.StartTime.TotalSeconds,
            LyricLineDurationSeconds = lyricState.Duration.TotalSeconds,
            NextLyricText = lyricState.NextText,
            NextLyricLineIndex = lyricState.NextLineIndex,
            NextLyricStartSeconds = lyricState.NextStartTime.TotalSeconds,
            NextLyricDurationSeconds = lyricState.NextDuration.TotalSeconds,
            PlaybackMode = playbackMode,
            VolumePercent = volumeState?.Percent ?? 0f,
            HasVolume = volumeState.HasValue,
            IsMuted = volumeState?.IsMuted ?? false,
            Error = string.Empty,
        });
        artwork.TrimIfNeeded(coverPath, previousCoverPath);
        return true;
    }

    private async Task<bool> ControlCoreAsync(MediaControlKind command)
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
                    if (await cdpBridge.TryResumeAsync(disposeCts.Token).ConfigureAwait(true))
                    {
                        return true;
                    }

                    var queue = queueReader.TryRead(null, null);
                    if (queue is { Items.Count: > 0 })
                    {
                        var firstId = queue.Items[Math.Clamp(queue.CurrentIndex, 0, queue.Items.Count - 1)].Id;
                        if (await cdpBridge.TryPlayTrackInCurrentListAsync(firstId, disposeCts.Token).ConfigureAwait(true)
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
                    if (await cdpBridge.TryStepTrackAsync(isNext, disposeCts.Token).ConfigureAwait(true))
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
                return await TogglePlayPauseAsync(isPlaying, controls);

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

    private string BuildNoSessionDiagnostic(string? preferredPlayer)
    {
        try
        {
            var preference = PlayerOptions.Normalize(preferredPlayer);
            if (preference is PlayerOptions.Auto or PlayerOptions.Current or "netease")
            {
                var now = Environment.TickCount64;
                if (now >= Volatile.Read(ref nextNetEaseDiagCheckTick))
                {
                    var procs = Process.GetProcessesByName("cloudmusic");
                    var hasNetEase = procs.Length > 0;
                    foreach (var p in procs)
                    {
                        p.Dispose();
                    }

                    var queueEmpty = hasNetEase && queueReader.IsQueueFileEmptyFast();
                    if (hasNetEase)
                    {
                        playbackLog.Poll();
                    }

                    Volatile.Write(ref cachedNetEaseRunningDiag, hasNetEase);
                    Volatile.Write(ref cachedNetEaseQueueEmptyDiag, queueEmpty);
                    Volatile.Write(ref nextNetEaseDiagCheckTick, now + 3_000);
                }

                if (Volatile.Read(ref cachedNetEaseRunningDiag))
                {
                    var smtcEnabled = playbackLog.SmtcEnabled;
                    var queueEmpty = Volatile.Read(ref cachedNetEaseQueueEmptyDiag);

                    if (smtcEnabled == false)
                    {
                        return "检测到网易云音乐已关闭 SMTC。请在网易云音乐打开：设置 → 系统 → 勾选“开启SMTC”，然后播放或切歌一次。";
                    }

                    if (queueEmpty)
                    {
                        // NetEase unregisters its Windows SMTC session whenever
                        // playingList is empty, even with SMTC enabled.
                        return "检测到网易云音乐正在运行（当前播放队列为空），暂无媒体会话。请在网易云音乐点击播放任意歌曲即可自动连接。";
                    }

                    if (smtcEnabled == true)
                    {
                        // With "auto-play on startup" unchecked, NetEase does
                        // not publish its SMTC session until playback starts.
                        return "检测到网易云音乐正在运行（已开启 SMTC），但尚未开始播放。请在网易云音乐点击播放或切歌一次即可连接。";
                    }

                    return "检测到网易云音乐正在运行，但 Windows 尚未收到媒体会话。请先播放或切歌一次；若播放中仍未连接，请检查：设置 → 系统 → 勾选“开启SMTC”。";
                }
            }
        }
        catch
        {
        }

        return "Windows 当前没有返回媒体会话。请确认播放器可以在系统音量/媒体浮窗中显示，然后播放或切歌一次。";
    }

    private async Task<bool> TogglePlayPauseAsync(
        bool isPlaying,
        GlobalSystemMediaTransportControlsSessionPlaybackControls controls)
    {
        if (isPlaying && controls.IsPauseEnabled && await session!.TryPauseAsync())
        {
            return true;
        }

        if (!isPlaying && controls.IsPlayEnabled && await session!.TryPlayAsync())
        {
            return true;
        }

        return controls.IsPlayPauseToggleEnabled && await session!.TryTogglePlayPauseAsync();
    }

}
