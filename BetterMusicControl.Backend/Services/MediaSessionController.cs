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
    private MediaSnapshot current = MediaSnapshot.Initial;
    private long timelineStartTicks;
    private long timelineEndTicks;
    private long timelineMinSeekTicks;
    private long timelineMaxSeekTicks;
    private string timelineTrackKey = string.Empty;
    private bool hasObservedInitialTrack;
    private TimeSpan localPosition;
    private DateTime localLastUtc;
    private bool localWasPlaying;
    private long seekHoldUntilTicks;
    private long lastOverlaySeekUptimeMs;
    private string lyricTrackKey = string.Empty;
    private string lyricSongId = string.Empty;
    private string resolvedQueueArtist = string.Empty;
    private long lyricIdRetryAfterTicks;
    private long lyricIdRetryUntilTicks;
    private string pendingPlaybackMode = string.Empty;
    private long pendingPlaybackModeUntilTicks;
    private string cachedCoverTrackKey = string.Empty;
    private string cachedCoverPath = string.Empty;
    private string cachedBlurredPath = string.Empty;
    private System.Numerics.Vector4 cachedCoverAccent;
    private long coverTrackSettleUntilTicks;
    private PlaylistSnapshot? cachedNetEaseQueue;
    private long cachedNetEaseQueueAtTicks;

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
            return userPlaylistsReader.GetPlaylistTracksAsync(playlistId, fallbackName, currentTitle, currentArtist);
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
            return PlayKugouUserPlaylistTrackAsync(songId);
        }

        return dispatcher.InvokeAsync(() => PlaySongWithQueueOnWinRtThreadAsync(songId, orderedSongIds));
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

        var stepCts = BeginNativeStep();
        await nativeStepGate.WaitAsync(disposeCts.Token).ConfigureAwait(false);
        try
        {
            var token = stepCts.Token;
            token.ThrowIfCancellationRequested();

            if (long.TryParse(songId, out var requestedSongId)
                && requestedSongId > 0
                && qqMusicNative.TryRead(out var liveSample)
                && liveSample.SongId == requestedSongId)
            {
                return RestartCurrentQqTrack();
            }

            // Use QQ Music's multi-song /playbysongid (AddPlaySongsQueue) to
            // switch immediately to the clicked song in a single IPC call while
            // loading the rest of the playlist behind it — zero Next/Prev stepping.
            var rotated = BuildRotatedQqSongIds(songId, orderedSongIds);
            return await Task.Run(() => qqMusicNative.TryPlaySongsQueue(rotated), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            nativeStepGate.Release();
        }
    }

    private static List<string> BuildRotatedQqSongIds(string targetSongId, IReadOnlyList<string>? sourceIds)
    {
        const int maxCount = 120;
        var result = new List<string>(maxCount) { targetSongId };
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

        var nowTicks = Environment.TickCount64;
        localPosition = TimeSpan.Zero;
        localLastUtc = DateTime.UtcNow;
        localWasPlaying = true;
        seekHoldUntilTicks = nowTicks + 1500;
        Volatile.Write(ref current, Volatile.Read(ref current) with
        {
            Position = TimeSpan.Zero,
            IsPlaying = true,
            PositionSampledAtTick = nowTicks,
            Error = string.Empty,
        });
        return true;
    }

    private async Task<bool> PlaySongWithQueueOnWinRtThreadAsync(string songId, string[] orderedSongIds)
    {
        // This command only talks to NetEase through its protocol bridge. Do a
        // non-blocking gate acquisition so a metadata refresh cannot delay a
        // click while it is waiting on a WinRT call.
        var gateTaken = await gate.WaitAsync(0).ConfigureAwait(true);
        try
        {
            var observed = Volatile.Read(ref current);
            if (!observed.HasSession || !IsNetEaseSource(observed.SourceAppUserModelId))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(songId) || songId.Any(c => !char.IsDigit(c)))
            {
                return false;
            }

            CancelPlaylistRebuild();
            if (!NetEaseSeekBridge.TryPlaySong(songId))
            {
                return false;
            }

            if (orderedSongIds is { Length: > 1 })
            {
                var startIdx = Array.FindIndex(orderedSongIds, id => string.Equals(id, songId, StringComparison.Ordinal));
                var remaining = new List<string>(Math.Min(orderedSongIds.Length, 200));
                if (startIdx >= 0)
                {
                    for (var i = startIdx + 1; i < orderedSongIds.Length && remaining.Count < 200; i++)
                    {
                        remaining.Add(orderedSongIds[i]);
                    }

                    for (var i = 0; i < startIdx && remaining.Count < 200; i++)
                    {
                        remaining.Add(orderedSongIds[i]);
                    }
                }
                else
                {
                    foreach (var id in orderedSongIds)
                    {
                        if (!string.Equals(id, songId, StringComparison.Ordinal) && remaining.Count < 200)
                        {
                            remaining.Add(id);
                        }
                    }
                }

                if (remaining.Count > 0)
                {
                    var rebuildCts = new CancellationTokenSource();
                    var prev = Interlocked.Exchange(ref playlistRebuildCts, rebuildCts);
                    prev?.Cancel();
                    prev?.Dispose();
                    var token = rebuildCts.Token;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await Task.Delay(700, token).ConfigureAwait(false);
                            if (!token.IsCancellationRequested && Volatile.Read(ref disposed) == 0)
                            {
                                NetEaseSeekBridge.TryPlaylistAddToNext(remaining);
                            }
                        }
                        catch
                        {
                        }
                    }, token);
                }
            }

            return true;
        }
        finally
        {
            if (gateTaken)
            {
                gate.Release();
            }
        }
    }

    public Task<bool> PlayUserPlaylistAsync(string playlistId) =>
        dispatcher.InvokeAsync(() => PlayUserPlaylistOnWinRtThreadAsync(playlistId));

    private async Task<bool> PlayUserPlaylistOnWinRtThreadAsync(string playlistId)
    {
        await gate.WaitAsync();
        try
        {
            if (session is null)
            {
                return false;
            }

            if (IsQqMusicSource(session.SourceAppUserModelId))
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

                var ok = await Task.Run(() => qqMusicNative.TryCatPlay(categoryId)).ConfigureAwait(true);
                if (!ok)
                {
                    return false;
                }

                Volatile.Write(ref current, Volatile.Read(ref current) with
                {
                    IsPlaying = true,
                    Position = TimeSpan.Zero,
                    PositionSampledAtTick = Environment.TickCount64,
                });
                return true;
            }

            if (!IsNetEaseSource(session.SourceAppUserModelId))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(playlistId) || playlistId.Any(c => !char.IsDigit(c)))
            {
                return false;
            }

            CancelPlaylistRebuild();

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

            if (!NetEaseSeekBridge.TryPlaySong(trackIds[0]))
            {
                return false;
            }

            if (trackIds.Count > 1)
            {
                var rest = trackIds.Skip(1).Take(200).ToList();
                var rebuildCts = new CancellationTokenSource();
                var prev = Interlocked.Exchange(ref playlistRebuildCts, rebuildCts);
                prev?.Cancel();
                prev?.Dispose();
                var token = rebuildCts.Token;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(700, token).ConfigureAwait(false);
                        if (!token.IsCancellationRequested && Volatile.Read(ref disposed) == 0)
                        {
                            NetEaseSeekBridge.TryPlaylistAddToNext(rest);
                        }
                    }
                    catch
                    {
                    }
                }, token);
            }

            return true;
        }
        finally
        {
            gate.Release();
        }
    }

    public PlaylistSnapshot? GetPlaylist(string currentTitle, string currentArtist)
    {
        var snap = Current;
        if (IsNetEaseSource(snap.SourceAppUserModelId))
        {
            var playlist = queueReader.TryRead(currentTitle, currentArtist);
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
        userPlaylistsReader.Dispose();
        qqMusicNative.Dispose();
        kugouNative.Dispose();
        lyrics.Dispose();
        try
        {
            dispatcher.InvokeAsync(() =>
            {
                DetachSessionEvents();
                return Task.CompletedTask;
            }).Wait(400);
        }
        catch
        {
            DetachSessionEvents();
        }

        dispatcher.Dispose();
    }

    private void CancelPlaylistRebuild()
    {
        var previous = Interlocked.Exchange(ref playlistRebuildCts, null);
        if (previous is not null)
        {
            try
            {
                previous.Cancel();
                previous.Dispose();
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
                previous.Dispose();
            }
            catch
            {
            }
        }
    }

    private CancellationTokenSource BeginNativeStep()
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(disposeCts.Token);
        var previous = Interlocked.Exchange(ref nativeStepCts, cts);
        if (previous is not null)
        {
            try
            {
                previous.Cancel();
                previous.Dispose();
            }
            catch
            {
            }
        }

        return cts;
    }

    private void SetNativePlaylistError(string message)
    {
        Volatile.Write(ref lastActionError, message ?? string.Empty);
    }

    private static bool QueueIdsMatch(IReadOnlyList<PlaylistItem> items, string[] expectedIds)
    {
        if (items.Count != expectedIds.Length)
        {
            return false;
        }

        for (var i = 0; i < expectedIds.Length; i++)
        {
            if (!string.Equals(items[i].Id, expectedIds[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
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

        if (ReferenceEquals(subscribedSession, target))
        {
            return;
        }

        DetachSessionEvents();
        if (target is null)
        {
            return;
        }

        try
        {
            target.MediaPropertiesChanged += OnSmtcSessionChanged;
            target.PlaybackInfoChanged += OnSmtcSessionChanged;
            target.TimelinePropertiesChanged += OnSmtcSessionChanged;
            subscribedSession = target;
        }
        catch
        {
        }
    }

    private void DetachSessionEvents()
    {
        var prev = subscribedSession;
        subscribedSession = null;
        if (prev is null)
        {
            return;
        }

        try
        {
            prev.MediaPropertiesChanged -= OnSmtcSessionChanged;
            prev.PlaybackInfoChanged -= OnSmtcSessionChanged;
            prev.TimelinePropertiesChanged -= OnSmtcSessionChanged;
        }
        catch
        {
        }
    }

    private void OnSmtcSessionChanged(GlobalSystemMediaTransportControlsSession sender, object args)
    {
        // Event-driven fast sync: coalesce bursty WinRT events within 45ms and
        // push a fresh snapshot immediately instead of waiting for the 500ms poll.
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
                var opts = lastRefreshOptions;
                if (opts is not null && Volatile.Read(ref disposed) == 0)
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

    private async Task<bool> SetPlaybackModeOnWinRtThreadAsync(string mode)
    {
        await gate.WaitAsync();
        try
        {
            var normalized = (mode ?? string.Empty).Trim().ToLowerInvariant();
            if (normalized is not ("cycle" or "single" or "random" or "order"))
            {
                return false;
            }

            var selected = session;
            if (selected is null)
            {
                return false;
            }

            if (IsNetEaseSource(selected.SourceAppUserModelId))
            {
                if (!NetEaseSeekBridge.TrySetPlaybackMode(normalized))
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

            if (IsQqMusicSource(selected.SourceAppUserModelId))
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

            if (IsKugouSource(selected.SourceAppUserModelId))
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
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, disposeCts.Token);
        var effectiveToken = linked.Token;
        await gate.WaitAsync(effectiveToken);
        try
        {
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
        await gate.WaitAsync();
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
        await gate.WaitAsync();
        try
        {
            if (session is null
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

            if (IsQqMusicSource(session.SourceAppUserModelId))
            {
                var durationSpan = TimeSpan.FromTicks(durationTicks);
                var ok = await Task.Run(() => qqMusicNative.TrySeek(target, durationSpan)).ConfigureAwait(true);
                if (!ok)
                {
                    return false;
                }

                var nowTicks = Environment.TickCount64;
                localPosition = target;
                localLastUtc = DateTime.UtcNow;
                localWasPlaying = session.GetPlaybackInfo().PlaybackStatus
                    == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                seekHoldUntilTicks = nowTicks + 1500;
                lastOverlaySeekUptimeMs = nowTicks;
                Volatile.Write(ref current, Volatile.Read(ref current) with
                {
                    Position = target,
                    PositionSampledAtTick = nowTicks,
                });
                return true;
            }

            if (IsKugouSource(session.SourceAppUserModelId))
            {
                var durationSpan = TimeSpan.FromTicks(durationTicks);
                var ok = await Task.Run(() => kugouNative.TrySeek(target, durationSpan)).ConfigureAwait(true);
                if (!ok)
                {
                    return false;
                }

                var nowTicks = Environment.TickCount64;
                localPosition = target;
                localLastUtc = DateTime.UtcNow;
                localWasPlaying = session.GetPlaybackInfo().PlaybackStatus
                    == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                seekHoldUntilTicks = nowTicks + 1500;
                lastOverlaySeekUptimeMs = nowTicks;
                Volatile.Write(ref current, Volatile.Read(ref current) with
                {
                    Position = target,
                    PositionSampledAtTick = nowTicks,
                });
                return true;
            }

            // NetEase can return true from SMTC's TryChangePlaybackPositionAsync
            // while silently ignoring the request (its timeline is often all
            // zero). Its own orpheus protocol is the path that really seeks.
            if (IsNetEaseSource(session.SourceAppUserModelId))
            {
                if (NetEaseSeekBridge.TrySeek(target))
                {
                    var nowTicks = Environment.TickCount64;
                    localPosition = target;
                    localLastUtc = DateTime.UtcNow;
                    localWasPlaying = session.GetPlaybackInfo().PlaybackStatus
                        == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                    seekHoldUntilTicks = nowTicks + 1500;
                    lastOverlaySeekUptimeMs = nowTicks;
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

            var accepted = await session.TryChangePlaybackPositionAsync(absoluteTicks);
            if (accepted)
            {
                var nowTicks = Environment.TickCount64;
                localPosition = target;
                localLastUtc = DateTime.UtcNow;
                localWasPlaying = session.GetPlaybackInfo().PlaybackStatus
                    == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                seekHoldUntilTicks = nowTicks + 1500;
                Volatile.Write(ref current, Volatile.Read(ref current) with
                {
                    Position = target,
                    PositionSampledAtTick = nowTicks,
                });
            }

            return accepted;
        }
        finally
        {
            gate.Release();
        }
    }

    private (string SongId, string FullArtist) ResolveNetEaseTrackMetadata(string title, string artist)
    {
        try
        {
            var snapshot = queueReader.TryRead(title, artist);
            if (snapshot is not null
                && snapshot.CurrentIndex >= 0
                && snapshot.CurrentIndex < snapshot.Items.Count)
            {
                var item = snapshot.Items[snapshot.CurrentIndex];
                return (item.Id, item.Artist ?? string.Empty);
            }
        }
        catch
        {
            // Fall back to the public title/artist search.
        }

        return (string.Empty, string.Empty);
    }

    private string ResolveDisplayArtist(
        string sourceId,
        string title,
        string smtcArtist,
        string smtcAlbumArtist,
        QqMusicNativeSnapshot? qqNativeSnapshot,
        KugouNativeSnapshot? kugouSnapshot)
    {
        var best = smtcArtist.Trim();
        if (IsEnrichedArtist(smtcAlbumArtist, best))
        {
            best = smtcAlbumArtist.Trim();
        }

        if (IsNetEaseSource(sourceId))
        {
            if (IsEnrichedArtist(resolvedQueueArtist, smtcArtist))
            {
                best = resolvedQueueArtist.Trim();
            }
        }
        else if (IsQqMusicSource(sourceId) && qqNativeSnapshot is { SongId: > 0 } qqRead)
        {
            var queue = qqQueueReader.TryRead(qqRead.SongId, title, smtcArtist);
            if (queue is not null
                && queue.CurrentIndex >= 0
                && queue.CurrentIndex < queue.Items.Count)
            {
                var queueItem = queue.Items[queue.CurrentIndex];
                var idMatched = string.Equals(
                    queueItem.Id,
                    qqRead.SongId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    StringComparison.Ordinal);
                if (!string.IsNullOrWhiteSpace(queueItem.Artist)
                    && (idMatched && queueItem.Artist.Trim().Length > best.Length
                        || IsEnrichedArtist(queueItem.Artist, best)))
                {
                    best = queueItem.Artist.Trim();
                }
            }
        }
        else if (IsKugouSource(sourceId) && kugouSnapshot is { } kugouRead)
        {
            if (kugouRead.MixSongId > 0)
            {
                var queue = kugouQueueReader.TryRead(kugouRead.MixSongId, title, smtcArtist);
                if (queue is not null
                    && queue.CurrentIndex >= 0
                    && queue.CurrentIndex < queue.Items.Count)
                {
                    var queueItem = queue.Items[queue.CurrentIndex];
                    var prefix = "kg:" + kugouRead.MixSongId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":";
                    var idMatched = queueItem.Id.StartsWith(prefix, StringComparison.Ordinal);
                    if (!string.IsNullOrWhiteSpace(queueItem.Artist)
                        && (idMatched && queueItem.Artist.Trim().Length > best.Length
                            || IsEnrichedArtist(queueItem.Artist, best)))
                    {
                        best = queueItem.Artist.Trim();
                    }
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
            || sourceAppUserModelId.Contains("netease", StringComparison.OrdinalIgnoreCase));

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
        await gate.WaitAsync();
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
        await gate.WaitAsync();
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
        await gate.WaitAsync();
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
                var anyAccepted = false;
                for (var step = 0; step < steps; step++)
                {
                    var ok = delta > 0
                        ? await session.TrySkipNextAsync()
                        : await session.TrySkipPreviousAsync();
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

            var snapshot = queueReader.TryRead(Current.Title, Current.Artist);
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
                if (!NetEaseSeekBridge.TrySeek(TimeSpan.Zero))
                {
                    return false;
                }

                NetEaseSeekBridge.TryResume();
                var nowTicks = Environment.TickCount64;
                localPosition = TimeSpan.Zero;
                localLastUtc = DateTime.UtcNow;
                localWasPlaying = true;
                seekHoldUntilTicks = nowTicks + 1500;
                lastOverlaySeekUptimeMs = nowTicks;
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

            var orderedIds = new List<string>(snapshot.Items.Count) { songId };
            for (var offset = 1; offset < snapshot.Items.Count; offset++)
            {
                orderedIds.Add(snapshot.Items[(selectedIndex + offset) % snapshot.Items.Count].Id);
            }

            if (!NetEaseSeekBridge.TryPlaySong(songId))
            {
                return false;
            }

            netEaseRebuildOrder = orderedIds;
        }
        finally
        {
            gate.Release();
        }

        // Rebuild the rest of the NetEase queue asynchronously off the WinRT
        // gate so the UI and media controls stay completely responsive.
        if (netEaseRebuildOrder is { Count: > 1 })
        {
            var cts = new CancellationTokenSource();
            var previous = Interlocked.Exchange(ref playlistRebuildCts, cts);
            if (previous is not null)
            {
                try
                {
                    previous.Cancel();
                    previous.Dispose();
                }
                catch
                {
                }
            }

            var token = cts.Token;
            var idsToRestore = netEaseRebuildOrder;
            _ = Task.Run(async () =>
            {
                try
                {
                    // Give NetEase a brief moment to resolve the selected track
                    // before re-appending the remaining queue in larger chunks
                    // (fewer child-process launches = dramatically less stutter).
                    await Task.Delay(950, token).ConfigureAwait(false);
                    const int chunkSize = 300;
                    for (var start = 1; start < idsToRestore.Count; start += chunkSize)
                    {
                        token.ThrowIfCancellationRequested();
                        var count = Math.Min(chunkSize, idsToRestore.Count - start);
                        if (!NetEaseSeekBridge.TryPlaylistAddToNext(idsToRestore.GetRange(start, count)))
                        {
                            break;
                        }

                        if (start + chunkSize < idsToRestore.Count)
                        {
                            await Task.Delay(220, token).ConfigureAwait(false);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch
                {
                }
            }, token);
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

        var stepCts = BeginNativeStep();
        await nativeStepGate.WaitAsync(disposeCts.Token).ConfigureAwait(false);
        try
        {
            var token = stepCts.Token;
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
            nativeStepGate.Release();
        }
    }

    private async Task<bool> PlayKugouUserPlaylistTrackAsync(string songId)
    {
        Volatile.Write(ref lastActionError, string.Empty);
        if (!songId.StartsWith("kgup:", StringComparison.Ordinal))
        {
            return false;
        }

        var remainder = songId.AsSpan(5);
        var separator = remainder.IndexOf(':');
        if (separator <= 0
            || !uint.TryParse(
                remainder[..separator],
                System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,
                out var mixSongId)
            || mixSongId == 0)
        {
            return false;
        }

        var stepCts = BeginNativeStep();
        await nativeStepGate.WaitAsync(disposeCts.Token).ConfigureAwait(false);
        try
        {
            var token = stepCts.Token;
            token.ThrowIfCancellationRequested();
            if (!kugouNative.TryRead(out var sample))
            {
                return false;
            }

            var snapshotNow = Current;
            var queue = kugouQueueReader.TryRead(sample.MixSongId, snapshotNow.Title, snapshotNow.Artist);
            if (queue is null)
            {
                return false;
            }

            // A saved playlist's song can be selected when it is also present in
            // the active queue. KuGou exposes no non-UI command for replacing the
            // queue, so a song outside the active queue fails closed.
            var prefix = "kg:" + mixSongId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":";
            for (var i = 0; i < queue.Items.Count; i++)
            {
                if (queue.Items[i].Id.StartsWith(prefix, StringComparison.Ordinal))
                {
                    return await StepKugouQueueLockedAsync(queue.Items[i].Id, token).ConfigureAwait(false);
                }
            }

            SetNativePlaylistError("酷狗音乐仅支持点播当前播放队列中已有的歌曲。");
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            nativeStepGate.Release();
        }
    }

    private async Task<bool> PlayKugouQueueItemOffGateAsync(string songId)
    {
        Volatile.Write(ref lastActionError, string.Empty);
        var stepCts = BeginNativeStep();
        await nativeStepGate.WaitAsync(disposeCts.Token).ConfigureAwait(false);
        try
        {
            return await StepKugouQueueLockedAsync(songId, stepCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            nativeStepGate.Release();
        }
    }

    private async Task<bool> StepKugouQueueLockedAsync(string songId, CancellationToken token)
    {
        if (!songId.StartsWith("kg:", StringComparison.Ordinal)
            || !kugouNative.TryRead(out var sample))
        {
            return false;
        }

        var snapshotNow = Current;
        var queue = kugouQueueReader.TryRead(sample.MixSongId, snapshotNow.Title, snapshotNow.Artist);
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
            if (!kugouNative.TrySeek(TimeSpan.Zero, sample.Duration))
            {
                return false;
            }

            if (!snapshotNow.IsPlaying && kugouNative.TryGetValidatedProcessId(out var playPid))
            {
                KugouNativeWindow.TryControl(playPid, MediaControlKind.Play);
            }

            var nowTicks = Environment.TickCount64;
            localPosition = TimeSpan.Zero;
            localLastUtc = DateTime.UtcNow;
            localWasPlaying = true;
            seekHoldUntilTicks = nowTicks + 1500;
            Volatile.Write(ref current, Volatile.Read(ref current) with
            {
                Position = TimeSpan.Zero,
                IsPlaying = true,
                PositionSampledAtTick = nowTicks,
                Error = string.Empty,
            });
            return true;
        }

        // Next/previous follow the visible queue in cycle/order/single modes.
        // Shuffle's next item is deliberately random, so fail closed instead
        // of playing an unrelated track.
        var mode = kugouNative.PlaybackMode;
        if (mode == "random")
        {
            SetNativePlaylistError("酷狗音乐随机播放模式下无法按队列顺序点播。");
            return false;
        }

        var delta = ComputeShortestStepDelta(
            queue.CurrentIndex, targetIndex, queue.Items.Count, allowWrap: mode == "cycle");
        var steps = Math.Abs(delta);
        if (steps > 30)
        {
            SetNativePlaylistError("目标歌曲距离当前曲目超过 30 首，暂不支持跨距步进点播。");
            return false;
        }

        if (!kugouNative.TryGetValidatedProcessId(out var pid))
        {
            return false;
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
        snapshot ??= queueReader.TryRead(observed.Title, observed.Artist);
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

        // A refresh may own the gate while waiting for WinRT metadata. Do not
        // queue the click behind that work. Current is an immutable snapshot and
        // the NetEase orpheus bridge is independent of the GSMTC object.
        var gateTaken = await gate.WaitAsync(0).ConfigureAwait(true);
        try
        {
            var latest = Volatile.Read(ref current);
            if (!latest.HasSession || !IsNetEaseSource(latest.SourceAppUserModelId))
            {
                return false;
            }

            if (selectedIndex == snapshot.CurrentIndex)
            {
                if (!NetEaseSeekBridge.TrySeek(TimeSpan.Zero))
                {
                    return false;
                }

                NetEaseSeekBridge.TryResume();
                var nowTicks = Environment.TickCount64;
                localPosition = TimeSpan.Zero;
                localLastUtc = DateTime.UtcNow;
                localWasPlaying = true;
                seekHoldUntilTicks = nowTicks + 1500;
                lastOverlaySeekUptimeMs = nowTicks;
                Volatile.Write(ref current, latest with
                {
                    Position = TimeSpan.Zero,
                    IsPlaying = true,
                    PositionSampledAtTick = nowTicks,
                    Error = string.Empty,
                });
                return true;
            }

            CancelPlaylistRebuild();
            var orderedIds = new List<string>(snapshot.Items.Count) { songId };
            for (var offset = 1; offset < snapshot.Items.Count; offset++)
            {
                orderedIds.Add(snapshot.Items[(selectedIndex + offset) % snapshot.Items.Count].Id);
            }

            if (!NetEaseSeekBridge.TryPlaySong(songId))
            {
                return false;
            }

            ScheduleNetEaseQueueRebuild(orderedIds);
            return true;
        }
        finally
        {
            if (gateTaken)
            {
                gate.Release();
            }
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
                CurrentIndex = FindPlaylistCurrentIndex(cachedNetEaseQueue.Items, currentTitle, currentArtist),
            };
        }
    }

    private static int FindPlaylistCurrentIndex(List<PlaylistItem> items, string? title, string? artist)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return -1;
        }

        var titleOnly = -1;
        for (var index = 0; index < items.Count; index++)
        {
            if (!string.Equals(items[index].Title, title.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            titleOnly = titleOnly < 0 ? index : titleOnly;
            if (string.IsNullOrWhiteSpace(artist)
                || items[index].Artist.Contains(artist.Trim(), StringComparison.OrdinalIgnoreCase)
                || artist.Trim().Contains(items[index].Artist, StringComparison.OrdinalIgnoreCase))
            {
                return index;
            }
        }

        return titleOnly;
    }

    private void ScheduleNetEaseQueueRebuild(List<string> orderedIds)
    {
        if (orderedIds.Count <= 1)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref playlistRebuildCts, cts);
        if (previous is not null)
        {
            try
            {
                previous.Cancel();
                previous.Dispose();
            }
            catch
            {
            }
        }

        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(700, token).ConfigureAwait(false);
                const int chunkSize = 300;
                for (var start = 1; start < orderedIds.Count; start += chunkSize)
                {
                    token.ThrowIfCancellationRequested();
                    var count = Math.Min(chunkSize, orderedIds.Count - start);
                    if (!NetEaseSeekBridge.TryPlaylistAddToNext(orderedIds.GetRange(start, count)))
                    {
                        break;
                    }

                    if (start + chunkSize < orderedIds.Count)
                    {
                        await Task.Delay(220, token).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
            }
        }, token);
    }

    private async Task<bool> SeekOnWinRtThreadUnlockedAsync(TimeSpan relativePosition)
    {
        if (session is null || timelineEndTicks <= timelineStartTicks)
        {
            return false;
        }

        if (!TryGetTimelineDurationTicks(out var durationTicks))
        {
            return false;
        }

        var targetTicks = Math.Clamp(relativePosition.Ticks, 0, durationTicks);
        var target = TimeSpan.FromTicks(targetTicks);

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

        var accepted = await session.TryChangePlaybackPositionAsync(absoluteTicks);
        if (accepted)
        {
            var nowTicks = Environment.TickCount64;
            localPosition = target;
            localLastUtc = DateTime.UtcNow;
            localWasPlaying = session.GetPlaybackInfo().PlaybackStatus
                == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            seekHoldUntilTicks = nowTicks + 1500;
            Volatile.Write(ref current, Volatile.Read(ref current) with
            {
                Position = target,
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
        var externalEvents = playbackLog.Poll();
        manager ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();

        var sessions = manager.GetSessions().ToArray();
        if (sessions.Length == 0)
        {
            DetachSessionEvents();
            session = null;
            timelineStartTicks = 0;
            timelineEndTicks = 0;
            // A long-lived session-manager instance has been observed not to
            // expose a player that registers its SMTC session later. Drop the
            // empty manager so the next tick calls RequestAsync again and sees
            // newly registered players (for example after enabling NetEase's
            // "开启SMTC" switch without restarting the game).
            manager = null;
            Volatile.Write(ref current, new MediaSnapshot
            {
                Error = BuildNoSessionDiagnostic(options.PreferredPlayer),
            });
            return;
        }

        var currentSession = manager.GetCurrentSession();
        var preference = PlayerOptions.Normalize(options.PreferredPlayer);
        GlobalSystemMediaTransportControlsSession? selected = null;

        if (preference is not (PlayerOptions.Auto or PlayerOptions.Current))
        {
            selected = sessions.FirstOrDefault(candidate =>
                MediaSessionSelection.MatchesPreferredPlayer(candidate.SourceAppUserModelId, preference));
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
            var candidates = new SessionCandidate[sessions.Length];
            var exactCurrentIndex = currentSession is null
                ? -1
                : Array.FindIndex(sessions, candidate => ReferenceEquals(candidate, currentSession));
            for (var i = 0; i < sessions.Length; i++)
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
            timelineStartTicks = 0;
            timelineEndTicks = 0;
            Volatile.Write(ref current, new MediaSnapshot { Error = "未选中媒体会话。" });
            return;
        }

        session = selected;
        AttachSessionEvents(session);
        var sourceId = session.SourceAppUserModelId ?? string.Empty;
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

        var properties = await session.TryGetMediaPropertiesAsync();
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
        var rawTimelinePos = timeline.Position;
        if (!IsNetEaseSource(sourceId)
            && isPlaying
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
        var title = properties.Title ?? string.Empty;
        var artist = properties.Artist ?? properties.AlbumArtist ?? string.Empty;
        if (kugouSnapshot is { Caption.Length: > 0 } kugouMetadata)
        {
            FillMetadataFromKugouCaption(kugouMetadata.Caption, ref title, ref artist);
        }

        var externalTrackKey = sourceId + "\u001f" + title + "\u001f" + artist;

        var lyricsTrackChanged = !string.Equals(externalTrackKey, lyricTrackKey, StringComparison.Ordinal);
        if (lyricsTrackChanged)
        {
            lyricTrackKey = externalTrackKey;
            if (IsNetEaseSource(sourceId))
            {
                (lyricSongId, resolvedQueueArtist) = ResolveNetEaseTrackMetadata(title, artist);
            }
            else
            {
                lyricSongId = string.Empty;
                resolvedQueueArtist = string.Empty;
            }

            lyricIdRetryAfterTicks = Environment.TickCount64 + 1500;
            lyricIdRetryUntilTicks = Environment.TickCount64 + 15000;
        }
        else if (IsNetEaseSource(sourceId)
                 && (lyricSongId.Length == 0 || resolvedQueueArtist.Length == 0)
                 && Environment.TickCount64 >= lyricIdRetryAfterTicks
                 && Environment.TickCount64 < lyricIdRetryUntilTicks)
        {
            // The queue file can lag behind a track change by a moment; retry a
            // few times for the exact NetEase song id and full multi-artist list
            // so version-specific tracks and collaborations resolve accurately.
            var (retriedId, retriedArtist) = ResolveNetEaseTrackMetadata(title, artist);
            if (retriedId.Length > 0)
            {
                lyricSongId = retriedId;
            }

            if (retriedArtist.Length > 0)
            {
                resolvedQueueArtist = retriedArtist;
            }

            lyricIdRetryAfterTicks = Environment.TickCount64 + 1500;
        }

        var displayArtist = ResolveDisplayArtist(
            sourceId,
            title,
            artist,
            properties.AlbumArtist ?? string.Empty,
            qqNativeSnapshot,
            kugouSnapshot);

        if (lyricSongId.Length > 0)
        {
            lyrics.RequestBySongId(lyricSongId, title, artist);
        }
        else
        {
            lyrics.Request(title, artist);
        }

        var effectiveTimeline = ResolveEffectiveTimeline(
            sourceId,
            title,
            artist,
            lyricSongId,
            isPlaying,
            timelineProjection,
            externalEvents);
        if (kugouSnapshot is { DurationMilliseconds: > 0 } kugouTimeline)
        {
            // KuGou's SMTC timeline is all zeros; its native song object is the
            // authoritative clock (100 ns position, millisecond duration).
            var kugouPos = kugouTimeline.Position;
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

        var lyricState = lyrics.GetCurrentLineState(title, artist, effectiveTimeline.Position, effectiveTimeline.Duration);
        var lyricText = lyricState.Text;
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
        var coverTrackChanged = !string.Equals(externalTrackKey, cachedCoverTrackKey, StringComparison.Ordinal);
        if (coverTrackChanged)
        {
            // Some players publish the new title before replacing the SMTC thumbnail.
            // Re-read during a short settling window so a stale first thumbnail is not
            // permanently cached under the new track key.
            coverTrackSettleUntilTicks = Environment.TickCount64 + 2000;
        }

        if (options.NeedsCover
            && !coverTrackChanged
            && Environment.TickCount64 >= coverTrackSettleUntilTicks
            && cachedCoverPath.Length > 0
            && File.Exists(cachedCoverPath))
        {
            coverPath = cachedCoverPath;
            accent = options.NeedsAccent ? cachedCoverAccent : default;
            if (options.NeedsBackdrop && (cachedBlurredPath.Length == 0 || !File.Exists(cachedBlurredPath)))
            {
                cachedBlurredPath = artwork.GetBlurredBackdrop(coverPath);
            }

            blurredPath = options.NeedsBackdrop ? cachedBlurredPath : string.Empty;
        }
        else
        {
            coverPath = options.NeedsCover
                ? await artwork.GetCoverAsync(properties, token)
                : string.Empty;
            accent = options.NeedsAccent
                ? artwork.GetAccent(coverPath, MediaTheme.CoverFallback)
                : default;
            blurredPath = options.NeedsBackdrop && coverPath.Length > 0
                ? artwork.GetBlurredBackdrop(coverPath)
                : string.Empty;
            if (coverPath.Length > 0)
            {
                cachedCoverTrackKey = externalTrackKey;
                cachedCoverPath = coverPath;
                cachedCoverAccent = accent;
                cachedBlurredPath = blurredPath;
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
        Volatile.Write(ref current, new MediaSnapshot
        {
            HasSession = true,
            SourceAppUserModelId = sourceId,
            SourceDisplayName = MediaSessionSelection.GetSourceDisplayName(sourceId),
            Title = title,
            Artist = displayArtist,
            AlbumTitle = properties.AlbumTitle ?? string.Empty,
            IsPlaying = isPlaying,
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
            Position = effectiveTimeline.Position,
            Duration = effectiveTimeline.Duration,
            PositionSampledAtTick = Environment.TickCount64,
            CoverPath = coverPath,
            BlurredCoverPath = blurredPath,
            CoverAccent = accent,
            LyricText = lyricText,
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

    private TimelineProjection ResolveEffectiveTimeline(
        string sourceId,
        string title,
        string artist,
        string songId,
        bool isPlaying,
        TimelineProjection smtc,
        NetEasePlaybackLogReader.LogEvents externalEvents)
    {
        var duration = smtc.Duration;
        if (duration <= TimeSpan.Zero && lyrics.TryGetDuration(title, artist, out var metadataDuration))
        {
            duration = metadataDuration;
        }

        var isFirstObservedTrack = !hasObservedInitialTrack;
        if (!string.IsNullOrWhiteSpace(title))
        {
            hasObservedInitialTrack = true;
        }

        var isNetEase = IsNetEaseSource(sourceId);
        var key = sourceId + "\u001f" + title + "\u001f" + artist;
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

        if (!string.Equals(key, timelineTrackKey, StringComparison.Ordinal))
        {
            timelineTrackKey = key;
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

        var seekHoldActive = Environment.TickCount64 < seekHoldUntilTicks;
        var useSmtcPosition = smtc.Position > TimeSpan.Zero;
        if (useSmtcPosition
            && seekHoldActive
            && Math.Abs((smtc.Position - localPosition).TotalSeconds) > 2.0)
        {
            // NetEase's SMTC can keep reporting the pre-seek position for a
            // short while. During the post-seek hold trust our local anchor
            // (the seek command already set it to the user's target).
            useSmtcPosition = false;
        }

        if (useSmtcPosition)
        {
            // A real timeline position is always authoritative.
            localPosition = smtc.Position;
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
                if (duration <= TimeSpan.Zero && trackedDur > TimeSpan.Zero)
                {
                    duration = trackedDur;
                }
            }
            else if (isPlaying
                     && duration > TimeSpan.Zero
                     && localPosition > TimeSpan.Zero
                     && localPosition >= duration - TimeSpan.FromSeconds(1))
            {
                localPosition = TimeSpan.Zero;
            }
        }
        else if (isPlaying
                 && duration > TimeSpan.Zero
                 && localPosition > TimeSpan.Zero
                 && localPosition >= duration - TimeSpan.FromSeconds(1))
        {
            // Some players keep the same title when a track repeats and reset
            // their timeline to zero. Do not let the local clock stay stuck at
            // the end in that case. SMTC's EndTime is zero for NetEase, so use
            // the resolved duration (SMTC or exact metadata) rather than
            // requiring SMTC timeline support.
            localPosition = TimeSpan.Zero;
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

    private async Task<bool> ControlCoreAsync(MediaControlKind command)
    {
        if (session is null)
        {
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

    private static string BuildNoSessionDiagnostic(string? preferredPlayer)
    {
        try
        {
            var preference = PlayerOptions.Normalize(preferredPlayer);
            if (preference is PlayerOptions.Auto or "netease")
            {
                var procs = Process.GetProcessesByName("cloudmusic");
                var hasNetEase = procs.Length > 0;
                foreach (var p in procs)
                {
                    p.Dispose();
                }

                if (hasNetEase)
                {
                    // NetEase does not register a Windows SMTC session unless its
                    // own "Enable SMTC" switch is on. Without that switch, no
                    // media session exists for any client to read or control.
                    return "检测到网易云音乐正在运行，但 Windows 没有收到它的媒体会话。请在网易云音乐打开：设置 → 常规 → 系统 → 勾选“开启SMTC”，然后切歌一次或重启网易云音乐。";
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
