using System.Diagnostics;
using System.Collections.Concurrent;
using System.Runtime.Loader;
using BetterMusicControl.Core;
using BetterMusicControl.Windows;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Command;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace BetterMusicControl;

public sealed class Plugin : IAsyncDalamudPlugin, IOverlayCommands
{
    private const string PrimaryCommand = "/music";
    private const string AliasCommand = "/bmc";

    public IDalamudPluginInterface PluginInterface { get; }
    public ICommandManager CommandManager { get; }
    public IChatGui ChatGui { get; }
    public ITextureProvider TextureProvider { get; }
    public ICondition Condition { get; }
    public IFramework Framework { get; }
    public IPluginLog Log { get; }

    public Configuration Config { get; private set; } = null!;
    public WindowSystem WindowSystem { get; } = new("BetterMusicControl");
    public float LayoutScale => Config.UiScale;

    internal OverlayFontManager FontManager { get; private set; } = null!;
    internal OverlayVectorTextCache VectorTextCache { get; private set; } = null!;
    internal OverlayIconAtlas IconAtlas { get; private set; } = null!;
    internal GeminiSkinAssets SkinAssets { get; private set; } = null!;
    internal DeepSeekSkinAssets DeepSeekAssets { get; private set; } = null!;
    internal ClaudeSkinAssets ClaudeAssets { get; private set; } = null!;
    internal GptSkinAssets GptAssets { get; private set; } = null!;
    internal JokebearSkinAssets JokebearAssets { get; private set; } = null!;
    internal MusicOverlayWindow OverlayWindow { get; private set; } = null!;
    internal MusicPlaylistWindow PlaylistWindow { get; private set; } = null!;
    internal MusicConfigWindow ConfigWindow { get; private set; } = null!;

    private BackendClient backend = null!;
    private RefreshPump refreshPump = null!;
    private string cacheDirectory = string.Empty;
    private string? pluginDirectoryPath;
    private int mainThreadId;
    private readonly ConcurrentQueue<Action> mainThreadActions = new();
    private int disposedFlag;
    private volatile bool isDisposed;
    private bool frameworkUpdateRegistered;
    private bool uiDrawRegistered;
    private bool openConfigUiRegistered;
    private bool openMainUiRegistered;
    private bool primaryCommandRegistered;
    private bool aliasCommandRegistered;

    private float lastAutoVpW = -1f;
    private float lastAutoVpH = -1f;
    private float lastAutoGlobalScale = -1f;
    private OverlayThemeStyle lastAutoTheme = (OverlayThemeStyle)(-1);
    private OverlayFontSource lastAutoFontSource = (OverlayFontSource)(-1);
    private string lastAutoFontName = string.Empty;

    public string LastAdaptiveLayoutSummary { get; private set; } = string.Empty;

    private readonly PlaybackService playback;
    private readonly PlaylistController playlists;
    private readonly QuickLaunchService launcher;
    private readonly DependencyService dependencies;
    private int startupAutoLaunchScheduled;

    internal QuickLaunchService Launcher => launcher;
    internal IPlaybackActions PlaybackActions => playback;
    public MediaSnapshot Current => playback.Current;
    public long TrackSwitchNonce => playback.TrackSwitchNonce;
    public bool IsTrackSwitchResetActive(MediaSnapshot state) => playback.IsTrackSwitchResetActive(state);
    public Task ExecuteMediaCommandAsync(MediaControlKind command) => playback.ExecuteMediaCommandAsync(command);
    public Task CyclePlaybackModeAsync() => playback.CyclePlaybackModeAsync();
    public Task SeekToAsync(TimeSpan position) => playback.SeekToAsync(position);
    public Task SetVolumeAsync(float volumePercent) => playback.SetVolumeAsync(volumePercent);
    public Task SetMutedAsync(bool muted) => playback.SetMutedAsync(muted);

