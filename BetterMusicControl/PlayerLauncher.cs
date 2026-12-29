using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using BetterMusicControl.Core;
using Microsoft.Win32;

namespace BetterMusicControl;

internal sealed record QuickLaunchPreset(
    string Key,
    string DisplayName,
    string ExeName,
    string ProcessName,
    string[] UriSchemes,
    string[] UninstallKeywords,
    string[] FallbackRelativePaths,
    string ExtraSilentArgs = "");

internal sealed record ResolvedLaunchTarget(
    string Key,
    string DisplayName,
    string? ExecutablePath,
    string? ProtocolUri,
    string Arguments,
    string? ProcessName,
    bool IsCustomPath)
{
    public bool IsAvailable => !string.IsNullOrWhiteSpace(ExecutablePath) || !string.IsNullOrWhiteSpace(ProtocolUri);
}

internal readonly record struct LaunchPlayerResult(
    bool Success,
    string Message,
    int? LaunchedProcessId = null,
    string? TargetDisplayName = null,
    string? TargetKey = null,
    string? TargetProcessName = null);

/// <summary>
/// Discovers installed desktop music players (NetEase Cloud Music, QQ Music,
/// KuGou, Spotify, Apple Music, or user-configured custom executables), checks
/// whether any music player is already running, and launches a target player
/// quietly in the background without stealing focus from FFXIV.
/// </summary>
internal static class PlayerLauncher
{
    public const string AutoKey = "auto";
    public const string CustomKey = "custom";

    public static readonly QuickLaunchPreset[] BuiltInPresets =
    [
        new(
            Key: "netease",
            DisplayName: "网易云音乐",
            ExeName: "cloudmusic.exe",
            ProcessName: "cloudmusic",
            UriSchemes: ["orpheus"],
            UninstallKeywords: ["网易云音乐", "CloudMusic", "NetEase Cloud Music"],
            FallbackRelativePaths:
            [
                @"NetEase\CloudMusic\cloudmusic.exe",
                @"CloudMusic\cloudmusic.exe",
            ]),
        new(
            Key: "qqmusic",
            DisplayName: "QQ 音乐",
            ExeName: "QQMusic.exe",
            ProcessName: "QQMusic",
            UriSchemes: ["qqmusic", "Tencent.QQMusic"],
            UninstallKeywords: ["QQ音乐", "QQ 音乐", "QQMusic"],
            FallbackRelativePaths:
            [
                @"Tencent\QQMusic\QQMusic.exe",
                @"QQMusic\QQMusic.exe",
            ]),
        new(
            Key: "kugou",
            DisplayName: "酷狗音乐",
            ExeName: "KuGou.exe",
            ProcessName: "KuGou",
            UriSchemes: ["kugou"],
            UninstallKeywords: ["酷狗音乐", "酷狗", "KuGou"],
            FallbackRelativePaths:
            [
                @"KuGou\KGMusic\KuGou.exe",
                @"KGMusic\KuGou.exe",
            ]),
        new(
            Key: "spotify",
            DisplayName: "Spotify",
            ExeName: "Spotify.exe",
            ProcessName: "Spotify",
            UriSchemes: ["spotify"],
            UninstallKeywords: ["Spotify"],
            FallbackRelativePaths:
            [
                @"Spotify\Spotify.exe",
            ],
            ExtraSilentArgs: "--minimized"),
        new(
            Key: "applemusic",
            DisplayName: "Apple Music",
            ExeName: "AppleMusic.exe",
            ProcessName: "AppleMusic",
            UriSchemes: ["music", "itmss"],
            UninstallKeywords: ["Apple Music"],
            FallbackRelativePaths: []),
    ];

    // Known desktop music player process names checked before startup auto-launch
    // so we never spawn a second player when one is already running (even paused).
    private static readonly string[] KnownPlayerProcessNames =
    [
        "cloudmusic",
        "QQMusic",
        "KuGou",
        "Spotify",
        "AppleMusic",
        "foobar2000",
        "MusicBee",
        "lx-music-desktop",
        "YesPlayMusic",
        "SaltPlayer",
        "AIMP",
        "kwmusic",
    ];

    private static readonly object CacheGate = new();
    private static int discoveryInFlight;
    private static int discoveryRescanPending;
    private static int cacheGeneration;
    private static readonly Dictionary<string, (string? ExePath, string? ProtocolUri, long UpdatedTick)> DiscoveryCache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Populates the discovery cache for all built-in players on a background thread
    /// so UI rendering (DrawOverlay / MusicConfigWindow) never touches Windows
    /// Registry Uninstall keys or Process enumeration on the game render thread.
    /// </summary>
    public static void WarmupCacheSynchronously()
    {
        var scanGen = Volatile.Read(ref cacheGeneration);
        var results = new Dictionary<string, (string? ExePath, string? ProtocolUri)>(StringComparer.OrdinalIgnoreCase);
        foreach (var preset in BuiltInPresets)
        {
            results[preset.Key] = DiscoverBuiltInUncached(preset);
        }

        var now = Environment.TickCount64;
        lock (CacheGate)
        {
            if (scanGen != Volatile.Read(ref cacheGeneration))
            {
                return;
            }

            foreach (var pair in results)
            {
                DiscoveryCache[pair.Key] = (pair.Value.ExePath, pair.Value.ProtocolUri, now);
            }
        }
    }

