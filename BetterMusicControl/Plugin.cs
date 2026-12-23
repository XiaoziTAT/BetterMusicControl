using System.Text.Json;
using BetterMusicControl.Core;
using BetterMusicControl.Windows;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Command;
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
    public IPluginLog Log { get; }

    public Configuration Config { get; private set; } = null!;
    public WindowSystem WindowSystem { get; } = new("BetterMusicControl");

    public float LayoutScale => Config.UiScale;

    internal OverlayFontManager FontManager { get; private set; } = null!;
    internal OverlayIconAtlas IconAtlas { get; private set; } = null!;
    internal GeminiSkinAssets SkinAssets { get; private set; } = null!;
    internal DeepSeekSkinAssets DeepSeekAssets { get; private set; } = null!;
    internal MusicOverlayWindow OverlayWindow { get; private set; } = null!;
    internal MusicPlaylistWindow PlaylistWindow { get; private set; } = null!;
    internal MusicConfigWindow ConfigWindow { get; private set; } = null!;

    private BackendClient backend = null!;
    private RefreshPump refreshPump = null!;
    private string cacheDirectory = string.Empty;

    private MediaSnapshot currentSnapshot = MediaSnapshot.Initial;
    private int generation;
    private long playPauseFeedbackUntil;
    private bool playPauseFeedbackValue;

    public bool PlaylistOpen { get; private set; }
    public PlaylistSnapshot? Playlist { get; private set; }
    public int PlaylistScrollOffset { get; set; }
    public string PlaylistError { get; private set; } = string.Empty;
    public bool PlaylistLoading { get; private set; }
    public bool PlaylistBusy { get; private set; }
    private int playlistLoadVersion;

    public MediaSnapshot Current => Volatile.Read(ref currentSnapshot);

    public Plugin(
        IDalamudPluginInterface pluginInterface,
        ICommandManager commandManager,
        IChatGui chatGui,
        ITextureProvider textureProvider,
        ICondition condition,
        IPluginLog log,
        IFramework framework)
    {
        PluginInterface = pluginInterface;
        CommandManager = commandManager;
        ChatGui = chatGui;
        TextureProvider = textureProvider;
        Condition = condition;
        Log = log;
        Framework = framework;
    }

    private IFramework Framework { get; }

    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        string? pluginDirectory = null;
        await Framework.Run
        (
            () =>
            {
                Config = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
                Config.Normalize();
                SaveConfig();

                cacheDirectory = Path.Combine(PluginInterface.ConfigDirectory.FullName, "cover-cache");
                Directory.CreateDirectory(cacheDirectory);

                pluginDirectory = PluginInterface.AssemblyLocation.DirectoryName;
                var dependencyDirectory = Path.Combine(PluginInterface.ConfigDirectory.FullName, "dependencies");
                EmbeddedDependencies.SetDirectories(pluginDirectory, dependencyDirectory);
            },
            cancellationToken
        ).ConfigureAwait(false);

        // Network access must stay off the Framework thread; existing local files skip it entirely.
        await EmbeddedDependencies.EnsureDependenciesAsync(pluginDirectory, cancellationToken).ConfigureAwait(false);

        await Framework.Run
        (
            () =>
            {
                backend = new BackendClient(cacheDirectory, pluginDirectory);

                FontManager = new OverlayFontManager(PluginInterface.UiBuilder);
                FontManager.EnsureBuilt(Config);
                IconAtlas = new OverlayIconAtlas(TextureProvider);
                SkinAssets = new GeminiSkinAssets(TextureProvider);
                DeepSeekAssets = new DeepSeekSkinAssets(TextureProvider);

                OverlayWindow = new MusicOverlayWindow(this);
                PlaylistWindow = new MusicPlaylistWindow(this);
                ConfigWindow = new MusicConfigWindow(this);
                WindowSystem.AddWindow(OverlayWindow);
                WindowSystem.AddWindow(PlaylistWindow);
                WindowSystem.AddWindow(ConfigWindow);

                ApplyUiVisibilityHooks();
                OverlayWindow.ApplyOptions();
                OverlayWindow.IsOpen = Config.OverlayEnabled;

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
            },
            cancellationToken
        ).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref generation);
        PluginInterface.UiBuilder.Draw -= DrawUi;
        PluginInterface.UiBuilder.OpenConfigUi -= OpenConfigUi;
        PluginInterface.UiBuilder.OpenMainUi -= ToggleOverlayUi;

        CommandManager.RemoveHandler(PrimaryCommand);
        CommandManager.RemoveHandler(AliasCommand);

        WindowSystem.RemoveAllWindows();
        OverlayWindow?.Dispose();
        FontManager?.Dispose();

        if (refreshPump is not null)
        {
            refreshPump.Cancel();
            try
            {
                await refreshPump.StopAsync().WaitAsync(TimeSpan.FromMilliseconds(600)).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        backend?.Dispose();
    }

    private void DrawUi()
    {
        FontManager.Tick(Config, ImGui.GetTime());
        var hideForCombat = Config.HideInCombat && Condition[ConditionFlag.InCombat];
        OverlayWindow.SuppressedByGameState = hideForCombat;
        PlaylistWindow.SuppressedByGameState = hideForCombat;
        WindowSystem.Draw();
    }

    public void RequestFontRebuild(bool immediate = false)
    {
        if (immediate)
        {
            FontManager.EnsureBuilt(Config);
        }
        else
        {
            FontManager.RequestRebuildDebounced(Config, ImGui.GetTime());
        }
    }

    public void OpenConfigUi() => ConfigWindow.IsOpen = true;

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
        PlaylistScrollOffset = 0;
        PlaylistError = string.Empty;
        PlaylistLoading = true;
        PlaylistBusy = false;
        var (pos, size) = OverlayWindow.LastWindowRect;
        PlaylistWindow.OnOpened(pos, size);
        PlaylistWindow.IsOpen = true;
        var version = Interlocked.Increment(ref playlistLoadVersion);
        _ = LoadPlaylistAsync(version);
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
        PlaylistError = string.Empty;
        Interlocked.Increment(ref playlistLoadVersion);
    }

    private async Task LoadPlaylistAsync(int version)
    {
        try
        {
            var current = Current;
            var json = await backend.GetPlaylistAsync(current.Title, current.Artist);
            if (version != Volatile.Read(ref playlistLoadVersion) || !PlaylistOpen)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(json))
            {
                Playlist = null;
                PlaylistError = IsNetEaseSource(current.SourceAppUserModelId)
                    ? "未找到网易云播放列表数据（请确认网易云桌面版已登录并播放过歌曲）"
                    : "当前会话暂无播放记录（切歌后将自动记录）";
                return;
            }

            var loaded = JsonSerializer.Deserialize<PlaylistSnapshot>(json);
            if (loaded is null || loaded.Items.Count == 0)
            {
                Playlist = null;
                PlaylistError = "播放列表为空";
                return;
            }

            Playlist = loaded;
            PlaylistError = string.Empty;
            PlaylistScrollOffset = loaded.CurrentIndex >= 0
                ? Math.Clamp(loaded.CurrentIndex - 2, 0, Math.Max(0, loaded.Items.Count - 5))
                : 0;
            PlaylistWindow.SyncScrollVisual(PlaylistScrollOffset);
        }
        catch (Exception exception)
        {
            if (version == Volatile.Read(ref playlistLoadVersion) && PlaylistOpen)
            {
                Playlist = null;
                PlaylistError = "读取播放列表失败: " + exception.Message;
            }
        }
        finally
        {
            if (version == Volatile.Read(ref playlistLoadVersion))
            {
                PlaylistLoading = false;
            }
        }
    }

    public async Task PlayPlaylistItemAsync(string songId)
    {
        if (PlaylistBusy)
        {
            return;
        }

        PlaylistBusy = true;
        PlaylistError = string.Empty;
        try
        {
            if (await backend.PlayPlaylistItemAsync(songId))
            {
                PlaylistBusy = false;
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
                PlaylistBusy = false;
                PlaylistError = "当前播放器未接受播放该歌曲";
            }
        }
        catch (Exception exception)
        {
            PlaylistBusy = false;
            PlaylistError = "播放选定歌曲失败: " + exception.Message;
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
            Volatile.Write(ref currentSnapshot, before with { Position = clamped });
        }

        try
        {
            if (await backend.SeekAsync(clamped))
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

        Volatile.Write(ref playPauseFeedbackValue, target.Value);
        Volatile.Write(ref playPauseFeedbackUntil, Environment.TickCount64 + 800);
        if (current.IsPlaying != target.Value)
        {
            Volatile.Write(ref currentSnapshot, current with { IsPlaying = target.Value });
        }
    }

    private void ClearOptimisticPlaybackState() =>
        Volatile.Write(ref playPauseFeedbackUntil, 0L);

    public void Chat(string message) => ChatGui.Print(message);

    public void ChatError(string message) => ChatGui.PrintError(message);
}
