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
    private readonly MethodInfo refreshMethod;
    private readonly MethodInfo controlMethod;
    private readonly MethodInfo seekMethod;
    private readonly MethodInfo setVolumeMethod;
    private readonly MethodInfo setMutedMethod;
    private readonly MethodInfo setPlaybackModeMethod;
    private readonly MethodInfo getPlaylistMethod;
    private readonly MethodInfo playPlaylistItemMethod;
    private readonly MethodInfo getUserPlaylistsMethod;
    private readonly MethodInfo getUserPlaylistTracksMethod;
    private readonly MethodInfo playSongWithQueueMethod;
    private readonly MethodInfo playUserPlaylistMethod;
    private readonly MethodInfo getLastActionErrorMethod;
    private readonly MethodInfo disposeMethod;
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

        refreshMethod = GetRequiredMethod(backendType, "RefreshAsync", [typeof(string), typeof(string), typeof(bool), typeof(bool), typeof(CancellationToken)]);
        controlMethod = GetRequiredMethod(backendType, "ControlAsync", [typeof(string)]);
        seekMethod = GetRequiredMethod(backendType, "SeekAsync", [typeof(TimeSpan)]);
        setVolumeMethod = GetRequiredMethod(backendType, "SetVolumeAsync", [typeof(float)]);
        setMutedMethod = GetRequiredMethod(backendType, "SetMutedAsync", [typeof(bool)]);
        setPlaybackModeMethod = GetRequiredMethod(backendType, "SetPlaybackModeAsync", [typeof(string)]);
        getPlaylistMethod = GetRequiredMethod(backendType, "GetPlaylistAsync", [typeof(string), typeof(string)]);
        playPlaylistItemMethod = GetRequiredMethod(backendType, "PlayPlaylistItemAsync", [typeof(string)]);
        getUserPlaylistsMethod = GetRequiredMethod(backendType, "GetUserPlaylistsAsync", Type.EmptyTypes);
        getUserPlaylistTracksMethod = GetRequiredMethod(backendType, "GetUserPlaylistTracksAsync", [typeof(string), typeof(string), typeof(string), typeof(string)]);
        playSongWithQueueMethod = GetRequiredMethod(backendType, "PlaySongWithQueueAsync", [typeof(string), typeof(string[]), typeof(string)]);
        playUserPlaylistMethod = GetRequiredMethod(backendType, "PlayUserPlaylistAsync", [typeof(string)]);
        getLastActionErrorMethod = GetRequiredMethod(backendType, "GetLastActionError", Type.EmptyTypes);
        disposeMethod = backendType.GetMethod("Dispose", BindingFlags.Instance | BindingFlags.Public)
            ?? throw new MissingMethodException(backendType.FullName, "Dispose");
    }

    private static MethodInfo GetRequiredMethod(Type type, string name, Type[] parameterTypes) =>
        type.GetMethod(name, BindingFlags.Instance | BindingFlags.Public, binder: null, types: parameterTypes, modifiers: null)
        ?? throw new MissingMethodException(type.FullName, name);

    public async Task<MediaSnapshot> RefreshAsync(MediaRefreshOptions options, CancellationToken token)
    {
        var task = (Task<string>)refreshMethod.Invoke(
            backend,
            [options.PreferredPlayer, options.ThemeMode, options.ShowAlbumArt, options.ShowCoverBackdrop, token])!;
        var json = await task.ConfigureAwait(false);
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

    public async Task<bool> ControlAsync(MediaControlKind command)
    {
        var task = (Task<bool>)controlMethod.Invoke(backend, [command.ToString()])!;
        return await task.ConfigureAwait(false);
    }

    public Task<bool> SeekAsync(TimeSpan relativePosition) =>
        (Task<bool>)seekMethod.Invoke(backend, [relativePosition])!;

    public Task<bool> SetVolumeAsync(float volumePercent) =>
        (Task<bool>)setVolumeMethod.Invoke(backend, [volumePercent])!;

    public Task<bool> SetMutedAsync(bool muted) =>
        (Task<bool>)setMutedMethod.Invoke(backend, [muted])!;

    public Task<bool> SetPlaybackModeAsync(string mode) =>
        (Task<bool>)setPlaybackModeMethod.Invoke(backend, [mode])!;

    public Task<string> GetPlaylistAsync(string currentTitle, string currentArtist) =>
        (Task<string>)getPlaylistMethod.Invoke(backend, [currentTitle, currentArtist])!;

    public Task<bool> PlayPlaylistItemAsync(string songId) =>
        (Task<bool>)playPlaylistItemMethod.Invoke(backend, [songId])!;

    public Task<string> GetUserPlaylistsAsync() =>
        (Task<string>)getUserPlaylistsMethod.Invoke(backend, null)!;

    public Task<string> GetUserPlaylistTracksAsync(string playlistId, string fallbackName, string currentTitle, string currentArtist) =>
        (Task<string>)getUserPlaylistTracksMethod.Invoke(backend, [playlistId, fallbackName, currentTitle, currentArtist])!;

    public Task<bool> PlaySongWithQueueAsync(string songId, string[] orderedSongIds, string playlistId = "") =>
        (Task<bool>)playSongWithQueueMethod.Invoke(backend, [songId, orderedSongIds, playlistId])!;

    public Task<bool> PlayUserPlaylistAsync(string playlistId) =>
        (Task<bool>)playUserPlaylistMethod.Invoke(backend, [playlistId])!;

    public string GetLastActionError() =>
        (string?)getLastActionErrorMethod.Invoke(backend, null) ?? string.Empty;

    public void Dispose()
    {
        try
        {
            disposeMethod.Invoke(backend, null);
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
