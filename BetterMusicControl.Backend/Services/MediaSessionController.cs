using System.Diagnostics;
using System.Text.Json;
using BetterMusicControl.Core;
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
    private readonly NetEaseUserPlaylistsReader userPlaylistsReader;
    private readonly QqMusicNativeAdapter qqMusicNative = new();
    private readonly KugouMusicNativeAdapter kugouNative = new();
    private readonly QqMusicQueueReader qqQueueReader;
    private readonly KugouQueueReader kugouQueueReader;
    private readonly WinRtDispatcher dispatcher = new();
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly SemaphoreSlim nativeStepGate = new(1, 1);
    private readonly CancellationTokenSource disposeCts = new();
    private readonly object historyGate = new();
    private readonly object netEaseQueueCacheGate = new();
    private readonly object timelineStateGate = new();
    private readonly List<PlaylistItem> sessionHistory = [];
    private readonly string historyFilePath;
    private string sessionHistorySource = string.Empty;
    private int sessionHistoryIndex = -1;
    private GlobalSystemMediaTransportControlsSessionManager? manager;
    private GlobalSystemMediaTransportControlsSession? session;
    private GlobalSystemMediaTransportControlsSession? subscribedSession;
    private MediaRefreshOptions? lastRefreshOptions;
    private int eventRefreshPending;
    private CancellationTokenSource? playlistRebuildCts;
    private CancellationTokenSource? nativeStepCts;
    private string lastActionError = string.Empty;

    public string LastActionError => Volatile.Read(ref lastActionError);
    private readonly PlaybackIdentity identity = new();
    private MediaSnapshot current = MediaSnapshot.Initial;
    private long timelineStartTicks;
    private long timelineEndTicks;
    private long timelineMinSeekTicks;
    private long timelineMaxSeekTicks;
    private long timelineTrackKey;
    private bool hasObservedInitialTrack;
    private TimeSpan localPosition;
    private DateTime localLastUtc;
    private bool localWasPlaying;
    private long seekHoldUntilTicks;
    private long lastOverlaySeekUptimeMs;
    private long timelineMutationEpoch;
    private long localAtEndSinceTicks;
    private DateTimeOffset lastSmtcTimelineUpdatedTime;
    private DateTimeOffset staleSmtcTimelineUpdatedTime;
    private long staleSmtcTimelineUntilTicks;
    private string smtcPauseTrackKey = string.Empty;
    private bool smtcObservedPausedOnTrack;
    private DateTimeOffset smtcPausedLastUpdatedTime;
    private DateTimeOffset smtcLastResumeUtc;
    private string netEaseLookupKey = string.Empty;
    private PlaylistItem? netEaseRecording;
    private long nextQueueRetryTick;
    private int mediaRevision;
    private int lastCoverRevision;
    private long nextNetEaseCoverCheck;
    private string netEaseCoverUrl = string.Empty;
    private string pendingPlaybackMode = string.Empty;
    private long pendingPlaybackModeUntilTicks;
    private string cachedCoverTrackKey = string.Empty;
    private string cachedCoverPath = string.Empty;
    private string cachedBlurredPath = string.Empty;
    private long cachedCoverExistsCheckedTick;
    private long cachedBlurredExistsCheckedTick;
    private System.Numerics.Vector4 cachedCoverAccent;
    private long coverTrackSettleUntilTicks;
    private PlaylistSnapshot? cachedNetEaseQueue;
    private long cachedNetEaseQueueAtTicks;
    private string lastLoadedNetEasePlaylistId = string.Empty;
    private long netEaseReplaceHoldUntilTicks;

    public MediaSessionController(ArtworkCache artwork)
    {
        this.artwork = artwork;
        userPlaylistsReader = new NetEaseUserPlaylistsReader(artwork.CacheDirectory);
        qqQueueReader = new QqMusicQueueReader(artwork.CacheDirectory);
        kugouQueueReader = new KugouQueueReader(artwork.CacheDirectory);
        historyFilePath = Path.Combine(artwork.CacheDirectory, "session-history.json");
        LoadSessionHistory();
        playbackLog.Initialize();
    }

    public MediaSnapshot Current => Volatile.Read(ref current);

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

    public Task<bool> PlayPlaylistItemAsync(string songId)
    {
        var observed = Volatile.Read(ref current);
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

        return dispatcher.InvokeAsync(() => PlayPlaylistItemOnWinRtThreadAsync(songId));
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
        var observed = Volatile.Read(ref current);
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

    private static List<string> BuildRotatedQqSongIds(string targetSongId, IReadOnlyList<string>? sourceIds)
    {
        const int maxCount = 1500;
        var result = new List<string>(Math.Min(sourceIds?.Count ?? 1, maxCount)) { targetSongId };
        if (sourceIds is null || sourceIds.Count <= 1)
        {
            return result;
        }

        var startIdx = -1;
        for (var i = 0; i < sourceIds.Count; i++)
        {
            if (string.Equals(sourceIds[i], targetSongId, StringComparison.Ordinal))
            {
                startIdx = i;
                break;
            }
        }

        var seen = new HashSet<string>(StringComparer.Ordinal) { targetSongId };
        if (startIdx >= 0)
        {
            for (var offset = 1; offset < sourceIds.Count && result.Count < maxCount; offset++)
            {
                var candidate = sourceIds[(startIdx + offset) % sourceIds.Count];
                if (!string.IsNullOrWhiteSpace(candidate) && seen.Add(candidate))
                {
                    result.Add(candidate);
                }
            }
        }
        else
        {
            foreach (var candidate in sourceIds)
            {
                if (result.Count >= maxCount)
                {
                    break;
                }

                if (!string.IsNullOrWhiteSpace(candidate) && seen.Add(candidate))
                {
                    result.Add(candidate);
                }
            }
        }

        return result;
    }

    private long RecordOptimisticTimelineMutation(
        TimeSpan position,
        bool isPlaying,
        long holdDurationMs,
        bool recordOverlaySeekUptime)
    {
        var nowTicks = Environment.TickCount64;
        lock (timelineStateGate)
        {
            timelineMutationEpoch++;
            localPosition = position;
            localLastUtc = DateTime.UtcNow;
            localWasPlaying = isPlaying;
            if (holdDurationMs > 0)
            {
                seekHoldUntilTicks = nowTicks + holdDurationMs;
            }

            if (recordOverlaySeekUptime)
            {
                lastOverlaySeekUptimeMs = nowTicks;
            }
        }

        return nowTicks;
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

        var nowTicks = RecordOptimisticTimelineMutation(
            TimeSpan.Zero,
            isPlaying: true,
            holdDurationMs: 1500,
            recordOverlaySeekUptime: false);
        Volatile.Write(ref current, Volatile.Read(ref current) with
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

            var latest = Volatile.Read(ref current);
            if (!latest.HasSession || !IsNetEaseSource(latest.SourceAppUserModelId))
            {
                return false;
            }

            CancelPlaylistRebuild();
            InvalidateCachedNetEaseQueue();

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

                    var nowTicks = RecordOptimisticTimelineMutation(
                        TimeSpan.Zero,
                        isPlaying: true,
                        holdDurationMs: 1500,
                        recordOverlaySeekUptime: true);
                    Volatile.Write(ref current, Volatile.Read(ref current) with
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
                    InvalidateCachedNetEaseQueue();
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

                InvalidateCachedNetEaseQueue();
                ScheduleConditionalNetEaseQueueRebuild(rotatedIds, Math.Min(liveQueue.Items.Count, 2));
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
                    InvalidateCachedNetEaseQueue();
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
            InvalidateCachedNetEaseQueue();
            if (rotatedIds.Count > 1 && playConfirmed)
            {
                ScheduleNetEaseQueueRebuild(rotatedIds, initialDelayMs: 350);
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

    private static List<string> BuildRotatedNetEaseSongIds(string targetSongId, IReadOnlyList<string>? sourceIds)
    {
        const int maxCount = 500;
        var result = new List<string>(Math.Min(sourceIds?.Count ?? 1, maxCount)) { targetSongId };
        if (sourceIds is null || sourceIds.Count <= 1)
        {
            return result;
        }

        var startIdx = -1;
        for (var i = 0; i < sourceIds.Count; i++)
        {
            if (string.Equals(sourceIds[i], targetSongId, StringComparison.Ordinal))
            {
                startIdx = i;
                break;
            }
        }

        var seen = new HashSet<string>(StringComparer.Ordinal) { targetSongId };
        if (startIdx >= 0)
        {
            for (var offset = 1; offset < sourceIds.Count && result.Count < maxCount; offset++)
            {
                var candidate = sourceIds[(startIdx + offset) % sourceIds.Count];
                if (!string.IsNullOrWhiteSpace(candidate)
                    && candidate.All(char.IsAsciiDigit)
                    && seen.Add(candidate))
                {
                    result.Add(candidate);
                }
            }
        }
        else
        {
            foreach (var candidate in sourceIds)
            {
                if (result.Count >= maxCount)
                {
                    break;
                }

                if (!string.IsNullOrWhiteSpace(candidate)
                    && candidate.All(char.IsAsciiDigit)
                    && seen.Add(candidate))
                {
                    result.Add(candidate);
                }
            }
        }

        return result;
    }

    private static bool QueueBelongsToPlaylist(IReadOnlyList<PlaylistItem> liveItems, IReadOnlyList<string> playlistIds)
    {
        if (liveItems.Count == 0 || playlistIds.Count == 0)
        {
            return false;
        }

        if (QueueIsSamePlaylist(liveItems, playlistIds))
        {
            return true;
        }

        // NetEase omits grey/no-copyright tracks from playingList (e.g. 758 playable
        // out of 773 playlist tracks) and caps our addToNext rebuild at 500 tracks.
        // Treat the live queue as belonging to this playlist if every live track is
        // in the playlist and the live queue covers the playlist's playable tracks.
        var playlistSet = new HashSet<string>(playlistIds, StringComparer.Ordinal);
        var minExpected = Math.Max(1, Math.Min(playlistIds.Count, 500) / 2);
        if (liveItems.Count < minExpected)
        {
            return false;
        }

        for (var i = 0; i < liveItems.Count; i++)
        {
            if (!playlistSet.Contains(liveItems[i].Id))
            {
                return false;
            }
        }

        return true;
    }

    private void InvalidateCachedNetEaseQueue()
    {
        lock (netEaseQueueCacheGate)
        {
            cachedNetEaseQueue = null;
            cachedNetEaseQueueAtTicks = 0;
        }
    }

    public Task<bool> PlayUserPlaylistAsync(string playlistId) =>
        PlayUserPlaylistOffGateAsync(playlistId);

    private async Task<bool> PlayUserPlaylistOffGateAsync(string playlistId)
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            return false;
        }

        var (stepCts, stepToken) = BeginNativeStep();
        var stepTaken = false;
        try
        {
            await nativeStepGate.WaitAsync(stepToken).ConfigureAwait(false);
            stepTaken = true;
            if (Volatile.Read(ref disposed) != 0)
            {
                return false;
            }

            var observed = Volatile.Read(ref current);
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

                var nowTicks = RecordOptimisticTimelineMutation(
                    TimeSpan.Zero,
                    isPlaying: true,
                    holdDurationMs: 0,
                    recordOverlaySeekUptime: false);
                Volatile.Write(ref current, Volatile.Read(ref current) with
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

                CancelPlaylistRebuild();
                InvalidateCachedNetEaseQueue();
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
                    ScheduleNetEaseQueueRebuild(BuildRotatedNetEaseSongIds(trackIds[0], trackIds));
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

                var nowTicks = RecordOptimisticTimelineMutation(
                    TimeSpan.Zero,
                    isPlaying: true,
                    holdDurationMs: 0,
                    recordOverlaySeekUptime: false);
                Volatile.Write(ref current, Volatile.Read(ref current) with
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
                lock (netEaseQueueCacheGate)
                {
                    cachedNetEaseQueue = playlist;
                    cachedNetEaseQueueAtTicks = Environment.TickCount64;
                }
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

        lock (historyGate)
        {
            if (sessionHistory.Count == 0
                || !string.Equals(sessionHistorySource, snap.SourceAppUserModelId, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return new PlaylistSnapshot
            {
                PlaylistName = $"{snap.SourceDisplayName} 播放记录",
                Items = sessionHistory.ToList(),
                CurrentIndex = Math.Clamp(sessionHistoryIndex, -1, sessionHistory.Count - 1),
            };
        }
    }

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

        CancelPlaylistRebuild();
        CancelNativeStep();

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
                    DetachSessionEvents();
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
            DetachSessionEvents();
        }

        dispatcher.Dispose();
        DetachSessionEvents();

        // Wait briefly for any off-gate native step task to unwind on disposeCts cancellation.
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

        audioVolume.Dispose();
        cdpBridge.Dispose();
        userPlaylistsReader.Dispose();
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

    private void CancelPlaylistRebuild()
    {
        var previous = Interlocked.Exchange(ref playlistRebuildCts, null);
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
        var cts = CancellationTokenSource.CreateLinkedTokenSource(disposeCts.Token);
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

    private static bool QueueIsSamePlaylist(IReadOnlyList<PlaylistItem> items, IReadOnlyList<string> expectedIds)
    {
        if (items.Count == 0 || items.Count != expectedIds.Count)
        {
            return false;
        }

        var count = items.Count;
        var firstId = items[0].Id;
        var checkedOffsets = 0;
        for (var rot = 0; rot < count && checkedOffsets < 6; rot++)
        {
            if (!string.Equals(expectedIds[rot], firstId, StringComparison.Ordinal))
            {
                continue;
            }

            checkedOffsets++;
            var match = true;
            for (var i = 1; i < count; i++)
            {
                if (!string.Equals(items[i].Id, expectedIds[(rot + i) % count], StringComparison.Ordinal))
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                return true;
            }
        }

        return false;
    }

    private static int ComputeShortestStepDelta(int currentIndex, int targetIndex, int count, bool allowWrap)
    {
        var direct = targetIndex - currentIndex;
        if (!allowWrap || count <= 1)
        {
            return direct;
        }

        var wrapForward = (targetIndex - currentIndex + count) % count;
        var wrapBackward = -((currentIndex - targetIndex + count) % count);
        return Math.Abs(wrapForward) <= Math.Abs(wrapBackward) ? wrapForward : wrapBackward;
    }

    private void AttachSessionEvents(GlobalSystemMediaTransportControlsSession? target)
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            DetachSessionEvents();
            return;
        }

        if (ReferenceEquals(Volatile.Read(ref subscribedSession), target))
        {
            return;
        }

        DetachSessionEvents();
        if (target is null)
        {
            return;
        }

        var mediaAttached = false;
        var playbackAttached = false;
        var timelineAttached = false;
        try
        {
            target.MediaPropertiesChanged += OnMediaPropertiesChanged;
            mediaAttached = true;
            target.PlaybackInfoChanged += OnSmtcSessionChanged;
            playbackAttached = true;
            target.TimelinePropertiesChanged += OnSmtcSessionChanged;
            timelineAttached = true;
            Interlocked.Exchange(ref subscribedSession, target);
            if (Volatile.Read(ref disposed) != 0)
            {
                DetachSessionEvents();
            }
        }
        catch
        {
            if (timelineAttached)
            {
                try { target.TimelinePropertiesChanged -= OnSmtcSessionChanged; } catch { }
            }

            if (playbackAttached)
            {
                try { target.PlaybackInfoChanged -= OnSmtcSessionChanged; } catch { }
            }

            if (mediaAttached)
            {
                try { target.MediaPropertiesChanged -= OnMediaPropertiesChanged; } catch { }
            }
        }
    }

    private void DetachSessionEvents()
    {
        var prev = Interlocked.Exchange(ref subscribedSession, null);
        if (prev is null)
        {
            return;
        }

        try { prev.MediaPropertiesChanged -= OnMediaPropertiesChanged; } catch { }
        try { prev.PlaybackInfoChanged -= OnSmtcSessionChanged; } catch { }
        try { prev.TimelinePropertiesChanged -= OnSmtcSessionChanged; } catch { }
    }

    private Action? onSessionChanged;
    private string cachedDisplayArtistKey = string.Empty;
    private string cachedDisplayArtistValue = string.Empty;
    private string prevTrackCoverForSettle = string.Empty;
    private long nextEmptyManagerResetTick;
    private long nextNetEaseDiagCheckTick;
    private bool cachedNetEaseRunningDiag;
    private bool cachedNetEaseQueueEmptyDiag;

    public void SetSessionChangedCallback(Action? callback) => Volatile.Write(ref onSessionChanged, callback);

    private void OnMediaPropertiesChanged(GlobalSystemMediaTransportControlsSession sender, object args)
    {
        Interlocked.Increment(ref mediaRevision);
        OnSmtcSessionChanged(sender, args);
    }

    private void OnSmtcSessionChanged(GlobalSystemMediaTransportControlsSession sender, object args)
    {
        // Event-driven fast sync: coalesce bursty WinRT events within 45ms and
        // wake the plugin's single-flight RefreshPump instead of running a
        // duplicate unconsumed full refresh inside the backend.
        if (Volatile.Read(ref disposed) != 0 || lastRefreshOptions is null)
        {
            return;
        }

        if (Interlocked.Exchange(ref eventRefreshPending, 1) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(45, disposeCts.Token).ConfigureAwait(false);
                if (Volatile.Read(ref disposed) != 0)
                {
                    return;
                }

                var cb = Volatile.Read(ref onSessionChanged);
                if (cb is not null)
                {
                    cb();
                }
                else if (lastRefreshOptions is { } opts)
                {
                    await RefreshAsync(opts, disposeCts.Token).ConfigureAwait(false);
                }
            }
            catch
            {
            }
            finally
            {
                Interlocked.Exchange(ref eventRefreshPending, 0);
            }
        });
    }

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
            var sourceId = selected?.SourceAppUserModelId ?? Volatile.Read(ref current).SourceAppUserModelId;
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
                Volatile.Write(ref current, Volatile.Read(ref current) with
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
                Volatile.Write(ref current, Volatile.Read(ref current) with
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
                Volatile.Write(ref current, Volatile.Read(ref current) with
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
            Volatile.Write(ref current, Volatile.Read(ref current) with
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
            Volatile.Write(ref current, Volatile.Read(ref current) with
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

    private PlaylistItem? ResolveNetEaseRecording(string title, string artist, string album, int durationMs, int revision, string id)
    {
        var key = $"{title}\u001f{artist}\u001f{album}\u001f{durationMs}\u001f{id}\u001f{revision}";
        var now = Environment.TickCount64;
        if (key != netEaseLookupKey || now >= nextQueueRetryTick)
        {
            netEaseLookupKey = key;
            var queue = queueReader.TryRead(null, null);
            netEaseRecording = queue is null ? null : NetEaseQueueReader.ResolveRecording(
                queue.Items, title, artist, album, durationMs, id);
            // Queue saves can lag the ID change. Never keep the previous assignment.
            nextQueueRetryTick = now + (netEaseRecording is null ? 2500 : 30000);
        }

        var candidateId = netEaseRecording?.Id ?? string.Empty;
        if (candidateId.Length == 0 && id.Length > 0)
        {
            var existingDetail = lyrics.GetNetEaseDetail(id);
            if (existingDetail is not null && NetEaseQueueReader.MatchesTrack(existingDetail, title, artist))
                candidateId = id;
            else
                lyrics.RequestBySongId(id, title, artist);
        }
        if (candidateId.Length == 0 || !candidateId.All(char.IsAsciiDigit)) return netEaseRecording;
        lyrics.RequestBySongId(candidateId, title, artist);
        if (netEaseRecording is { CoverUrl.Length: > 0 }) return netEaseRecording;
        var detail = lyrics.GetNetEaseDetail(candidateId);
        return detail is not null && NetEaseQueueReader.MatchesTrack(detail, title, artist) ? detail : netEaseRecording;
    }

    private string ResolveDisplayArtist(
        string sourceId,
        string title,
        string smtcArtist,
        string smtcAlbumArtist,
        LyricsProvider.QqResult? qqResult,
        KugouNativeSnapshot? kugouSnapshot)
    {
        if (IsQqMusicSource(sourceId))
        {
            return TrackMatching.DisplayArtist(smtcArtist, qqResult?.Artist, smtcAlbumArtist, recordingConfirmed: true);
        }

        var best = smtcArtist.Trim();
        if (IsEnrichedArtist(smtcAlbumArtist, best))
        {
            best = smtcAlbumArtist.Trim();
        }

        if (IsKugouSource(sourceId) && kugouSnapshot is { } kugouRead)
        {
            if (kugouRead.MixSongId > 0)
            {
                var artistCacheKey = $"kg|{sourceId}|{kugouRead.MixSongId}|{title}|{smtcArtist}";
                string? queueArtist;
                if (string.Equals(artistCacheKey, cachedDisplayArtistKey, StringComparison.Ordinal))
                {
                    queueArtist = cachedDisplayArtistValue;
                }
                else
                {
                    queueArtist = string.Empty;
                    var queue = kugouQueueReader.TryRead(kugouRead.MixSongId, title, smtcArtist);
                    if (queue is not null
                        && queue.CurrentIndex >= 0
                        && queue.CurrentIndex < queue.Items.Count)
                    {
                        queueArtist = queue.Items[queue.CurrentIndex].Artist ?? string.Empty;
                    }

                    cachedDisplayArtistKey = artistCacheKey;
                    cachedDisplayArtistValue = queueArtist;
                }

                if (!string.IsNullOrWhiteSpace(queueArtist)
                    && (queueArtist.Trim().Length > best.Length || IsEnrichedArtist(queueArtist, best)))
                {
                    best = queueArtist.Trim();
                }
            }

            if (!string.IsNullOrWhiteSpace(kugouRead.Caption))
            {
                var caption = kugouRead.Caption.Trim();
                var sep = caption.IndexOf(" - ", StringComparison.Ordinal);
                if (sep > 0 && sep < caption.Length - 3)
                {
                    var captionArtist = caption[..sep].Trim();
                    var captionTitle = caption[(sep + 3)..].Trim();
                    if (string.Equals(captionTitle, title.Trim(), StringComparison.OrdinalIgnoreCase)
                        && IsEnrichedArtist(captionArtist, best))
                    {
                        best = captionArtist;
                    }
                }
            }
        }

        if (lyrics.TryGetFullArtist(title, smtcArtist, out var apiFullArtist)
            && IsEnrichedArtist(apiFullArtist, best))
        {
            best = apiFullArtist.Trim();
        }

        return best;
    }

    private static bool IsEnrichedArtist(string? candidate, string? current)
    {
        var cand = candidate?.Trim() ?? string.Empty;
        var curr = current?.Trim() ?? string.Empty;
        if (cand.Length == 0 || cand.Length <= curr.Length)
        {
            return false;
        }

        if (curr.Length == 0)
        {
            return true;
        }

        if (cand.Contains(curr, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var firstCurr = curr.Split(['/', '&', ',', '、', ';', '，'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();
        return !string.IsNullOrWhiteSpace(firstCurr)
            && firstCurr.Length >= 2
            && cand.Contains(firstCurr, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsNetEaseSource(string? sourceAppUserModelId) =>
        !string.IsNullOrEmpty(sourceAppUserModelId)
        && (sourceAppUserModelId.Contains("cloudmusic", StringComparison.OrdinalIgnoreCase)
            || sourceAppUserModelId.Contains("netease", StringComparison.OrdinalIgnoreCase)
            || sourceAppUserModelId.Contains("网易云", StringComparison.Ordinal));

    private static bool IsQqMusicSource(string? sourceAppUserModelId) =>
        !string.IsNullOrEmpty(sourceAppUserModelId)
        && (sourceAppUserModelId.Contains("qqmusic", StringComparison.OrdinalIgnoreCase)
            || sourceAppUserModelId.Contains("tencent.qqmusic", StringComparison.OrdinalIgnoreCase));

    private static bool IsKugouSource(string? sourceAppUserModelId) =>
        !string.IsNullOrEmpty(sourceAppUserModelId)
        && sourceAppUserModelId.Contains("kugou", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// KuGou's song-object caption is "artist - title". Prefer SMTC's split
    /// metadata when present, and only use the caption to fill in whichever
    /// piece SMTC did not provide.
    /// </summary>
    private static void FillMetadataFromKugouCaption(string caption, ref string title, ref string artist)
    {
        var captionText = caption.Trim();
        var separator = captionText.IndexOf(" - ", StringComparison.Ordinal);
        if (separator <= 0 || separator >= captionText.Length - 3)
        {
            return;
        }

        var captionArtist = captionText[..separator].Trim();
        var captionTitle = captionText[(separator + 3)..].Trim();
        if (captionArtist.Length == 0 || captionTitle.Length == 0)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(artist))
        {
            artist = captionArtist;
            title = captionTitle;
        }
        else if (string.IsNullOrWhiteSpace(title)
                 && string.Equals(artist.Trim(), captionArtist, StringComparison.OrdinalIgnoreCase))
        {
            title = captionTitle;
        }
        else if (string.IsNullOrWhiteSpace(artist)
                 && string.Equals(title.Trim(), captionTitle, StringComparison.OrdinalIgnoreCase))
        {
            artist = captionArtist;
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
            var snapshot = Volatile.Read(ref current);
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
            var snapshot = Volatile.Read(ref current);
            return snapshot.HasSession
                && audioVolume.SetMuted(snapshot.SourceAppUserModelId, muted);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<bool> PlayPlaylistItemOnWinRtThreadAsync(string songId)
    {
        // Session-history navigation needs the thread-bound GSMTC object. The
        // NetEase path below uses its protocol bridge and can be handled ahead
        // of a slow refresh, so a refresh never makes a click wait for seconds.
        var observed = Volatile.Read(ref current);
        if (!songId.StartsWith("hist:", StringComparison.Ordinal)
            && IsNetEaseSource(observed.SourceAppUserModelId))
        {
            return await PlayNetEasePlaylistItemFastAsync(songId, observed);
        }

        List<string>? netEaseRebuildOrder = null;
        if (!await WaitGateForCommandAsync())
        {
            return false;
        }

        try
        {
            if (session is null)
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

                int delta;
                lock (historyGate)
                {
                    if (targetIndex < 0 || targetIndex >= sessionHistory.Count)
                    {
                        return false;
                    }

                    delta = targetIndex - sessionHistoryIndex;
                }

                if (delta == 0)
                {
                    return await SeekOnWinRtThreadUnlockedAsync(TimeSpan.Zero);
                }

                var steps = Math.Min(Math.Abs(delta), 15);
                var stepCommand = delta > 0 ? MediaControlKind.Next : MediaControlKind.Previous;
                var anyAccepted = false;
                for (var step = 0; step < steps; step++)
                {
                    var ok = await ControlCoreAsync(stepCommand);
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

            if (IsQqMusicSource(session.SourceAppUserModelId)
                || IsKugouSource(session.SourceAppUserModelId))
            {
                return false;
            }

            if (!IsNetEaseSource(session.SourceAppUserModelId))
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
                var restartedViaCdp = await cdpBridge.TrySeekAsync(TimeSpan.Zero, disposeCts.Token).ConfigureAwait(true);
                if (restartedViaCdp)
                {
                    _ = await cdpBridge.TryResumeAsync(disposeCts.Token).ConfigureAwait(true);
                }
                else
                {
                    if (!NetEaseSeekBridge.TrySeek(TimeSpan.Zero))
                    {
                        return false;
                    }

                    NetEaseSeekBridge.TryResume();
                }

                var nowTicks = RecordOptimisticTimelineMutation(
                    TimeSpan.Zero,
                    isPlaying: true,
                    holdDurationMs: 1500,
                    recordOverlaySeekUptime: true);
                Volatile.Write(ref current, Volatile.Read(ref current) with
                {
                    Position = TimeSpan.Zero,
                    IsPlaying = true,
                    PositionSampledAtTick = nowTicks,
                });
                return true;
            }

            // Cancel any in-flight queue rebuild from a previous click before
            // starting the newly chosen track.
            CancelPlaylistRebuild();

            var cdpJump = await cdpBridge.TryPlayTrackInCurrentListAsync(songId, disposeCts.Token).ConfigureAwait(true);
            if (cdpJump == NetEaseCdpPlayResult.Succeeded)
            {
                InvalidateCachedNetEaseQueue();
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

            InvalidateCachedNetEaseQueue();
            netEaseRebuildOrder = orderedIds;
        }
        finally
        {
            gate.Release();
        }

        // Rebuild the rest of the NetEase queue asynchronously off the WinRT
        // gate only if a legacy NetEase 2.x client shrunk playingList to <= 1.
        if (netEaseRebuildOrder is { Count: > 1 })
        {
            ScheduleConditionalNetEaseQueueRebuild(netEaseRebuildOrder, Math.Min(netEaseRebuildOrder.Count, 2));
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
                    var nowTicks = RecordOptimisticTimelineMutation(
                        newPos,
                        isPlaying: true,
                        holdDurationMs: restarted ? 1500 : 0,
                        recordOverlaySeekUptime: false);
                    Volatile.Write(ref current, Volatile.Read(ref current) with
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
                    RecordOptimisticTimelineMutation(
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
                    RecordOptimisticTimelineMutation(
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

    private static bool KugouQueueMatchesTargets(PlaylistSnapshot? liveQueue, IReadOnlyList<KugouPlayTarget> targets)
    {
        if (liveQueue is null || liveQueue.Items.Count == 0 || liveQueue.Items.Count != targets.Count)
        {
            return false;
        }

        for (var i = 0; i < targets.Count; i++)
        {
            var queueItem = liveQueue.Items[i];
            var target = targets[i];
            if (target.MixSongId > 0)
            {
                var prefix = "kg:" + target.MixSongId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":";
                if (queueItem.Id.StartsWith(prefix, StringComparison.Ordinal))
                {
                    continue;
                }
            }

            if (!string.Equals(queueItem.Title.Trim(), target.Title.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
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
            var nowTicks = RecordOptimisticTimelineMutation(
                newPos,
                isPlaying: true,
                holdDurationMs: seeked ? 1500 : 0,
                recordOverlaySeekUptime: false);
            Volatile.Write(ref current, Volatile.Read(ref current) with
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
                    RecordOptimisticTimelineMutation(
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
        var snapshot = GetCachedNetEaseQueue(observed.Title, observed.Artist);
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
            if (Volatile.Read(ref disposed) != 0)
            {
                return false;
            }

            var latest = Volatile.Read(ref current);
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

                var nowTicks = RecordOptimisticTimelineMutation(
                    TimeSpan.Zero,
                    isPlaying: true,
                    holdDurationMs: 1500,
                    recordOverlaySeekUptime: true);
                Volatile.Write(ref current, Volatile.Read(ref current) with
                {
                    Position = TimeSpan.Zero,
                    IsPlaying = true,
                    PositionSampledAtTick = nowTicks,
                    Error = string.Empty,
                });
                return true;
            }

            CancelPlaylistRebuild();
            var cdpJump = await cdpBridge.TryPlayTrackInCurrentListAsync(songId, stepToken).ConfigureAwait(false);
            if (cdpJump == NetEaseCdpPlayResult.Succeeded)
            {
                InvalidateCachedNetEaseQueue();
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

            InvalidateCachedNetEaseQueue();
            ScheduleConditionalNetEaseQueueRebuild(orderedIds, Math.Min(snapshot.Items.Count, 2));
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

    private PlaylistSnapshot? GetCachedNetEaseQueue(string? currentTitle, string? currentArtist)
    {
        lock (netEaseQueueCacheGate)
        {
            if (cachedNetEaseQueue is null
                || Environment.TickCount64 - cachedNetEaseQueueAtTicks > 30_000)
            {
                return null;
            }

            return new PlaylistSnapshot
            {
                PlaylistName = cachedNetEaseQueue.PlaylistName,
                Items = cachedNetEaseQueue.Items.ToList(),
                CurrentIndex = NetEaseQueueReader.FindCurrentIndex(cachedNetEaseQueue.Items, currentTitle, currentArtist, playbackLog.TrackedSongId),
            };
        }
    }

    private void ScheduleConditionalNetEaseQueueRebuild(List<string> orderedIds, int expectedMinCount)
    {
        if (orderedIds.Count <= 1 || expectedMinCount <= 1)
        {
            return;
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(disposeCts.Token);
        var token = cts.Token;
        var previous = Interlocked.Exchange(ref playlistRebuildCts, cts);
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

        _ = Task.Run(async () =>
        {
            try
            {
                // NetEase 3.x preserves the full playingList across play/song;
                // only legacy NetEase 2.x shrinks playingList to 1 track. Check
                // disk state first so 3.x never suffers unnecessary extra bridge calls.
                await Task.Delay(850, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                var live = queueReader.TryRead(null, null);
                if (live is not null && live.Items.Count >= expectedMinCount)
                {
                    return;
                }

                await RebuildNetEaseQueueChunkedAsync(orderedIds, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
            }
            finally
            {
                Interlocked.CompareExchange(ref playlistRebuildCts, null, cts);
                try
                {
                    cts.Dispose();
                }
                catch
                {
                }
            }
        }, CancellationToken.None);
    }

    private void ScheduleNetEaseQueueRebuild(List<string> orderedIds, int initialDelayMs = 750)
    {
        if (orderedIds.Count <= 1)
        {
            return;
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(disposeCts.Token);
        var token = cts.Token;
        var previous = Interlocked.Exchange(ref playlistRebuildCts, cts);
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

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(initialDelayMs, token).ConfigureAwait(false);
                await RebuildNetEaseQueueChunkedAsync(orderedIds, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
            }
            finally
            {
                Interlocked.CompareExchange(ref playlistRebuildCts, null, cts);
                try
                {
                    cts.Dispose();
                }
                catch
                {
                }
            }
        }, CancellationToken.None);
    }

    private async Task RebuildNetEaseQueueChunkedAsync(List<string> orderedIds, CancellationToken token)
    {
        // Keep each base64-encoded orpheus:// URI well under Windows'
        // ShellExecuteExW ~2083-char URI ceiling (~50 song IDs ≈ 1050 chars).
        // NetEase's addToNext inserts each batch immediately AFTER the currently
        // playing song, so sending chunks in REVERSE order yields the exact
        // sequential order [clicked, next, ..., prev] in playingList!
        const int chunkSize = 50;
        var chunks = new List<List<string>>();
        for (var start = 1; start < orderedIds.Count; start += chunkSize)
        {
            var count = Math.Min(chunkSize, orderedIds.Count - start);
            chunks.Add(orderedIds.GetRange(start, count));
        }

        for (var c = chunks.Count - 1; c >= 0; c--)
        {
            token.ThrowIfCancellationRequested();
            if (Volatile.Read(ref disposed) != 0)
            {
                return;
            }

            if (!NetEaseSeekBridge.TryPlaylistAddToNext(chunks[c]))
            {
                break;
            }

            if (c > 0)
            {
                await Task.Delay(240, token).ConfigureAwait(false);
            }
        }

        InvalidateCachedNetEaseQueue();
    }

    private async Task<bool> SeekOnWinRtThreadUnlockedAsync(TimeSpan relativePosition)
    {
        var currentSnap = Volatile.Read(ref current);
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
            var nowTicks = RecordOptimisticTimelineMutation(
                target,
                isPlayingNow,
                holdDurationMs: 1500,
                recordOverlaySeekUptime: true);
            Volatile.Write(ref current, Volatile.Read(ref current) with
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
            var nowTicks = RecordOptimisticTimelineMutation(
                target,
                isPlayingNow,
                holdDurationMs: 1500,
                recordOverlaySeekUptime: true);
            Volatile.Write(ref current, Volatile.Read(ref current) with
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
                var nowTicks = RecordOptimisticTimelineMutation(
                    target,
                    isPlayingNow,
                    holdDurationMs: 1500,
                    recordOverlaySeekUptime: true);
                Volatile.Write(ref current, Volatile.Read(ref current) with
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
            var nowTicks = RecordOptimisticTimelineMutation(
                effectiveTarget,
                isPlayingNow,
                holdDurationMs: 1500,
                recordOverlaySeekUptime: false);
            Volatile.Write(ref current, Volatile.Read(ref current) with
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
        lastRefreshOptions = options;
        long refreshTimelineEpoch;
        lock (timelineStateGate)
        {
            refreshTimelineEpoch = timelineMutationEpoch;
        }

        var preference = PlayerOptions.Normalize(options.PreferredPlayer);
        var currentSnapSource = Volatile.Read(ref current).SourceAppUserModelId;
        var shouldPollNetEaseLog = preference is PlayerOptions.Auto or PlayerOptions.Current or "netease"
            && (string.IsNullOrEmpty(currentSnapSource) || IsNetEaseSource(currentSnapSource));
        var externalEvents = shouldPollNetEaseLog ? playbackLog.Poll() : default;
        manager ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask(token);

        var sessions = manager.GetSessions();
        var netEaseHoldUntil = Volatile.Read(ref netEaseReplaceHoldUntilTicks);
        GlobalSystemMediaTransportControlsSession? heldNetEaseSession = null;
        if (netEaseHoldUntil > 0)
        {
            var holdNow = Environment.TickCount64;
            if (holdNow >= netEaseHoldUntil)
            {
                Volatile.Write(ref netEaseReplaceHoldUntilTicks, 0);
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
            DetachSessionEvents();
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
            Volatile.Write(ref current, new MediaSnapshot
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
                DetachSessionEvents();
                session = null;
                return;
            }

            if (selected is null
                && preference == "kugou"
                && TryRefreshNativeKugouSession(options, token, refreshTimelineEpoch))
            {
                DetachSessionEvents();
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
            DetachSessionEvents();
            session = null;
            ResetNoSessionState();
            Volatile.Write(ref current, new MediaSnapshot { Error = "未选中媒体会话。" });
            return;
        }

        session = selected;
        AttachSessionEvents(session);
        var sourceId = session.SourceAppUserModelId ?? string.Empty;
        var isNetEase = IsNetEaseSource(sourceId);
        if (isNetEase && !shouldPollNetEaseLog) externalEvents = playbackLog.Poll();
        var revision = Volatile.Read(ref mediaRevision);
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
            FillMetadataFromKugouCaption(kugouMetadata.Caption, ref title, ref artist);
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

        LyricsProvider.QqResult? qqResult = null;
        if (isQqMusic)
        {
            var songId = qqNativeSnapshot is { SongId: > 0 } qq ? qq.SongId : 0;
            var lookupArtist = songId == 0 && artist.Length == 0 ? properties.AlbumArtist?.Trim() ?? string.Empty : artist;
            var track = new LyricsProvider.QqTrack(
                songId, title.Trim(), lookupArtist, properties.AlbumTitle?.Trim() ?? string.Empty,
                (int)Math.Clamp(Math.Round(timelineProjection.Duration.TotalSeconds), 0, int.MaxValue));
            qqResult = lyrics.RequestQq(track);
            externalTrackKey += $"\u001f{track.SongId}\u001f{track.Artist}\u001f{track.Album}";
        }
        else
        {
            lyrics.StopQq();
        }

        var trackedId = isNetEase ? playbackLog.TrackedSongId : string.Empty;
        var recording = isNetEase
            ? ResolveNetEaseRecording(title, artist, properties.AlbumTitle?.Trim() ?? string.Empty,
                (int)Math.Clamp(timelineProjection.Duration.TotalMilliseconds, 0, int.MaxValue), revision, trackedId)
            : null;
        var lyricSongId = recording is not null && recording.Id.All(char.IsAsciiDigit) ? recording.Id : string.Empty;
        if (isNetEase)
        {
            externalTrackKey += $"\u001f{lyricSongId}\u001f{properties.AlbumTitle}\u001f{trackedId}";
        }
        else
        {
            netEaseLookupKey = string.Empty;
            netEaseRecording = null;
        }

        var displayArtist = isNetEase
            ? TrackMatching.DisplayArtist(artist, recording?.Artist, properties.AlbumArtist, recordingConfirmed: true)
            : ResolveDisplayArtist(sourceId, title, artist, properties.AlbumArtist ?? string.Empty, qqResult, kugouSnapshot);

        KugouTrackMetadata kugouTrackMeta = default;
        var hasKugouTrackMeta = isKugou
            && kugouQueueReader.TryReadTrackMetadata(kugouSnapshot?.MixSongId, title, displayArtist, out kugouTrackMeta);
        if (hasKugouTrackMeta && IsEnrichedArtist(kugouTrackMeta.Artist, displayArtist))
        {
            displayArtist = kugouTrackMeta.Artist;
        }

        var knownDurationForLyrics = kugouSnapshot is { DurationMilliseconds: > 0 } kgDur
            ? kgDur.Duration
            : hasKugouTrackMeta && kugouTrackMeta.DurationMilliseconds > 0
                ? TimeSpan.FromMilliseconds(kugouTrackMeta.DurationMilliseconds)
                : timelineProjection.Duration;

        var awaitingDetail = trackedId.Length > 0 && lyricSongId.Length == 0;
        if (lyricSongId.Length == 0 && !isQqMusic && !awaitingDetail)
        {
            lyrics.Request(
                title,
                artist,
                knownDuration: knownDurationForLyrics,
                preferKugou: isKugou,
                kugouFileHash: hasKugouTrackMeta ? kugouTrackMeta.FileHash : null,
                isConfirmedInstrumental: hasKugouTrackMeta && kugouTrackMeta.IsInstrumental);
        }

        var songIdForSnapshot = isNetEase ? lyricSongId
            : isQqMusic && qqNativeSnapshot is { SongId: > 0 } qqSong ? qqSong.SongId.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : kugouSnapshot is { MixSongId: > 0 } kgSong ? kgSong.MixSongId.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : string.Empty;
        var playbackSequence = identity.Observe(sourceId, songIdForSnapshot, title, artist, properties.AlbumTitle ?? "",
            isNetEase && externalEvents.Start is { } start && start.SongId == songIdForSnapshot);
        var effectiveTimeline = ResolveEffectiveTimeline(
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
            lock (timelineStateGate)
            {
                var kugouPos = kugouTimeline.Position;
                if (timelineMutationEpoch != refreshTimelineEpoch)
                {
                    kugouPos = TimeSpan.FromTicks(Math.Clamp(localPosition.Ticks, 0L, kugouTimeline.Duration.Ticks));
                    effectiveTimeline = new TimelineProjection(
                        kugouPos,
                        kugouTimeline.Duration,
                        kugouTimeline.Duration > TimeSpan.Zero);
                }
                else
                {
                    if (Environment.TickCount64 < seekHoldUntilTicks
                        && Math.Abs((kugouPos - localPosition).TotalSeconds) > 2.0)
                    {
                        kugouPos = TimeSpan.FromTicks(Math.Clamp(localPosition.Ticks, 0L, kugouTimeline.Duration.Ticks));
                    }

                    effectiveTimeline = new TimelineProjection(
                        kugouPos,
                        kugouTimeline.Duration,
                        kugouTimeline.Duration > TimeSpan.Zero);
                    localPosition = effectiveTimeline.Position;
                    localLastUtc = DateTime.UtcNow;
                    localWasPlaying = isPlaying;
                }
            }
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
            RecordSessionHistory(sourceId, title, displayArtist);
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

        string coverPath;
        System.Numerics.Vector4 accent;
        string blurredPath;
        var netEaseUrl = recording?.CoverUrl ?? string.Empty;
        var coverTrackChanged = !string.Equals(externalTrackKey, cachedCoverTrackKey, StringComparison.Ordinal);
        if (isNetEase && (revision != lastCoverRevision || netEaseCoverUrl != netEaseUrl))
        {
            coverTrackChanged = true;
        }
        if (coverTrackChanged)
        {
            // Remember previous cover so if the new thumbnail already has a distinct
            // content hash we can finish settling immediately instead of re-reading for 2s.
            prevTrackCoverForSettle = cachedCoverPath;
            coverTrackSettleUntilTicks = Environment.TickCount64 + 2000;
            lastCoverRevision = revision;
            netEaseCoverUrl = netEaseUrl;
            nextNetEaseCoverCheck = 0;
        }

        var coverNowTicks = Environment.TickCount64;
        var cachedCoverValid = false;
        if (options.NeedsCover
            && (!isNetEase || coverNowTicks < nextNetEaseCoverCheck)
            && !coverTrackChanged
            && coverNowTicks >= coverTrackSettleUntilTicks
            && cachedCoverPath.Length > 0)
        {
            if (coverNowTicks - cachedCoverExistsCheckedTick < 5_000)
            {
                cachedCoverValid = true;
            }
            else if (File.Exists(cachedCoverPath))
            {
                cachedCoverExistsCheckedTick = coverNowTicks;
                cachedCoverValid = true;
            }
        }

        if (cachedCoverValid)
        {
            coverPath = cachedCoverPath;
            if (options.NeedsAccent && cachedCoverAccent.W <= 0.01f)
            {
                cachedCoverAccent = artwork.GetAccent(coverPath, MediaTheme.CoverFallback);
            }

            accent = options.NeedsAccent ? cachedCoverAccent : default;
            if (options.NeedsBackdrop)
            {
                var blurredValid = cachedBlurredPath.Length > 0
                    && (coverNowTicks - cachedBlurredExistsCheckedTick < 5_000 || File.Exists(cachedBlurredPath));
                if (!blurredValid)
                {
                    cachedBlurredPath = artwork.GetBlurredBackdrop(coverPath);
                }

                if (cachedBlurredPath.Length > 0)
                {
                    cachedBlurredExistsCheckedTick = coverNowTicks;
                }
            }

            blurredPath = options.NeedsBackdrop ? cachedBlurredPath : string.Empty;
        }
        else
        {
            coverPath = string.Empty;
            if (options.NeedsCover && isNetEase && netEaseUrl.Length > 0)
            {
                // The thumbnail may still represent the previous song even after
                // SMTC announces the new title. Prefer the current queue album.
                var path = NativePlaylistCoverCache.ResolveUrl(netEaseUrl, artwork.CacheDirectory);
                if (File.Exists(path) && CoverImageProcessor.CanDecode(path)) coverPath = path;
                nextNetEaseCoverCheck = coverNowTicks + (coverPath.Length > 0 ? 30_000 : path.Length > 0 ? 500 : 10_000);
            }
            if (options.NeedsCover && coverPath.Length == 0)
            {
                coverPath = await artwork.GetCoverAsync(properties, token, validateImage: isQqMusic || isNetEase);
                if (isNetEase && netEaseUrl.Length == 0) nextNetEaseCoverCheck = coverNowTicks + 5000;
            }
            var usingQqFallback = false;
            if (options.NeedsCover && coverPath.Length == 0 && qqResult is { CoverUrl.Length: > 0 })
            {
                var fallback = NativePlaylistCoverCache.ResolveUrl(qqResult.CoverUrl, artwork.CacheDirectory);
                if (fallback.Length == 0)
                {
                    // An empty path denotes a failed download. A non-existent
                    // file with a path is still being fetched by the cache.
                    lyrics.ReportQqCoverFailure(qqResult.CoverUrl);
                }
                else if (File.Exists(fallback))
                {
                    if (CoverImageProcessor.CanDecode(fallback))
                    {
                        coverPath = fallback;
                        usingQqFallback = true;
                    }
                    else
                    {
                        lyrics.ReportQqCoverFailure(qqResult.CoverUrl);
                    }
                }
            }

            if (options.NeedsCover
                && coverPath.Length == 0
                && hasKugouTrackMeta
                && !string.IsNullOrWhiteSpace(kugouTrackMeta.AlbumCoverUrl))
            {
                var nativeCover = NativePlaylistCoverCache.ResolveUrl(kugouTrackMeta.AlbumCoverUrl, artwork.CacheDirectory);
                if (!string.IsNullOrEmpty(nativeCover) && File.Exists(nativeCover))
                {
                    coverPath = nativeCover;
                }
            }
            accent = options.NeedsAccent
                ? artwork.GetAccent(coverPath, MediaTheme.CoverFallback)
                : default;
            blurredPath = options.NeedsBackdrop && coverPath.Length > 0
                ? artwork.GetBlurredBackdrop(coverPath)
                : string.Empty;
            if (coverPath.Length > 0)
            {
                if (!usingQqFallback && !string.Equals(coverPath, prevTrackCoverForSettle, StringComparison.OrdinalIgnoreCase))
                {
                    // Distinct thumbnail hash already received — end settle window early!
                    coverTrackSettleUntilTicks = 0;
                    prevTrackCoverForSettle = string.Empty;
                }

                cachedCoverTrackKey = externalTrackKey;
                cachedCoverPath = coverPath;
                cachedCoverAccent = accent;
                cachedBlurredPath = blurredPath;
                cachedCoverExistsCheckedTick = Environment.TickCount64;
                cachedBlurredExistsCheckedTick = blurredPath.Length > 0 ? cachedCoverExistsCheckedTick : 0;
            }
            else if (!string.Equals(externalTrackKey, cachedCoverTrackKey, StringComparison.Ordinal))
            {
                cachedCoverTrackKey = string.Empty;
                cachedCoverPath = string.Empty;
                cachedBlurredPath = string.Empty;
                cachedCoverAccent = default;
            }
        }

        var previousCoverPath = Volatile.Read(ref current).CoverPath;
        token.ThrowIfCancellationRequested();

        var finalPosition = effectiveTimeline.Position;
        var finalIsPlaying = isPlaying;
        lock (timelineStateGate)
        {
            if (timelineMutationEpoch != refreshTimelineEpoch)
            {
                finalPosition = effectiveTimeline.Duration > TimeSpan.Zero
                    ? TimeSpan.FromTicks(Math.Clamp(localPosition.Ticks, 0L, effectiveTimeline.Duration.Ticks))
                    : localPosition;
                finalIsPlaying = localWasPlaying;
            }
        }

        var lyricState = awaitingDetail ? new LyricsProvider.LyricLineState(string.Empty, -1, default, default)
            : qqResult?.LineAt(finalPosition, effectiveTimeline.Duration)
            ?? lyrics.GetCurrentLineState(title, artist, finalPosition, effectiveTimeline.Duration, lyricSongId);

        Volatile.Write(ref current, new MediaSnapshot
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

        var prev = Volatile.Read(ref current);
        var sameTrack = IsNetEaseSource(prev.SourceAppUserModelId) && prev.Title == title && prev.Artist == artist
            && standbyItem?.Id == netEaseRecording?.Id;
        var coverPath = sameTrack ? prev.CoverPath : string.Empty;
        var blurredPath = sameTrack ? prev.BlurredCoverPath : string.Empty;
        var accent = sameTrack ? prev.CoverAccent : default;

        Volatile.Write(ref current, new MediaSnapshot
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
        lock (timelineStateGate)
        {
            timelineTrackKey = 0;
            localPosition = TimeSpan.Zero;
            localLastUtc = default;
            localWasPlaying = false;
            localAtEndSinceTicks = 0;
            seekHoldUntilTicks = 0;
            staleSmtcTimelineUntilTicks = 0;
        }

        smtcPauseTrackKey = string.Empty;
        smtcObservedPausedOnTrack = false;
        smtcPausedLastUpdatedTime = default;
        smtcLastResumeUtc = default;
        netEaseLookupKey = string.Empty;
        netEaseRecording = null;
        cachedCoverTrackKey = string.Empty;
        cachedCoverPath = string.Empty;
        cachedBlurredPath = string.Empty;
        cachedCoverAccent = default;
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
            FillMetadataFromKugouCaption(liveSnapshot.Caption, ref title, ref artist);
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

        var displayArtist = ResolveDisplayArtist(
            sourceId,
            title,
            artist,
            string.Empty,
            qqResult: null,
            kugouSnapshot: hasLive ? liveSnapshot : null);
        if (hasTrackMeta && IsEnrichedArtist(trackMeta.Artist, displayArtist))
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
        lock (timelineStateGate)
        {
            if (timelineMutationEpoch != refreshTimelineEpoch)
            {
                position = duration > TimeSpan.Zero
                    ? TimeSpan.FromTicks(Math.Clamp(localPosition.Ticks, 0L, duration.Ticks))
                    : localPosition;
                isPlaying = localWasPlaying;
            }
            else
            {
                if (hasLive
                    && Environment.TickCount64 < seekHoldUntilTicks
                    && Math.Abs((position - localPosition).TotalSeconds) > 2.0)
                {
                    position = TimeSpan.FromTicks(Math.Clamp(localPosition.Ticks, 0L, duration.Ticks));
                }

                localPosition = position;
                localLastUtc = DateTime.UtcNow;
                localWasPlaying = isPlaying;
            }
        }

        timelineStartTicks = 0;
        timelineEndTicks = Math.Max(0L, duration.Ticks);
        timelineMinSeekTicks = 0;
        timelineMaxSeekTicks = timelineEndTicks;

        netEaseLookupKey = string.Empty;
        netEaseRecording = null;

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
        var previousCoverPath = Volatile.Read(ref current).CoverPath;
        var activeId = activeMixSongId > 0 ? activeMixSongId.ToString(System.Globalization.CultureInfo.InvariantCulture) : "";
        Volatile.Write(ref current, new MediaSnapshot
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

    private TimelineProjection ResolveEffectiveTimeline(
        long playbackSequence,
        string sourceId,
        string title,
        string artist,
        string songId,
        bool isPlaying,
        TimelineProjection smtc,
        DateTimeOffset smtcLastUpdatedTime,
        NetEasePlaybackLogReader.LogEvents externalEvents,
        long refreshTimelineEpoch,
        bool smtcTimelinePreResume,
        LyricsProvider.QqResult? qqResult)
    {
        var duration = smtc.Duration;
        if (duration <= TimeSpan.Zero && qqResult is not null)
        {
            duration = TimeSpan.FromMilliseconds(qqResult.DurationMs);
        }
        else if (duration <= TimeSpan.Zero && lyrics.TryGetDuration(title, artist, out var metadataDuration, songId))
        {
            duration = metadataDuration;
        }

        var isFirstObservedTrack = !hasObservedInitialTrack;
        if (!string.IsNullOrWhiteSpace(title))
        {
            hasObservedInitialTrack = true;
        }

        var isNetEase = IsNetEaseSource(sourceId);
        var key = playbackSequence;
        var now = DateTime.UtcNow;

        TimeSpan AdvanceFromAnchor(TimeSpan basePosition, DateTime anchorUtc)
        {
            if (!isPlaying)
            {
                return basePosition;
            }

            var elapsed = now - anchorUtc;
            return elapsed > TimeSpan.Zero && elapsed < TimeSpan.FromHours(6)
                ? basePosition + elapsed
                : basePosition;
        }

        lock (timelineStateGate)
        {
        // An off-gate seek/track-switch mutated localPosition/localWasPlaying while this
        // refresh was awaiting WinRT properties: do not clobber the optimistic timeline.
        if (timelineMutationEpoch != refreshTimelineEpoch)
        {
            var preserved = duration > TimeSpan.Zero
                ? TimeSpan.FromTicks(Math.Clamp(localPosition.Ticks, 0L, duration.Ticks))
                : localPosition < TimeSpan.Zero ? TimeSpan.Zero : localPosition;
            return new TimelineProjection(preserved, duration, duration > TimeSpan.Zero);
        }

        if (key != timelineTrackKey)
        {
            timelineTrackKey = key;
            localAtEndSinceTicks = 0;
            staleSmtcTimelineUntilTicks = 0;
            var smtcTimelineLooksStale = !isFirstObservedTrack
                && !isNetEase
                && smtc.Position > TimeSpan.FromSeconds(3)
                && smtcLastUpdatedTime.Year >= 2020
                && (smtcLastUpdatedTime == lastSmtcTimelineUpdatedTime
                    || (DateTimeOffset.UtcNow - smtcLastUpdatedTime) > TimeSpan.FromSeconds(2.5));
            if (isNetEase && externalEvents.Start is { } startOnNewTrack
                && (string.IsNullOrEmpty(songId) || string.Equals(startOnNewTrack.SongId, songId, StringComparison.Ordinal)))
            {
                localPosition = AdvanceFromAnchor(TimeSpan.Zero, startOnNewTrack.EventUtc);
                seekHoldUntilTicks = Environment.TickCount64 + 1500;
            }
            else if (isNetEase && externalEvents.Seek is { } seekOnNewTrack)
            {
                localPosition = AdvanceFromAnchor(seekOnNewTrack.Position, seekOnNewTrack.EventUtc);
                seekHoldUntilTicks = Environment.TickCount64 + 1500;
            }
            else if (smtcTimelineLooksStale)
            {
                // Player published the new track's title before resetting SMTC's
                // timeline. Start cleanly at 0:00 and ignore only this stale
                // LastUpdatedTime snapshot until SMTC publishes the new track's timeline.
                localPosition = TimeSpan.Zero;
                seekHoldUntilTicks = 0;
                staleSmtcTimelineUpdatedTime = smtcLastUpdatedTime;
                staleSmtcTimelineUntilTicks = Environment.TickCount64 + 1800;
            }
            else if (smtc.Position > TimeSpan.Zero)
            {
                localPosition = smtc.Position;
                seekHoldUntilTicks = 0;
            }
            else if (isNetEase
                     && playbackLog.TryGetTrackedPosition(
                         songId,
                         isPlaying,
                         minEventUptimeMs: 0,
                         out var seededPos,
                         out var seededDur,
                         allowUnknownSongId: isFirstObservedTrack))
            {
                localPosition = seededPos;
                if (duration <= TimeSpan.Zero && seededDur > TimeSpan.Zero)
                {
                    duration = seededDur;
                }

                seekHoldUntilTicks = 0;
            }
            else
            {
                localPosition = TimeSpan.Zero;
                seekHoldUntilTicks = 0;
            }

            localLastUtc = now;
            localWasPlaying = isPlaying;
        }
        else if (isNetEase && externalEvents.Start is { } restartSameTrack
                 && (string.IsNullOrEmpty(songId) || string.Equals(restartSameTrack.SongId, songId, StringComparison.Ordinal)))
        {
            // Single-track loop (or replaying the current track) logs a reload from 0:00.
            localPosition = AdvanceFromAnchor(TimeSpan.Zero, restartSameTrack.EventUtc);
            localLastUtc = now;
            localWasPlaying = isPlaying;
            seekHoldUntilTicks = Environment.TickCount64 + 1500;
        }
        else if (isNetEase && externalEvents.Seek is { } seekSameTrack)
        {
            // User dragged NetEase's own progress bar directly in the player UI.
            localPosition = AdvanceFromAnchor(seekSameTrack.Position, seekSameTrack.EventUtc);
            localLastUtc = now;
            localWasPlaying = isPlaying;
            seekHoldUntilTicks = Environment.TickCount64 + 1500;
        }
        else if (localLastUtc != default)
        {
            if (localWasPlaying)
            {
                var elapsed = now - localLastUtc;
                if (elapsed > TimeSpan.Zero && elapsed < TimeSpan.FromHours(6))
                {
                    localPosition += elapsed;
                }
            }

            localLastUtc = now;
            localWasPlaying = isPlaying;
        }

        var nowTicksForTimeline = Environment.TickCount64;
        var seekHoldActive = nowTicksForTimeline < seekHoldUntilTicks;
        var smtcExplicitZeroUpdate = !isNetEase
            && !IsKugouSource(sourceId)
            && smtc.Position == TimeSpan.Zero
            && smtc.HasSeekableDuration
            && smtcLastUpdatedTime.Year >= 2020
            && smtcLastUpdatedTime != lastSmtcTimelineUpdatedTime;
        var useSmtcPosition = !smtcTimelinePreResume && (smtc.Position > TimeSpan.Zero || smtcExplicitZeroUpdate);
        if (staleSmtcTimelineUntilTicks > 0)
        {
            if (nowTicksForTimeline >= staleSmtcTimelineUntilTicks
                || smtcLastUpdatedTime != staleSmtcTimelineUpdatedTime
                || smtc.Position <= TimeSpan.FromSeconds(3))
            {
                staleSmtcTimelineUntilTicks = 0;
            }
            else
            {
                useSmtcPosition = false;
            }
        }

        if (smtcLastUpdatedTime.Year >= 2020)
        {
            lastSmtcTimelineUpdatedTime = smtcLastUpdatedTime;
        }

        if (useSmtcPosition
            && seekHoldActive
            && Math.Abs((smtc.Position - localPosition).TotalSeconds) > 2.0)
        {
            // NetEase's SMTC can keep reporting the pre-seek position for a
            // short while. During the post-seek hold trust our local anchor
            // (the seek command already set it to the user's target).
            useSmtcPosition = false;
        }

        var usedFallbackWrapCheck = false;
        if (useSmtcPosition)
        {
            // A real timeline position is always authoritative.
            localPosition = smtc.Position;
            localAtEndSinceTicks = 0;
        }
        else if (isNetEase)
        {
            // Continuously anchor to NetEase's exact audio_player.cpp timeline
            // (which accounts for the ~600ms pause fade-out and exact ms resume
            // timestamps), while respecting any just-issued overlay seek until
            // NetEase echoes setPlayingPosition in its log.
            var minTrackerEventUptimeMs = seekHoldActive && lastOverlaySeekUptimeMs > 0
                ? lastOverlaySeekUptimeMs - 200
                : 0;
            if (playbackLog.TryGetTrackedPosition(
                    songId,
                    isPlaying,
                    minTrackerEventUptimeMs,
                    out var trackedPos,
                    out var trackedDur,
                    allowUnknownSongId: isFirstObservedTrack))
            {
                localPosition = trackedPos;
                localAtEndSinceTicks = 0;
                if (duration <= TimeSpan.Zero && trackedDur > TimeSpan.Zero)
                {
                    duration = trackedDur;
                }
            }
            else
            {
                usedFallbackWrapCheck = true;
            }
        }
        else
        {
            usedFallbackWrapCheck = true;
        }

        if (usedFallbackWrapCheck
            && isPlaying
            && duration > TimeSpan.FromSeconds(3)
            && localPosition >= duration)
        {
            // Some players keep the same title when a track repeats and reset
            // their timeline to zero. Wait briefly past full duration (1.5s)
            // instead of wrapping early during the final second of the song.
            if (localAtEndSinceTicks == 0)
            {
                localAtEndSinceTicks = nowTicksForTimeline;
            }
            else if (nowTicksForTimeline - localAtEndSinceTicks >= 1500)
            {
                localPosition = TimeSpan.Zero;
                localAtEndSinceTicks = 0;
            }
        }
        else if (!usedFallbackWrapCheck || !isPlaying || localPosition < duration)
        {
            localAtEndSinceTicks = 0;
        }

        if (duration > TimeSpan.Zero && localPosition > duration)
        {
            localPosition = duration;
        }

        if (localPosition < TimeSpan.Zero)
        {
            localPosition = TimeSpan.Zero;
        }

        // NetEase reports a usable duration for most tracks but leaves
        // Position at zero and IsPlaybackPositionEnabled false for some
        // releases. Use the locally advanced clock in that case, and fill the
        // duration from the public metadata lookup when SMTC has none.
        var position = useSmtcPosition ? smtc.Position : localPosition;
        if (duration > TimeSpan.Zero && position > duration)
        {
            position = duration;
        }

        if (duration < TimeSpan.Zero)
        {
            duration = TimeSpan.Zero;
        }

        return new TimelineProjection(position, duration, duration > TimeSpan.Zero);
        }
    }

    private async Task<bool> ControlCoreAsync(MediaControlKind command)
    {
        if (session is null)
        {
            var currentSnap = Volatile.Read(ref current);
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
                    lock (timelineStateGate)
                    {
                        localWasPlaying = nextPlaying;
                        localLastUtc = DateTime.UtcNow;
                    }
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

    private sealed class PersistedSessionHistory
    {
        public string Source { get; set; } = string.Empty;
        public int CurrentIndex { get; set; } = -1;
        public List<PlaylistItem> Items { get; set; } = [];
    }

    private void LoadSessionHistory()
    {
        try
        {
            if (!File.Exists(historyFilePath))
            {
                return;
            }

            var json = File.ReadAllText(historyFilePath);
            var loaded = JsonSerializer.Deserialize<PersistedSessionHistory>(json);
            if (loaded is null || loaded.Items.Count == 0 || string.IsNullOrWhiteSpace(loaded.Source))
            {
                return;
            }

            lock (historyGate)
            {
                sessionHistorySource = loaded.Source;
                sessionHistory.Clear();
                for (var i = 0; i < loaded.Items.Count && i < 100; i++)
                {
                    var item = loaded.Items[i];
                    if (!string.IsNullOrWhiteSpace(item.Title))
                    {
                        sessionHistory.Add(new PlaylistItem("hist:" + sessionHistory.Count, item.Title, item.Artist ?? string.Empty));
                    }
                }

                sessionHistoryIndex = sessionHistory.Count > 0
                    ? Math.Clamp(loaded.CurrentIndex, 0, sessionHistory.Count - 1)
                    : -1;
            }
        }
        catch
        {
        }
    }

    private void SaveSessionHistoryUnlocked()
    {
        try
        {
            var payload = new PersistedSessionHistory
            {
                Source = sessionHistorySource,
                CurrentIndex = sessionHistoryIndex,
                Items = sessionHistory.ToList(),
            };
            var json = JsonSerializer.Serialize(payload);
            var temp = historyFilePath + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, historyFilePath, overwrite: true);
        }
        catch
        {
        }
    }

    private void RecordSessionHistory(string sourceId, string title, string artist)
    {
        lock (historyGate)
        {
            if (!string.Equals(sessionHistorySource, sourceId, StringComparison.OrdinalIgnoreCase))
            {
                sessionHistory.Clear();
                sessionHistorySource = sourceId;
                sessionHistoryIndex = -1;
            }

            var displayArtist = string.IsNullOrWhiteSpace(artist) ? "未知歌手" : artist;
            if (sessionHistoryIndex >= 0
                && sessionHistoryIndex < sessionHistory.Count
                && string.Equals(sessionHistory[sessionHistoryIndex].Title, title, StringComparison.OrdinalIgnoreCase)
                && string.Equals(sessionHistory[sessionHistoryIndex].Artist, displayArtist, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            // If the user navigated back/forward to an existing entry in the
            // history list, move the current pointer instead of duplicating it.
            for (var i = sessionHistory.Count - 1; i >= 0; i--)
            {
                if (string.Equals(sessionHistory[i].Title, title, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(sessionHistory[i].Artist, displayArtist, StringComparison.OrdinalIgnoreCase))
                {
                    sessionHistoryIndex = i;
                    SaveSessionHistoryUnlocked();
                    return;
                }
            }

            const int maxHistory = 100;
            if (sessionHistory.Count >= maxHistory)
            {
                sessionHistory.RemoveAt(0);
                for (var i = 0; i < sessionHistory.Count; i++)
                {
                    sessionHistory[i] = sessionHistory[i] with { Id = "hist:" + i };
                }
            }

            var nextIndex = sessionHistory.Count;
            sessionHistory.Add(new PlaylistItem("hist:" + nextIndex, title, displayArtist));
            sessionHistoryIndex = nextIndex;
            SaveSessionHistoryUnlocked();
        }
    }
}
