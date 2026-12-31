using static BetterMusicControl.Services.QueuePlanning;
using System.Diagnostics;
using BetterMusicControl.Core;
using static BetterMusicControl.Core.PlayerSources;
using Windows.Media;
using Windows.Media.Control;

namespace BetterMusicControl.Services;

internal sealed class SessionState
{
    public MediaSnapshot Snapshot = MediaSnapshot.Initial;
}

// Only the controller owns the WinRT session. Queue navigation uses its existing
// dispatcher and command gate to preserve ordering with seek and refresh.
internal sealed record QueueSession(
    Func<Func<Task<bool>>, Task<bool>> Dispatch,
    Func<Task<bool>> EnterAsync,
    Action Leave,
    Func<string?> SourceOnDispatcher,
    Func<TimeSpan, Task<bool>> SeekAsync,
    Func<MediaControlKind, Task<bool>> ControlAsync);

internal sealed class PlaylistPlayback(string cacheDirectory, CancellationToken lifetime, QueueSession session,
    SessionState state, PlaybackTimeline playbackTimeline, SessionHistory history,
    NetEaseQueueReader queueReader, NetEasePlaybackLogReader playbackLog, NetEaseCdpBridge cdpBridge,
    QqMusicNativeAdapter qqMusicNative, KugouMusicNativeAdapter kugouNative, KugouQueueReader kugouQueueReader,
    Action? onQqIdentityUpdated = null) : IDisposable
{
    private readonly SemaphoreSlim nativeStepGate = new(1, 1);
    private CancellationTokenSource? nativeStepCts;
    private string lastActionError = string.Empty;
    public string LastActionError => Volatile.Read(ref lastActionError);
    private string lastLoadedNetEasePlaylistId = string.Empty;
    private long netEaseReplaceHoldUntilTicks;
    private readonly NetEaseQueueCoordinator netEaseQueue = new(queueReader, playbackLog, lifetime);
    private readonly NetEaseUserPlaylistsReader userPlaylistsReader = new(cacheDirectory);
    private readonly QqMusicQueueReader qqQueueReader = new(cacheDirectory, lifetime, onQqIdentityUpdated);
    internal LyricsProvider.QqTrack WithCachedQqIdentity(LyricsProvider.QqTrack input) =>
        qqQueueReader.WithCachedIdentity(input);

    private MediaSnapshot Current => Volatile.Read(ref state.Snapshot);

    public long ReplacementDeadline => Volatile.Read(ref netEaseReplaceHoldUntilTicks);
    public void ExpireReplacement(long observedDeadline) =>
        Interlocked.CompareExchange(ref netEaseReplaceHoldUntilTicks, 0, observedDeadline);

    public void CancelPending()
    {
        netEaseQueue.CancelPlaylistRebuild();
        CancelNativeStep();
    }

    public void Dispose()
    {
        // Wait briefly for any off-gate native step task to unwind on lifetime cancellation.
        var stepDrained = false;
        try
        {
            stepDrained = nativeStepGate.Wait(250);
        }
        catch
        {
        }
        finally
        {
            if (stepDrained)
            {
                nativeStepGate.Release();
            }
        }
        userPlaylistsReader.Dispose();
    }

    public Task<bool> PlayPlaylistItemAsync(string songId)
    {
        var observed = Volatile.Read(ref state.Snapshot);
        if (!songId.StartsWith("hist:", StringComparison.Ordinal))
        {
            if (IsQqMusicSource(observed.SourceAppUserModelId))
            {
                return PlayQqQueueItemOffGateAsync(songId);
            }

            if (IsKugouSource(observed.SourceAppUserModelId))
            {
                return PlayKugouQueueItemOffGateAsync(songId);
            }
        }

        return session.Dispatch(() => PlayPlaylistItemOnWinRtThreadAsync(songId));
    }

    public UserPlaylistsSnapshot? GetUserPlaylists()
    {
        var snap = Current;
        if (IsNetEaseSource(snap.SourceAppUserModelId))
        {
            return userPlaylistsReader.TryRead();
        }

        if (IsQqMusicSource(snap.SourceAppUserModelId))
        {
            return qqQueueReader.TryReadUserPlaylists();
        }

        if (IsKugouSource(snap.SourceAppUserModelId))
        {
            return kugouQueueReader.TryReadUserPlaylists();
        }

        return null;
    }

    public Task<PlaylistSnapshot?> GetUserPlaylistTracksAsync(
        string playlistId,
        string fallbackName,
        string currentTitle,
        string currentArtist)
    {
        var snap = Current;
        if (IsNetEaseSource(snap.SourceAppUserModelId))
        {
            return userPlaylistsReader.GetPlaylistTracksAsync(playlistId, fallbackName, currentTitle, currentArtist, playbackLog.TrackedSongId);
        }

        if (IsQqMusicSource(snap.SourceAppUserModelId))
        {
            return Task.Run(() =>
            {
                long? songId = qqMusicNative.TryRead(out var read) ? read.SongId : null;
                return qqQueueReader.TryReadUserPlaylistTracks(
                    playlistId, fallbackName, songId, currentTitle, currentArtist);
            });
        }

        if (IsKugouSource(snap.SourceAppUserModelId))
        {
            return Task.Run(() =>
            {
                uint? mixSongId = kugouNative.TryRead(out var read) ? read.MixSongId : null;
                return kugouQueueReader.TryReadUserPlaylistTracks(
                    playlistId, fallbackName, mixSongId, currentTitle, currentArtist);
            });
        }

        return Task.FromResult<PlaylistSnapshot?>(null);
    }

    public Task<bool> PlaySongWithQueueAsync(string songId, string[] orderedSongIds, string playlistId = "")
    {
        var observed = Volatile.Read(ref state.Snapshot);
        if (observed.HasSession && IsQqMusicSource(observed.SourceAppUserModelId))
        {
            return PlayQqUserPlaylistSongAsync(songId, orderedSongIds, playlistId);
        }

        if (observed.HasSession && IsKugouSource(observed.SourceAppUserModelId))
        {
            return PlayKugouUserPlaylistTrackAsync(songId, playlistId);
        }

        if (observed.HasSession && IsNetEaseSource(observed.SourceAppUserModelId))
        {
            return PlayNetEaseSongWithQueueAsync(songId, orderedSongIds, playlistId);
        }

        return Task.FromResult(false);
    }

    private async Task<bool> PlayQqUserPlaylistSongAsync(string songId, string[] orderedSongIds, string playlistId)
    {
        Volatile.Write(ref lastActionError, string.Empty);
        if (string.IsNullOrWhiteSpace(songId)
            || songId.Length > 19
            || !songId.All(char.IsAsciiDigit))
        {
            return false;
        }

        var (stepCts, token) = BeginNativeStep();
        var gateTaken = false;
        try
        {
            await nativeStepGate.WaitAsync(token).ConfigureAwait(false);
            gateTaken = true;
            token.ThrowIfCancellationRequested();

            long categoryId = 0;
            if (!string.IsNullOrWhiteSpace(playlistId)
                && playlistId.StartsWith("qqpl:", StringComparison.Ordinal))
            {
                long.TryParse(
                    playlistId.AsSpan(5),
                    System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out categoryId);
            }

            var hasLive = qqMusicNative.TryRead(out var liveSample);
            var snapshotNow = Current;
            var liveQueue = qqQueueReader.TryRead(
                hasLive ? liveSample.SongId : null,
                snapshotNow.Title,
                snapshotNow.Artist);
            var alreadyInThisPlaylist = liveQueue is { Items.Count: > 0 }
                && orderedSongIds is { Length: > 0 }
                && QueueIsSamePlaylist(liveQueue.Items, orderedSongIds);

            // Only short-circuit to a 0:00 restart when the active queue ALREADY
            // is this playlist. If the same song happens to be playing inside a
            // different playlist, we still replace Cat 985 with the clicked list.
            if (alreadyInThisPlaylist
                && long.TryParse(songId, out var requestedSongId)
                && requestedSongId > 0
                && hasLive
                && liveSample.SongId == requestedSongId)
            {
                return RestartCurrentQqTrack();
            }

            var clickedIdx = orderedSongIds is { Length: > 0 }
                ? Array.FindIndex(orderedSongIds, id => string.Equals(id, songId, StringComparison.Ordinal))
                : -1;

            // Use /catplay for 1-song playlists (single-ID /playbysongid appends
            // to Cat 201 instead of replacing Cat 985) and for clicking track #0
            // in non-random mode (preserves exact original order even for 2000+
            // track playlists).
            if (categoryId > 0
                && (orderedSongIds is not { Length: > 1 }
                    || (clickedIdx == 0 && qqMusicNative.PlaybackMode != "random")))
            {
                var catOk = await Task.Run(() => qqMusicNative.TryCatPlay(categoryId), token).ConfigureAwait(false);
                if (catOk)
                {
                    return true;
                }
            }

            // Replace Cat 985 with the full playlist rotated so the clicked song
            // is first, using QQ Music's single-command comma-separated batch
            // format (100% silent, instant jump, zero old-queue pollution).
            var rotated = BuildRotatedQqSongIds(songId, orderedSongIds);
            return await Task.Run(() => qqMusicNative.TryPlaySongsQueue(rotated), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            if (gateTaken)
            {
                nativeStepGate.Release();
            }

            EndNativeStep(stepCts);
        }
    }

    private bool RestartCurrentQqTrack()
    {
        var snapshotNow = Current;
        if (!qqMusicNative.TrySeek(TimeSpan.Zero, snapshotNow.Duration))
        {
            return false;
        }

        if (!snapshotNow.IsPlaying && qqMusicNative.TryGetValidatedProcessId(out var playPid))
        {
            QqMusicWindow.TryControl(playPid, MediaControlKind.Play);
        }

        var nowTicks = playbackTimeline.RecordMutation(
            TimeSpan.Zero,
            isPlaying: true,
            holdDurationMs: 1500,
            recordOverlaySeekUptime: false);
        Volatile.Write(ref state.Snapshot, Volatile.Read(ref state.Snapshot) with
        {
            Position = TimeSpan.Zero,
            IsPlaying = true,
            PositionSampledAtTick = nowTicks,
            Error = string.Empty,
        });
        return true;
    }

    private async Task<bool> PlayNetEaseSongWithQueueAsync(string songId, string[] orderedSongIds, string playlistId)
    {
        Volatile.Write(ref lastActionError, string.Empty);
        if (string.IsNullOrWhiteSpace(songId) || songId.Any(c => !char.IsAsciiDigit(c)))
        {
            return false;
        }

        var (stepCts, token) = BeginNativeStep();
        var gateTaken = false;
        try
        {
            await nativeStepGate.WaitAsync(token).ConfigureAwait(false);
            gateTaken = true;
            token.ThrowIfCancellationRequested();

            var latest = Volatile.Read(ref state.Snapshot);
            if (!latest.HasSession || !IsNetEaseSource(latest.SourceAppUserModelId))
            {
                return false;
            }

            netEaseQueue.CancelPlaylistRebuild();
            netEaseQueue.InvalidateCachedNetEaseQueue();

            var cleanPlaylistId = (playlistId ?? string.Empty).Trim();
            var hasNumericPlaylistId = cleanPlaylistId.Length > 0 && cleanPlaylistId.All(char.IsAsciiDigit);

            var liveQueue = queueReader.TryReadWithSource(latest.Title, latest.Artist, out var activePlaylistId, playbackLog.TrackedSongId);
            var liveMatchesOrdered = liveQueue is { Items.Count: > 0 }
                && orderedSongIds is { Length: > 0 }
                && QueueBelongsToPlaylist(liveQueue.Items, orderedSongIds);
            var alreadyActivePlaylist = liveQueue is { Items.Count: > 0 }
                && liveQueue.Items.Any(i => string.Equals(i.Id, songId, StringComparison.Ordinal))
                && ((hasNumericPlaylistId && string.Equals(activePlaylistId, cleanPlaylistId, StringComparison.Ordinal))
                    || (hasNumericPlaylistId
                        && string.Equals(Volatile.Read(ref lastLoadedNetEasePlaylistId), cleanPlaylistId, StringComparison.Ordinal)
                        && liveMatchesOrdered)
                    || liveMatchesOrdered);

            var rotatedIds = BuildRotatedNetEaseSongIds(songId, orderedSongIds);

            if (alreadyActivePlaylist && liveQueue is not null)
            {
                // Already playing inside this exact playlist: jump directly to
                // the clicked track without clearing or rebuilding the queue.
                if (liveQueue.CurrentIndex >= 0
                    && liveQueue.CurrentIndex < liveQueue.Items.Count
                    && string.Equals(liveQueue.Items[liveQueue.CurrentIndex].Id, songId, StringComparison.Ordinal))
                {
                    var restartedViaCdp = await cdpBridge.TrySeekAsync(TimeSpan.Zero, token).ConfigureAwait(false);
                    if (restartedViaCdp)
                    {
                        _ = await cdpBridge.TryResumeAsync(token).ConfigureAwait(false);
                    }
                    else
                    {
                        if (!NetEaseSeekBridge.TrySeek(TimeSpan.Zero))
                        {
                            return false;
                        }

                        NetEaseSeekBridge.TryResume();
                    }

                    var nowTicks = playbackTimeline.RecordMutation(
                        TimeSpan.Zero,
                        isPlaying: true,
                        holdDurationMs: 1500,
                        recordOverlaySeekUptime: true);
                    Volatile.Write(ref state.Snapshot, Volatile.Read(ref state.Snapshot) with
                    {
                        Position = TimeSpan.Zero,
                        IsPlaying = true,
                        PositionSampledAtTick = nowTicks,
                        Error = string.Empty,
                    });
                    return true;
                }

                var jumpRes = await cdpBridge.TryPlayTrackInCurrentListAsync(songId, token).ConfigureAwait(false);
                if (jumpRes == NetEaseCdpPlayResult.Succeeded)
                {
                    netEaseQueue.InvalidateCachedNetEaseQueue();
                    return true;
                }

                if (jumpRes == NetEaseCdpPlayResult.Unavailable)
                {
                    Volatile.Write(ref lastActionError, "当前歌曲暂无音源，无法播放。");
                    return false;
                }

                if (!NetEaseSeekBridge.TryPlaySong(songId))
                {
                    return false;
                }

                netEaseQueue.InvalidateCachedNetEaseQueue();
                netEaseQueue.ScheduleConditionalNetEaseQueueRebuild(rotatedIds, Math.Min(liveQueue.Items.Count, 2));
                return true;
            }

            // Primary cross-playlist switch engine (CDP native Redux dispatch):
            // Atomically replaces NetEase's playingList in exact original order
            // and starts directly on songId with zero child processes, zero
            // window flashing, and zero SMTC disconnect.
            if (hasNumericPlaylistId)
            {
                var cdpRes = await cdpBridge.TryPlayPlaylistTrackAsync(cleanPlaylistId, songId, token).ConfigureAwait(false);
                if (cdpRes == NetEaseCdpPlayResult.Succeeded)
                {
                    Volatile.Write(ref lastLoadedNetEasePlaylistId, cleanPlaylistId);
                    netEaseQueue.InvalidateCachedNetEaseQueue();
                    return true;
                }

                if (cdpRes == NetEaseCdpPlayResult.Unavailable)
                {
                    // Never fall back to orpheus:// clear+play for a known
                    // no-copyright/unplayable track — keep the current song and
                    // SMTC session completely undisturbed!
                    Volatile.Write(ref lastActionError, "当前歌曲暂无音源，无法播放。");
                    return false;
                }
            }

            // Fallback engine (1.4.1.1 orpheus:// flow) when NetEase was not
            // launched with local CDP or if CDP dispatch did not succeed:
            // 1. Clear the previous playingList via official onWebMessage
            //    playingList/clear so zero old songs survive and track #1 is
            //    NEVER played first.
            // 2. Immediately play the exact clicked song via play/song.
            // 3. Append the remaining songs of the clicked playlist in exact
            //    sequential order via reverse-ordered 50-ID addToNext chunks.
            if (liveQueue is { Items.Count: > 0 })
            {
                // NetEase briefly unregisters its Windows SMTC session while
                // playingList is empty (~200-400ms). Hold the current NetEase
                // snapshot across the handoff so we never flicker to another
                // paused player or "no session".
                Volatile.Write(ref netEaseReplaceHoldUntilTicks, Environment.TickCount64 + 3500);
                if (NetEaseSeekBridge.TryClearPlayingList())
                {
                    // Wait for playingList to flush empty AND give NetEase's
                    // audio_player.cpp ~220ms to finish Clear End! so play/song
                    // is never dropped mid-teardown.
                    var queueEmptied = false;
                    for (var attempt = 0; attempt < 16; attempt++)
                    {
                        await Task.Delay(50, token).ConfigureAwait(false);
                        if (queueReader.IsQueueFileEmptyFast())
                        {
                            queueEmptied = true;
                            break;
                        }
                    }

                    if (queueEmptied)
                    {
                        await Task.Delay(220, token).ConfigureAwait(false);
                    }
                }
            }

            token.ThrowIfCancellationRequested();
            if (!NetEaseSeekBridge.TryPlaySong(songId))
            {
                Volatile.Write(ref netEaseReplaceHoldUntilTicks, 0);
                return false;
            }

            // Confirm NetEase actually populated playingList before scheduling
            // addToNext. If the client dropped play/song during audio teardown,
            // retry once so NetEase is never left stranded with an empty queue
            // and an unregistered SMTC session.
            var playConfirmed = false;
            for (var attempt = 0; attempt < 16; attempt++)
            {
                await Task.Delay(75, token).ConfigureAwait(false);
                if (!queueReader.IsQueueFileEmptyFast())
                {
                    playConfirmed = true;
                    break;
                }
            }

            if (!playConfirmed)
            {
                token.ThrowIfCancellationRequested();
                Volatile.Write(ref netEaseReplaceHoldUntilTicks, Environment.TickCount64 + 3000);
                if (!NetEaseSeekBridge.TryPlaySong(songId))
                {
                    Volatile.Write(ref netEaseReplaceHoldUntilTicks, 0);
                    return false;
                }

                for (var attempt = 0; attempt < 12; attempt++)
                {
                    await Task.Delay(75, token).ConfigureAwait(false);
                    if (!queueReader.IsQueueFileEmptyFast())
                    {
                        playConfirmed = true;
                        break;
                    }
                }
            }

            Volatile.Write(ref lastLoadedNetEasePlaylistId, cleanPlaylistId);
            netEaseQueue.InvalidateCachedNetEaseQueue();
            if (rotatedIds.Count > 1 && playConfirmed)
            {
                netEaseQueue.ScheduleNetEaseQueueRebuild(rotatedIds, initialDelayMs: 350);
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            if (gateTaken)
            {
                nativeStepGate.Release();
            }

            EndNativeStep(stepCts);
        }
    }

    public Task<bool> PlayUserPlaylistAsync(string playlistId) =>
        PlayUserPlaylistOffGateAsync(playlistId);

    private async Task<bool> PlayUserPlaylistOffGateAsync(string playlistId)
    {
        if (lifetime.IsCancellationRequested)
        {
            return false;
        }

        var (stepCts, stepToken) = BeginNativeStep();
        var stepTaken = false;
        try
        {
            await nativeStepGate.WaitAsync(stepToken).ConfigureAwait(false);
            stepTaken = true;
            if (lifetime.IsCancellationRequested)
            {
                return false;
            }

            var observed = Volatile.Read(ref state.Snapshot);
            var sourceId = observed.SourceAppUserModelId;
            if (!observed.HasSession || string.IsNullOrEmpty(sourceId))
            {
                return false;
            }

            if (IsKugouSource(sourceId))
            {
                if (!kugouNative.TryGetValidatedProcessId(out var kugouPid)
                    || !kugouQueueReader.TryReadPlaylistPlayTargets(playlistId, out var targets, out _))
                {
                    return false;
                }

                stepToken.ThrowIfCancellationRequested();
                var ok = KugouNativeWindow.TryReplaceQueueAndPlay(kugouPid, playlistId, targets, 0)
                    ? NotifyKugouReplaceAndReturnTrue(targets, 0)
                    : TryPlayKugouTarget(kugouPid, targets[0]);
                if (!ok)
                {
                    return false;
                }

                var nowTicks = playbackTimeline.RecordMutation(
                    TimeSpan.Zero,
                    isPlaying: true,
                    holdDurationMs: 0,
                    recordOverlaySeekUptime: false);
                Volatile.Write(ref state.Snapshot, Volatile.Read(ref state.Snapshot) with
                {
                    IsPlaying = true,
                    Position = TimeSpan.Zero,
                    PositionSampledAtTick = nowTicks,
                    Error = string.Empty,
                });
                return true;
            }

            if (IsNetEaseSource(sourceId))
            {
                if (string.IsNullOrWhiteSpace(playlistId) || playlistId.Any(c => !char.IsAsciiDigit(c)))
                {
                    return false;
                }

                netEaseQueue.CancelPlaylistRebuild();
                netEaseQueue.InvalidateCachedNetEaseQueue();
                Volatile.Write(ref lastLoadedNetEasePlaylistId, playlistId);

                var cdpRes = await cdpBridge.TryPlayPlaylistTrackAsync(playlistId, songId: null, stepToken).ConfigureAwait(false);
                if (cdpRes == NetEaseCdpPlayResult.Succeeded)
                {
                    return true;
                }

                if (cdpRes == NetEaseCdpPlayResult.Unavailable)
                {
                    Volatile.Write(ref lastActionError, "该歌单暂无可播放音源。");
                    return false;
                }

                stepToken.ThrowIfCancellationRequested();
                if (NetEaseSeekBridge.TryPlayPlaylist(playlistId))
                {
                    return true;
                }

                // Fallback: if direct playlist protocol call failed, try cached track IDs from webdb.dat.
                var trackIds = userPlaylistsReader.TryGetTrackIds(playlistId);
                if (trackIds is null || trackIds.Count == 0)
                {
                    return false;
                }

                stepToken.ThrowIfCancellationRequested();
                if (!NetEaseSeekBridge.TryPlaySong(trackIds[0]))
                {
                    return false;
                }

                if (trackIds.Count > 1)
                {
                    netEaseQueue.ScheduleNetEaseQueueRebuild(BuildRotatedNetEaseSongIds(trackIds[0], trackIds));
                }

                return true;
            }

            if (IsQqMusicSource(sourceId))
            {
                if (!playlistId.StartsWith("qqpl:", StringComparison.Ordinal)
                    || !long.TryParse(
                        playlistId.AsSpan(5),
                        System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture,
                        out var categoryId)
                    || categoryId <= 0)
                {
                    return false;
                }

                stepToken.ThrowIfCancellationRequested();
                var ok = qqMusicNative.TryCatPlay(categoryId);
                if (!ok)
                {
                    return false;
                }

                var nowTicks = playbackTimeline.RecordMutation(
                    TimeSpan.Zero,
                    isPlaying: true,
                    holdDurationMs: 0,
                    recordOverlaySeekUptime: false);
                Volatile.Write(ref state.Snapshot, Volatile.Read(ref state.Snapshot) with
                {
                    IsPlaying = true,
                    Position = TimeSpan.Zero,
                    PositionSampledAtTick = nowTicks,
                });
                return true;
            }

            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            if (stepTaken)
            {
                nativeStepGate.Release();
            }

            EndNativeStep(stepCts);
        }
    }

    private bool NotifyKugouReplaceAndReturnTrue(IReadOnlyList<KugouPlayTarget> targets, int startIndex)
    {
        kugouQueueReader.NotifyPendingQueueReplace(targets, startIndex);
        return true;
    }

    public PlaylistSnapshot? GetPlaylist(string currentTitle, string currentArtist)
    {
        var snap = Current;
        if (IsNetEaseSource(snap.SourceAppUserModelId))
        {
            var playlist = queueReader.TryRead(currentTitle, currentArtist, playbackLog.TrackedSongId);
            if (playlist is not null)
            {
                netEaseQueue.Remember(playlist);
            }

            return playlist;
        }

        if (IsQqMusicSource(snap.SourceAppUserModelId))
        {
            long? songId = qqMusicNative.TryRead(out var qqSample) ? qqSample.SongId : null;
            var playlist = qqQueueReader.TryRead(songId, currentTitle, currentArtist);
            if (playlist is not null)
            {
                return playlist;
            }
        }

        if (IsKugouSource(snap.SourceAppUserModelId))
        {
            uint? mixSongId = kugouNative.TryRead(out var kugouSample)
                ? kugouSample.MixSongId
                : null;
            var playlist = kugouQueueReader.TryRead(mixSongId, currentTitle, currentArtist);
            if (playlist is not null)
            {
                return playlist;
            }
        }

        return history.GetPlaylist(snap);
    }

    private void CancelNativeStep()
    {
        var previous = Interlocked.Exchange(ref nativeStepCts, null);
        if (previous is not null)
        {
            try
            {
                previous.Cancel();
            }
            catch
            {
            }
        }
    }

    private (CancellationTokenSource Cts, CancellationToken Token) BeginNativeStep()
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        var token = cts.Token;
        var previous = Interlocked.Exchange(ref nativeStepCts, cts);
        if (previous is not null)
        {
            try
            {
                previous.Cancel();
            }
            catch
            {
            }
        }

        return (cts, token);
    }

    private void EndNativeStep(CancellationTokenSource cts)
    {
        Interlocked.CompareExchange(ref nativeStepCts, null, cts);
        try
        {
            cts.Dispose();
        }
        catch
        {
        }
    }

    private void SetNativePlaylistError(string message)
    {
        Volatile.Write(ref lastActionError, message ?? string.Empty);
    }

    private async Task<bool> PlayPlaylistItemOnWinRtThreadAsync(string songId)
    {
        // Session-history navigation needs the thread-bound GSMTC object. The
        // NetEase path below uses its protocol bridge and can be handled ahead
        // of a slow refresh, so a refresh never makes a click wait for seconds.
        var observed = Volatile.Read(ref state.Snapshot);
        if (!songId.StartsWith("hist:", StringComparison.Ordinal)
            && IsNetEaseSource(observed.SourceAppUserModelId))
        {
            return await PlayNetEasePlaylistItemFastAsync(songId, observed);
        }

        List<string>? netEaseRebuildOrder = null;
        if (!await session.EnterAsync())
        {
            return false;
        }

        try
        {
            var source = session.SourceOnDispatcher();
            if (source is null)
            {
                return false;
            }

            // Session history playlist navigation for QQ Music & other SMTC players.
            if (songId.StartsWith("hist:", StringComparison.Ordinal))
            {
                if (!int.TryParse(songId.AsSpan(5), out var targetIndex))
                {
                    return false;
                }

                if (!history.TryGetDelta(targetIndex, out var delta)) return false;

                if (delta == 0)
                {
                    return await session.SeekAsync(TimeSpan.Zero);
                }

                var steps = Math.Min(Math.Abs(delta), 15);
                var stepCommand = delta > 0 ? MediaControlKind.Next : MediaControlKind.Previous;
                var anyAccepted = false;
                for (var step = 0; step < steps; step++)
                {
                    var ok = await session.ControlAsync(stepCommand);
                    if (!ok)
                    {
                        break;
                    }

                    anyAccepted = true;
                    if (step + 1 < steps)
                    {
                        await Task.Delay(90);
                    }
                }

                return anyAccepted;
            }

            if (IsQqMusicSource(source)
                || IsKugouSource(source))
            {
                return false;
            }

            if (!IsNetEaseSource(source))
            {
                return false;
            }

            var snapshot = queueReader.TryRead(Current.Title, Current.Artist, playbackLog.TrackedSongId);
            if (snapshot is null || snapshot.Items.Count == 0)
            {
                return false;
            }

            var selectedIndex = -1;
            for (var index = 0; index < snapshot.Items.Count; index++)
            {
                if (snapshot.Items[index].Id == songId)
                {
                    selectedIndex = index;
                    break;
                }
            }

            if (selectedIndex < 0)
            {
                return false;
            }

            if (selectedIndex == snapshot.CurrentIndex)
            {
                // play/song is a no-op when it targets the already-playing
                // track; just restart it without rebuilding the queue.
                var restartedViaCdp = await cdpBridge.TrySeekAsync(TimeSpan.Zero, lifetime).ConfigureAwait(true);
                if (restartedViaCdp)
                {
                    _ = await cdpBridge.TryResumeAsync(lifetime).ConfigureAwait(true);
                }
                else
                {
                    if (!NetEaseSeekBridge.TrySeek(TimeSpan.Zero))
                    {
                        return false;
                    }

                    NetEaseSeekBridge.TryResume();
                }

                var nowTicks = playbackTimeline.RecordMutation(
                    TimeSpan.Zero,
                    isPlaying: true,
                    holdDurationMs: 1500,
                    recordOverlaySeekUptime: true);
                Volatile.Write(ref state.Snapshot, Volatile.Read(ref state.Snapshot) with
                {
                    Position = TimeSpan.Zero,
                    IsPlaying = true,
                    PositionSampledAtTick = nowTicks,
                });
                return true;
            }

            // Cancel any in-flight queue rebuild from a previous click before
            // starting the newly chosen track.
            netEaseQueue.CancelPlaylistRebuild();

            var cdpJump = await cdpBridge.TryPlayTrackInCurrentListAsync(songId, lifetime).ConfigureAwait(true);
            if (cdpJump == NetEaseCdpPlayResult.Succeeded)
            {
                netEaseQueue.InvalidateCachedNetEaseQueue();
                return true;
            }

            if (cdpJump == NetEaseCdpPlayResult.Unavailable)
            {
                Volatile.Write(ref lastActionError, "当前歌曲暂无音源，无法播放。");
                return false;
            }

            var orderedIds = new List<string>(snapshot.Items.Count) { songId };
            for (var offset = 1; offset < snapshot.Items.Count; offset++)
            {
                orderedIds.Add(snapshot.Items[(selectedIndex + offset) % snapshot.Items.Count].Id);
            }

            if (!NetEaseSeekBridge.TryPlaySong(songId))
            {
                return false;
            }

            netEaseQueue.InvalidateCachedNetEaseQueue();
            netEaseRebuildOrder = orderedIds;
        }
        finally
        {
            session.Leave();
        }

        // Rebuild the rest of the NetEase queue asynchronously off the WinRT
        // gate only if a legacy NetEase 2.x client shrunk playingList to <= 1.
        if (netEaseRebuildOrder is { Count: > 1 })
        {
            netEaseQueue.ScheduleConditionalNetEaseQueueRebuild(netEaseRebuildOrder, Math.Min(netEaseRebuildOrder.Count, 2));
        }

        return true;
    }

    private async Task<bool> PlayQqQueueItemOffGateAsync(string songId)
    {
        Volatile.Write(ref lastActionError, string.Empty);
        if (string.IsNullOrWhiteSpace(songId)
            || songId.Length > 19
            || !songId.All(char.IsAsciiDigit))
        {
            return false;
        }

        var (stepCts, token) = BeginNativeStep();
        var gateTaken = false;
        try
        {
            await nativeStepGate.WaitAsync(token).ConfigureAwait(false);
            gateTaken = true;
            token.ThrowIfCancellationRequested();

            long? liveSongId = qqMusicNative.TryRead(out var sample) ? sample.SongId : null;
            if (long.TryParse(songId, out var requestedSongId)
                && requestedSongId > 0
                && liveSongId == requestedSongId)
            {
                return RestartCurrentQqTrack();
            }

            var snapshotNow = Current;
            var queue = qqQueueReader.TryRead(liveSongId, snapshotNow.Title, snapshotNow.Artist);
            if (queue is { Items.Count: 1 })
            {
                return RestartCurrentQqTrack();
            }

            var queueIds = queue is { Items.Count: > 0 }
                ? queue.Items.Select(item => item.Id).ToArray()
                : Array.Empty<string>();
            var rotated = BuildRotatedQqSongIds(songId, queueIds);
            return await Task.Run(() => qqMusicNative.TryPlaySongsQueue(rotated), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            if (gateTaken)
            {
                nativeStepGate.Release();
            }

            EndNativeStep(stepCts);
        }
    }

    private async Task<bool> PlayKugouUserPlaylistTrackAsync(string songId, string playlistId = "")
    {
        Volatile.Write(ref lastActionError, string.Empty);
        if (!songId.StartsWith("kgup:", StringComparison.Ordinal))
        {
            return false;
        }

        var (stepCts, token) = BeginNativeStep();
        var gateTaken = false;
        try
        {
            await nativeStepGate.WaitAsync(token).ConfigureAwait(false);
            gateTaken = true;
            token.ThrowIfCancellationRequested();

            if (!kugouNative.TryGetValidatedProcessId(out var pid))
            {
                SetNativePlaylistError("未连接到酷狗音乐进程。");
                return false;
            }

            var hasLive = kugouNative.TryRead(out var sample);
            var snapshotNow = Current;
            List<KugouPlayTarget> playlistTargets = [];
            List<string> playlistItemIds = [];
            var hasPlaylist = !string.IsNullOrWhiteSpace(playlistId)
                && kugouQueueReader.TryReadPlaylistPlayTargets(playlistId, out playlistTargets, out playlistItemIds);
            var clickedIndex = hasPlaylist
                ? playlistItemIds.FindIndex(id => string.Equals(id, songId, StringComparison.Ordinal))
                : -1;

            KugouPlayTarget playTarget = default;
            var hasTarget = clickedIndex >= 0 && clickedIndex < playlistTargets.Count;
            if (hasTarget)
            {
                playTarget = playlistTargets[clickedIndex];
            }
            else if (!string.IsNullOrWhiteSpace(playlistId))
            {
                hasTarget = kugouQueueReader.TryReadSongPlayTarget(playlistId, songId, out playTarget);
            }

            var liveQueue = kugouQueueReader.TryRead(
                hasLive ? sample.MixSongId : null,
                snapshotNow.Title,
                snapshotNow.Artist);
            var alreadyInThisPlaylist = hasPlaylist && KugouQueueMatchesTargets(liveQueue, playlistTargets);

            // Only short-circuit to a 0:00 restart if KuGou's active queue
            // ALREADY is this playlist AND the clicked song is already playing.
            if (alreadyInThisPlaylist
                && hasTarget
                && ((hasLive && playTarget.MixSongId > 0 && sample.MixSongId == playTarget.MixSongId)
                    || (!string.IsNullOrWhiteSpace(playTarget.Title)
                        && string.Equals(playTarget.Title.Trim(), snapshotNow.Title.Trim(), StringComparison.OrdinalIgnoreCase)
                        && (string.IsNullOrWhiteSpace(playTarget.Artist)
                            || string.IsNullOrWhiteSpace(snapshotNow.Artist)
                            || playTarget.Artist.Contains(snapshotNow.Artist, StringComparison.OrdinalIgnoreCase)
                            || snapshotNow.Artist.Contains(playTarget.Artist, StringComparison.OrdinalIgnoreCase)))))
            {
                var restarted = hasLive && kugouNative.TrySeek(TimeSpan.Zero, sample.Duration);
                var resumed = false;
                if (!snapshotNow.IsPlaying)
                {
                    resumed = KugouNativeWindow.TryControl(pid, MediaControlKind.Play);
                }

                if (restarted || resumed)
                {
                    var newPos = restarted ? TimeSpan.Zero : snapshotNow.Position;
                    var nowTicks = playbackTimeline.RecordMutation(
                        newPos,
                        isPlaying: true,
                        holdDurationMs: restarted ? 1500 : 0,
                        recordOverlaySeekUptime: false);
                    Volatile.Write(ref state.Snapshot, Volatile.Read(ref state.Snapshot) with
                    {
                        Position = newPos,
                        IsPlaying = true,
                        PositionSampledAtTick = nowTicks,
                        Error = string.Empty,
                    });
                    return true;
                }
            }

            // Replace KuGou's active play queue with the entire selected playlist
            // and jump directly to the clicked song (100% silent via TaskListener
            // WM_COPYDATA dwData=0x14, wParam=0, QueueInfo.Clear="1" + Index).
            if (hasPlaylist && clickedIndex >= 0)
            {
                var replaced = await Task.Run(
                    () => KugouNativeWindow.TryReplaceQueueAndPlay(pid, playlistId, playlistTargets, clickedIndex),
                    token).ConfigureAwait(false);
                if (replaced)
                {
                    kugouQueueReader.NotifyPendingQueueReplace(playlistTargets, clickedIndex);
                    playbackTimeline.RecordMutation(
                        TimeSpan.Zero,
                        isPlaying: true,
                        holdDurationMs: 0,
                        recordOverlaySeekUptime: false);
                    await Task.Delay(250, token).ConfigureAwait(false);
                    return true;
                }
            }

            // Fallback (e.g., purely local imported file without MixSongId/Hash).
            if (hasTarget)
            {
                var ok = await Task.Run(() => TryPlayKugouTarget(pid, playTarget), token).ConfigureAwait(false);
                if (ok)
                {
                    playbackTimeline.RecordMutation(
                        TimeSpan.Zero,
                        isPlaying: true,
                        holdDurationMs: 0,
                        recordOverlaySeekUptime: false);
                    await Task.Delay(250, token).ConfigureAwait(false);
                    return true;
                }
            }

            // Final fallback: parse MixSongID directly from songId if DB lookup missed.
            if (!songId.StartsWith("kgup:local:", StringComparison.Ordinal))
            {
                var rem = songId.AsSpan(5);
                var sep = rem.IndexOf(':');
                if (sep > 0
                    && uint.TryParse(
                        rem[..sep],
                        System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture,
                        out var parsedMixId)
                    && parsedMixId > 0)
                {
                    var ok = await Task.Run(
                        () => KugouNativeWindow.TryPlayOnlineSong(pid, parsedMixId, null, null, null),
                        token).ConfigureAwait(false);
                    if (ok)
                    {
                        await Task.Delay(250, token).ConfigureAwait(false);
                        return true;
                    }
                }
            }

            SetNativePlaylistError("未能切换至该酷狗歌曲，请确认歌曲文件有效或网络正常。");
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            if (gateTaken)
            {
                nativeStepGate.Release();
            }

            EndNativeStep(stepCts);
        }
    }

    private static bool TryPlayKugouTarget(int pid, KugouPlayTarget target)
    {
        if (!string.IsNullOrWhiteSpace(target.LocalFilePath) && File.Exists(target.LocalFilePath))
        {
            return KugouNativeWindow.TryPlayLocalFile(pid, target.LocalFilePath);
        }

        if (target.MixSongId > 0 || !string.IsNullOrWhiteSpace(target.FileHash))
        {
            return KugouNativeWindow.TryPlayOnlineSong(
                pid,
                target.MixSongId,
                target.FileHash,
                target.Title,
                target.Artist);
        }

        return false;
    }

    private async Task<bool> PlayKugouQueueItemOffGateAsync(string songId)
    {
        Volatile.Write(ref lastActionError, string.Empty);
        var (stepCts, token) = BeginNativeStep();
        var gateTaken = false;
        try
        {
            await nativeStepGate.WaitAsync(token).ConfigureAwait(false);
            gateTaken = true;
            return await StepKugouQueueLockedAsync(songId, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            if (gateTaken)
            {
                nativeStepGate.Release();
            }

            EndNativeStep(stepCts);
        }
    }

    private async Task<bool> StepKugouQueueLockedAsync(string songId, CancellationToken token)
    {
        if (!songId.StartsWith("kg:", StringComparison.Ordinal))
        {
            return false;
        }

        var hasLive = kugouNative.TryRead(out var sample);
        var snapshotNow = Current;
        var queue = kugouQueueReader.TryRead(
            hasLive ? sample.MixSongId : null,
            snapshotNow.Title,
            snapshotNow.Artist);
        if (queue is null || queue.CurrentIndex < 0)
        {
            return false;
        }

        var targetIndex = -1;
        for (var i = 0; i < queue.Items.Count; i++)
        {
            if (string.Equals(queue.Items[i].Id, songId, StringComparison.Ordinal))
            {
                targetIndex = i;
                break;
            }
        }

        if (targetIndex < 0)
        {
            return false;
        }

        if (targetIndex == queue.CurrentIndex)
        {
            var seeked = hasLive && kugouNative.TrySeek(TimeSpan.Zero, sample.Duration);
            var started = false;
            if (!snapshotNow.IsPlaying && kugouNative.TryGetValidatedProcessId(out var playPid))
            {
                started = KugouNativeWindow.TryControl(playPid, MediaControlKind.Play);
            }

            if (!seeked && !started)
            {
                return false;
            }

            var newPos = seeked ? TimeSpan.Zero : snapshotNow.Position;
            var nowTicks = playbackTimeline.RecordMutation(
                newPos,
                isPlaying: true,
                holdDurationMs: seeked ? 1500 : 0,
                recordOverlaySeekUptime: false);
            Volatile.Write(ref state.Snapshot, Volatile.Read(ref state.Snapshot) with
            {
                Position = newPos,
                IsPlaying = true,
                PositionSampledAtTick = nowTicks,
                Error = string.Empty,
            });
            return true;
        }

        if (!kugouNative.TryGetValidatedProcessId(out var pid))
        {
            return false;
        }

        // Jump straight to targetIndex inside the live queue while keeping the
        // exact live queue intact (no duplicate entries appended to KuGou's
        // PlayQueueAssistItem_*). For 1-step adjacent clicks in non-random mode
        // a single Next/Previous message is equally instant and handles purely
        // local files too; for everything else use TryReplaceQueueAndPlay first.
        var mode = kugouNative.PlaybackMode;
        var delta = ComputeShortestStepDelta(
            queue.CurrentIndex, targetIndex, queue.Items.Count, allowWrap: mode == "cycle");
        var steps = Math.Abs(delta);
        if (mode == "random" || steps > 1)
        {
            if (kugouQueueReader.TryReadPlaylistPlayTargets(null, out var liveTargets, out var liveIds))
            {
                var liveTargetIdx = liveIds.FindIndex(id => string.Equals(id, songId, StringComparison.Ordinal));
                if (liveTargetIdx >= 0
                    && await Task.Run(
                        () => KugouNativeWindow.TryReplaceQueueAndPlay(pid, "livequeue", liveTargets, liveTargetIdx),
                        token).ConfigureAwait(false))
                {
                    kugouQueueReader.NotifyPendingQueueReplace(liveTargets);
                    playbackTimeline.RecordMutation(
                        TimeSpan.Zero,
                        isPlaying: true,
                        holdDurationMs: 0,
                        recordOverlaySeekUptime: false);
                    await Task.Delay(250, token).ConfigureAwait(false);
                    return true;
                }
            }

            if (mode == "random" || steps > 3)
            {
                if (kugouQueueReader.TryReadSongPlayTarget(null, songId, out var directTarget)
                    && await Task.Run(() => TryPlayKugouTarget(pid, directTarget), token).ConfigureAwait(false))
                {
                    await Task.Delay(250, token).ConfigureAwait(false);
                    return true;
                }

                if (mode == "random")
                {
                    SetNativePlaylistError("酷狗音乐随机播放模式下未能直接跳转该曲目。");
                    return false;
                }

                if (steps > 30)
                {
                    SetNativePlaylistError("目标歌曲距离当前曲目超过 30 首且未能直接跳转。");
                    return false;
                }
            }
        }

        uint targetMixSongId = 0;
        var sep = songId.IndexOf(':', 3);
        if (sep > 3)
        {
            uint.TryParse(
                songId.AsSpan(3, sep - 3),
                System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,
                out targetMixSongId);
        }

        var command = delta > 0 ? MediaControlKind.Next : MediaControlKind.Previous;
        for (var i = 0; i < steps; i++)
        {
            token.ThrowIfCancellationRequested();
            if (!KugouNativeWindow.TryControl(pid, command))
            {
                return false;
            }

            await Task.Delay(350, token).ConfigureAwait(false);
            if (targetMixSongId != 0
                && kugouNative.TryRead(out var live)
                && live.MixSongId == targetMixSongId)
            {
                break;
            }
        }

        await Task.Delay(250, token).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> PlayNetEasePlaylistItemFastAsync(string songId, MediaSnapshot observed)
    {
        var snapshot = netEaseQueue.GetCachedNetEaseQueue(observed.Title, observed.Artist);
        snapshot ??= queueReader.TryRead(observed.Title, observed.Artist, playbackLog.TrackedSongId);
        if (snapshot is null || snapshot.Items.Count == 0)
        {
            return false;
        }

        var selectedIndex = snapshot.Items.FindIndex(item => string.Equals(item.Id, songId, StringComparison.Ordinal));
        if (selectedIndex < 0)
        {
            return false;
        }

        var selectedItem = snapshot.Items[selectedIndex];
        if (selectedItem.IsPlayable == false)
        {
            Volatile.Write(ref lastActionError, $"无法播放《{selectedItem.Title}》：{selectedItem.AvailabilityReason}。");
            return false;
        }

        Volatile.Write(ref lastActionError, string.Empty);

        // Serialize against PlayNetEaseSongWithQueueAsync / PlayUserPlaylistOffGateAsync
        // via nativeStepGate without waiting behind a slow WinRT refresh gate.
        var (stepCts, stepToken) = BeginNativeStep();
        var stepTaken = false;
        try
        {
            await nativeStepGate.WaitAsync(stepToken).ConfigureAwait(false);
            stepTaken = true;
            if (lifetime.IsCancellationRequested)
            {
                return false;
            }

            var latest = Volatile.Read(ref state.Snapshot);
            if (!latest.HasSession || !IsNetEaseSource(latest.SourceAppUserModelId))
            {
                return false;
            }

            if (selectedIndex == snapshot.CurrentIndex)
            {
                var restartedViaCdp = await cdpBridge.TrySeekAsync(TimeSpan.Zero, stepToken).ConfigureAwait(false);
                if (restartedViaCdp)
                {
                    _ = await cdpBridge.TryResumeAsync(stepToken).ConfigureAwait(false);
                }
                else
                {
                    stepToken.ThrowIfCancellationRequested();
                    if (!NetEaseSeekBridge.TrySeek(TimeSpan.Zero))
                    {
                        return false;
                    }

                    NetEaseSeekBridge.TryResume();
                }

                var nowTicks = playbackTimeline.RecordMutation(
                    TimeSpan.Zero,
                    isPlaying: true,
                    holdDurationMs: 1500,
                    recordOverlaySeekUptime: true);
                Volatile.Write(ref state.Snapshot, Volatile.Read(ref state.Snapshot) with
                {
                    Position = TimeSpan.Zero,
                    IsPlaying = true,
                    PositionSampledAtTick = nowTicks,
                    Error = string.Empty,
                });
                return true;
            }

            netEaseQueue.CancelPlaylistRebuild();
            var cdpJump = await cdpBridge.TryPlayTrackInCurrentListAsync(songId, stepToken).ConfigureAwait(false);
            if (cdpJump == NetEaseCdpPlayResult.Succeeded)
            {
                netEaseQueue.InvalidateCachedNetEaseQueue();
                return true;
            }

            if (cdpJump == NetEaseCdpPlayResult.Unavailable)
            {
                Volatile.Write(ref lastActionError, "当前歌曲暂无音源，无法播放。");
                return false;
            }

            stepToken.ThrowIfCancellationRequested();
            var orderedIds = new List<string>(snapshot.Items.Count) { songId };
            for (var offset = 1; offset < snapshot.Items.Count; offset++)
            {
                orderedIds.Add(snapshot.Items[(selectedIndex + offset) % snapshot.Items.Count].Id);
            }

            if (!NetEaseSeekBridge.TryPlaySong(songId))
            {
                return false;
            }

            netEaseQueue.InvalidateCachedNetEaseQueue();
            netEaseQueue.ScheduleConditionalNetEaseQueueRebuild(orderedIds, Math.Min(snapshot.Items.Count, 2));
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            if (stepTaken)
            {
                nativeStepGate.Release();
            }

            EndNativeStep(stepCts);
        }
    }
}
