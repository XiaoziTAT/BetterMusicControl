using System.Collections.Concurrent;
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

public sealed class Plugin : IDalamudPlugin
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

    public Configuration Config { get; }
    public WindowSystem WindowSystem { get; } = new("BetterMusicControl");
    public float LayoutScale => Config.UiScale;

    internal OverlayFontManager FontManager { get; }
    internal OverlayVectorTextCache VectorTextCache { get; }
    internal OverlayIconAtlas IconAtlas { get; }
    internal GeminiSkinAssets SkinAssets { get; }
    internal DeepSeekSkinAssets DeepSeekAssets { get; }
    internal ClaudeSkinAssets ClaudeAssets { get; }
    internal MusicOverlayWindow OverlayWindow { get; }
    internal MusicPlaylistWindow PlaylistWindow { get; }
    internal MusicConfigWindow ConfigWindow { get; }

    private readonly BackendClient backend = null!;
    private readonly RefreshPump refreshPump = null!;
    private readonly string cacheDirectory;
    private readonly int mainThreadId;
    private readonly ConcurrentQueue<Action> mainThreadActions = new();
    private volatile bool isDisposed;

    private MediaSnapshot currentSnapshot = MediaSnapshot.Initial;
    private int generation;
    private long playPauseFeedbackUntil;
    private bool playPauseFeedbackValue;
    private float lastAutoVpW = -1f;
    private float lastAutoVpH = -1f;
    private float lastAutoGlobalScale = -1f;
    private OverlayThemeStyle lastAutoTheme = (OverlayThemeStyle)(-1);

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
    private int userPlaylistsLoadVersion;

    public MediaSnapshot Current => Volatile.Read(ref currentSnapshot);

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
        mainThreadId = Environment.CurrentManagedThreadId;

        Config = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        Config.Normalize();
        SaveConfig();

        cacheDirectory = Path.Combine(PluginInterface.ConfigDirectory.FullName, "cover-cache");
        Directory.CreateDirectory(cacheDirectory);

        try
        {
            var pluginDirectory = PluginInterface.AssemblyLocation.DirectoryName;
            EmbeddedDependencies.SetPluginDirectory(pluginDirectory);
            backend = new BackendClient(cacheDirectory, pluginDirectory);

            FontManager = new OverlayFontManager(PluginInterface.UiBuilder);
            FontManager.EnsureBuilt(Config);
            VectorTextCache = new OverlayVectorTextCache(TextureProvider, PluginInterface.DalamudAssetDirectory.FullName);
            IconAtlas = new OverlayIconAtlas(TextureProvider);
            SkinAssets = new GeminiSkinAssets(TextureProvider);
            DeepSeekAssets = new DeepSeekSkinAssets(TextureProvider);
            ClaudeAssets = new ClaudeSkinAssets(TextureProvider);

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
            PluginInterface.UiBuilder.Draw += DrawUi;
            PluginInterface.UiBuilder.OpenConfigUi += OpenConfigUi;
            PluginInterface.UiBuilder.OpenMainUi += ToggleOverlayUi;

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
            CommandManager.AddHandler(AliasCommand, new CommandInfo(OnCommand)
            {
                HelpMessage = "同 /music：" + CommandParser.Usage,
                ShowInHelp = false,
            });

            refreshPump = new RefreshPump(RefreshOnceAsync, () => Config.RefreshIntervalMs);
            refreshPump.Start();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (isDisposed)
        {
            return;
        }

        isDisposed = true;
        Interlocked.Increment(ref generation);
        Interlocked.Increment(ref playlistLoadVersion);

        Framework.Update -= OnFrameworkUpdate;
        PluginInterface.UiBuilder.Draw -= DrawUi;
        PluginInterface.UiBuilder.OpenConfigUi -= OpenConfigUi;
        PluginInterface.UiBuilder.OpenMainUi -= ToggleOverlayUi;

        while (mainThreadActions.TryDequeue(out _))
        {
        }

        try
        {
            CommandManager.RemoveHandler(PrimaryCommand);
        }
        catch
        {
        }

        try
        {
            CommandManager.RemoveHandler(AliasCommand);
        }
        catch
        {
        }

        WindowSystem.RemoveAllWindows();
        OverlayWindow?.Dispose();
        IconAtlas?.Dispose();
        VectorTextCache?.Dispose();
        FontManager?.Dispose();

        if (refreshPump is not null)
        {
            refreshPump.Cancel();
            try
            {
                refreshPump.StopAsync().Wait(600);
            }
            catch
            {
            }
        }

        backend?.Dispose();
    }

    private void OnFrameworkUpdate(IFramework _) => DrainMainThreadActions();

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
        DrainMainThreadActions();
        ApplyAdaptiveLayoutIfNeeded();
        FontManager.Tick(Config, ImGui.GetTime());
        VectorTextCache.Tick();
        IconAtlas.Tick();
        var hideForCombat = Config.HideInCombat && Condition[ConditionFlag.InCombat];
        OverlayWindow.SuppressedByGameState = hideForCombat;
        PlaylistWindow.SuppressedByGameState = hideForCombat;
        WindowSystem.Draw();
    }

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
        if (!force
            && MathF.Abs(vpSize.X - lastAutoVpW) < 16f
            && MathF.Abs(vpSize.Y - lastAutoVpH) < 16f
            && MathF.Abs(globalScale - lastAutoGlobalScale) < 0.02f
            && Config.ThemeStyle == lastAutoTheme)
        {
            return;
        }

        lastAutoVpW = vpSize.X;
        lastAutoVpH = vpSize.Y;
        lastAutoGlobalScale = globalScale;
        lastAutoTheme = Config.ThemeStyle;

        var proposal = AdaptiveLayoutEngine.Compute(vpSize, globalScale, Config.ThemeStyle);
        LastAdaptiveLayoutSummary = proposal.Summary;

        var changed = MathF.Abs(Config.UiScale - proposal.UiScale) > 0.005f
            || MathF.Abs(Config.PrimaryFontSize - proposal.PrimaryFontSize) > 0.4f
            || MathF.Abs(Config.SecondaryFontSize - proposal.SecondaryFontSize) > 0.4f
            || MathF.Abs(Config.PlaylistFontSize - proposal.PlaylistFontSize) > 0.4f;
        if (!changed)
        {
            return;
        }

        Config.UiScale = proposal.UiScale;
        Config.PrimaryFontSize = proposal.PrimaryFontSize;
        Config.SecondaryFontSize = proposal.SecondaryFontSize;
        Config.PlaylistFontSize = proposal.PlaylistFontSize;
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

    public void RequestRefresh() => refreshPump.Pulse();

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
            var snapshot = await backend.RefreshAsync(options, token).ConfigureAwait(false);
            if (Environment.TickCount64 < Volatile.Read(ref playPauseFeedbackUntil))
            {
                snapshot = snapshot with { IsPlaying = Volatile.Read(ref playPauseFeedbackValue) };
            }

            if (!token.IsCancellationRequested && expectedGeneration == Volatile.Read(ref generation))
            {
                Volatile.Write(ref currentSnapshot, snapshot);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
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
        var optimistic = command is MediaControlKind.PlayPause or MediaControlKind.Play or MediaControlKind.Pause;
        if (optimistic)
        {
            ApplyOptimisticPlaybackState(command);
        }

        try
        {
            if (await backend.ControlAsync(command))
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

            ChatError("更好的音乐控制界面命令失败: " + exception.Message);
        }
    }

    public async Task CyclePlaybackModeAsync()
    {
        var before = Volatile.Read(ref currentSnapshot);
        if (!before.HasSession || string.IsNullOrEmpty(before.PlaybackMode))
        {
            return;
        }

        var next = NextPlaybackMode(before.PlaybackMode);
        Volatile.Write(ref currentSnapshot, before with { PlaybackMode = next });
        try
        {
            if (await backend.SetPlaybackModeAsync(next))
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
        UserPlaylistsLoading = IsNetEaseSource(Current.SourceAppUserModelId);
        var (pos, size) = OverlayWindow.LastWindowRect;
        PlaylistWindow.OnOpened(pos, size);
        PlaylistWindow.IsOpen = true;
        var version = Interlocked.Increment(ref playlistLoadVersion);
        var sidebarVersion = Interlocked.Increment(ref userPlaylistsLoadVersion);
        _ = LoadPlaylistAsync(version);
        if (IsNetEaseSource(Current.SourceAppUserModelId))
        {
            _ = LoadUserPlaylistsAsync(sidebarVersion);
        }
        else
        {
            UserPlaylists = null;
            UserPlaylistsLoading = false;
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
        PlaylistLoading = false;
        PlaylistBusy = false;
        UserPlaylistsLoading = false;
        PlaylistError = string.Empty;
        Interlocked.Increment(ref playlistLoadVersion);
        Interlocked.Increment(ref userPlaylistsLoadVersion);
    }

    private async Task LoadUserPlaylistsAsync(int sidebarVersion)
    {
        try
        {
            var json = await backend.GetUserPlaylistsAsync().ConfigureAwait(false);
            if (sidebarVersion != Volatile.Read(ref userPlaylistsLoadVersion))
            {
                return;
            }

            UserPlaylistsSnapshot? loaded = null;
            if (!string.IsNullOrWhiteSpace(json))
            {
                loaded = JsonSerializer.Deserialize<UserPlaylistsSnapshot>(json);
            }

            RunOnMainThread(() =>
            {
                if (sidebarVersion != Volatile.Read(ref userPlaylistsLoadVersion) || !PlaylistOpen)
                {
                    return;
                }

                UserPlaylists = loaded;
                UserPlaylistsLoading = false;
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

                UserPlaylistsLoading = false;
            });
        }
    }

    public void SelectCurrentQueueView()
    {
        if (!PlaylistOpen)
        {
            return;
        }

        SelectedUserPlaylistId = string.Empty;
        SelectedUserPlaylistName = string.Empty;
        Playlist = null;
        PlaylistError = string.Empty;
        PlaylistLoading = true;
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

        SelectedUserPlaylistId = playlistId;
        SelectedUserPlaylistName = playlistName;
        Playlist = null;
        PlaylistError = string.Empty;
        PlaylistLoading = true;
        PlaylistScrollOffset = 0;
        PlaylistWindow.SyncScrollVisual(0);
        var version = Interlocked.Increment(ref playlistLoadVersion);
        _ = LoadUserPlaylistTracksAsync(version, playlistId, playlistName);
    }

    private async Task LoadUserPlaylistTracksAsync(int version, string playlistId, string playlistName)
    {
        try
        {
            var current = Current;
            var json = await backend.GetUserPlaylistTracksAsync(playlistId, playlistName, current.Title, current.Artist).ConfigureAwait(false);
            if (version != Volatile.Read(ref playlistLoadVersion))
            {
                return;
            }

            PlaylistSnapshot? loaded = null;
            if (!string.IsNullOrWhiteSpace(json))
            {
                loaded = JsonSerializer.Deserialize<PlaylistSnapshot>(json);
            }

            RunOnMainThread(() =>
            {
                if (version != Volatile.Read(ref playlistLoadVersion) || !PlaylistOpen)
                {
                    return;
                }

                if (loaded is null || loaded.Items.Count == 0)
                {
                    Playlist = null;
                    PlaylistError = $"未能读取歌单「{playlistName}」的歌曲列表（隐私歌单请先在网易云客户端内点开一次缓存）";
                    PlaylistLoading = false;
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
    }

    public async Task PlaySelectedUserPlaylistAsync()
    {
        if (PlaylistBusy || string.IsNullOrWhiteSpace(SelectedUserPlaylistId))
        {
            return;
        }

        var playlistId = SelectedUserPlaylistId;
        var playlistName = SelectedUserPlaylistName;
        var version = Volatile.Read(ref playlistLoadVersion);
        PlaylistBusy = true;
        PlaylistError = string.Empty;
        try
        {
            var accepted = await backend.PlayUserPlaylistAsync(playlistId).ConfigureAwait(false);
            if (accepted)
            {
                ApplyOptimisticPlaybackState(MediaControlKind.Play);
            }

            RunOnMainThread(() =>
            {
                if (version != Volatile.Read(ref playlistLoadVersion) || !PlaylistOpen)
                {
                    return;
                }

                PlaylistBusy = false;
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
            var message = "播放歌单失败: " + exception.Message;
            RunOnMainThread(() =>
            {
                if (version != Volatile.Read(ref playlistLoadVersion) || !PlaylistOpen)
                {
                    return;
                }

                PlaylistBusy = false;
                PlaylistError = message;
            });
        }
    }

    private async Task LoadPlaylistAsync(int version)
    {
        try
        {
            var current = Current;
            var json = await backend.GetPlaylistAsync(current.Title, current.Artist).ConfigureAwait(false);
            if (version != Volatile.Read(ref playlistLoadVersion))
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(json))
            {
                var emptyError = IsNetEaseSource(current.SourceAppUserModelId)
                    ? "未找到网易云播放列表数据（请确认网易云桌面版已登录并播放过歌曲）"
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
            RunOnMainThread(() =>
            {
                if (version != Volatile.Read(ref playlistLoadVersion) || !PlaylistOpen)
                {
                    return;
                }

                if (loaded is null || loaded.Items.Count == 0)
                {
                    Playlist = null;
                    PlaylistError = "播放列表为空";
                    PlaylistLoading = false;
                    return;
                }

                Playlist = loaded;
                PlaylistError = string.Empty;
                PlaylistScrollOffset = loaded.CurrentIndex >= 0
                    ? Math.Clamp(loaded.CurrentIndex - 2, 0, Math.Max(0, loaded.Items.Count - 5))
                    : 0;
                PlaylistWindow.SyncScrollVisual(PlaylistScrollOffset);
                PlaylistLoading = false;
            });
        }
        catch (Exception exception)
        {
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
    }

    public async Task PlayPlaylistItemAsync(string songId)
    {
        if (PlaylistBusy)
        {
            return;
        }

        var version = Volatile.Read(ref playlistLoadVersion);
        var browsingUserPlaylist = !string.IsNullOrEmpty(SelectedUserPlaylistId);
        var orderedIds = browsingUserPlaylist && Playlist is not null
            ? Playlist.Items.Select(item => item.Id).ToArray()
            : Array.Empty<string>();
        PlaylistBusy = true;
        PlaylistError = string.Empty;
        try
        {
            var accepted = browsingUserPlaylist && orderedIds.Length > 0
                ? await backend.PlaySongWithQueueAsync(songId, orderedIds).ConfigureAwait(false)
                : await backend.PlayPlaylistItemAsync(songId).ConfigureAwait(false);
            if (accepted)
            {
                ApplyOptimisticPlaybackState(MediaControlKind.Play);
            }

            RunOnMainThread(() =>
            {
                if (version != Volatile.Read(ref playlistLoadVersion) || !PlaylistOpen)
                {
                    return;
                }

                PlaylistBusy = false;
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
                }
                else
                {
                    PlaylistError = "当前播放器未接受播放该歌曲";
                }
            });
        }
        catch (Exception exception)
        {
            var message = "播放选定歌曲失败: " + exception.Message;
            RunOnMainThread(() =>
            {
                if (version != Volatile.Read(ref playlistLoadVersion) || !PlaylistOpen)
                {
                    return;
                }

                PlaylistBusy = false;
                PlaylistError = message;
            });
        }
    }

    public async Task SeekToAsync(TimeSpan position)
    {
        var before = Volatile.Read(ref currentSnapshot);
        var clamped = before.Duration > TimeSpan.Zero
            ? TimeSpan.FromTicks(Math.Clamp(position.Ticks, 0, before.Duration.Ticks))
            : TimeSpan.Zero;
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
            if (await backend.SeekAsync(clamped).ConfigureAwait(false))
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
        try
        {
            if (await backend.SetVolumeAsync(Math.Clamp(volumePercent, 0f, 100f)))
            {
                RequestRefresh();
            }
            else
            {
                ChatError("更好的音乐控制界面: 未找到可调节音量的播放器音频会话。");
            }
        }
        catch (Exception exception)
        {
            ChatError("更好的音乐控制界面音量调节失败: " + exception.Message);
        }
    }

    public async Task SetMutedAsync(bool muted)
    {
        try
        {
            if (await backend.SetMutedAsync(muted))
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

    public void Chat(string message) => RunOnMainThread(() => ChatGui.Print(message));

    public void ChatError(string message) => RunOnMainThread(() => ChatGui.PrintError(message));
}
