using System.Collections.Concurrent;
using System.Runtime.Loader;
using System.Text.Json;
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

public sealed class Plugin : IAsyncDalamudPlugin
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

    private MediaSnapshot currentSnapshot = MediaSnapshot.Initial;
    private int generation;
    private long playPauseFeedbackUntil;
    private bool playPauseFeedbackValue;
    private long trackSwitchResetUntilTick;
    private string trackSwitchOriginKey = string.Empty;
    private long trackSwitchOriginPosMs;
    private long trackSwitchNonce;
    private float lastAutoVpW = -1f;
    private float lastAutoVpH = -1f;
    private float lastAutoGlobalScale = -1f;
    private OverlayThemeStyle lastAutoTheme = (OverlayThemeStyle)(-1);
    private OverlayFontSource lastAutoFontSource = (OverlayFontSource)(-1);
    private string lastAutoFontName = string.Empty;

    public string LastAdaptiveLayoutSummary { get; private set; } = string.Empty;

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
    private MediaSnapshot? lastPlaylistSyncSnapshot;
    private CancellationTokenSource? playbackVerificationCts;
    private float optimisticVolumePercent = -1f;
    private long optimisticVolumeUntilTick;
    private int volumeFeedbackVersion;
    private readonly CancellationTokenSource quickLaunchCts = new();
    private readonly TaskCompletionSource firstRefreshCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int quickLaunchInProgress;
    private string quickLaunchStatus = string.Empty;
    private long quickLaunchStatusUntilTick;
    private int startupAutoLaunchScheduled;
    private EmbeddedDependencies.DependencyRuntimeReport? dependencyReport;
    private IReadOnlyList<EmbeddedDependencies.DependencySourceProbeResult>? sourceProbeResults;
    private int dependencyCheckInProgress;
    private int sourceProbeInProgress;
    private string sourceProbeTimestamp = string.Empty;

    public MediaSnapshot Current => Volatile.Read(ref currentSnapshot);
    public long TrackSwitchNonce => Volatile.Read(ref trackSwitchNonce);

    public bool IsTrackSwitchResetActive(MediaSnapshot state)
    {
        var until = Volatile.Read(ref trackSwitchResetUntilTick);
        if (until <= 0)
        {
            return false;
        }

        if (Environment.TickCount64 >= until)
        {
            Volatile.Write(ref trackSwitchResetUntilTick, 0L);
            return false;
        }

        var originKey = Volatile.Read(ref trackSwitchOriginKey);
        return state.HasSession
            && string.Equals(BuildTrackIdentityKey(state), originKey, StringComparison.Ordinal);
    }
    public bool QuickLaunchInProgress => Volatile.Read(ref quickLaunchInProgress) != 0;
    public string QuickLaunchStatus =>
        Environment.TickCount64 < Volatile.Read(ref quickLaunchStatusUntilTick)
            ? Volatile.Read(ref quickLaunchStatus)
            : string.Empty;
    internal EmbeddedDependencies.DependencyRuntimeReport? DependencyReport => Volatile.Read(ref dependencyReport);
    internal IReadOnlyList<EmbeddedDependencies.DependencySourceProbeResult>? SourceProbeResults => Volatile.Read(ref sourceProbeResults);
    internal bool DependencyCheckInProgress => Volatile.Read(ref dependencyCheckInProgress) != 0 || EmbeddedDependencies.IsOperationInProgress;
    internal bool SourceProbeInProgress => Volatile.Read(ref sourceProbeInProgress) != 0;
    internal string SourceProbeTimestamp => Volatile.Read(ref sourceProbeTimestamp);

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
                    Volatile.Write(ref dependencyReport, EmbeddedDependencies.GetRuntimeReport(pluginDirectory));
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

                        refreshPump = new RefreshPump(RefreshOnceAsync, () => Config.RefreshIntervalMs);
                        backend?.SetSessionChangedCallback(() => refreshPump?.Pulse());
                        refreshPump.Start();

                        if (Config.QuickLaunchEnabled
                            && Config.AutoLaunchPlayerOnStartup
                            && Interlocked.Exchange(ref startupAutoLaunchScheduled, 1) == 0)
                        {
                            _ = RunStartupAutoLaunchCheckAsync(GetSafeQuickLaunchToken());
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
        Interlocked.Increment(ref generation);
        Interlocked.Increment(ref playlistLoadVersion);
        Interlocked.Increment(ref playlistActionVersion);
        Interlocked.Increment(ref userPlaylistsLoadVersion);
        CancelPlaybackVerification();
        firstRefreshCompleted.TrySetResult();
        try
        {
            quickLaunchCts.Cancel();
            quickLaunchCts.Dispose();
        }
        catch
        {
        }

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

    private void DrawUi()
    {
        if (isDisposed)
        {
            return;
        }

        DrawUiTickBody();
        if (isDisposed)
        {
            return;
        }

        DrawUiWindowsBody();
    }

    private void DrawUiTickBody()
    {
        DrainMainThreadActions();
        MaybeRefreshUserPlaylists();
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

    private CancellationToken GetSafeQuickLaunchToken()
    {
        if (isDisposed)
        {
            return new CancellationToken(canceled: true);
        }

        try
        {
            return quickLaunchCts.Token;
        }
        catch (ObjectDisposedException)
        {
            return new CancellationToken(canceled: true);
        }
    }

    internal ResolvedLaunchTarget ResolveQuickLaunchTarget(string? overrideKey = null) =>
        PlayerLauncher.ResolveTarget(Config, overrideKey);

    internal IReadOnlyList<ResolvedLaunchTarget> ResolveAllQuickLaunchTargets() =>
        PlayerLauncher.ResolveAllTargets(Config);

    public void InvalidateQuickLaunchCache() => PlayerLauncher.InvalidateCache();

    public void PreviewConnectionAnimation()
    {
        if (!OverlayWindow.IsOpen)
        {
            SetOverlayVisible(true);
        }

        OverlayWindow.TriggerConnectionAnimationPreview();
    }

    internal void RefreshDependencyReportAsync(bool forceDiskRehash = true)
    {
        if (isDisposed || Interlocked.CompareExchange(ref dependencyCheckInProgress, 1, 0) != 0)
        {
            return;
        }

        var fallbackDir = pluginDirectoryPath;
        _ = Task.Run(() =>
        {
            try
            {
                Volatile.Write(ref dependencyReport, EmbeddedDependencies.GetRuntimeReport(fallbackDir, forceDiskRehash));
            }
            catch
            {
            }
            finally
            {
                Volatile.Write(ref dependencyCheckInProgress, 0);
            }
        });
    }

    internal void ProbeDownloadSourcesAsync()
    {
        if (isDisposed || Interlocked.CompareExchange(ref sourceProbeInProgress, 1, 0) != 0)
        {
            return;
        }

        var token = GetSafeQuickLaunchToken();
        _ = Task.Run(async () =>
        {
            try
            {
                var results = await EmbeddedDependencies.ProbeDownloadSourcesAsync(token).ConfigureAwait(false);
                Volatile.Write(ref sourceProbeResults, results);
                Volatile.Write(ref sourceProbeTimestamp, DateTime.Now.ToString("HH:mm:ss"));
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Download source probe failed");
            }
            finally
            {
                Volatile.Write(ref sourceProbeInProgress, 0);
            }
        });
    }

    internal void RepairDependenciesAsync()
    {
        if (isDisposed || Interlocked.CompareExchange(ref dependencyCheckInProgress, 1, 0) != 0)
        {
            return;
        }

        var fallbackDir = pluginDirectoryPath;
        var token = GetSafeQuickLaunchToken();
        _ = Task.Run(async () =>
        {
            try
            {
                await EmbeddedDependencies.EnsureDependenciesAsync(
                    fallbackDir,
                    onDownloadStarted: () => Chat("BetterMusicControl: 正在下载并校验缺失的 WinRT 运行库…"),
                    logInfo: msg => Log.Information(msg),
                    logWarn: msg => Log.Warning(msg),
                    cancellationToken: token,
                    ensureDiskCache: true).ConfigureAwait(false);
                Volatile.Write(ref dependencyReport, EmbeddedDependencies.GetRuntimeReport(fallbackDir, forceDiskRehash: true));
                Chat("BetterMusicControl: WinRT 运行库检查与校验完成。");
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Volatile.Write(ref dependencyReport, EmbeddedDependencies.GetRuntimeReport(fallbackDir, forceDiskRehash: true));
                ChatError("BetterMusicControl: " + ex.Message);
            }
            finally
            {
                Volatile.Write(ref dependencyCheckInProgress, 0);
            }
        });
    }

    internal void OpenDependencyCacheFolder()
    {
        try
        {
            var dir = DependencyReport?.CacheDirectory;
            if (string.IsNullOrWhiteSpace(dir))
            {
                dir = Path.Combine(PluginInterface.ConfigDirectory.FullName, "dependencies");
            }

            Directory.CreateDirectory(dir);
            using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = dir,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            ChatError("BetterMusicControl: 无法打开运行库目录 — " + ex.Message);
        }
    }

    public async Task<bool> LaunchQuickPlayerAsync(string? overrideTargetKey = null, bool isStartupAutoLaunch = false)
    {
        if (isDisposed || !Config.QuickLaunchEnabled)
        {
            return false;
        }

        if (Interlocked.CompareExchange(ref quickLaunchInProgress, 1, 0) != 0)
        {
            return false;
        }

        var token = GetSafeQuickLaunchToken();
        try
        {
            var resolved = PlayerLauncher.ResolveTarget(Config, overrideTargetKey);
            Volatile.Write(ref quickLaunchStatus, $"正在启动 {resolved.DisplayName}…");
            Volatile.Write(ref quickLaunchStatusUntilTick, Environment.TickCount64 + 14_000);

            var result = await PlayerLauncher.LaunchInBackgroundAsync(
                Config,
                overrideTargetKey,
                logInfo: msg => Log.Information(msg),
                logWarn: msg => Log.Warning(msg),
                onRefreshHint: RequestRefresh,
                cancellationToken: token).ConfigureAwait(false);

            if (!result.Success)
            {
                Volatile.Write(ref quickLaunchStatusUntilTick, 0L);
                ChatError("BetterMusicControl: " + result.Message);
                return false;
            }

            var launchedDisplayName = result.TargetDisplayName ?? resolved.DisplayName;
            Volatile.Write(ref quickLaunchStatus, $"正在连接 {launchedDisplayName}…");
            Volatile.Write(ref quickLaunchStatusUntilTick, Environment.TickCount64 + 17_000);

            if (isStartupAutoLaunch)
            {
                Chat($"BetterMusicControl: 未检测到运行中的音乐播放器，已在后台自动启动 {launchedDisplayName}。");
            }
            else
            {
                Chat("BetterMusicControl: " + result.Message);
            }

            // Wait for the launched player to publish its SMTC or native session while pulsing refreshes.
            // For KuGou, cold launch restores the last track paused without registering Windows SMTC
            // until playback begins; automatically send Play once KuGou's UI finishes initializing so
            // it immediately begins playing and binds SMTC + kgplayer.dll cleanly.
            var targetKey = result.TargetKey ?? resolved.Key;
            var targetProcessName = result.TargetProcessName ?? resolved.ProcessName;
            var isKugouTarget = string.Equals(targetKey, "kugou", StringComparison.OrdinalIgnoreCase)
                || string.Equals(targetProcessName, "KuGou", StringComparison.OrdinalIgnoreCase);
            var autoPlayAttempts = 0;
            long nextAutoPlayTick = 0;
            var waitUntil = Environment.TickCount64 + 16_000;
            while (!isDisposed && !token.IsCancellationRequested && Environment.TickCount64 < waitUntil)
            {
                var snap = Current;
                if (snap.HasSession)
                {
                    if (!isKugouTarget || snap.IsPlaying || autoPlayAttempts >= 3)
                    {
                        break;
                    }

                    var nowTick = Environment.TickCount64;
                    if (nextAutoPlayTick == 0)
                    {
                        // Give KuGou's freshly opened kugou_ui ~1.2s to finish binding its footer bar.
                        nextAutoPlayTick = nowTick + 1_200;
                        Volatile.Write(ref quickLaunchStatus, "酷狗已启动，正在自动开始播放…");
                        Volatile.Write(ref quickLaunchStatusUntilTick, nowTick + 10_000);
                    }
                    else if (nowTick >= nextAutoPlayTick)
                    {
                        autoPlayAttempts++;
                        try
                        {
                            var client = Volatile.Read(ref backend);
                            if (client is not null && !isDisposed && await client.ControlAsync(MediaControlKind.Play).ConfigureAwait(false))
                            {
                                RequestRefresh();
                                await Task.Delay(1_400, token).ConfigureAwait(false);
                                RequestRefresh();
                                await Task.Delay(500, token).ConfigureAwait(false);
                                if (Current.IsPlaying)
                                {
                                    break;
                                }
                            }
                        }
                        catch
                        {
                        }

                        nextAutoPlayTick = Environment.TickCount64 + 1_500;
                        continue;
                    }
                }

                await Task.Delay(400, token).ConfigureAwait(false);
                RequestRefresh();
            }

            Volatile.Write(ref quickLaunchStatusUntilTick, 0L);
            return true;
        }
        catch (OperationCanceledException)
        {
            Volatile.Write(ref quickLaunchStatusUntilTick, 0L);
            return false;
        }
        catch (Exception ex)
        {
            Volatile.Write(ref quickLaunchStatusUntilTick, 0L);
            Log.Warning(ex, "Quick launch player failed");
            ChatError("BetterMusicControl: 启动播放器失败 — " + ex.Message);
            return false;
        }
        finally
        {
            Volatile.Write(ref quickLaunchInProgress, 0);
        }
    }

    private async Task RunStartupAutoLaunchCheckAsync(CancellationToken token)
    {
        try
        {
            // Wait for the initial SMTC poll so we never launch a duplicate player
            // when a Windows media session is already active at plugin startup.
            await Task.WhenAny(firstRefreshCompleted.Task, Task.Delay(2_200, token)).ConfigureAwait(false);
            await Task.Delay(250, token).ConfigureAwait(false);

            if (isDisposed
                || token.IsCancellationRequested
                || !Config.QuickLaunchEnabled
                || !Config.AutoLaunchPlayerOnStartup)
            {
                return;
            }

            if (Current.HasSession)
            {
                Log.Information("[QuickLaunch] Startup auto-launch skipped: active media session already detected.");
                return;
            }

            if (PlayerLauncher.IsAnyKnownPlayerRunning(Config))
            {
                Log.Information("[QuickLaunch] Startup auto-launch skipped: music player process already running.");
                return;
            }

            await LaunchQuickPlayerAsync(overrideTargetKey: null, isStartupAutoLaunch: true).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[QuickLaunch] Startup auto-launch check failed");
        }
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

    public static bool IsNetEaseSource(string? sourceAppUserModelId) =>
        !string.IsNullOrEmpty(sourceAppUserModelId)
        && (sourceAppUserModelId.Contains("cloudmusic", StringComparison.OrdinalIgnoreCase)
            || sourceAppUserModelId.Contains("netease", StringComparison.OrdinalIgnoreCase));

    public static bool IsQQMusicSource(string? sourceAppUserModelId) =>
        !string.IsNullOrEmpty(sourceAppUserModelId)
        && (sourceAppUserModelId.Contains("qqmusic", StringComparison.OrdinalIgnoreCase)
            || sourceAppUserModelId.Contains("tencent.qqmusic", StringComparison.OrdinalIgnoreCase));

    public static bool IsKugouSource(string? sourceAppUserModelId) =>
        !string.IsNullOrEmpty(sourceAppUserModelId)
        && sourceAppUserModelId.Contains("kugou", StringComparison.OrdinalIgnoreCase);

    public static bool SupportsUserPlaylists(string? sourceAppUserModelId) =>
        IsNetEaseSource(sourceAppUserModelId)
        || IsQQMusicSource(sourceAppUserModelId)
        || IsKugouSource(sourceAppUserModelId);

    public static bool CanPlaySelectedUserPlaylist(string? sourceAppUserModelId) =>
        IsNetEaseSource(sourceAppUserModelId)
        || IsQQMusicSource(sourceAppUserModelId)
        || IsKugouSource(sourceAppUserModelId);

    private static string NextPlaybackMode(string mode) => mode switch
    {
        "cycle" => "single",
        "single" => "random",
        "random" => "order",
        _ => "cycle",
    };

    private Task RefreshOnceAsync(CancellationToken token)
    {
        var options = new MediaRefreshOptions(
            Config.PreferredPlayer,
            ThemeOptions.Cover,
            ShowAlbumArt: true,
            ShowCoverBackdrop: Config.ShowCoverBackdrop);
        return RefreshCoreAsync(options, token, Volatile.Read(ref generation));
    }

    private async Task RefreshCoreAsync(MediaRefreshOptions options, CancellationToken token, int expectedGeneration)
    {
        try
        {
            var client = Volatile.Read(ref backend);
            if (client is null || isDisposed)
            {
                firstRefreshCompleted.TrySetResult();
                return;
            }

            var snapshot = await client.RefreshAsync(options, token).ConfigureAwait(false);
            if (Environment.TickCount64 < Volatile.Read(ref playPauseFeedbackUntil))
            {
                snapshot = snapshot with { IsPlaying = Volatile.Read(ref playPauseFeedbackValue) };
            }

            var optimisticVolume = Volatile.Read(ref optimisticVolumePercent);
            if (optimisticVolume >= 0f && Environment.TickCount64 < Volatile.Read(ref optimisticVolumeUntilTick) && snapshot.HasVolume)
            {
                if (MathF.Abs(snapshot.VolumePercent - optimisticVolume) <= 1.0f)
                {
                    Volatile.Write(ref optimisticVolumePercent, -1f);
                }
                else
                {
                    snapshot = snapshot with { VolumePercent = optimisticVolume, HasVolume = true };
                }
            }
            else if (optimisticVolume >= 0f)
            {
                Volatile.Write(ref optimisticVolumePercent, -1f);
            }
            var resetUntil = Volatile.Read(ref trackSwitchResetUntilTick);
            if (resetUntil > 0)
            {
                var originKey = Volatile.Read(ref trackSwitchOriginKey);
                var freshKey = BuildTrackIdentityKey(snapshot);
                var originPosMs = Volatile.Read(ref trackSwitchOriginPosMs);
                var restartedSameTrack = string.Equals(freshKey, originKey, StringComparison.Ordinal)
                    && originPosMs >= 1500
                    && snapshot.Position.TotalMilliseconds < 1500;
                if (!snapshot.HasSession
                    || !string.Equals(freshKey, originKey, StringComparison.Ordinal)
                    || restartedSameTrack
                    || Environment.TickCount64 >= resetUntil)
                {
                    Volatile.Write(ref trackSwitchResetUntilTick, 0L);
                }
            }

            if (!token.IsCancellationRequested && expectedGeneration == Volatile.Read(ref generation))
            {
                Volatile.Write(ref currentSnapshot, snapshot);
            }

            firstRefreshCompleted.TrySetResult();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            firstRefreshCompleted.TrySetResult();
            throw;
        }
        catch (Exception exception)
        {
            firstRefreshCompleted.TrySetResult();
            Log.Warning(exception, "Media refresh failed");
            if (expectedGeneration != Volatile.Read(ref generation))
            {
                return;
            }

            Volatile.Write(ref currentSnapshot, Volatile.Read(ref currentSnapshot) with
            {
                Error = "刷新失败: " + exception.Message,
            });
        }
    }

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

    public async Task ExecuteMediaCommandAsync(MediaControlKind command)
    {
        var client = Volatile.Read(ref backend);
        if (client is null || isDisposed)
        {
            return;
        }

        var optimistic = command is MediaControlKind.PlayPause or MediaControlKind.Play or MediaControlKind.Pause;
        var isTrackSwitch = command is MediaControlKind.Next or MediaControlKind.Previous;
        if (optimistic)
        {
            ApplyOptimisticPlaybackState(command);
        }
        else if (isTrackSwitch)
        {
            BeginOptimisticTrackSwitch();
        }

        try
        {
            if (await client.ControlAsync(command))
            {
                RequestRefresh();
            }
            else
            {
                if (optimistic)
                {
                    ClearOptimisticPlaybackState();
                    RequestRefresh();
                }
                else if (isTrackSwitch)
                {
                    CancelOptimisticTrackSwitch();
                }

                ChatError("更好的音乐控制界面: 当前播放器未接受该媒体控制命令。");
            }
        }
        catch (Exception exception)
        {
            if (optimistic)
            {
                ClearOptimisticPlaybackState();
                RequestRefresh();
            }
            else if (isTrackSwitch)
            {
                CancelOptimisticTrackSwitch();
            }

            ChatError("更好的音乐控制界面命令失败: " + exception.Message);
        }
    }

    public async Task CyclePlaybackModeAsync()
    {
        var client = Volatile.Read(ref backend);
        if (client is null || isDisposed)
        {
            return;
        }

        var before = Volatile.Read(ref currentSnapshot);
        if (!before.HasSession || string.IsNullOrEmpty(before.PlaybackMode))
        {
            return;
        }

        var next = NextPlaybackMode(before.PlaybackMode);
        Volatile.Write(ref currentSnapshot, before with { PlaybackMode = next });
        try
        {
            if (await client.SetPlaybackModeAsync(next))
            {
                RequestRefresh();
                return;
            }

            var current = Volatile.Read(ref currentSnapshot);
            if (string.Equals(current.PlaybackMode, next, StringComparison.Ordinal))
            {
                Volatile.Write(ref currentSnapshot, current with { PlaybackMode = before.PlaybackMode });
            }

            ChatError("更好的音乐控制界面: 当前播放器未接受播放模式切换。");
        }
        catch (Exception exception)
        {
            var current = Volatile.Read(ref currentSnapshot);
            if (string.Equals(current.PlaybackMode, next, StringComparison.Ordinal))
            {
                Volatile.Write(ref currentSnapshot, current with { PlaybackMode = before.PlaybackMode });
            }

            ChatError("更好的音乐控制界面切换播放模式失败: " + exception.Message);
        }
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
        if (!Current.HasSession)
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
        UserPlaylistsLoading = SupportsUserPlaylists(Current.SourceAppUserModelId);
        lastUserPlaylistsSource = Current.SourceAppUserModelId;
        lastPlaylistSyncSnapshot = Current;
        lastPlaylistSyncSourceId = Current.SourceAppUserModelId ?? string.Empty;
        lastPlaylistSyncTitle = Current.Title ?? string.Empty;
        lastPlaylistSyncArtist = Current.Artist ?? string.Empty;
        consecutiveEmptyUserPlaylistsRefresh = 0;
        nextUserPlaylistsRefreshTick = Environment.TickCount64 + 2500;
        var (pos, size) = OverlayWindow.LastWindowRect;
        PlaylistWindow.OnOpened(pos, size);
        PlaylistWindow.IsOpen = true;
        var version = Interlocked.Increment(ref playlistLoadVersion);
        var sidebarVersion = Interlocked.Increment(ref userPlaylistsLoadVersion);
        _ = LoadPlaylistAsync(version);
        if (SupportsUserPlaylists(Current.SourceAppUserModelId))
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
        PlaylistWindow.IsOpen = false;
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

    private void MaybeRefreshUserPlaylists()
    {
        if (isDisposed || !PlaylistOpen)
        {
            return;
        }

        var now = Environment.TickCount64;
        var current = Current;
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
                PlaylistWindow.SyncScrollVisual(0);
                var queueVersion = Interlocked.Increment(ref playlistLoadVersion);
                _ = LoadPlaylistAsync(queueVersion);

                var sidebarVersion = Interlocked.Increment(ref userPlaylistsLoadVersion);
                if (SupportsUserPlaylists(source))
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
            if (!string.Equals(curSrc, lastPlaylistSyncSourceId, StringComparison.Ordinal)
                || !string.Equals(curTitle, lastPlaylistSyncTitle, StringComparison.Ordinal)
                || !string.Equals(curArtist, lastPlaylistSyncArtist, StringComparison.Ordinal))
            {
                lastPlaylistSyncSourceId = curSrc;
                lastPlaylistSyncTitle = curTitle;
                lastPlaylistSyncArtist = curArtist;
                if (!PlaylistLoading && !PlaylistBusy && Playlist is { Items.Count: > 0 } activeList)
                {
                    var matched = activeList.Items.FindIndex(item => TrackMatches(current, item));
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

        if (now < nextUserPlaylistsRefreshTick || !SupportsUserPlaylists(source))
        {
            return;
        }

        nextUserPlaylistsRefreshTick = now + 2500;
        _ = LoadUserPlaylistsAsync(
            Volatile.Read(ref userPlaylistsLoadVersion), backgroundRefresh: true);

        // Also keep the active right-hand track list (either a browsed playlist
        // or the live queue) synchronized when songs are added/deleted inside
        // KuGou / QQ Music / NetEase while the playlist window stays open.
        var trackSwitchPending = IsTrackSwitchResetActive(current)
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
            var client = Volatile.Read(ref backend);
            if (client is null || isDisposed)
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

            RunOnMainThread(() =>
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
            RunOnMainThread(() =>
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
        PlaylistWindow.SyncScrollVisual(0);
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
        PlaylistWindow.SyncScrollVisual(0);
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
            var client = Volatile.Read(ref backend);
            if (client is null || isDisposed)
            {
                return;
            }

            var current = Current;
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

            RunOnMainThread(() =>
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
                PlaylistWindow.SyncScrollVisual(0);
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
            RunOnMainThread(() =>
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

    private static bool PlaylistSnapshotsEqual(PlaylistSnapshot? left, PlaylistSnapshot? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left is null || right is null)
        {
            return false;
        }

        if (left.CurrentIndex != right.CurrentIndex
            || !string.Equals(left.PlaylistName, right.PlaylistName, StringComparison.Ordinal)
            || left.Items.Count != right.Items.Count)
        {
            return false;
        }

        for (var i = 0; i < left.Items.Count; i++)
        {
            var a = left.Items[i];
            var b = right.Items[i];
            if (!string.Equals(a.Id, b.Id, StringComparison.Ordinal)
                || !string.Equals(a.Title, b.Title, StringComparison.Ordinal)
                || !string.Equals(a.Artist, b.Artist, StringComparison.Ordinal)
                || a.IsPlayable != b.IsPlayable)
            {
                return false;
            }
        }

        return true;
    }

    private static void NormalizePlaylist(PlaylistSnapshot? snapshot)
    {
        if (snapshot is null)
        {
            return;
        }

        snapshot.Items ??= [];
        for (var i = snapshot.Items.Count - 1; i >= 0; i--)
        {
            var item = snapshot.Items[i];
            if (item is null)
            {
                snapshot.Items.RemoveAt(i);
                if (snapshot.CurrentIndex > i)
                {
                    snapshot.CurrentIndex--;
                }
                else if (snapshot.CurrentIndex == i)
                {
                    snapshot.CurrentIndex = -1;
                }

                continue;
            }

            if (item.Id is null || item.Title is null || item.Artist is null || item.AvailabilityReason is null)
            {
                snapshot.Items[i] = new PlaylistItem(
                    item.Id ?? string.Empty,
                    item.Title ?? string.Empty,
                    item.Artist ?? string.Empty)
                {
                    IsPlayable = item.IsPlayable,
                    AvailabilityReason = item.AvailabilityReason ?? string.Empty,
                };
            }
        }

        snapshot.PlaylistName ??= string.Empty;
        snapshot.CurrentIndex = snapshot.Items.Count == 0
            ? -1
            : Math.Clamp(snapshot.CurrentIndex, -1, snapshot.Items.Count - 1);
    }

    private static void NormalizeUserPlaylists(UserPlaylistsSnapshot? snapshot)
    {
        if (snapshot is null)
        {
            return;
        }

        snapshot.Created = NormalizeUserPlaylistList(snapshot.Created);
        snapshot.Subscribed = NormalizeUserPlaylistList(snapshot.Subscribed);
    }

    private static List<UserPlaylistEntry> NormalizeUserPlaylistList(List<UserPlaylistEntry>? entries)
    {
        if (entries is null)
        {
            return [];
        }

        for (var i = entries.Count - 1; i >= 0; i--)
        {
            var entry = entries[i];
            if (entry is null)
            {
                entries.RemoveAt(i);
                continue;
            }

            if (entry.Id is null || entry.Name is null || entry.CoverUrl is null || entry.LocalCoverPath is null)
            {
                entries[i] = entry with
                {
                    Id = entry.Id ?? string.Empty,
                    Name = entry.Name ?? string.Empty,
                    CoverUrl = entry.CoverUrl ?? string.Empty,
                    LocalCoverPath = entry.LocalCoverPath ?? string.Empty,
                };
            }
        }

        return entries;
    }

    public async Task PlaySelectedUserPlaylistAsync()
    {
        var client = Volatile.Read(ref backend);
        if (client is null || isDisposed || PlaylistBusy || string.IsNullOrWhiteSpace(SelectedUserPlaylistId))
        {
            return;
        }

        var playlistId = SelectedUserPlaylistId;
        var playlistName = SelectedUserPlaylistName;
        var version = Volatile.Read(ref playlistLoadVersion);
        var actionVersion = Interlocked.Increment(ref playlistActionVersion);
        PlaylistBusy = true;
        PlaylistError = string.Empty;
        BeginOptimisticTrackSwitch();
        try
        {
            var accepted = await client.PlayUserPlaylistAsync(playlistId).ConfigureAwait(false);
            if (accepted)
            {
                ApplyOptimisticPlaybackState(MediaControlKind.Play);
            }
            else
            {
                CancelOptimisticTrackSwitch();
            }

            RunOnMainThread(() =>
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

                    RequestRefresh();
                }
                else
                {
                    PlaylistError = $"播放歌单「{playlistName}」失败";
                }
            });
        }
        catch (Exception exception)
        {
            CancelOptimisticTrackSwitch();
            var message = "播放歌单失败: " + exception.Message;
            RunOnMainThread(() =>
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
            var client = Volatile.Read(ref backend);
            if (client is null || isDisposed)
            {
                return;
            }

            var current = Current;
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

                var emptyError = IsNetEaseSource(current.SourceAppUserModelId)
                    ? "未找到网易云播放列表数据（请确认网易云桌面版已登录并播放过歌曲）"
                    : IsQQMusicSource(current.SourceAppUserModelId)
                        ? "未找到 QQ 音乐播放队列（请确认 QQ 音乐客户端正在播放歌曲）"
                        : IsKugouSource(current.SourceAppUserModelId)
                            ? "未找到酷狗音乐播放队列（请确认酷狗音乐客户端正在播放歌曲）"
                            : "当前会话暂无播放记录（切歌后将自动记录）";
                RunOnMainThread(() =>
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
            RunOnMainThread(() =>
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
                    PlaylistWindow.SyncScrollVisual(PlaylistScrollOffset);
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
            RunOnMainThread(() =>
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
        var client = Volatile.Read(ref backend);
        if (client is null || isDisposed || PlaylistBusy)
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
            ChatError("BetterMusicControl: " + PlaylistError);
            return;
        }

        BeginOptimisticTrackSwitch();
        try
        {
            var accepted = browsingUserPlaylist && orderedIds.Length > 0
                ? await client.PlaySongWithQueueAsync(songId, orderedIds, selectedPlaylistId).ConfigureAwait(false)
                : await client.PlayPlaylistItemAsync(songId).ConfigureAwait(false);
            var actionError = string.Empty;
            if (accepted)
            {
                ApplyOptimisticPlaybackState(MediaControlKind.Play);
            }
            else
            {
                CancelOptimisticTrackSwitch();
                try
                {
                    actionError = client.GetLastActionError();
                }
                catch
                {
                }
            }

            RunOnMainThread(() =>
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

                    RequestRefresh();
                    // Availability verification via SMTC title matching is only
                    // for NetEase VIP/no-copyright tracks; QQ/KuGou DB titles
                    // frequently differ slightly from SMTC titles and must not
                    // be marked permanently unplayable as "网易云未能开始播放".
                    if (IsNetEaseSource(Current.SourceAppUserModelId)
                        && requestedItem is not null
                        && !TrackMatches(Current, requestedItem))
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
            CancelOptimisticTrackSwitch();
            var message = "播放选定歌曲失败: " + exception.Message;
            RunOnMainThread(() =>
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
                if (TrackMatches(Current, requestedItem))
                {
                    return;
                }
            }

            RunOnMainThread(() =>
            {
                if (version != Volatile.Read(ref playlistLoadVersion)
                    || !PlaylistOpen
                    || Playlist is null)
                {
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
                ChatError("BetterMusicControl: " + PlaylistError);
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

    private static bool TrackMatches(MediaSnapshot snapshot, PlaylistItem item)
    {
        if (string.IsNullOrWhiteSpace(snapshot.Title)
            || !string.Equals(snapshot.Title.Trim(), item.Title.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return string.IsNullOrWhiteSpace(item.Artist)
            || string.IsNullOrWhiteSpace(snapshot.Artist)
            || snapshot.Artist.Contains(item.Artist, StringComparison.OrdinalIgnoreCase)
            || item.Artist.Contains(snapshot.Artist, StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildUnavailableMessage(PlaylistItem item) =>
        string.IsNullOrWhiteSpace(item.AvailabilityReason)
            ? $"无法播放《{item.Title}》。"
            : $"无法播放《{item.Title}》：{item.AvailabilityReason}。";

    public async Task SeekToAsync(TimeSpan position)
    {
        var client = Volatile.Read(ref backend);
        if (client is null || isDisposed)
        {
            return;
        }

        CancelOptimisticTrackSwitch();
        var before = Volatile.Read(ref currentSnapshot);
        var clamped = before.Duration > TimeSpan.Zero
            ? TimeSpan.FromTicks(Math.Clamp(position.Ticks, 0, before.Duration.Ticks))
            : position < TimeSpan.Zero
                ? TimeSpan.Zero
                : position;
        if (before.HasSession && before.Duration > TimeSpan.Zero)
        {
            Volatile.Write(ref currentSnapshot, before with
            {
                Position = clamped,
                PositionSampledAtTick = Environment.TickCount64,
            });
        }

        try
        {
            if (await client.SeekAsync(clamped).ConfigureAwait(false))
            {
                RequestRefresh();
            }
            else
            {
                RequestRefresh();
                ChatError("更好的音乐控制界面: 当前播放器不支持进度跳转。");
            }
        }
        catch (Exception exception)
        {
            RequestRefresh();
            ChatError("更好的音乐控制界面跳转失败: " + exception.Message);
        }
    }

    public async Task SetVolumeAsync(float volumePercent)
    {
        var client = Volatile.Read(ref backend);
        if (client is null || isDisposed)
        {
            return;
        }

        var target = Math.Clamp(volumePercent, 0f, 100f);
        var requestVersion = Interlocked.Increment(ref volumeFeedbackVersion);
        var before = Volatile.Read(ref currentSnapshot);
        Volatile.Write(ref optimisticVolumeUntilTick, Environment.TickCount64 + 1800);
        Volatile.Write(ref optimisticVolumePercent, target);
        if (before.HasSession)
        {
            Volatile.Write(ref currentSnapshot, before with { VolumePercent = target, HasVolume = true });
        }

        try
        {
            if (await client.SetVolumeAsync(target).ConfigureAwait(false))
            {
                RequestRefresh();
            }
            else
            {
                if (requestVersion == Volatile.Read(ref volumeFeedbackVersion))
                {
                    Volatile.Write(ref optimisticVolumePercent, -1f);
                    Volatile.Write(ref currentSnapshot, Volatile.Read(ref currentSnapshot) with
                    {
                        VolumePercent = before.VolumePercent,
                        HasVolume = before.HasVolume,
                    });
                    ChatError("音量控制失败：未找到可控制的音频会话。");
                }

                RequestRefresh();
            }
        }
        catch (Exception exception)
        {
            if (requestVersion == Volatile.Read(ref volumeFeedbackVersion))
            {
                Volatile.Write(ref optimisticVolumePercent, -1f);
                Volatile.Write(ref currentSnapshot, Volatile.Read(ref currentSnapshot) with
                {
                    VolumePercent = before.VolumePercent,
                    HasVolume = before.HasVolume,
                });
                ChatError("音量控制失败：" + exception.Message);
            }

            RequestRefresh();
        }
    }
    public async Task SetMutedAsync(bool muted)
    {
        var client = Volatile.Read(ref backend);
        if (client is null || isDisposed)
        {
            return;
        }

        try
        {
            if (await client.SetMutedAsync(muted))
            {
                RequestRefresh();
            }
            else
            {
                ChatError("更好的音乐控制界面: 未找到可静音的播放器音频会话。");
            }
        }
        catch (Exception exception)
        {
            ChatError("更好的音乐控制界面静音切换失败: " + exception.Message);
        }
    }

    private void ApplyOptimisticPlaybackState(MediaControlKind command)
    {
        var current = Volatile.Read(ref currentSnapshot);
        bool? target = command switch
        {
            MediaControlKind.PlayPause => !current.IsPlaying,
            MediaControlKind.Play => true,
            MediaControlKind.Pause => false,
            _ => null,
        };
        if (target is null)
        {
            return;
        }

        var nowTick = Environment.TickCount64;
        Volatile.Write(ref playPauseFeedbackValue, target.Value);
        Volatile.Write(ref playPauseFeedbackUntil, nowTick + 800);
        if (current.IsPlaying != target.Value)
        {
            var position = current.Position;
            if (current.IsPlaying && !target.Value && current.PositionSampledAtTick > 0 && current.Duration > TimeSpan.Zero)
            {
                // Freeze position at its smoothly advanced point so clicking Pause does not snap backward.
                var elapsedMs = Math.Clamp(nowTick - current.PositionSampledAtTick, 0L, Config.RefreshIntervalMs + 1500L);
                var advanced = position + TimeSpan.FromMilliseconds(elapsedMs);
                position = advanced > current.Duration ? current.Duration : advanced;
            }

            Volatile.Write(ref currentSnapshot, current with
            {
                IsPlaying = target.Value,
                Position = position,
                PositionSampledAtTick = nowTick,
            });
        }
    }

    private void ClearOptimisticPlaybackState() =>
        Volatile.Write(ref playPauseFeedbackUntil, 0L);

    private static string BuildTrackIdentityKey(MediaSnapshot snapshot) =>
        (snapshot.SourceAppUserModelId ?? string.Empty)
        + "\u001f" + (snapshot.Title ?? string.Empty)
        + "\u001f" + (snapshot.Artist ?? string.Empty);

    private void BeginOptimisticTrackSwitch()
    {
        var current = Volatile.Read(ref currentSnapshot);
        if (!current.HasSession)
        {
            return;
        }

        Volatile.Write(ref trackSwitchOriginKey, BuildTrackIdentityKey(current));
        Volatile.Write(ref trackSwitchOriginPosMs, (long)Math.Max(0.0, current.Position.TotalMilliseconds));
        Volatile.Write(ref trackSwitchResetUntilTick, Environment.TickCount64 + 2200L);
        Interlocked.Increment(ref trackSwitchNonce);
    }

    private void CancelOptimisticTrackSwitch() =>
        Volatile.Write(ref trackSwitchResetUntilTick, 0L);

    public void Chat(string message) => RunOnMainThread(() => ChatGui.Print(message));

    public void ChatError(string message) => RunOnMainThread(() => ChatGui.PrintError(message));
}