    public bool PlaylistOpen => playlists.PlaylistOpen;
    public PlaylistSnapshot? Playlist => playlists.Playlist;
    public UserPlaylistsSnapshot? UserPlaylists => playlists.UserPlaylists;
    public string SelectedUserPlaylistId => playlists.SelectedUserPlaylistId;
    public string SelectedUserPlaylistName => playlists.SelectedUserPlaylistName;
    public bool UserPlaylistsLoading => playlists.UserPlaylistsLoading;
    public int PlaylistScrollOffset { get => playlists.PlaylistScrollOffset; set => playlists.PlaylistScrollOffset = value; }
    public string PlaylistError => playlists.PlaylistError;
    public bool PlaylistLoading => playlists.PlaylistLoading;
    public bool PlaylistBusy => playlists.PlaylistBusy;
    public void TogglePlaylistPanel() => playlists.TogglePlaylistPanel();
    public void OpenPlaylistPanel() => playlists.OpenPlaylistPanel();
    public void ClosePlaylistPanel() => playlists.ClosePlaylistPanel();
    public void SelectCurrentQueueView() => playlists.SelectCurrentQueueView();
    public void BrowseUserPlaylist(string playlistId, string playlistName) => playlists.BrowseUserPlaylist(playlistId, playlistName);
    public Task PlaySelectedUserPlaylistAsync() => playlists.PlaySelectedUserPlaylistAsync();
    public Task PlayPlaylistItemAsync(string songId) => playlists.PlayPlaylistItemAsync(songId);

    public bool QuickLaunchInProgress => launcher.QuickLaunchInProgress;
    public string QuickLaunchStatus => launcher.QuickLaunchStatus;
    internal ResolvedLaunchTarget ResolveQuickLaunchTarget(string? overrideKey = null) => launcher.ResolveQuickLaunchTarget(overrideKey);
    internal IReadOnlyList<ResolvedLaunchTarget> ResolveAllQuickLaunchTargets() => launcher.ResolveAllQuickLaunchTargets();
    public void InvalidateQuickLaunchCache() => launcher.InvalidateQuickLaunchCache();
    public Task<bool> LaunchQuickPlayerAsync(string? overrideTargetKey = null, bool isStartupAutoLaunch = false) => launcher.LaunchQuickPlayerAsync(overrideTargetKey, isStartupAutoLaunch);

    internal EmbeddedDependencies.DependencyRuntimeReport? DependencyReport => dependencies.DependencyReport;
    internal IReadOnlyList<EmbeddedDependencies.DependencySourceProbeResult>? SourceProbeResults => dependencies.SourceProbeResults;
    internal bool DependencyCheckInProgress => dependencies.DependencyCheckInProgress;
    internal bool SourceProbeInProgress => dependencies.SourceProbeInProgress;
    internal string SourceProbeTimestamp => dependencies.SourceProbeTimestamp;
    internal void RefreshDependencyReportAsync(bool forceDiskRehash = true) => dependencies.RefreshDependencyReportAsync(forceDiskRehash);
    internal void ProbeDownloadSourcesAsync() => dependencies.ProbeDownloadSourcesAsync();
    internal void RepairDependenciesAsync() => dependencies.RepairDependenciesAsync();
    internal void OpenDependencyCacheFolder() => dependencies.OpenDependencyCacheFolder();

    public Plugin(
        IDalamudPluginInterface pluginInterface,
        ICommandManager commandManager,
        IChatGui chatGui,
        ITextureProvider textureProvider,
        ICondition condition,
        IFramework framework,
        IPluginLog log)
    {
        PluginInterface = pluginInterface;
        CommandManager = commandManager;
        ChatGui = chatGui;
        TextureProvider = textureProvider;
        Condition = condition;
        Framework = framework;
        Log = log;
        var host = new ApplicationHost(() => Volatile.Read(ref backend), () => Config,
            () => isDisposed, RunOnMainThread, RequestRefresh, Chat, ChatError, log);
        playback = new(host);
        playlists = new(host, playback, () => OverlayWindow, () => PlaylistWindow);
        launcher = new(host, playback);
        dependencies = new(host, launcher.GetSafeQuickLaunchToken,
            () => pluginDirectoryPath, () => PluginInterface.ConfigDirectory.FullName);
    }

    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        string? pluginDirectory = null;
        string? assetDirectory = null;
        var notifiedDownload = 0;
        BackendClient? preparedBackend = null;
        byte[][]? preparedIconMasks = null;

