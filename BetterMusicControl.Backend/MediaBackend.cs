using System.Text.Json;
using BetterMusicControl.Core;
using BetterMusicControl.Services;

namespace BetterMusicControl.Backend;

/// <summary>
/// WinRT-facing facade loaded inside an isolated child AssemblyLoadContext so
/// the main Dalamud plugin assembly stays completely free of WinRT metadata.
/// </summary>
public sealed class MediaBackend : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        IncludeFields = true,
    };

    private readonly MediaSessionController controller;

    public MediaBackend(string cacheDirectory)
    {
        NetEaseSeekBridge.Reset();
        NativePlaylistCoverCache.Reset();
        var artwork = new ArtworkCache(cacheDirectory);
        controller = new MediaSessionController(artwork);
    }

    public async Task<string> RefreshAsync(
        string preferredPlayer,
        string themeMode,
        bool showAlbumArt,
        bool showCoverBackdrop,
        CancellationToken token)
    {
        await controller.RefreshAsync(
            new MediaRefreshOptions(preferredPlayer, themeMode, showAlbumArt, showCoverBackdrop),
            token).ConfigureAwait(false);
        return JsonSerializer.Serialize(controller.Current, JsonOptions);
    }

    public Task<bool> ControlAsync(string command)
    {
        return Enum.TryParse<MediaControlKind>(command, ignoreCase: true, out var kind)
            ? controller.ControlAsync(kind)
            : Task.FromResult(false);
    }

    public Task<bool> SeekAsync(TimeSpan relativePosition) => controller.SeekAsync(relativePosition);

    public Task<bool> SetVolumeAsync(float volumePercent) => controller.SetVolumeAsync(volumePercent);

    public Task<bool> SetMutedAsync(bool muted) => controller.SetMutedAsync(muted);

    public Task<bool> SetPlaybackModeAsync(string mode) => controller.SetPlaybackModeAsync(mode);

    public Task<string> GetPlaylistAsync(string currentTitle, string currentArtist)
    {
        return Task.Run(() =>
        {
            var snapshot = controller.GetPlaylist(currentTitle, currentArtist);
            return snapshot is null ? string.Empty : JsonSerializer.Serialize(snapshot, JsonOptions);
        });
    }

    public Task<bool> PlayPlaylistItemAsync(string songId) => controller.PlayPlaylistItemAsync(songId);

    public Task<string> GetUserPlaylistsAsync()
    {
        return Task.Run(() =>
        {
            var snapshot = controller.GetUserPlaylists();
            return snapshot is null ? string.Empty : JsonSerializer.Serialize(snapshot, JsonOptions);
        });
    }

    public async Task<string> GetUserPlaylistTracksAsync(
        string playlistId,
        string fallbackName,
        string currentTitle,
        string currentArtist)
    {
        var snapshot = await controller.GetUserPlaylistTracksAsync(playlistId, fallbackName, currentTitle, currentArtist).ConfigureAwait(false);
        return snapshot is null ? string.Empty : JsonSerializer.Serialize(snapshot, JsonOptions);
    }

    public Task<bool> PlaySongWithQueueAsync(string songId, string[] orderedSongIds, string playlistId = "") =>
        controller.PlaySongWithQueueAsync(songId, orderedSongIds, playlistId);

    public Task<bool> PlayUserPlaylistAsync(string playlistId) => controller.PlayUserPlaylistAsync(playlistId);

    public string GetLastActionError() => controller.LastActionError;

    public void Dispose()
    {
        controller.Dispose();
        NativePlaylistCoverCache.Shutdown();
        NetEaseSeekBridge.Shutdown();
    }
}
