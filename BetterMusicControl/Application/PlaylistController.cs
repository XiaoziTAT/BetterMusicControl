using System.Text.Json;
using BetterMusicControl.Windows;
using static BetterMusicControl.PlaylistNormalization;
using BetterMusicControl.Core;

namespace BetterMusicControl;

internal sealed class PlaylistController(ApplicationHost host, PlaybackService playback,
    Func<MusicOverlayWindow> getOverlay, Func<MusicPlaylistWindow> getWindow)
{
    public bool PlaylistOpen { get; private set; }
    public PlaylistSnapshot? Playlist { get; private set; }
    public UserPlaylistsSnapshot? UserPlaylists { get; private set; }
    public string SelectedUserPlaylistId { get; private set; } = string.Empty;
    public string SelectedUserPlaylistName { get; private set; } = string.Empty;
    public bool UserPlaylistsLoading { get; private set; }
    public int PlaylistScrollOffset { get; set; }
    public string PlaylistError { get; private set; } = string.Empty;
    public bool PlaylistLoading { get; private set; }
    public bool PlaylistBusy { get; private set; }
    private int playlistLoadVersion;
    private int playlistActionVersion;
    private int userPlaylistsLoadVersion;
    private long nextUserPlaylistsRefreshTick;
    private int userPlaylistsRefreshInFlight;
    private int playlistTracksRefreshInFlight;
    private string lastUserPlaylistsJson = string.Empty;
    private string lastPlaylistJson = string.Empty;
    private string lastPlaylistJsonScope = string.Empty;
    private int consecutiveEmptyUserPlaylistsRefresh;
    private string lastUserPlaylistsSource = string.Empty;
    private string lastPlaylistSyncSourceId = string.Empty;
    private string lastPlaylistSyncTitle = string.Empty;
    private string lastPlaylistSyncArtist = string.Empty;
    private long lastPlaylistSequence;
    private string lastPlaylistSongId = "";
    private MediaSnapshot? lastPlaylistSyncSnapshot;
    private CancellationTokenSource? playbackVerificationCts;

    public void Stop()
    {
        Interlocked.Increment(ref playlistLoadVersion);
        Interlocked.Increment(ref playlistActionVersion);
        Interlocked.Increment(ref userPlaylistsLoadVersion);
        CancelPlaybackVerification();
    }

    public void TogglePlaylistPanel()
    {
        if (PlaylistOpen)
        {
            ClosePlaylistPanel();
        }
        else
        {
            OpenPlaylistPanel();
        }
    }

    public void OpenPlaylistPanel()
    {
        if (!playback.Current.HasSession)
        {
            return;
        }

        PlaylistOpen = true;
        Playlist = null;
        SelectedUserPlaylistId = string.Empty;
        SelectedUserPlaylistName = string.Empty;
        PlaylistScrollOffset = 0;
        PlaylistError = string.Empty;
        PlaylistLoading = true;
        PlaylistBusy = false;
        Interlocked.Increment(ref playlistActionVersion);
        UserPlaylistsLoading = Plugin.SupportsUserPlaylists(playback.Current.SourceAppUserModelId);
        lastUserPlaylistsSource = playback.Current.SourceAppUserModelId;
        lastPlaylistSyncSnapshot = playback.Current;
        lastPlaylistSyncSourceId = playback.Current.SourceAppUserModelId ?? string.Empty;
        lastPlaylistSyncTitle = playback.Current.Title ?? string.Empty;
        lastPlaylistSyncArtist = playback.Current.Artist ?? string.Empty;
        consecutiveEmptyUserPlaylistsRefresh = 0;
        nextUserPlaylistsRefreshTick = Environment.TickCount64 + 2500;
        var (pos, size) = getOverlay().LastWindowRect;
        getWindow().OnOpened(pos, size);
        getWindow().IsOpen = true;
        var version = Interlocked.Increment(ref playlistLoadVersion);
        var sidebarVersion = Interlocked.Increment(ref userPlaylistsLoadVersion);
        _ = LoadPlaylistAsync(version);
        if (Plugin.SupportsUserPlaylists(playback.Current.SourceAppUserModelId))
        {
            _ = LoadUserPlaylistsAsync(sidebarVersion);
        }
        else
        {
            UserPlaylists = null;
            UserPlaylistsLoading = false;
            nextUserPlaylistsRefreshTick = 0;
        }
    }

    public void ClosePlaylistPanel()
    {
        getWindow().IsOpen = false;
        if (!PlaylistOpen)
        {
            return;
        }

        PlaylistOpen = false;
        nextUserPlaylistsRefreshTick = 0;
        consecutiveEmptyUserPlaylistsRefresh = 0;
        lastPlaylistSyncSnapshot = null;
        lastPlaylistSyncSourceId = string.Empty;
        lastPlaylistSyncTitle = string.Empty;
        lastPlaylistSyncArtist = string.Empty;
        lastUserPlaylistsJson = string.Empty;
        lastPlaylistJson = string.Empty;
        lastPlaylistJsonScope = string.Empty;
        PlaylistLoading = false;
        PlaylistBusy = false;
        UserPlaylistsLoading = false;
        PlaylistError = string.Empty;
        CancelPlaybackVerification();
        Interlocked.Increment(ref playlistLoadVersion);
        Interlocked.Increment(ref playlistActionVersion);
        Interlocked.Increment(ref userPlaylistsLoadVersion);
    }

    internal void MaybeRefreshUserPlaylists()
    {
        if (host.IsDisposed() || !PlaylistOpen)
        {
            return;
        }

        var now = Environment.TickCount64;
        var current = playback.Current;
        var source = current.SourceAppUserModelId;
        if (!ReferenceEquals(current, lastPlaylistSyncSnapshot))
        {
            lastPlaylistSyncSnapshot = current;
            if (!string.Equals(source, lastUserPlaylistsSource, StringComparison.Ordinal))
            {
                // Player preference/session changed while the playlist window was
                // open. Reset stale playlists/queue from the previous player and
                // load the new player's queue & sidebar immediately.
                lastUserPlaylistsSource = source;
                lastPlaylistSyncSourceId = source ?? string.Empty;
                lastPlaylistSyncTitle = current.Title ?? string.Empty;
                lastPlaylistSyncArtist = current.Artist ?? string.Empty;
                consecutiveEmptyUserPlaylistsRefresh = 0;
                CancelPlaybackVerification();
                SelectedUserPlaylistId = string.Empty;
                SelectedUserPlaylistName = string.Empty;
                Playlist = null;
                PlaylistError = string.Empty;
                PlaylistLoading = true;
                PlaylistBusy = false;
                Interlocked.Increment(ref playlistActionVersion);
                PlaylistScrollOffset = 0;
                getWindow().SyncScrollVisual(0);
                var queueVersion = Interlocked.Increment(ref playlistLoadVersion);
                _ = LoadPlaylistAsync(queueVersion);

                var sidebarVersion = Interlocked.Increment(ref userPlaylistsLoadVersion);
                if (Plugin.SupportsUserPlaylists(source))
                {
                    UserPlaylists = null;
                    UserPlaylistsLoading = true;
                    nextUserPlaylistsRefreshTick = now + 2500;
                    _ = LoadUserPlaylistsAsync(sidebarVersion, backgroundRefresh: false);
                }
                else
                {
                    UserPlaylists = null;
                    UserPlaylistsLoading = false;
                    nextUserPlaylistsRefreshTick = 0;
                }

                return;
            }

            // Keep the active-track highlight synchronized when tracks advance while
            // the playlist window remains open (zero per-frame allocations).
            var curSrc = source ?? string.Empty;
            var curTitle = current.Title ?? string.Empty;
            var curArtist = current.Artist ?? string.Empty;
            var verificationPending = Volatile.Read(ref playbackVerificationCts) is not null;
            if (current.PlaybackSequence != lastPlaylistSequence || current.SongId != lastPlaylistSongId
                || !string.Equals(curSrc, lastPlaylistSyncSourceId, StringComparison.Ordinal)
                || !string.Equals(curTitle, lastPlaylistSyncTitle, StringComparison.Ordinal)
                || !string.Equals(curArtist, lastPlaylistSyncArtist, StringComparison.Ordinal))
            {
                lastPlaylistSequence = current.PlaybackSequence;
                lastPlaylistSongId = current.SongId;
                lastPlaylistSyncSourceId = curSrc;
                lastPlaylistSyncTitle = curTitle;
                lastPlaylistSyncArtist = curArtist;
                if (!PlaylistLoading && !PlaylistBusy && Playlist is { Items.Count: > 0 } activeList)
                {
                    var matched = PlaylistMatching.FindCurrentIndex(current, activeList.Items);
                    if (matched >= 0)
                    {
                        activeList.CurrentIndex = matched;
                    }
                    else if (!verificationPending)
                    {
                        if (string.IsNullOrEmpty(SelectedUserPlaylistId))
                        {
                            var queueVersion = Interlocked.Increment(ref playlistLoadVersion);
                            _ = LoadPlaylistAsync(queueVersion, preserveExistingOnRefresh: true);
                        }
                        else
                        {
                            // Trigger an immediate ID-based background sync (handles QQ/KuGou
                            // tracks whose DB title differs slightly from SMTC title) instead
                            // of blinking CurrentIndex to -1 for 2.5 seconds.
                            _ = LoadUserPlaylistTracksAsync(
                                Volatile.Read(ref playlistLoadVersion),
                                SelectedUserPlaylistId,
                                SelectedUserPlaylistName,
                                backgroundRefresh: true);
                        }
                    }
                }
            }
        }

        if (now < nextUserPlaylistsRefreshTick || !Plugin.SupportsUserPlaylists(source))
        {
            return;
        }

        nextUserPlaylistsRefreshTick = now + 2500;
        _ = LoadUserPlaylistsAsync(
            Volatile.Read(ref userPlaylistsLoadVersion), backgroundRefresh: true);

        // Also keep the active right-hand track list (either a browsed playlist
        // or the live queue) synchronized when songs are added/deleted inside
        // KuGou / QQ Music / NetEase while the playlist window stays open.
        var trackSwitchPending = playback.IsTrackSwitchResetActive(current)
            || Volatile.Read(ref playbackVerificationCts) is not null;
        if (!PlaylistLoading && !PlaylistBusy && !trackSwitchPending)
        {
            var currentTracksVersion = Volatile.Read(ref playlistLoadVersion);
            if (!string.IsNullOrEmpty(SelectedUserPlaylistId))
            {
                _ = LoadUserPlaylistTracksAsync(
                    currentTracksVersion,
                    SelectedUserPlaylistId,
                    SelectedUserPlaylistName,
                    backgroundRefresh: true);
            }
            else
            {
                _ = LoadPlaylistAsync(
                    currentTracksVersion,
                    preserveExistingOnRefresh: true,
                    backgroundRefresh: true);
            }
        }
    }

    private async Task LoadUserPlaylistsAsync(int sidebarVersion, bool backgroundRefresh = false)
    {
        if (backgroundRefresh
            && Interlocked.CompareExchange(ref userPlaylistsRefreshInFlight, 1, 0) != 0)
        {
            return;
        }

        try
        {
            var client = host.GetBackend();
            if (client is null || host.IsDisposed())
            {
                return;
            }

            var json = await client.GetUserPlaylistsAsync().ConfigureAwait(false);
            if (sidebarVersion != Volatile.Read(ref userPlaylistsLoadVersion))
            {
                return;
            }

            if (backgroundRefresh
                && !string.IsNullOrWhiteSpace(json)
                && UserPlaylists is not null
                && string.Equals(json, lastUserPlaylistsJson, StringComparison.Ordinal))
            {
                return;
            }

            UserPlaylistsSnapshot? loaded = null;
            if (!string.IsNullOrWhiteSpace(json))
            {
                loaded = JsonSerializer.Deserialize<UserPlaylistsSnapshot>(json);
                NormalizeUserPlaylists(loaded);
            }

            if (loaded is not null)
            {
                lastUserPlaylistsJson = json;
            }
            else if (!backgroundRefresh)
            {
                lastUserPlaylistsJson = string.Empty;
            }

            host.RunOnMainThread(() =>
            {
                if (sidebarVersion != Volatile.Read(ref userPlaylistsLoadVersion) || !PlaylistOpen)
                {
                    return;
                }

                if (loaded is null)
                {
                    if (backgroundRefresh)
                    {
                        // Tolerate one transient read failure while the player is
                        // writing its DB, but clear stale lists if it persists.
                        consecutiveEmptyUserPlaylistsRefresh++;
                        if (consecutiveEmptyUserPlaylistsRefresh < 2)
                        {
                            return;
                        }
                    }

                    UserPlaylists = null;
                    UserPlaylistsLoading = false;
                    if (!string.IsNullOrEmpty(SelectedUserPlaylistId))
                    {
                        SelectCurrentQueueView();
                    }

                    return;
                }

                consecutiveEmptyUserPlaylistsRefresh = 0;
                var hasAny = loaded.Created.Count + loaded.Subscribed.Count > 0;
                UserPlaylists = hasAny ? loaded : null;
                UserPlaylistsLoading = false;
                if (!string.IsNullOrEmpty(SelectedUserPlaylistId)
                    && (!hasAny || !ContainsUserPlaylist(loaded, SelectedUserPlaylistId)))
                {
                    // The playlist was deleted, or the account/player changed.
                    SelectCurrentQueueView();
                }
            });
        }
        catch
        {
            host.RunOnMainThread(() =>
            {
                if (sidebarVersion != Volatile.Read(ref userPlaylistsLoadVersion) || !PlaylistOpen)
                {
                    return;
                }

                if (!backgroundRefresh)
                {
                    UserPlaylistsLoading = false;
                }
            });
        }
        finally
        {
            if (backgroundRefresh)
            {
                Volatile.Write(ref userPlaylistsRefreshInFlight, 0);
            }
        }
    }

    private static bool ContainsUserPlaylist(UserPlaylistsSnapshot snapshot, string playlistId) =>
        snapshot.Created.Any(entry => string.Equals(entry.Id, playlistId, StringComparison.Ordinal))
        || snapshot.Subscribed.Any(entry => string.Equals(entry.Id, playlistId, StringComparison.Ordinal));

    public void SelectCurrentQueueView()
    {
        if (!PlaylistOpen)
        {
            return;
        }

        CancelPlaybackVerification();
        SelectedUserPlaylistId = string.Empty;
        SelectedUserPlaylistName = string.Empty;
        Playlist = null;
        PlaylistError = string.Empty;
        PlaylistLoading = true;
        PlaylistBusy = false;
        Interlocked.Increment(ref playlistActionVersion);
        PlaylistScrollOffset = 0;
        getWindow().SyncScrollVisual(0);
        var version = Interlocked.Increment(ref playlistLoadVersion);
        _ = LoadPlaylistAsync(version);
    }

    public void BrowseUserPlaylist(string playlistId, string playlistName)
    {
        if (!PlaylistOpen || string.IsNullOrWhiteSpace(playlistId))
        {
            return;
        }

        CancelPlaybackVerification();
        SelectedUserPlaylistId = playlistId;
        SelectedUserPlaylistName = playlistName;
        Playlist = null;
        PlaylistError = string.Empty;
        PlaylistLoading = true;
        PlaylistBusy = false;
        Interlocked.Increment(ref playlistActionVersion);
        PlaylistScrollOffset = 0;
        getWindow().SyncScrollVisual(0);
        var version = Interlocked.Increment(ref playlistLoadVersion);
        _ = LoadUserPlaylistTracksAsync(version, playlistId, playlistName);
    }

    private async Task LoadUserPlaylistTracksAsync(
        int version,
        string playlistId,
        string playlistName,
        bool backgroundRefresh = false)
    {
        if (backgroundRefresh
            && Interlocked.CompareExchange(ref playlistTracksRefreshInFlight, 1, 0) != 0)
        {
            return;
        }

        try
        {
            var client = host.GetBackend();
            if (client is null || host.IsDisposed())
            {
                return;
            }

            var current = playback.Current;
            var json = await client.GetUserPlaylistTracksAsync(playlistId, playlistName, current.Title, current.Artist).ConfigureAwait(false);
            if (version != Volatile.Read(ref playlistLoadVersion))
            {
                return;
            }

            if (backgroundRefresh
                && !string.IsNullOrWhiteSpace(json)
                && Playlist is not null
                && string.Equals(lastPlaylistJsonScope, playlistId, StringComparison.Ordinal)
                && string.Equals(json, lastPlaylistJson, StringComparison.Ordinal))
            {
                return;
            }

            PlaylistSnapshot? loaded = null;
            if (!string.IsNullOrWhiteSpace(json))
            {
                loaded = JsonSerializer.Deserialize<PlaylistSnapshot>(json);
                NormalizePlaylist(loaded);
            }

            if (loaded is not null)
            {
                lastPlaylistJsonScope = playlistId;
                lastPlaylistJson = json;
            }
            else if (!backgroundRefresh)
            {
                lastPlaylistJsonScope = string.Empty;
                lastPlaylistJson = string.Empty;
            }

            host.RunOnMainThread(() =>
            {
                if (version != Volatile.Read(ref playlistLoadVersion)
                    || !PlaylistOpen
                    || !string.Equals(SelectedUserPlaylistId, playlistId, StringComparison.Ordinal))
                {
                    return;
                }

                if (loaded is null)
                {
                    if (backgroundRefresh)
                    {
                        return;
                    }

                    Playlist = null;
                    PlaylistError = $"未能读取歌单「{playlistName}」的歌曲列表";
                    PlaylistLoading = false;
                    return;
                }

                if (backgroundRefresh)
                {
                    if (!PlaylistSnapshotsEqual(Playlist, loaded))
                    {
                        Playlist = loaded;
                        PlaylistError = string.Empty;
                        PlaylistScrollOffset = Math.Clamp(PlaylistScrollOffset, 0, Math.Max(0, loaded.Items.Count - 1));
                    }

                    return;
                }

                Playlist = loaded;
                PlaylistError = string.Empty;
                PlaylistScrollOffset = 0;
                getWindow().SyncScrollVisual(0);
                PlaylistLoading = false;
            });
        }
        catch (Exception exception)
        {
            if (backgroundRefresh)
            {
                return;
            }

            var message = "读取歌单歌曲失败: " + exception.Message;
            host.RunOnMainThread(() =>
            {
                if (version != Volatile.Read(ref playlistLoadVersion) || !PlaylistOpen)
                {
                    return;
                }

                Playlist = null;
                PlaylistError = message;
                PlaylistLoading = false;
            });
        }
        finally
        {
            if (backgroundRefresh)
            {
                Volatile.Write(ref playlistTracksRefreshInFlight, 0);
            }
        }
    }

    public async Task PlaySelectedUserPlaylistAsync()
    {
        var client = host.GetBackend();
        if (client is null || host.IsDisposed() || PlaylistBusy || string.IsNullOrWhiteSpace(SelectedUserPlaylistId))
        {
            return;
        }

        var playlistId = SelectedUserPlaylistId;
        var playlistName = SelectedUserPlaylistName;
        var version = Volatile.Read(ref playlistLoadVersion);
        var actionVersion = Interlocked.Increment(ref playlistActionVersion);
        PlaylistBusy = true;
        PlaylistError = string.Empty;
        playback.BeginOptimisticTrackSwitch();
        try
        {
            var accepted = await client.PlayUserPlaylistAsync(playlistId).ConfigureAwait(false);
            if (accepted)
            {
                playback.ApplyOptimisticPlaybackState(MediaControlKind.Play);
            }
            else
            {
                playback.CancelOptimisticTrackSwitch();
            }

            host.RunOnMainThread(() =>
            {
                if (actionVersion == Volatile.Read(ref playlistActionVersion))
                {
                    PlaylistBusy = false;
                }

                if (version != Volatile.Read(ref playlistLoadVersion) || !PlaylistOpen)
                {
                    return;
                }

                if (accepted)
                {
                    if (Playlist is not null && Playlist.Items.Count > 0)
                    {
                        Playlist.CurrentIndex = 0;
                    }

                    host.RequestRefresh();
                }
                else
                {
                    PlaylistError = $"播放歌单「{playlistName}」失败";
                }
            });
        }
        catch (Exception exception)
        {
            playback.CancelOptimisticTrackSwitch();
            var message = "播放歌单失败: " + exception.Message;
            host.RunOnMainThread(() =>
            {
                if (actionVersion == Volatile.Read(ref playlistActionVersion))
                {
                    PlaylistBusy = false;
                }

                if (version != Volatile.Read(ref playlistLoadVersion) || !PlaylistOpen)
                {
                    return;
                }

                PlaylistError = message;
            });
        }
    }

    private async Task LoadPlaylistAsync(
        int version,
        bool preserveExistingOnRefresh = false,
        bool backgroundRefresh = false)
    {
        if (backgroundRefresh
            && Interlocked.CompareExchange(ref playlistTracksRefreshInFlight, 1, 0) != 0)
        {
            return;
        }

        try
        {
            var client = host.GetBackend();
            if (client is null || host.IsDisposed())
            {
                return;
            }

            var current = playback.Current;
            var json = await client.GetPlaylistAsync(current.Title, current.Artist).ConfigureAwait(false);
            if (version != Volatile.Read(ref playlistLoadVersion))
            {
                return;
            }

            if (backgroundRefresh
                && !string.IsNullOrWhiteSpace(json)
                && Playlist is not null
                && string.Equals(lastPlaylistJsonScope, "__queue__", StringComparison.Ordinal)
                && string.Equals(json, lastPlaylistJson, StringComparison.Ordinal))
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(json))
            {
                if (preserveExistingOnRefresh)
                {
                    return;
                }

                var emptyError = Plugin.IsNetEaseSource(current.SourceAppUserModelId)
                    ? "未找到网易云播放列表数据（请确认网易云桌面版已登录并播放过歌曲）"
                    : Plugin.IsQQMusicSource(current.SourceAppUserModelId)
                        ? "未找到 QQ 音乐播放队列（请确认 QQ 音乐客户端正在播放歌曲）"
                        : Plugin.IsKugouSource(current.SourceAppUserModelId)
                            ? "未找到酷狗音乐播放队列（请确认酷狗音乐客户端正在播放歌曲）"
                            : "当前会话暂无播放记录（切歌后将自动记录）";
                host.RunOnMainThread(() =>
                {
                    if (version != Volatile.Read(ref playlistLoadVersion) || !PlaylistOpen)
                    {
                        return;
                    }

                    Playlist = null;
                    PlaylistError = emptyError;
                    PlaylistLoading = false;
                });
                return;
            }

            var loaded = JsonSerializer.Deserialize<PlaylistSnapshot>(json);
            NormalizePlaylist(loaded);
            if (loaded is not null && loaded.Items.Count > 0)
            {
                lastPlaylistJsonScope = "__queue__";
                lastPlaylistJson = json;
            }
            else if (!backgroundRefresh)
            {
                lastPlaylistJsonScope = string.Empty;
                lastPlaylistJson = string.Empty;
            }
            host.RunOnMainThread(() =>
            {
                if (version != Volatile.Read(ref playlistLoadVersion)
                    || !PlaylistOpen
                    || (backgroundRefresh && !string.IsNullOrEmpty(SelectedUserPlaylistId)))
                {
                    return;
                }

                if (loaded is null || loaded.Items.Count == 0)
                {
                    if (preserveExistingOnRefresh)
                    {
                        return;
                    }

                    Playlist = null;
                    PlaylistError = "播放列表为空";
                    PlaylistLoading = false;
                    return;
                }

                if (backgroundRefresh && PlaylistSnapshotsEqual(Playlist, loaded))
                {
                    return;
                }

                Playlist = loaded;
                PlaylistError = string.Empty;
                if (!preserveExistingOnRefresh)
                {
                    PlaylistScrollOffset = loaded.CurrentIndex >= 0
                        ? Math.Clamp(loaded.CurrentIndex - 2, 0, Math.Max(0, loaded.Items.Count - 5))
                        : 0;
                    getWindow().SyncScrollVisual(PlaylistScrollOffset);
                }
                else
                {
                    PlaylistScrollOffset = Math.Clamp(PlaylistScrollOffset, 0, Math.Max(0, loaded.Items.Count - 1));
                }

                PlaylistLoading = false;
            });
        }
        catch (Exception exception)
        {
            if (preserveExistingOnRefresh)
            {
                return;
            }

            var message = "读取播放列表失败: " + exception.Message;
            host.RunOnMainThread(() =>
            {
                if (version != Volatile.Read(ref playlistLoadVersion) || !PlaylistOpen)
                {
                    return;
                }

                Playlist = null;
                PlaylistError = message;
                PlaylistLoading = false;
            });
        }
        finally
        {
            if (backgroundRefresh)
            {
                Volatile.Write(ref playlistTracksRefreshInFlight, 0);
            }
        }
    }

    public async Task PlayPlaylistItemAsync(string songId)
    {
        var client = host.GetBackend();
        if (client is null || host.IsDisposed() || PlaylistBusy)
        {
            return;
        }

        var version = Volatile.Read(ref playlistLoadVersion);
        var actionVersion = Interlocked.Increment(ref playlistActionVersion);
        var selectedPlaylistId = SelectedUserPlaylistId;
        var browsingUserPlaylist = !string.IsNullOrEmpty(selectedPlaylistId);
        var requestedItem = Playlist?.Items.FirstOrDefault(item => string.Equals(item.Id, songId, StringComparison.Ordinal));
        var previousIndex = Playlist?.CurrentIndex ?? -1;
        var orderedIds = browsingUserPlaylist && Playlist is not null
            ? Playlist.Items.Select(item => item.Id).ToArray()
            : Array.Empty<string>();
        PlaylistBusy = true;
        PlaylistError = string.Empty;

        if (requestedItem?.IsPlayable == false)
        {
            PlaylistBusy = false;
            PlaylistError = BuildUnavailableMessage(requestedItem);
            host.ChatError("BetterMusicControl: " + PlaylistError);
            return;
        }

        playback.BeginOptimisticTrackSwitch();
        try
        {
            var accepted = browsingUserPlaylist && orderedIds.Length > 0
                ? await client.PlaySongWithQueueAsync(songId, orderedIds, selectedPlaylistId).ConfigureAwait(false)
                : await client.PlayPlaylistItemAsync(songId).ConfigureAwait(false);
            var actionError = string.Empty;
            if (accepted)
            {
                playback.ApplyOptimisticPlaybackState(MediaControlKind.Play);
            }
            else
            {
                playback.CancelOptimisticTrackSwitch();
                try
                {
                    actionError = client.GetLastActionError();
                }
                catch
                {
                }
            }

            host.RunOnMainThread(() =>
            {
                if (actionVersion == Volatile.Read(ref playlistActionVersion))
                {
                    PlaylistBusy = false;
                }

                if (version != Volatile.Read(ref playlistLoadVersion) || !PlaylistOpen)
                {
                    return;
                }

                if (accepted)
                {
                    if (Playlist is not null)
                    {
                        var idx = Playlist.Items.FindIndex(item => string.Equals(item.Id, songId, StringComparison.Ordinal));
                        if (idx >= 0)
                        {
                            Playlist.CurrentIndex = idx;
                        }
                    }

                    host.RequestRefresh();
                    // Availability verification via SMTC title matching is only
                    // for NetEase VIP/no-copyright tracks; QQ/KuGou DB titles
                    // frequently differ slightly from SMTC titles and must not
                    // be marked permanently unplayable as "网易云未能开始播放".
                    if (Plugin.IsNetEaseSource(playback.Current.SourceAppUserModelId)
                        && requestedItem is not null
                        && !PlaylistMatching.TrackMatches(playback.Current, requestedItem))
                    {
                        StartPlaybackVerification(requestedItem, version, previousIndex);
                    }
                }
                else
                {
                    PlaylistError = !string.IsNullOrWhiteSpace(actionError)
                        ? actionError
                        : "当前会话未能播放该歌曲。";
                }
            });
        }
        catch (Exception exception)
        {
            playback.CancelOptimisticTrackSwitch();
            var message = "播放选定歌曲失败: " + exception.Message;
            host.RunOnMainThread(() =>
            {
                if (actionVersion == Volatile.Read(ref playlistActionVersion))
                {
                    PlaylistBusy = false;
                }

                if (version != Volatile.Read(ref playlistLoadVersion) || !PlaylistOpen)
                {
                    return;
                }

                PlaylistError = message;
            });
        }
    }

    private void StartPlaybackVerification(PlaylistItem requestedItem, int version, int previousIndex)
    {
        CancelPlaybackVerification();
        var cts = new CancellationTokenSource();
        playbackVerificationCts = cts;
        _ = VerifyPlaybackAsync(requestedItem, version, previousIndex, cts);
    }

    private async Task VerifyPlaybackAsync(
        PlaylistItem requestedItem,
        int version,
        int previousIndex,
        CancellationTokenSource cts)
    {
        var token = cts.Token;
        try
        {
            // NetEase can need a short moment to switch playlists and update
            // SMTC metadata. Polling avoids falsely marking a valid track
            // unavailable during a cross-playlist handoff on slower PCs.
            for (var attempt = 0; attempt < 11; attempt++)
            {
                await Task.Delay(350, token).ConfigureAwait(false);
                if (PlaylistMatching.TrackMatches(playback.Current, requestedItem))
                {
                    return;
                }
            }

            host.RunOnMainThread(() =>
            {
                if (version != Volatile.Read(ref playlistLoadVersion)
                    || !PlaylistOpen
                    || Playlist is null)
                {
                    return;
                }

                // A delayed or partial client update is not proof of unavailability.
                if (token.IsCancellationRequested || PlaylistMatching.TrackMatches(playback.Current, requestedItem)) return;
                if (playback.Current.SongId.Length == 0 && string.Equals(playback.Current.Title, requestedItem.Title, StringComparison.OrdinalIgnoreCase))
                {
                    PlaylistError = $"暂时无法确认《{requestedItem.Title}》的播放版本，请稍后重试。";
                    return;
                }

                var index = Playlist.Items.FindIndex(item => string.Equals(item.Id, requestedItem.Id, StringComparison.Ordinal));
                if (index >= 0)
                {
                    Playlist.Items[index] = Playlist.Items[index] with
                    {
                        IsPlayable = false,
                        AvailabilityReason = "网易云未能开始播放",
                    };
                }

                if (previousIndex >= -1 && previousIndex < Playlist.Items.Count)
                {
                    Playlist.CurrentIndex = previousIndex;
                }

                PlaylistError = $"无法播放《{requestedItem.Title}》：网易云未返回可播放音源。";
                host.ChatError("BetterMusicControl: " + PlaylistError);
            });
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (Interlocked.CompareExchange(ref playbackVerificationCts, null, cts) == cts)
            {
                try
                {
                    cts.Dispose();
                }
                catch
                {
                }
            }
        }
    }

    private void CancelPlaybackVerification()
    {
        var cts = Interlocked.Exchange(ref playbackVerificationCts, null);
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
            cts.Dispose();
        }
        catch
        {
        }
    }



    private static string BuildUnavailableMessage(PlaylistItem item) =>
        string.IsNullOrWhiteSpace(item.AvailabilityReason)
            ? $"无法播放《{item.Title}》。"
            : $"无法播放《{item.Title}》：{item.AvailabilityReason}。";
}