        try
        {
            await Framework.Run(
                () =>
                {
                    mainThreadId = Environment.CurrentManagedThreadId;

                    var loadedConfig = PluginInterface.GetPluginConfig() as Configuration;
                    var isNewOrMigrated = loadedConfig is null || loadedConfig.Version < 10;
                    Config = loadedConfig ?? new Configuration();
                    Config.Normalize();
                    if (isNewOrMigrated)
                    {
                        SaveConfig();
                    }

                    cacheDirectory = Path.Combine(PluginInterface.ConfigDirectory.FullName, "cover-cache");
                    Directory.CreateDirectory(cacheDirectory);

                    pluginDirectory = PluginInterface.AssemblyLocation.DirectoryName;
                    pluginDirectoryPath = pluginDirectory;
                    assetDirectory = PluginInterface.DalamudAssetDirectory.FullName;
                    var dependencyDirectory = Path.Combine(PluginInterface.ConfigDirectory.FullName, "dependencies");
                    EmbeddedDependencies.SetDirectories(pluginDirectory, dependencyDirectory);
                    EmbeddedDependencies.EnsureResolverRegistered();
                },
                cancellationToken).ConfigureAwait(false);

            // Start non-blocking player discovery in the background immediately so
            // rendering never touches Windows Registry or process enumeration.
            PlayerLauncher.RequestBackgroundRefresh();

            // Keep network downloads, SHA-256 verification, 25 MB WinRT ALC loading,
            // BackendClient/NetEase log/SQLite initialization, and icon mask rasterization
            // completely off the FFXIV Framework thread so enabling the plugin causes zero freeze.
            await EmbeddedDependencies.EnsureDependenciesAsync(
                pluginDirectory,
                onDownloadStarted: () =>
                {
                    if (Interlocked.Exchange(ref notifiedDownload, 1) == 0)
                    {
                        TryRunOnTick(() =>
                            ChatGui.Print("BetterMusicControl: 首次启动正在下载并校验 WinRT 运行库，请稍候…"));
                    }
                },
                logInfo: message => Log.Information(message),
                logWarn: message => Log.Warning(message),
                cancellationToken: cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();

            // Preload WinRT assemblies + construct BackendClient & icon alpha masks off the game thread.
            var maskTask = Task.Run(OverlayIconAtlas.PrepareMasterMasks, cancellationToken);
            var backendTask = Task.Run(() =>
            {
                EmbeddedDependencies.PreloadSharedAssemblies(pluginDirectory);
                var client = new BackendClient(cacheDirectory, pluginDirectory);
                try
                {
                    dependencies.Initialize(pluginDirectory);
                    return client;
                }
                catch
                {
                    client.Dispose();
                    throw;
                }
            }, cancellationToken);

            try
            {
                await Task.WhenAll(maskTask, backendTask).ConfigureAwait(false);
                preparedIconMasks = await maskTask.ConfigureAwait(false);
                preparedBackend = await backendTask.ConfigureAwait(false);
            }
            catch
            {
                if (backendTask.IsCompletedSuccessfully)
                {
                    try
                    {
                        backendTask.Result.Dispose();
                    }
                    catch
                    {
                    }
                }
                else if (!backendTask.IsCompleted)
                {
                    _ = backendTask.ContinueWith(
                        static t =>
                        {
                            if (t.IsCompletedSuccessfully)
                            {
                                try
                                {
                                    t.Result.Dispose();
                                }
                                catch
                                {
                                }
                            }
                        },
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }

                throw;
            }

            if (Volatile.Read(ref notifiedDownload) != 0)
            {
                TryRunOnTick(() =>
                    ChatGui.Print("BetterMusicControl: WinRT 运行库校验完成，正在加载界面。"));
            }

            await Framework.Run(
                () =>
                {
                    if (isDisposed)
                    {
                        preparedBackend?.Dispose();
                        preparedBackend = null;
                        return;
                    }

                    try
                    {
                        backend = preparedBackend;
                        preparedBackend = null;

                        FontManager = new OverlayFontManager(PluginInterface.UiBuilder);
                        FontManager.EnsureBuilt(Config);
                        VectorTextCache = new OverlayVectorTextCache(TextureProvider, assetDirectory ?? PluginInterface.DalamudAssetDirectory.FullName);
                        IconAtlas = new OverlayIconAtlas(TextureProvider, preparedIconMasks);
                        SkinAssets = new GeminiSkinAssets(TextureProvider);
                        DeepSeekAssets = new DeepSeekSkinAssets(TextureProvider);
                        ClaudeAssets = new ClaudeSkinAssets(TextureProvider);
                        GptAssets = new GptSkinAssets(TextureProvider);
                        JokebearAssets = new JokebearSkinAssets(TextureProvider);

                        OverlayWindow = new MusicOverlayWindow(this);
                        PlaylistWindow = new MusicPlaylistWindow(this);
                        ConfigWindow = new MusicConfigWindow(this);
                        WindowSystem.AddWindow(OverlayWindow);
                        WindowSystem.AddWindow(PlaylistWindow);
                        WindowSystem.AddWindow(ConfigWindow);

                        ApplyUiVisibilityHooks();
                        OverlayWindow.ApplyOptions();
                        OverlayWindow.IsOpen = Config.OverlayEnabled;

                        Framework.Update += OnFrameworkUpdate;
                        frameworkUpdateRegistered = true;
                        PluginInterface.UiBuilder.Draw += DrawUi;
                        uiDrawRegistered = true;
                        PluginInterface.UiBuilder.OpenConfigUi += OpenConfigUi;
                        openConfigUiRegistered = true;
                        PluginInterface.UiBuilder.OpenMainUi += ToggleOverlayUi;
                        openMainUiRegistered = true;

                        var cmdInfo = new CommandInfo(OnCommand)
                        {
                            HelpMessage = "音乐播放器控制命令\n"
                                + "  - /music - 显示或隐藏悬浮窗\n"
                                + "  - /music playpause | play | pause - 播放 / 暂停\n"
                                + "  - /music next | prev - 下一曲 / 上一曲\n"
                                + "  - /music seek <秒> - 跳转到指定进度（例：/music seek 60）\n"
                                + "  - /music lock | hide - 锁定或隐藏悬浮窗\n"
                                + "  - /music config - 打开插件设置窗口",
                        };
                        CommandManager.AddHandler(PrimaryCommand, cmdInfo);
                        primaryCommandRegistered = true;
                        CommandManager.AddHandler(AliasCommand, new CommandInfo(OnCommand)
                        {
                            HelpMessage = "同 /music：" + CommandParser.Usage,
                            ShowInHelp = false,
                        });
                        aliasCommandRegistered = true;

                        refreshPump = new RefreshPump(playback.RefreshOnceAsync, () => Config.RefreshIntervalMs);
                        backend?.SetSessionChangedCallback(() => refreshPump?.Pulse());
                        refreshPump.Start();

                        if (Config.QuickLaunchEnabled
                            && Config.AutoLaunchPlayerOnStartup
                            && Interlocked.Exchange(ref startupAutoLaunchScheduled, 1) == 0)
                        {
                            _ = launcher.RunStartupAutoLaunchCheckAsync(launcher.GetSafeQuickLaunchToken());
                        }
                    }
                    catch
                    {
                        CleanupUiAndServicesOnFrameworkThread();
                        throw;
                    }
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            if (Volatile.Read(ref notifiedDownload) != 0)
            {
                var detail = ex.Message;
                TryRunOnTick(() =>
                    ChatGui.PrintError($"BetterMusicControl: 运行库准备失败 — {detail}"));
            }

            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            preparedBackend?.Dispose();
            preparedBackend = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        isDisposed = true;
        refreshPump?.Cancel();

        if (mainThreadId != 0 && Environment.CurrentManagedThreadId == mainThreadId)
        {
            CleanupUiAndServicesOnFrameworkThread();
        }
        else
        {
            try
            {
                await Framework.Run(CleanupUiAndServicesOnFrameworkThread)
                    .WaitAsync(TimeSpan.FromSeconds(2))
                    .ConfigureAwait(false);
            }
            catch
            {
                CleanupUiAndServicesOnFrameworkThread();
            }
        }

        var pump = Interlocked.Exchange(ref refreshPump!, null);
        if (pump is not null)
        {
            pump.Cancel();
            try
            {
                await pump.StopAsync().WaitAsync(TimeSpan.FromMilliseconds(600)).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        Interlocked.Exchange(ref backend!, null)?.Dispose();
        var pluginLoadContext = AssemblyLoadContext.GetLoadContext(typeof(Plugin).Assembly);
        if (pluginLoadContext is not null && pluginLoadContext != AssemblyLoadContext.Default)
        {
            EmbeddedDependencies.UnregisterResolver();
        }
    }

    private void CleanupUiAndServicesOnFrameworkThread()
    {
        if (Interlocked.Exchange(ref disposedFlag, 1) != 0)
        {
            return;
        }

        isDisposed = true;
        playback.Stop();
        playlists.Stop();
        try { launcher.Dispose(); }
        catch (Exception ex) { Log.Warning(ex, "Could not stop quick launch"); }

        if (frameworkUpdateRegistered)
        {
            frameworkUpdateRegistered = false;
            try
            {
                Framework.Update -= OnFrameworkUpdate;
            }
            catch
            {
            }
        }

        if (uiDrawRegistered)
        {
            uiDrawRegistered = false;
            try
            {
                PluginInterface.UiBuilder.Draw -= DrawUi;
            }
            catch
            {
            }
        }

        if (openConfigUiRegistered)
        {
            openConfigUiRegistered = false;
            try
            {
                PluginInterface.UiBuilder.OpenConfigUi -= OpenConfigUi;
            }
            catch
            {
            }
        }

        if (openMainUiRegistered)
        {
            openMainUiRegistered = false;
            try
            {
                PluginInterface.UiBuilder.OpenMainUi -= ToggleOverlayUi;
            }
            catch
            {
            }
        }

        while (mainThreadActions.TryDequeue(out _))
        {
        }

        if (primaryCommandRegistered)
        {
            primaryCommandRegistered = false;
            try
            {
                CommandManager.RemoveHandler(PrimaryCommand);
            }
            catch
            {
            }
        }

        if (aliasCommandRegistered)
        {
            aliasCommandRegistered = false;
            try
            {
                CommandManager.RemoveHandler(AliasCommand);
            }
            catch
            {
            }
        }

        WindowSystem.RemoveAllWindows();
        OverlayWindow?.Dispose();
        PlaylistWindow?.Dispose();
        GptAssets?.Dispose();
        JokebearAssets?.Dispose();
        IconAtlas?.Dispose();
        VectorTextCache?.Dispose();
        FontManager?.Dispose();

        refreshPump?.Cancel();
    }

    private void TryRunOnTick(Action action)
    {
        try
        {
            _ = Framework.RunOnTick(action);
        }
        catch
        {
        }
    }

    private void OnFrameworkUpdate(IFramework _)
    {
        if (isDisposed)
        {
            return;
        }

        DrainMainThreadActions();
    }

    private void DrainMainThreadActions()
    {
        while (!isDisposed && mainThreadActions.TryDequeue(out var action))
        {
            try
            {
                action();
            }
            catch (Exception exception)
            {
                Log.Warning(exception, "Main-thread UI callback failed");
            }
        }
    }

    private void RunOnMainThread(Action action)
    {
        if (isDisposed)
        {
            return;
        }

        if (Environment.CurrentManagedThreadId == mainThreadId)
        {
            action();
            return;
        }

        mainThreadActions.Enqueue(action);
    }

    internal long LastDrawMicroseconds { get; private set; }
    internal long RefreshMicroseconds => playback.RefreshMicroseconds;

    private void DrawUi()
    {
        if (isDisposed)
        {
            return;
        }

        var start = Stopwatch.GetTimestamp();
        DrawUiTickBody();
        if (isDisposed)
        {
            return;
        }

        DrawUiWindowsBody();
        LastDrawMicroseconds = (long)Stopwatch.GetElapsedTime(start).TotalMicroseconds;
    }

    private void DrawUiTickBody()
    {
        DrainMainThreadActions();
        playlists.MaybeRefreshUserPlaylists();
        ApplyAdaptiveLayoutIfNeeded();
        FontManager.Tick(Config, ImGui.GetTime());
        VectorTextCache.Tick();
        IconAtlas.Tick();
        var hideForCombat = Config.HideInCombat && Condition[ConditionFlag.InCombat];
        OverlayWindow.SuppressedByGameState = hideForCombat;
        PlaylistWindow.SuppressedByGameState = hideForCombat;
    }

    private void DrawUiWindowsBody() => WindowSystem.Draw();

    public void ApplyAdaptiveLayoutIfNeeded(bool force = false)
    {
        if (!Config.AutoLayoutSizing)
        {
            return;
        }

        var vpSize = ImGui.GetMainViewport().Size;
        if (vpSize.X < 320f || vpSize.Y < 240f)
        {
            return;
        }

        var globalScale = ImGuiHelpers.GlobalScale;
        var selectedFontName = Config.FontSource switch
        {
            OverlayFontSource.SystemFont => Config.SystemFontFile,
            OverlayFontSource.CustomFile => Config.CustomFontPath,
            _ => Config.FontSource.ToString(),
        };
        if (!force
            && MathF.Abs(vpSize.X - lastAutoVpW) < 16f
            && MathF.Abs(vpSize.Y - lastAutoVpH) < 16f
            && MathF.Abs(globalScale - lastAutoGlobalScale) < 0.02f
            && Config.ThemeStyle == lastAutoTheme
            && Config.FontSource == lastAutoFontSource
            && string.Equals(selectedFontName, lastAutoFontName, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        lastAutoVpW = vpSize.X;
        lastAutoVpH = vpSize.Y;
        lastAutoGlobalScale = globalScale;
        lastAutoTheme = Config.ThemeStyle;
        lastAutoFontSource = Config.FontSource;
        lastAutoFontName = selectedFontName;

        var proposal = AdaptiveLayoutEngine.Compute(
            vpSize,
            globalScale,
            Config.ThemeStyle,
            Config.FontSource,
            selectedFontName);
        LastAdaptiveLayoutSummary = proposal.Summary;

        var changed = MathF.Abs(Config.UiScale - proposal.UiScale) > 0.005f
            || MathF.Abs(Config.PrimaryFontSize - proposal.PrimaryFontSize) > 0.4f
            || MathF.Abs(Config.SecondaryFontSize - proposal.SecondaryFontSize) > 0.4f
            || MathF.Abs(Config.PlaylistFontSize - proposal.PlaylistFontSize) > 0.4f
            || MathF.Abs(Config.FontWeight - proposal.FontWeight) > 0.005f;
        if (!changed)
        {
            return;
        }

        Config.UiScale = proposal.UiScale;
        Config.PrimaryFontSize = proposal.PrimaryFontSize;
        Config.SecondaryFontSize = proposal.SecondaryFontSize;
        Config.PlaylistFontSize = proposal.PlaylistFontSize;
        Config.FontWeight = proposal.FontWeight;
        SaveConfig();
        OverlayWindow.RequestSizeApply();
        PlaylistWindow.RequestSizeApply();
        RequestFontRebuild(immediate: true);
    }

    public void RequestFontRebuild(bool immediate = false, bool forceReload = false)
    {
        VectorTextCache?.InvalidateFontPath();
        if (forceReload)
        {
            VectorTextCache?.Clear(reloadFonts: true);
        }

        if (immediate)
        {
            FontManager.EnsureBuilt(Config, forceReload);
        }
        else
        {
            FontManager.RequestRebuildDebounced(Config, ImGui.GetTime());
        }

        OverlayWindow?.RequestFontPrewarm();
    }

    public bool IsConfigOpen => ConfigWindow.IsOpen;

    public void OpenConfigUi() => ConfigWindow.IsOpen = true;

    public void ToggleConfigUi() => ConfigWindow.IsOpen = !ConfigWindow.IsOpen;

    public void PreviewConnectionAnimation()
    {
        if (!OverlayWindow.IsOpen)
        {
            SetOverlayVisible(true);
        }

        OverlayWindow.TriggerConnectionAnimationPreview();
    }

    public void ToggleOverlayUi()
    {
        if (OverlayWindow.IsOpen && Config.OverlayLocked)
        {
            ChatError("更好的音乐控制界面: 窗口已锁定，请先解锁再隐藏。");
            return;
        }

        SetOverlayVisible(!OverlayWindow.IsOpen);
    }

    public void ApplyUiVisibilityHooks()
    {
        PluginInterface.UiBuilder.DisableCutsceneUiHide = !Config.HideInCutscene;
        PluginInterface.UiBuilder.DisableGposeUiHide = !Config.HideInGpose;
        PluginInterface.UiBuilder.DisableUserUiHide = !Config.HideWhenGameUiHidden;
    }

    public void SaveConfig()
    {
        Config.Normalize();
        PluginInterface.SavePluginConfig(Config);
    }

    public void RequestRefresh() => refreshPump?.Pulse();

    public void SetOverlayVisible(bool visible)
    {
        Config.OverlayEnabled = visible;
        if (!visible)
        {
            OverlayWindow.ClearInteractionState();
            ClosePlaylistPanel();
        }
        else
        {
            OverlayWindow.RequestSizeApply();
        }

        OverlayWindow.IsOpen = visible;
        SaveConfig();
    }

    public void ToggleLock()
    {
        Config.OverlayLocked = !Config.OverlayLocked;
        OverlayWindow.ApplyOptions();
        SaveConfig();
    }

    public static bool IsNetEaseSource(string? source) => PlayerSources.IsNetEaseSource(source);
    public static bool IsQQMusicSource(string? source) => PlayerSources.IsQqMusicSource(source);
    public static bool IsKugouSource(string? source) => PlayerSources.IsKugouSource(source);

    public static bool SupportsUserPlaylists(string? sourceAppUserModelId) =>
        IsNetEaseSource(sourceAppUserModelId)
        || IsQQMusicSource(sourceAppUserModelId)
        || IsKugouSource(sourceAppUserModelId);

    public static bool CanPlaySelectedUserPlaylist(string? sourceAppUserModelId) =>
        IsNetEaseSource(sourceAppUserModelId)
        || IsQQMusicSource(sourceAppUserModelId)
        || IsKugouSource(sourceAppUserModelId);

    private void OnCommand(string command, string args)
    {
        var parsed = CommandParser.Parse(args);
        switch (parsed.Kind)
        {
            case MediaUiCommandKind.ToggleOverlay:
                ToggleOverlayUi();
                return;

            case MediaUiCommandKind.Hide:
                if (Config.OverlayLocked)
                {
                    ChatError("更好的音乐控制界面: 窗口已锁定，请先解锁再隐藏。");
                }
                else
                {
                    SetOverlayVisible(false);
                }

                return;

            case MediaUiCommandKind.Lock:
                ToggleLock();
                Chat("更好的音乐控制界面: 窗口已" + (Config.OverlayLocked ? "锁定" : "解锁"));
                return;

            case MediaUiCommandKind.Config:
                OpenConfigUi();
                return;

            case MediaUiCommandKind.Help:
                Chat(CommandParser.Usage);
                return;

            case MediaUiCommandKind.Invalid:
                ChatError("更好的音乐控制界面: " + (parsed.Error ?? "参数无效") + "。" + CommandParser.Usage);
                return;

            case MediaUiCommandKind.Seek:
                _ = SeekToAsync(parsed.SeekPosition);
                return;

            case MediaUiCommandKind.PlayPause:
                _ = ExecuteMediaCommandAsync(MediaControlKind.PlayPause);
                return;

            case MediaUiCommandKind.Play:
                _ = ExecuteMediaCommandAsync(MediaControlKind.Play);
                return;

            case MediaUiCommandKind.Pause:
                _ = ExecuteMediaCommandAsync(MediaControlKind.Pause);
                return;

            case MediaUiCommandKind.Next:
                _ = ExecuteMediaCommandAsync(MediaControlKind.Next);
                return;

            case MediaUiCommandKind.Previous:
                _ = ExecuteMediaCommandAsync(MediaControlKind.Previous);
                return;
        }
    }

    public void Chat(string message) => RunOnMainThread(() => ChatGui.Print(message));

    public void ChatError(string message) => RunOnMainThread(() => ChatGui.PrintError(message));
}
