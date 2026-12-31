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
    private readonly MediaTransport transport;

    private GlobalSystemMediaTransportControlsSessionManager? manager;
    private GlobalSystemMediaTransportControlsSession? session;
    private readonly SessionEventMonitor events;

    private readonly PlaybackIdentity identity = new();
    private readonly SessionState state = new();
    internal PlaylistPlayback Playlists { get; }

    private string smtcPauseTrackKey = string.Empty;
    private bool smtcObservedPausedOnTrack;
    private DateTimeOffset smtcPausedLastUpdatedTime;
    private DateTimeOffset smtcLastResumeUtc;
    private readonly NetEaseRecordingResolver netEase;
    private readonly TrackResolver tracks;

    private readonly ArtworkResolver covers;

    public MediaSessionController(ArtworkCache artwork)
    {
        this.artwork = artwork;
        playbackTimeline = new(lyrics, playbackLog);
        transport = new(state, playbackTimeline, cdpBridge, queueReader, qqMusicNative, kugouNative, disposeCts.Token);
        events = new(disposeCts.Token, RefreshAsync);

        covers = new(artwork, lyrics);
        netEase = new(queueReader, lyrics);

        kugouQueueReader = new KugouQueueReader(artwork.CacheDirectory);
        history = new(artwork.CacheDirectory);
        var queueSession = new QueueSession(action => dispatcher.InvokeAsync(action), WaitGateForCommandAsync,
            () => gate.Release(), () => session?.SourceAppUserModelId,
            position => transport.SeekAsync(position, session), command => transport.ControlAsync(command, session));
        Playlists = new(artwork.CacheDirectory, disposeCts.Token, queueSession, state, playbackTimeline, history,
            queueReader, playbackLog, cdpBridge, qqMusicNative, kugouNative, kugouQueueReader, events.RequestRefresh);
        tracks = new(netEase, kugouQueueReader, lyrics, Playlists.WithCachedQqIdentity);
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
        var cleanup = DisposeCoreAsync();
        try
        {
            // Give normal cancellation and dispatcher draining time to finish
            // before the parent backend requests its collectible context unload.
            // A stalled player API must not freeze plugin shutdown indefinitely.
            cleanup.Wait(TimeSpan.FromSeconds(3));
        }
        catch
        {
        }
    }

    private async Task DisposeCoreAsync()
    {
        try
        {
            await dispatcher.ShutdownAsync(async () =>
            {
                await gate.WaitAsync();
                try
                {
                    events.DetachSessionEvents();
                    session = null;
                    manager = null;
                }
                finally
                {
                    gate.Release();
                }
            }).ConfigureAwait(false);
        }
        catch
        {
        }

        // These collaborators remain alive until every accepted dispatcher task
        // has completed on the WinRT owner thread.
        Playlists.Dispose();
        NativePlaylistCoverCache.Shutdown();
        NetEaseSeekBridge.Shutdown();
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
        if (!await WaitGateForCommandAsync()) return false;
        try { return await transport.SetModeAsync(mode, session); }
        finally { gate.Release(); }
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
            return await transport.ControlAsync(command, session);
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
            return await transport.SeekAsync(relativePosition, session);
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
        lyrics.SelectSource(sourceId);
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
        var artist = TrackResolver.SelectSmtcTrackArtist(sourceId, properties.Artist, properties.AlbumArtist);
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
            && (timeline.EndTime > timeline.StartTime || (isQqMusic && timeline.Position > timeline.StartTime))
            && timeline.LastUpdatedTime.Year >= 2020)
        {
            var elapsedSinceUpdate = DateTimeOffset.UtcNow - timeline.LastUpdatedTime;
            if (elapsedSinceUpdate > TimeSpan.Zero && elapsedSinceUpdate < TimeSpan.FromHours(6))
            {
                rawTimelinePos += elapsedSinceUpdate;
            }
        }

        var rawSmtcDuration = timeline.EndTime > timeline.StartTime
            ? timeline.EndTime - timeline.StartTime
            : TimeSpan.Zero;
        var rawRelativePos = rawTimelinePos > timeline.StartTime
            ? rawTimelinePos - timeline.StartTime
            : TimeSpan.Zero;
        var initialDuration = isQqMusic
            ? MediaTimeline.UnwrapDuration32(rawSmtcDuration, rawRelativePos, TimeSpan.Zero)
            : rawSmtcDuration;

        var resolved = tracks.Resolve(sourceId, title, artist, properties.AlbumTitle, properties.AlbumArtist,
            initialDuration, revision, isNetEase ? playbackLog.TrackedSongId : "", qqNativeSnapshot, kugouSnapshot);
        var effectiveDuration = isQqMusic
            ? MediaTimeline.UnwrapDuration32(rawSmtcDuration, rawRelativePos, resolved.QqKnownDuration)
            : rawSmtcDuration;
        var effectiveEndTime = effectiveDuration > rawSmtcDuration && timeline.StartTime <= TimeSpan.MaxValue - effectiveDuration
            ? timeline.StartTime + effectiveDuration
            : timeline.EndTime;
        var timelineProjection = MediaTimeline.Project(timeline.StartTime, effectiveEndTime, rawTimelinePos);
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

        transport.SetRange(timeline, timelineProjection, effectiveTimeline);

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
            playbackMode = MediaTransport.ResolveSmtcPlaybackMode(playback);
        }

        playbackMode = transport.ModeFeedback.Resolve(sourceId, playbackMode, Environment.TickCount64);

        var (coverPath, blurredPath, accent, coverOrigin, coverHit) = await covers.ResolveAsync(options, properties, resolved, revision, token);

        token.ThrowIfCancellationRequested();
        // A newer media event already scheduled a refresh while the artwork was loading.
        if (revision != events.Revision) return;
        var previousCoverPath = Volatile.Read(ref state.Snapshot).CoverPath;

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
            QqLyrics = qqResult is null ? null : qqResult.Diagnostics ?? new(QqLyricStatus.Loading, QqLyricRoute.None, 1, 0, 0),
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
        lyrics.SelectSource(sourceId);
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
        playbackMode = transport.ModeFeedback.Resolve(sourceId, playbackMode, Environment.TickCount64, standby: true);

        transport.SetNativeRange(TimeSpan.Zero);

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
        transport.ModeFeedback.Reset();
        identity.Disconnect();
        lyrics.SelectSource("");
        transport.SetNativeRange(TimeSpan.Zero);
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

        lyrics.SelectSource(sourceId);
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

        transport.SetNativeRange(duration);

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
        playbackMode = transport.ModeFeedback.Resolve(sourceId, playbackMode, Environment.TickCount64);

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
}