    public static void RequestBackgroundRefresh()
    {
        if (Interlocked.CompareExchange(ref discoveryInFlight, 1, 0) != 0)
        {
            Volatile.Write(ref discoveryRescanPending, 1);
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                do
                {
                    Volatile.Write(ref discoveryRescanPending, 0);
                    WarmupCacheSynchronously();
                }
                while (Interlocked.Exchange(ref discoveryRescanPending, 0) != 0);
            }
            catch
            {
            }
            finally
            {
                Volatile.Write(ref discoveryInFlight, 0);
                if (Interlocked.Exchange(ref discoveryRescanPending, 0) != 0)
                {
                    RequestBackgroundRefresh();
                }
            }
        });
    }

    public static string NormalizeTargetKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return AutoKey;
        }

        var trimmed = key.Trim().ToLowerInvariant();
        if (trimmed is AutoKey or CustomKey)
        {
            return trimmed;
        }

        return BuiltInPresets.Any(p => string.Equals(p.Key, trimmed, StringComparison.OrdinalIgnoreCase))
            ? trimmed
            : AutoKey;
    }

    public static string GetOptionLabel(string? key)
    {
        var normalized = NormalizeTargetKey(key);
        if (normalized == AutoKey)
        {
            return "自动选择（跟随优先播放器 / 本机已安装）";
        }

        if (normalized == CustomKey)
        {
            return "自定义播放器（手动指定程序路径）";
        }

        return BuiltInPresets.First(p => p.Key == normalized).DisplayName;
    }

    public static string GetShortDisplayName(string? key, Configuration config)
    {
        var resolved = ResolveTarget(config, key);
        return resolved.DisplayName;
    }

    public static void InvalidateCache()
    {
        Interlocked.Increment(ref cacheGeneration);
        lock (CacheGate)
        {
            DiscoveryCache.Clear();
        }

        lock (FileExistsCacheGate)
        {
            FileExistsCache.Clear();
        }

        RequestBackgroundRefresh();
    }

    public static ResolvedLaunchTarget ResolveTarget(Configuration config, string? overrideKey = null, bool allowSyncScan = false)
    {
        var key = NormalizeTargetKey(overrideKey ?? config.QuickLaunchPlayer);

        if (key == AutoKey)
        {
            // 1. Follow explicit PreferredPlayer if the user picked one.
            var pref = PlayerOptions.Normalize(config.PreferredPlayer);
            if (pref is not (PlayerOptions.Auto or PlayerOptions.Current))
            {
                var preferredResolved = ResolveBuiltInTarget(pref, config, allowSyncScan);
                if (preferredResolved is not null)
                {
                    return preferredResolved;
                }
            }

            // 2. Otherwise pick the first installed built-in player on this PC.
            foreach (var preset in BuiltInPresets)
            {
                var candidate = ResolveBuiltInTarget(preset.Key, config, allowSyncScan);
                if (candidate is { IsAvailable: true })
                {
                    return candidate;
                }
            }

            // 3. Fall back to custom path if configured.
            if (!string.IsNullOrWhiteSpace(config.QuickLaunchCustomPath))
            {
                return ResolveCustomTarget(config);
            }

            // 4. Last resort: report NetEase (unavailable) so the UI shows a clear label.
            return ResolveBuiltInTarget("netease", config, allowSyncScan)!;
        }

        if (key == CustomKey)
        {
            return ResolveCustomTarget(config);
        }

        return ResolveBuiltInTarget(key, config, allowSyncScan) ?? ResolveCustomTarget(config);
    }

    public static IReadOnlyList<ResolvedLaunchTarget> ResolveAllTargets(Configuration config, bool allowSyncScan = false)
    {
        var list = new List<ResolvedLaunchTarget>(BuiltInPresets.Length + 1);
        foreach (var preset in BuiltInPresets)
        {
            var resolved = ResolveBuiltInTarget(preset.Key, config, allowSyncScan);
            if (resolved is not null)
            {
                list.Add(resolved);
            }
        }

        var custom = ResolveCustomTarget(config);
        if (custom.IsAvailable || string.Equals(config.QuickLaunchPlayer, CustomKey, StringComparison.OrdinalIgnoreCase))
        {
            list.Add(custom);
        }

        return list;
    }

    public static bool IsAnyKnownPlayerRunning(Configuration config)
    {
        var extraNames = new HashSet<string>(KnownPlayerProcessNames, StringComparer.OrdinalIgnoreCase);
        TryAddProcessNameFromPath(extraNames, config.QuickLaunchCustomPath);
        if (config.QuickLaunchPlayerPaths is not null)
        {
            foreach (var path in config.QuickLaunchPlayerPaths.Values)
            {
                TryAddProcessNameFromPath(extraNames, path);
            }
        }

        return IsAnyProcessNameRunning(extraNames);
    }

    public static bool IsTargetPlayerRunning(ResolvedLaunchTarget target)
    {
        if (string.IsNullOrWhiteSpace(target.ProcessName))
        {
            return false;
        }

        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { target.ProcessName };
        return IsAnyProcessNameRunning(set);
    }

    public static async Task<LaunchPlayerResult> LaunchInBackgroundAsync(
        Configuration config,
        string? overrideTargetKey = null,
        Action<string>? logInfo = null,
        Action<string>? logWarn = null,
        Action? onRefreshHint = null,
        CancellationToken cancellationToken = default)
    {
        // Snapshot the foreground window and launch config fields on the caller thread,
        // then offload all Registry scans, process/window enumeration, TCP probing, and
        // process creation off the FFXIV Framework/ImGui render thread.
        var prevForeground = GetForegroundWindow();
        var gameProcessId = Environment.ProcessId;
        var configSnapshot = new Configuration
        {
            PreferredPlayer = config.PreferredPlayer,
            QuickLaunchPlayer = config.QuickLaunchPlayer,
            QuickLaunchCustomPath = config.QuickLaunchCustomPath,
            QuickLaunchCustomArgs = config.QuickLaunchCustomArgs,
            QuickLaunchPlayerPaths = config.QuickLaunchPlayerPaths is not null
                ? new Dictionary<string, string>(config.QuickLaunchPlayerPaths, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
        };

        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            var target = ResolveTarget(configSnapshot, overrideTargetKey, allowSyncScan: true);
            if (!target.IsAvailable)
            {
                return new LaunchPlayerResult(
                    false,
                    $"未找到「{target.DisplayName}」的安装路径，请在「设置 → 播放器与状态」中手动指定 .exe 程序路径。",
                    TargetDisplayName: target.DisplayName,
                    TargetKey: target.Key,
                    TargetProcessName: target.ProcessName);
            }

            if (IsTargetPlayerRunning(target))
            {
                onRefreshHint?.Invoke();
                return new LaunchPlayerResult(
                    true,
                    $"{target.DisplayName} 已在后台运行，正在刷新连接（若仍未连接，请在播放器中播放歌曲并确认已开启系统媒体控制 SMTC）。",
                    TargetDisplayName: target.DisplayName,
                    TargetKey: target.Key,
                    TargetProcessName: target.ProcessName);
            }

            var existingWindows = SnapshotVisibleTopLevelWindows(target.ProcessName);

            int? launchedPid = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(target.ExecutablePath) && File.Exists(target.ExecutablePath))
                {
                    var launchArgs = BuildEffectiveLaunchArguments(target);
                    logInfo?.Invoke($"[QuickLaunch] Launching {target.DisplayName} in background: {target.ExecutablePath}");
                    launchedPid = StartProcessMinimizedNoActivate(
                        target.ExecutablePath,
                        launchArgs,
                        logWarn);
                }
                else if (!string.IsNullOrWhiteSpace(target.ProtocolUri))
                {
                    logInfo?.Invoke($"[QuickLaunch] Launching {target.DisplayName} via URI: {target.ProtocolUri}");
                    using var proc = Process.Start(new ProcessStartInfo
                    {
                        FileName = target.ProtocolUri,
                        UseShellExecute = true,
                        WindowStyle = ProcessWindowStyle.Minimized,
                    });
                    launchedPid = proc?.Id;
                }
                else
                {
                    return new LaunchPlayerResult(
                        false,
                        $"无法启动「{target.DisplayName}」：程序文件不存在。",
                        TargetDisplayName: target.DisplayName,
                        TargetKey: target.Key,
                        TargetProcessName: target.ProcessName);
                }
            }
            catch (Exception ex)
            {
                logWarn?.Invoke($"[QuickLaunch] Failed to launch {target.DisplayName}: {ex.Message}");
                return new LaunchPlayerResult(
                    false,
                    $"启动「{target.DisplayName}」失败：{ex.Message}",
                    TargetDisplayName: target.DisplayName,
                    TargetKey: target.Key,
                    TargetProcessName: target.ProcessName);
            }

            // Start a strictly time-bounded background window monitor so Electron/CEF/custom-skin
            // music players that ignore STARTUPINFO.SW_SHOWMINNOACTIVE are minimized cleanly on
            // their first appearance without stealing focus from FFXIV.
            _ = TameNewlyLaunchedWindowAsync(
                launchedPid,
                target.ProcessName,
                existingWindows,
                prevForeground,
                gameProcessId,
                onRefreshHint,
                cancellationToken);

            return new LaunchPlayerResult(
                true,
                $"已在后台启动 {target.DisplayName}，正在等待媒体会话连接…",
                launchedPid,
                target.DisplayName,
                target.Key,
                target.ProcessName);
        }, cancellationToken).ConfigureAwait(false);
    }

    private static readonly object FileExistsCacheGate = new();
    private static readonly Dictionary<string, (bool Exists, long ExpireTick)> FileExistsCache = new(StringComparer.OrdinalIgnoreCase);

    private static bool CachedFileExists(string path)
    {
        var now = Environment.TickCount64;
        lock (FileExistsCacheGate)
        {
            if (FileExistsCache.TryGetValue(path, out var entry) && now < entry.ExpireTick)
            {
                return entry.Exists;
            }
        }

        var exists = File.Exists(path);
        lock (FileExistsCacheGate)
        {
            if (FileExistsCache.Count > 64)
            {
                FileExistsCache.Clear();
            }

            FileExistsCache[path] = (exists, now + 15_000);
        }

        return exists;
    }

    private static ResolvedLaunchTarget? ResolveBuiltInTarget(string key, Configuration config, bool allowSyncScan)
    {
        var preset = BuiltInPresets.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));
        if (preset is null)
        {
            return null;
        }

        // Respect per-preset manual path override if configured and valid.
        if (config.QuickLaunchPlayerPaths is not null
            && config.QuickLaunchPlayerPaths.TryGetValue(preset.Key, out var manualPath)
            && !string.IsNullOrWhiteSpace(manualPath))
        {
            var cleaned = NormalizeExecutablePath(manualPath);
            if (!string.IsNullOrWhiteSpace(cleaned) && CachedFileExists(cleaned))
            {
                var procName = Path.GetFileNameWithoutExtension(cleaned);
                return new ResolvedLaunchTarget(
                    preset.Key,
                    preset.DisplayName,
                    cleaned,
                    ProtocolUri: null,
                    Arguments: preset.ExtraSilentArgs,
                    ProcessName: string.IsNullOrWhiteSpace(procName) ? preset.ProcessName : procName,
                    IsCustomPath: true);
            }
        }

        var (exePath, protocolUri) = GetOrDiscoverBuiltIn(preset, allowSyncScan);
        return new ResolvedLaunchTarget(
            preset.Key,
            preset.DisplayName,
            exePath,
            protocolUri,
            Arguments: preset.ExtraSilentArgs,
            ProcessName: preset.ProcessName,
            IsCustomPath: false);
    }

    private static ResolvedLaunchTarget ResolveCustomTarget(Configuration config)
    {
        var cleaned = NormalizeExecutablePath(config.QuickLaunchCustomPath);
        var valid = !string.IsNullOrWhiteSpace(cleaned)
            && cleaned.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            && CachedFileExists(cleaned);
        var name = valid ? Path.GetFileNameWithoutExtension(cleaned) : string.Empty;
        var displayName = string.IsNullOrWhiteSpace(name) ? "自定义播放器" : name;
        return new ResolvedLaunchTarget(
            CustomKey,
            displayName,
            valid ? cleaned : null,
            ProtocolUri: null,
            Arguments: config.QuickLaunchCustomArgs ?? string.Empty,
            ProcessName: string.IsNullOrWhiteSpace(name) ? null : name,
            IsCustomPath: true);
    }

    private static (string? ExePath, string? ProtocolUri) GetOrDiscoverBuiltIn(QuickLaunchPreset preset, bool allowSyncScan)
    {
        var now = Environment.TickCount64;
        (string? ExePath, string? ProtocolUri, long UpdatedTick) cached = default;
        var hasCached = false;
        var isFresh = false;
        lock (CacheGate)
        {
            hasCached = DiscoveryCache.TryGetValue(preset.Key, out cached);
            // Installed music players rarely change during a game session;
            // keep discovery cached for 10 minutes instead of rescanning the full Uninstall registry every 30s.
            isFresh = hasCached && cached.UpdatedTick != 0 && now - cached.UpdatedTick < 600_000;
        }

        if (isFresh)
        {
            return (cached.ExePath, cached.ProtocolUri);
        }

        if (!allowSyncScan)
        {
            RequestBackgroundRefresh();
            return hasCached ? (cached.ExePath, cached.ProtocolUri) : (null, null);
        }

        var scanGen = Volatile.Read(ref cacheGeneration);
        var discovered = DiscoverBuiltInUncached(preset);
        var completedAt = Environment.TickCount64;
        lock (CacheGate)
        {
            if (scanGen == Volatile.Read(ref cacheGeneration))
            {
                DiscoveryCache[preset.Key] = (discovered.ExePath, discovered.ProtocolUri, completedAt);
            }
        }

        return discovered;
    }

    private static (string? ExePath, string? ProtocolUri) DiscoverBuiltInUncached(QuickLaunchPreset preset)
    {
        // 1. Running process (fast, 100% accurate if already open).
        var fromRunning = TryFindFromRunningProcess(preset.ProcessName);
        if (fromRunning is not null)
        {
            return (fromRunning, null);
        }

        // 2. Windows App Paths registry.
        var fromAppPaths = TryFindFromAppPaths(preset.ExeName);
        if (fromAppPaths is not null)
        {
            return (fromAppPaths, null);
        }

        // 3. Registered URI scheme shell\open\command or Store URL Protocol registration
        // (e.g. orpheus://, kugou://, qqmusic://, spotify:, music:).
        string? registeredScheme = null;
        foreach (var scheme in preset.UriSchemes)
        {
            var command = TryReadProtocolCommand(scheme);
            if (!string.IsNullOrWhiteSpace(command))
            {
                registeredScheme ??= scheme + ":";
                var parsedExe = ExtractExecutablePathFromCommand(command);
                if (!string.IsNullOrWhiteSpace(parsedExe)
                    && string.Equals(Path.GetFileName(parsedExe), preset.ExeName, StringComparison.OrdinalIgnoreCase)
                    && !parsedExe.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase)
                    && File.Exists(parsedExe))
                {
                    return (parsedExe, null);
                }
            }
            else if (registeredScheme is null && IsProtocolSchemeRegistered(scheme))
            {
                registeredScheme = scheme + ":";
            }
        }

        // 4. Uninstall registry entries (DisplayIcon / InstallLocation / UninstallString).
        var fromUninstall = TryFindFromUninstallRegistry(preset);
        if (fromUninstall is not null)
        {
            return (fromUninstall, null);
        }

        // 5. Well-known local install directories.
        var fromCommon = TryFindFromCommonDirectories(preset.FallbackRelativePaths);
        if (fromCommon is not null)
        {
            return (fromCommon, null);
        }

        // 6. Store / URI protocol fallback (e.g., Microsoft Store Spotify / Apple Music).
        if (registeredScheme is not null)
        {
            return (null, registeredScheme);
        }

        return (null, null);
    }

    private static string? TryFindFromRunningProcess(string processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return null;
        }

        Process[] processes;
        try
        {
            processes = Process.GetProcessesByName(processName);
        }
        catch
        {
            return null;
        }

        try
        {
            string? fallbackPath = null;
            foreach (var p in processes)
            {
                try
                {
                    var path = p.MainModule?.FileName;
                    if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                    {
                        continue;
                    }

                    var normalized = PreferParentLauncherIfVersioned(path);
                    if (HasRealPlayerUiWindow(p.Id, processName))
                    {
                        return normalized;
                    }

                    fallbackPath ??= normalized;
                }
                catch
                {
                }
            }

            return fallbackPath;
        }
        finally
        {
            foreach (var p in processes)
            {
                try { p.Dispose(); } catch { }
            }
        }
    }

    /// <summary>
    /// Players like KuGou ship a stable launcher (e.g. KGMusic\KuGou.exe) that
    /// spawns a versioned binary (e.g. KGMusic\20.1.75.28047\KuGou.exe). Prefer
    /// the parent launcher when present so updates never break cached paths.
    /// </summary>
    private static string PreferParentLauncherIfVersioned(string exePath)
    {
        try
        {
            var fileName = Path.GetFileName(exePath);
            var dir = Path.GetDirectoryName(exePath);
            var parentDir = string.IsNullOrWhiteSpace(dir) ? null : Path.GetDirectoryName(dir);
            if (!string.IsNullOrWhiteSpace(fileName) && !string.IsNullOrWhiteSpace(parentDir))
            {
                var parentExe = Path.Combine(parentDir, fileName);
                if (File.Exists(parentExe))
                {
                    return parentExe;
                }
            }
        }
        catch
        {
        }

        return exePath;
    }

    private static string? TryFindFromAppPaths(string exeName)
    {
        if (string.IsNullOrWhiteSpace(exeName))
        {
            return null;
        }

        var subKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + exeName;
        foreach (var (hive, view) in new[]
        {
            (RegistryHive.CurrentUser, RegistryView.Default),
            (RegistryHive.LocalMachine, RegistryView.Registry64),
            (RegistryHive.LocalMachine, RegistryView.Registry32),
        })
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var key = baseKey.OpenSubKey(subKey);
                var raw = key?.GetValue(null) as string;
                var parsed = ExtractExecutablePathFromCommand(raw);
                if (!string.IsNullOrWhiteSpace(parsed) && File.Exists(parsed))
                {
                    return parsed;
                }
            }
            catch
            {
            }
        }

        return null;
    }

    private static string? TryReadProtocolCommand(string scheme)
    {
        var subKey = $@"SOFTWARE\Classes\{scheme}\shell\open\command";
        foreach (var (hive, view) in new[]
        {
            (RegistryHive.CurrentUser, RegistryView.Default),
            (RegistryHive.LocalMachine, RegistryView.Registry64),
            (RegistryHive.LocalMachine, RegistryView.Registry32),
        })
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var key = baseKey.OpenSubKey(subKey);
                var raw = key?.GetValue(null) as string;
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    return raw;
                }
            }
            catch
            {
            }
        }

        return null;
    }

    private static bool IsProtocolSchemeRegistered(string scheme)
    {
        var subKey = $@"SOFTWARE\Classes\{scheme}";
        foreach (var (hive, view) in new[]
        {
            (RegistryHive.CurrentUser, RegistryView.Default),
            (RegistryHive.LocalMachine, RegistryView.Registry64),
            (RegistryHive.LocalMachine, RegistryView.Registry32),
        })
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var key = baseKey.OpenSubKey(subKey);
                if (key is null)
                {
                    continue;
                }

                if (key.GetValue("URL Protocol") is not null)
                {
                    return true;
                }

                using var openCmd = key.OpenSubKey(@"shell\open\command");
                if (openCmd?.GetValue("DelegateExecute") is string de && !string.IsNullOrWhiteSpace(de))
                {
                    return true;
                }
            }
            catch
            {
            }
        }

        return false;
    }

    private static string? TryFindFromUninstallRegistry(QuickLaunchPreset preset)
    {
        const string uninstallPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        foreach (var (hive, view) in new[]
        {
            (RegistryHive.LocalMachine, RegistryView.Registry64),
            (RegistryHive.LocalMachine, RegistryView.Registry32),
            (RegistryHive.CurrentUser, RegistryView.Default),
        })
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var uninstallRoot = baseKey.OpenSubKey(uninstallPath);
                if (uninstallRoot is null)
                {
                    continue;
                }

                foreach (var subName in uninstallRoot.GetSubKeyNames())
                {
                    try
                    {
                        using var entry = uninstallRoot.OpenSubKey(subName);
                        if (entry is null)
                        {
                            continue;
                        }

                        var displayName = entry.GetValue("DisplayName") as string ?? string.Empty;
                        var matches = preset.UninstallKeywords.Any(kw =>
                            displayName.Contains(kw, StringComparison.OrdinalIgnoreCase)
                            || subName.Contains(kw, StringComparison.OrdinalIgnoreCase));
                        if (!matches)
                        {
                            continue;
                        }

                        var displayIcon = ExtractExecutablePathFromCommand(entry.GetValue("DisplayIcon") as string);
                        if (!string.IsNullOrWhiteSpace(displayIcon)
                            && string.Equals(Path.GetFileName(displayIcon), preset.ExeName, StringComparison.OrdinalIgnoreCase)
                            && File.Exists(displayIcon))
                        {
                            return displayIcon;
                        }

                        var installLoc = NormalizeExecutablePath(entry.GetValue("InstallLocation") as string);
                        if (!string.IsNullOrWhiteSpace(installLoc))
                        {
                            var candidate = Path.Combine(installLoc, preset.ExeName);
                            if (File.Exists(candidate))
                            {
                                return candidate;
                            }
                        }

                        var uninstallCmd = ExtractExecutablePathFromCommand(entry.GetValue("UninstallString") as string);
                        if (!string.IsNullOrWhiteSpace(uninstallCmd))
                        {
                            var uninstallDir = Path.GetDirectoryName(uninstallCmd);
                            if (!string.IsNullOrWhiteSpace(uninstallDir))
                            {
                                var candidate = Path.Combine(uninstallDir, preset.ExeName);
                                if (File.Exists(candidate))
                                {
                                    return candidate;
                                }
                            }
                        }
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
            }
        }

        return null;
    }

    private static string? TryFindFromCommonDirectories(string[] relativePaths)
    {
        if (relativePaths.Length == 0)
        {
            return null;
        }

        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        };

        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            foreach (var rel in relativePaths)
            {
                var candidate = Path.Combine(root, rel);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Extracts a clean .exe path from Windows registry command lines, including
    /// quoted commands without trailing spaces (e.g. "D:\App\CloudMusic\cloudmusic.exe"--webcmd="%1")
    /// and DisplayIcon strings with icon indices (e.g. "D:\App\QQMusic\QQMusic.exe",0).
    /// </summary>
    internal static string? ExtractExecutablePathFromCommand(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();

        // Quoted executable path at start: "C:\Path With Spaces\app.exe"...
        if (trimmed.StartsWith('"'))
        {
            var endQuote = trimmed.IndexOf('"', 1);
            if (endQuote > 1)
            {
                var inner = trimmed.Substring(1, endQuote - 1).Trim();
                return StripIconIndex(inner);
            }
        }

        // Unquoted path containing ".exe"
        var exeIdx = trimmed.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeIdx >= 0)
        {
            var candidate = trimmed.Substring(0, exeIdx + 4).Trim().Trim('"', '\'');
            return StripIconIndex(candidate);
        }

        return StripIconIndex(trimmed.Trim('"', '\''));
    }

    private static string? StripIconIndex(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var comma = path.LastIndexOf(',');
        if (comma > 0 && comma < path.Length - 1)
        {
            var suffix = path[(comma + 1)..].Trim();
            if (int.TryParse(suffix, out _))
            {
                path = path[..comma].Trim();
            }
        }

        return Environment.ExpandEnvironmentVariables(path).Trim().Trim('"', '\'');
    }

    internal static string NormalizeExecutablePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        return Environment.ExpandEnvironmentVariables(path).Trim().Trim('"', '\'').Trim();
    }

    private static void TryAddProcessNameFromPath(HashSet<string> target, string? path)
    {
        var cleaned = NormalizeExecutablePath(path);
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return;
        }

        var name = Path.GetFileNameWithoutExtension(cleaned);
        if (!string.IsNullOrWhiteSpace(name))
        {
            target.Add(name);
        }
    }

    private static bool IsAnyProcessNameRunning(HashSet<string> processNames)
    {
        if (processNames.Count == 0)
        {
            return false;
        }

        Process[] all;
        try
        {
            all = Process.GetProcesses();
        }
        catch
        {
            return false;
        }

        var candidatePidsByName = new Dictionary<int, string>();
        try
        {
            foreach (var proc in all)
            {
                try
                {
                    var name = proc.ProcessName;
                    if (processNames.Contains(name))
                    {
                        candidatePidsByName[proc.Id] = name;
                    }
                }
                catch
                {
                }
            }
        }
        finally
        {
            foreach (var proc in all)
            {
                try { proc.Dispose(); } catch { }
            }
        }

        if (candidatePidsByName.Count == 0)
        {
            return false;
        }

        // Chromium/CEF/Electron players (KuGou, NetEase, QQ Music, Spotify) often
        // leave orphaned windowless --type=renderer / --type=gpu-process child
        // processes behind after exit. Require a real player top-level UI window
        // (visible, minimized, or hidden to system tray) before treating the
        // player as actively running.
        return AnyPidHasRealPlayerUiWindow(candidatePidsByName);
    }

    private static bool HasRealPlayerUiWindow(int pid, string processName) =>
        AnyPidHasRealPlayerUiWindow(new Dictionary<int, string> { [pid] = processName });

    private static bool AnyPidHasRealPlayerUiWindow(Dictionary<int, string> pidsByName)
    {
        var found = false;
        EnumWindows(
            (hwnd, _) =>
            {
                if (GetWindowThreadProcessId(hwnd, out var owner) == 0
                    || !pidsByName.TryGetValue((int)owner, out var procName))
                {
                    return true;
                }

                if (string.Equals(procName, "KuGou", StringComparison.OrdinalIgnoreCase))
                {
                    // KuGou's main window (visible, minimized, or tray-hidden) always
                    // uses class "kugou_ui" with "酷狗音乐" in the title (excluding
                    // the desktop lyrics overlay window). Orphan CEF renderer/utility
                    // processes own no kugou_ui window at all.
                    if (string.Equals(GetWindowClassName(hwnd), "kugou_ui", StringComparison.Ordinal))
                    {
                        var title = GetWindowTitleText(hwnd);
                        if (title.Contains("酷狗音乐", StringComparison.Ordinal)
                            && !title.Contains("桌面歌词", StringComparison.Ordinal))
                        {
                            found = true;
                            return false;
                        }
                    }

                    return true;
                }

                // For other desktop players (NetEase, QQ Music, Spotify, Apple Music,
                // foobar2000, custom .exe), accept any real top-level UI window
                // (visible, minimized, or hidden to tray) that has normal UI
                // dimensions (>= 200x120) and either is visible or carries a title /
                // known player main-window class.
                if (HasNormalUiDimensions(hwnd))
                {
                    if (IsWindowVisible(hwnd)
                        || !string.IsNullOrWhiteSpace(GetWindowTitleText(hwnd))
                        || IsKnownPlayerMainWindowClass(GetWindowClassName(hwnd)))
                    {
                        found = true;
                        return false;
                    }
                }

                return true;
            },
            nint.Zero);
        return found;
    }

    private static bool HasNormalUiDimensions(nint hwnd)
    {
        if (!IsIconic(hwnd) && GetWindowRect(hwnd, out var rect))
        {
            if ((rect.Right - rect.Left) >= 200 && (rect.Bottom - rect.Top) >= 120)
            {
                return true;
            }
        }

        var placement = new WINDOWPLACEMENT
        {
            length = (uint)Marshal.SizeOf<WINDOWPLACEMENT>(),
        };
        if (GetWindowPlacement(hwnd, ref placement))
        {
            var w = placement.rcNormalPosition.Right - placement.rcNormalPosition.Left;
            var h = placement.rcNormalPosition.Bottom - placement.rcNormalPosition.Top;
            if (w >= 200 && h >= 120)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsKnownPlayerMainWindowClass(string className) =>
        className is "OrpheusBrowserHost" or "TXGuiFoundation" or "Chrome_WidgetWin_1" or "kugou_ui";

    private static string GetWindowClassName(nint hwnd)
    {
        var sb = new StringBuilder(128);
        return GetClassNameW(hwnd, sb, sb.Capacity) > 0 ? sb.ToString() : string.Empty;
    }

    private static string GetWindowTitleText(nint hwnd)
    {
        var sb = new StringBuilder(256);
        return GetWindowTextW(hwnd, sb, sb.Capacity) > 0 ? sb.ToString() : string.Empty;
    }

    private static readonly int[] NetEaseCdpCandidatePorts = [29223, 29224, 29225, 29226, 29227];

    /// <summary>
    /// Automatically attaches local-only Chromium DevTools arguments when
    /// launching NetEase Cloud Music so BetterMusicControl's built-in CDP
    /// fast-path activates seamlessly with zero user configuration.
    /// </summary>
    private static string BuildEffectiveLaunchArguments(ResolvedLaunchTarget target)
    {
        var baseArgs = target.Arguments?.Trim() ?? string.Empty;
        var isNetEase = string.Equals(target.Key, "netease", StringComparison.OrdinalIgnoreCase)
            || string.Equals(target.ProcessName, "cloudmusic", StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(target.ExecutablePath)
                && string.Equals(Path.GetFileName(target.ExecutablePath), "cloudmusic.exe", StringComparison.OrdinalIgnoreCase));

        if (!isNetEase || baseArgs.Contains("--remote-debugging-port", StringComparison.OrdinalIgnoreCase))
        {
            return baseArgs;
        }

        var port = PickAvailableLoopbackPort(NetEaseCdpCandidatePorts);
        if (port <= 0)
        {
            return baseArgs;
        }

        var cdpArgs = $"--remote-debugging-address=127.0.0.1 --remote-debugging-port={port}";
        return string.IsNullOrEmpty(baseArgs) ? cdpArgs : $"{baseArgs} {cdpArgs}";
    }

    private static int PickAvailableLoopbackPort(int[] candidates)
    {
        foreach (var port in candidates)
        {
            TcpListener? listener = null;
            try
            {
                listener = new TcpListener(IPAddress.Loopback, port);
                listener.Start();
                return port;
            }
            catch
            {
            }
            finally
            {
                try
                {
                    listener?.Stop();
                }
                catch
                {
                }
            }
        }

        return 0;
    }

    private static int? StartProcessMinimizedNoActivate(string exePath, string arguments, Action<string>? logWarn)
    {
        var workingDir = Path.GetDirectoryName(exePath);
        var commandLine = string.IsNullOrWhiteSpace(arguments)
            ? $"\"{exePath}\""
            : $"\"{exePath}\" {arguments}";

        var startup = new STARTUPINFO
        {
            cb = Marshal.SizeOf<STARTUPINFO>(),
            dwFlags = STARTF_USESHOWWINDOW,
            wShowWindow = SW_SHOWMINNOACTIVE,
        };

        var cmdBuilder = new StringBuilder(commandLine);
        if (CreateProcessW(
            exePath,
            cmdBuilder,
            nint.Zero,
            nint.Zero,
            bInheritHandles: false,
            dwCreationFlags: 0,
            nint.Zero,
            workingDir,
            ref startup,
            out var procInfo))
        {
            var pid = (int)procInfo.dwProcessId;
            if (procInfo.hThread != nint.Zero) CloseHandle(procInfo.hThread);
            if (procInfo.hProcess != nint.Zero) CloseHandle(procInfo.hProcess);
            return pid;
        }

        var lastError = Marshal.GetLastWin32Error();
        logWarn?.Invoke($"[QuickLaunch] CreateProcessW returned Win32 error {lastError}, falling back to ShellExecute.");

        using var fallback = Process.Start(new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = arguments,
            WorkingDirectory = string.IsNullOrWhiteSpace(workingDir) ? string.Empty : workingDir,
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Minimized,
        });
        return fallback?.Id;
    }

    private static async Task TameNewlyLaunchedWindowAsync(
        int? launchedPid,
        string? processName,
        HashSet<nint> preExistingWindows,
        nint prevForegroundHwnd,
        int gameProcessId,
        Action? onRefreshHint,
        CancellationToken cancellationToken)
    {
        try
        {
            var startedAt = Environment.TickCount64;
            // Multi-stage launchers (such as KuGou.exe spawning its versioned
            // subfolder KuGou.exe and a splash screen before kugou_ui) can take
            // 6-12 seconds on a cold launch to present their real main window.
            var deadline = startedAt + 14_500;
            long settleUntil = 0;
            var sawRealMainWindow = false;
            var isKugou = string.Equals(processName, "KuGou", StringComparison.OrdinalIgnoreCase);
            var minimizeAttempts = new Dictionary<nint, (int Count, long LastTick)>();
            var nextRefreshHint = startedAt + 1_000;

            while (!cancellationToken.IsCancellationRequested && Environment.TickCount64 < deadline)
            {
                await Task.Delay(110, cancellationToken).ConfigureAwait(false);
                var now = Environment.TickCount64;

                if (now >= nextRefreshHint)
                {
                    onRefreshHint?.Invoke();
                    nextRefreshHint = now + 1_000;
                }

                var candidatePids = CollectMatchingPids(launchedPid, processName);
                if (candidatePids.Count == 0)
                {
                    continue;
                }

                var newlyVisible = FindVisibleMainWindows(candidatePids, preExistingWindows);
                var minimizedAnyThisTick = false;
                foreach (var hwnd in newlyVisible)
                {
                    if (!sawRealMainWindow && GetWindowRect(hwnd, out var rc)
                        && (rc.Right - rc.Left) >= 500
                        && (rc.Bottom - rc.Top) >= 350)
                    {
                        sawRealMainWindow = true;
                    }

                    minimizeAttempts.TryGetValue(hwnd, out var info);
                    // Custom-chrome players like KuGou call ShowWindow(SW_SHOWNORMAL)
                    // repeatedly during cold initialization even when started minimized.
                    // Re-minimize up to 5 times during startup, then stop so later user
                    // Alt-Tab restores are never disturbed.
                    var maxRetries = isKugou ? 5 : 3;
                    if (info.Count >= maxRetries || (info.Count > 0 && now - info.LastTick < 260))
                    {
                        continue;
                    }

                    var cmd = info.Count == 0 ? SW_SHOWMINNOACTIVE : SW_MINIMIZE;
                    ShowWindowAsync(hwnd, cmd);
                    minimizeAttempts[hwnd] = (info.Count + 1, now);
                    minimizedAnyThisTick = true;
                }

                // If the launched player briefly grabbed foreground focus away from FFXIV,
                // restore focus back to our game window immediately.
                var currentFg = GetForegroundWindow();
                if (currentFg != nint.Zero && currentFg != prevForegroundHwnd)
                {
                    GetWindowThreadProcessId(currentFg, out var fgPid);
                    if (candidatePids.Contains((int)fgPid)
                        && prevForegroundHwnd != nint.Zero
                        && IsWindow(prevForegroundHwnd))
                    {
                        GetWindowThreadProcessId(prevForegroundHwnd, out var prevPid);
                        if ((int)prevPid == gameProcessId)
                        {
                            SetForegroundWindow(prevForegroundHwnd);
                        }
                    }
                }

                if (minimizedAnyThisTick)
                {
                    // Do not let an early splash screen cut the watch short before
                    // KuGou's real main window (>= 500x350) has appeared and settled.
                    settleUntil = Math.Max(settleUntil, now + (isKugou ? 3_500 : 2_800));
                }

                if (settleUntil > 0
                    && now >= settleUntil
                    && (!isKugou || sawRealMainWindow)
                    && now - startedAt >= 5_500)
                {
                    break;
                }
            }

            onRefreshHint?.Invoke();
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    private static HashSet<nint> SnapshotVisibleTopLevelWindows(string? processName)
    {
        var pids = CollectMatchingPids(null, processName);
        return pids.Count == 0 ? [] : FindVisibleMainWindows(pids, preExisting: null);
    }

    private static HashSet<int> CollectMatchingPids(int? launchedPid, string? processName)
    {
        var result = new HashSet<int>();
        if (launchedPid is > 0)
        {
            result.Add(launchedPid.Value);
        }

        if (string.IsNullOrWhiteSpace(processName))
        {
            return result;
        }

        Process[] procs;
        try
        {
            procs = Process.GetProcessesByName(processName);
        }
        catch
        {
            return result;
        }

        try
        {
            foreach (var p in procs)
            {
                try { result.Add(p.Id); } catch { }
            }
        }
        finally
        {
            foreach (var p in procs)
            {
                try { p.Dispose(); } catch { }
            }
        }

        return result;
    }

    private static HashSet<nint> FindVisibleMainWindows(HashSet<int> pids, HashSet<nint>? preExisting)
    {
        var found = new HashSet<nint>();
        EnumWindows(
            (hwnd, _) =>
            {
                if (preExisting is not null && preExisting.Contains(hwnd))
                {
                    return true;
                }

                if (!IsWindowVisible(hwnd) || IsIconic(hwnd))
                {
                    return true;
                }

                GetWindowThreadProcessId(hwnd, out var pid);
                if (!pids.Contains((int)pid))
                {
                    return true;
                }

                // Skip tiny tray/tooltip/message helper windows.
                if (GetWindowRect(hwnd, out var rect))
                {
                    var w = rect.Right - rect.Left;
                    var h = rect.Bottom - rect.Top;
                    if (w < 160 || h < 100)
                    {
                        return true;
                    }
                }

                found.Add(hwnd);
                return true;
            },
            nint.Zero);
        return found;
    }

    private const int STARTF_USESHOWWINDOW = 0x00000001;
    private const short SW_MINIMIZE = 6;
    private const short SW_SHOWMINNOACTIVE = 7;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public nint lpReserved2;
        public nint hStdInput;
        public nint hStdOutput;
        public nint hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public nint hProcess;
        public nint hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private delegate bool EnumWindowsProc(nint hWnd, nint lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(
        string? lpApplicationName,
        StringBuilder? lpCommandLine,
        nint lpProcessAttributes,
        nint lpThreadAttributes,
        bool bInheritHandles,
        uint dwCreationFlags,
        nint lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint hObject);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindowAsync(nint hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPLACEMENT
    {
        public uint length;
        public uint flags;
        public uint showCmd;
        public POINT ptMinPosition;
        public POINT ptMaxPosition;
        public RECT rcNormalPosition;
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool GetWindowPlacement(nint hWnd, ref WINDOWPLACEMENT lpwndpl);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(nint hWnd, StringBuilder lpString, int nMaxCount);
}
