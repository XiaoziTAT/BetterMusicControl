using System.Globalization;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using BetterMusicControl.Core;

namespace BetterMusicControl;

/// <summary>
/// Reflection bridge to the embedded WinRT backend inside a collectible child
/// AssemblyLoadContext, keeping WinRT types out of the main plugin assembly.
/// </summary>
internal sealed class BackendClient : IDisposable
{
    private const string BackendResourceName =
        "BetterMusicControl.Embedded.BetterMusicControl.Backend.dll";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        IncludeFields = true,
    };

    private readonly object backend;
    private readonly Func<string, string, bool, bool, CancellationToken, Task<string>> refreshDelegate;
    private readonly Func<string, Task<bool>> controlDelegate;
    private readonly Func<TimeSpan, Task<bool>> seekDelegate;
    private readonly Func<float, Task<bool>> setVolumeDelegate;
    private readonly Func<bool, Task<bool>> setMutedDelegate;
    private readonly Func<string, Task<bool>> setPlaybackModeDelegate;
    private readonly Func<string, string, Task<string>> getPlaylistDelegate;
    private readonly Func<string, Task<bool>> playPlaylistItemDelegate;
    private readonly Func<Task<string>> getUserPlaylistsDelegate;
    private readonly Func<string, string, string, string, Task<string>> getUserPlaylistTracksDelegate;
    private readonly Func<string, string[], string, Task<bool>> playSongWithQueueDelegate;
    private readonly Func<string, Task<bool>> playUserPlaylistDelegate;
    private readonly Func<string> getLastActionErrorDelegate;
    private readonly Action<Action?>? setSessionChangedCallbackDelegate;
    private readonly Action disposeDelegate;
    private readonly BackendLoadContext loadContext;

    public BackendClient(string cacheDirectory, string? pluginDirectory = null)
    {
        var moduleAssembly = typeof(BackendClient).Assembly;
        using var stream = moduleAssembly.GetManifestResourceStream(BackendResourceName)
            ?? throw new InvalidOperationException("Embedded WinRT backend is missing.");
        var moduleDirectory = !string.IsNullOrWhiteSpace(pluginDirectory)
            ? pluginDirectory
            : Path.GetDirectoryName(moduleAssembly.Location);
        loadContext = new BackendLoadContext(moduleDirectory);
        try
        {
            var backendAssembly = loadContext.LoadFromStream(stream);
            var backendType = backendAssembly.GetType(
                "BetterMusicControl.Backend.MediaBackend",
                throwOnError: true)!;

            backend = Activator.CreateInstance(
                backendType,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                binder: null,
                args: [cacheDirectory],
                culture: CultureInfo.InvariantCulture)
                ?? throw new InvalidOperationException("Could not create the WinRT backend.");

            refreshDelegate = CreateDelegate<Func<string, string, bool, bool, CancellationToken, Task<string>>>(
                backendType, "RefreshAsync", [typeof(string), typeof(string), typeof(bool), typeof(bool), typeof(CancellationToken)]);
            controlDelegate = CreateDelegate<Func<string, Task<bool>>>(backendType, "ControlAsync", [typeof(string)]);
            seekDelegate = CreateDelegate<Func<TimeSpan, Task<bool>>>(backendType, "SeekAsync", [typeof(TimeSpan)]);
            setVolumeDelegate = CreateDelegate<Func<float, Task<bool>>>(backendType, "SetVolumeAsync", [typeof(float)]);
            setMutedDelegate = CreateDelegate<Func<bool, Task<bool>>>(backendType, "SetMutedAsync", [typeof(bool)]);
            setPlaybackModeDelegate = CreateDelegate<Func<string, Task<bool>>>(backendType, "SetPlaybackModeAsync", [typeof(string)]);
            getPlaylistDelegate = CreateDelegate<Func<string, string, Task<string>>>(backendType, "GetPlaylistAsync", [typeof(string), typeof(string)]);
            playPlaylistItemDelegate = CreateDelegate<Func<string, Task<bool>>>(backendType, "PlayPlaylistItemAsync", [typeof(string)]);
            getUserPlaylistsDelegate = CreateDelegate<Func<Task<string>>>(backendType, "GetUserPlaylistsAsync", Type.EmptyTypes);
            getUserPlaylistTracksDelegate = CreateDelegate<Func<string, string, string, string, Task<string>>>(
                backendType, "GetUserPlaylistTracksAsync", [typeof(string), typeof(string), typeof(string), typeof(string)]);
            playSongWithQueueDelegate = CreateDelegate<Func<string, string[], string, Task<bool>>>(
                backendType, "PlaySongWithQueueAsync", [typeof(string), typeof(string[]), typeof(string)]);
            playUserPlaylistDelegate = CreateDelegate<Func<string, Task<bool>>>(backendType, "PlayUserPlaylistAsync", [typeof(string)]);
            getLastActionErrorDelegate = CreateDelegate<Func<string>>(backendType, "GetLastActionError", Type.EmptyTypes);
            var cbMethod = backendType.GetMethod("SetSessionChangedCallback", BindingFlags.Instance | BindingFlags.Public, binder: null, types: [typeof(Action)], modifiers: null);
            if (cbMethod is not null)
            {
                setSessionChangedCallbackDelegate = (Action<Action?>)cbMethod.CreateDelegate(typeof(Action<Action?>), backend);
            }

            disposeDelegate = CreateDelegate<Action>(backendType, "Dispose", Type.EmptyTypes);
        }
        catch
        {
            try
            {
                (backend as IDisposable)?.Dispose();
            }
            catch
            {
            }

            try
            {
                loadContext.Unload();
            }
            catch
            {
            }

            throw;
        }
    }

    public void SetSessionChangedCallback(Action? callback) => setSessionChangedCallbackDelegate?.Invoke(callback);

    private T CreateDelegate<T>(Type type, string name, Type[] parameterTypes) where T : Delegate
    {
        var method = type.GetMethod(name, BindingFlags.Instance | BindingFlags.Public, binder: null, types: parameterTypes, modifiers: null)
            ?? throw new MissingMethodException(type.FullName, name);
        return (T)method.CreateDelegate(typeof(T), backend);
    }

    public async Task<MediaSnapshot> RefreshAsync(MediaRefreshOptions options, CancellationToken token)
    {
        var json = await refreshDelegate(
            options.PreferredPlayer, options.ThemeMode, options.ShowAlbumArt, options.ShowCoverBackdrop, token).ConfigureAwait(false);
        var snapshot = JsonSerializer.Deserialize<MediaSnapshot>(json, JsonOptions)
            ?? throw new InvalidOperationException("The WinRT backend returned an empty snapshot.");
        return NormalizeSnapshot(snapshot);
    }

    private static MediaSnapshot NormalizeSnapshot(MediaSnapshot snapshot) =>
        snapshot with
        {
            SourceAppUserModelId = snapshot.SourceAppUserModelId ?? string.Empty,
            SourceDisplayName = snapshot.SourceDisplayName ?? string.Empty,
            Title = snapshot.Title ?? string.Empty,
            Artist = snapshot.Artist ?? string.Empty,
            AlbumTitle = snapshot.AlbumTitle ?? string.Empty,
            CoverPath = snapshot.CoverPath ?? string.Empty,
            BlurredCoverPath = snapshot.BlurredCoverPath ?? string.Empty,
            LyricText = snapshot.LyricText ?? string.Empty,
            NextLyricText = snapshot.NextLyricText ?? string.Empty,
            PlaybackMode = snapshot.PlaybackMode ?? string.Empty,
            Error = snapshot.Error ?? string.Empty,
        };

    public Task<bool> ControlAsync(MediaControlKind command) =>
        controlDelegate(command.ToString());

    public Task<bool> SeekAsync(TimeSpan relativePosition) =>
        seekDelegate(relativePosition);

    public Task<bool> SetVolumeAsync(float volumePercent) =>
        setVolumeDelegate(volumePercent);

    public Task<bool> SetMutedAsync(bool muted) =>
        setMutedDelegate(muted);

    public Task<bool> SetPlaybackModeAsync(string mode) =>
        setPlaybackModeDelegate(mode);

    public Task<string> GetPlaylistAsync(string currentTitle, string currentArtist) =>
        getPlaylistDelegate(currentTitle, currentArtist);

    public Task<bool> PlayPlaylistItemAsync(string songId) =>
        playPlaylistItemDelegate(songId);

    public Task<string> GetUserPlaylistsAsync() =>
        getUserPlaylistsDelegate();

    public Task<string> GetUserPlaylistTracksAsync(string playlistId, string fallbackName, string currentTitle, string currentArtist) =>
        getUserPlaylistTracksDelegate(playlistId, fallbackName, currentTitle, currentArtist);

    public Task<bool> PlaySongWithQueueAsync(string songId, string[] orderedSongIds, string playlistId = "") =>
        playSongWithQueueDelegate(songId, orderedSongIds, playlistId);

    public Task<bool> PlayUserPlaylistAsync(string playlistId) =>
        playUserPlaylistDelegate(playlistId);

    public string GetLastActionError() =>
        getLastActionErrorDelegate() ?? string.Empty;

    public void Dispose()
    {
        try
        {
            setSessionChangedCallbackDelegate?.Invoke(null);
            disposeDelegate();
        }
        catch
        {
        }

        try
        {
            loadContext.Unload();
        }
        catch
        {
        }
    }

    private sealed class BackendLoadContext : AssemblyLoadContext
    {
        private readonly string? fallbackDirectory;

        public BackendLoadContext(string? fallbackDirectory)
            : base("BetterMusicControl.Backend", isCollectible: true)
        {
            this.fallbackDirectory = fallbackDirectory;
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            return assemblyName.Name is "WinRT.Runtime" or "Microsoft.Windows.SDK.NET"
                ? EmbeddedDependencies.GetShared(assemblyName.Name!, fallbackDirectory)
                : null;
        }
    }
}
