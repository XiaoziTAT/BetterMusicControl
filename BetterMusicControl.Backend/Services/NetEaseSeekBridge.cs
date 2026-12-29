using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace BetterMusicControl.Services;

/// <summary>
/// NetEase's SMTC timeline is unreliable: for some tracks it reports zero
/// duration/position and returns true from TryChangePlaybackPositionAsync
/// without actually seeking. The desktop client registers its own
/// orpheus://&lt;base64(JSON)&gt; protocol (cloudmusic.exe --webcmd) which does
/// perform a real seek (playing/setPlayingPosition -> DoSeek).
///
/// Any webcmd briefly shows the client window. Before sending, all cloudmusic
/// top-level windows are given an empty region so they cannot paint; a short
/// guard keeps that true, returns the previous focus, then restores the
/// original visibility state. Only the fixed seek command is ever issued.
/// </summary>
internal static class NetEaseSeekBridge
{
    // Shortened guard window (1.8s instead of 8.5s) and non-redundant region
    // blinding prevent DWM/UI stutter while still suppressing webcmd flashes.
    private const int GuardDurationMs = 1800;
    private const int SwHide = 0;
    private const int SwShownoactivate = 4;
    private const int SwMinimize = 6;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFramechanged = 0x0020;
    private const int GwlExStyle = -20;
    private const long WsExTopmost = 0x00000008L;
    private const long WsExNoActivate = 0x08000000L;
    private const long WsExLayered = 0x00080000L;
    private const uint LwaAlpha = 0x00000002;
    private const uint LsfwLock = 1;
    private const uint LsfwUnlock = 2;
    private const uint SeeMaskNoCloseProcess = 0x00000040;
    private const uint SeeMaskNoAsync = 0x00000100;
    private const uint SeeMaskFlagNoUi = 0x00000400;
    private const uint ForwarderExitWaitMs = 500;
    private static readonly IntPtr HwndTopmost = new(-1);

    private static readonly object Guard = new();
    private static readonly object SendSerializeLock = new();
    private static GuardContext? activeContext;
    private static Thread? guardThread;
    private static bool isShutDown;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellExecuteInfo
    {
        public int CbSize;
        public uint FMask;
        public IntPtr Hwnd;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Verb;
        [MarshalAs(UnmanagedType.LPWStr)] public string? File;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Parameters;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Directory;
        public int Show;
        public IntPtr HInstApp;
        public IntPtr IdList;
        [MarshalAs(UnmanagedType.LPWStr)] public string? ClassName;
        public IntPtr ClassKey;
        public uint HotKey;
        public IntPtr Icon;
        public IntPtr Process;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ShellExecuteExW(ref ShellExecuteInfo executeInfo);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int command);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetLayeredWindowAttributes(
        IntPtr hWnd,
        uint crKey,
        byte bAlpha,
        uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool GetLayeredWindowAttributes(
        IntPtr hWnd,
        out uint crKey,
        out byte bAlpha,
        out uint dwFlags);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hWnd, IntPtr region, bool redraw);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtrW(IntPtr hWnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtrW(IntPtr hWnd, int index, IntPtr newValue);

    [DllImport("user32.dll")]
    private static extern bool LockSetForegroundWindow(uint lockCode);

    public static bool TrySeek(TimeSpan position)
    {
        var seconds = Math.Round(Math.Max(0.0, position.TotalSeconds), 3);
        var json = "{\"cmd\":\"seek\",\"value\":"
            + seconds.ToString("0.###", CultureInfo.InvariantCulture)
            + "}";
        return TrySend(json);
    }

    public static bool TrySetPlaybackMode(string mode)
    {
        if (mode is not ("cycle" or "single" or "random" or "order"))
        {
            return false;
        }

        // onWebMessage accepts these four lowercase values and maps them to
        // playCycle / playOneCycle / playRandom / playOrder. The client then
        // logs「播放模式切换」, which NetEasePlaybackLogReader reads back.
        var json = "{\"cmd\":\"mode\",\"value\":\"" + mode + "\"}";
        // The switchPlayingMode saga needs a paintable window. When NetEase was
        // already genuinely visible (not merely ghosted by an active guard), do
        // not empty its region for this command; fall back to the normal blinded
        // guard when it is hidden/minimized.
        bool sendDirect;
        lock (Guard)
        {
            if (isShutDown)
            {
                return false;
            }

            sendDirect = activeContext is { } ctx
                ? HasOriginallyVisibleMainWindow(ctx)
                : HasVisibleNetEaseWindow();
            if (sendDirect && activeContext is { } blindingCtx)
            {
                // Restore the blinded main window before sending direct mode switch so
                // switchPlayingMode's paintable-window requirement is satisfied.
                RestoreAll(blindingCtx);
                activeContext = null;
                Monitor.PulseAll(Guard);
            }
        }

        return sendDirect ? TrySendDirect(json) : TrySend(json);
    }

    public static bool TryPlaySong(string songId)
    {
        if (string.IsNullOrEmpty(songId) || songId.Any(character => !char.IsAsciiDigit(character)))
        {
            return false;
        }

        // play/song replaces the queue with this song and starts it. The
        // caller re-appends the rest of the playlist immediately afterwards.
        return TrySend("{\"cmd\":\"play\",\"type\":\"song\",\"id\":\"" + songId + "\"}");
    }

    public static bool TryPlayPlaylist(string playlistId)
    {
        if (string.IsNullOrEmpty(playlistId) || playlistId.Any(character => !char.IsAsciiDigit(character)))
        {
            return false;
        }

        return TrySend("{\"cmd\":\"play\",\"type\":\"playlist\",\"id\":\"" + playlistId + "\"}");
    }

    /// <summary>
    /// Clears NetEase's active playingList via its official onWebMessage
    /// handler (<c>playingList/clearCurPlayingList</c>) so a subsequent
    /// <see cref="TryPlaySong"/> starts directly on the clicked track with zero
    /// leftover songs from the previous playlist and without playing track #1.
    /// </summary>
    public static bool TryClearPlayingList() =>
        TrySend("{\"cmd\":\"playingList\",\"type\":\"clear\"}");

    public static bool TryPlaylistAddToNext(IReadOnlyList<string> songIds)
    {
        if (songIds.Count == 0)
        {
            return true;
        }

        var value = new StringBuilder(songIds.Count * 14);
        value.Append('[');
        for (var index = 0; index < songIds.Count; index++)
        {
            var songId = songIds[index];
            if (string.IsNullOrEmpty(songId) || songId.Any(character => !char.IsAsciiDigit(character)))
            {
                return false;
            }

            if (index > 0)
            {
                value.Append(',');
            }

            value.Append('"').Append(songId).Append('"');
        }

        value.Append(']');
        return TrySend("{\"cmd\":\"playingList\",\"type\":\"addToNext\",\"value\":" + value + "}");
    }

    public static bool TryResume() => TrySend("{\"cmd\":\"resume\"}");

    private static bool TrySend(string json)
    {
        var uri = "orpheus://" + Convert.ToBase64String(Encoding.UTF8.GetBytes(json));

        // Serialize consecutive orpheus:// --webcmd launches and wait for the
        // short-lived forwarder process to finish handing off its IPC message
        // so back-to-back commands (e.g. playingList/clear -> play/song ->
        // addToNext) never collide on NetEase's single-instance IPC check.
        lock (SendSerializeLock)
        {
            var spawnedProcess = IntPtr.Zero;
            try
            {
                lock (Guard)
                {
                    if (isShutDown)
                    {
                        return false;
                    }

                    var processIds = GetNetEaseProcessIds();
                    if (processIds.Count == 0)
                    {
                        return false;
                    }

                    // NetEase's white border/frame windows (OrpheusShadow) are
                    // re-shown by the client after webcmd. Mute them before sending and
                    // never un-mute them (they are not part of the normal content).
                    MuteShadowWindows(processIds);

                    var isNew = activeContext is null;
                    var context = activeContext ??= new GuardContext
                    {
                        ForegroundBefore = GetForegroundWindow(),
                    };
                    lock (context.Sync)
                    {
                        foreach (var pid in processIds)
                        {
                            context.ProcessIds.Add(pid);
                        }
                    }

                    if (isNew)
                    {
                        CaptureInitialWindows(context);
                    }

                    BlindWindows(context);
                    context.LastSeekTicks = Environment.TickCount64;
                    if (!context.LockedForeground && LockSetForegroundWindow(LsfwLock))
                    {
                        context.LockedForeground = true;
                    }

                    // Keep the game as the shell owner and request a non-activating
                    // launch. The protocol handler may still briefly notify Explorer,
                    // so the guard immediately restores the original foreground when
                    // the taskbar or a CloudMusic window wins focus.
                    if (!TryShellExecuteNoActivate(context.ForegroundBefore, uri, out spawnedProcess))
                    {
                        if (isNew && !context.GuardStarted)
                        {
                            RestoreAll(context);
                            activeContext = null;
                        }

                        return false;
                    }

                    if (!context.GuardStarted)
                    {
                        context.GuardStarted = true;
                        var guard = new Thread(() => GuardLoop(context))
                        {
                            IsBackground = true,
                            Name = "MediaControlOverlay.NetEaseSeekGuard",
                        };
                        guardThread = guard;
                        guard.Start();
                    }

                    RestoreFocusIfStolen(context);
                }

                // Wait outside Guard lock so GuardLoop can keep blinding &
                // restoring focus freely while the forwarder delivers IPC.
                WaitForForwarderExit(spawnedProcess);
                return true;
            }
            finally
            {
                if (spawnedProcess != IntPtr.Zero)
                {
                    CloseHandle(spawnedProcess);
                }
            }
        }
    }

    private static bool TrySendDirect(string json)
    {
        lock (SendSerializeLock)
        {
            lock (Guard)
            {
                if (isShutDown)
                {
                    return false;
                }
            }

            var uri = "orpheus://" + Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
            var spawnedProcess = IntPtr.Zero;
            try
            {
                if (!TryShellExecuteNoActivate(GetForegroundWindow(), uri, out spawnedProcess))
                {
                    return false;
                }

                WaitForForwarderExit(spawnedProcess);
                return true;
            }
            finally
            {
                if (spawnedProcess != IntPtr.Zero)
                {
                    CloseHandle(spawnedProcess);
                }
            }
        }
    }

    private static bool TryShellExecuteNoActivate(IntPtr owner, string uri, out IntPtr processHandle)
    {
        processHandle = IntPtr.Zero;
        var executeInfo = new ShellExecuteInfo
        {
            CbSize = Marshal.SizeOf<ShellExecuteInfo>(),
            FMask = SeeMaskNoCloseProcess | SeeMaskNoAsync | SeeMaskFlagNoUi,
            Hwnd = owner,
            Verb = "open",
            File = uri,
            Show = SwShownoactivate,
        };

        try
        {
            var ok = ShellExecuteExW(ref executeInfo)
                && executeInfo.HInstApp.ToInt64() > 32;
            if (ok)
            {
                processHandle = executeInfo.Process;
                return true;
            }

            if (executeInfo.Process != IntPtr.Zero)
            {
                CloseHandle(executeInfo.Process);
            }

            return false;
        }
        catch
        {
            if (executeInfo.Process != IntPtr.Zero)
            {
                CloseHandle(executeInfo.Process);
            }

            return false;
        }
    }

    private static void WaitForForwarderExit(IntPtr processHandle)
    {
        if (processHandle == IntPtr.Zero)
        {
            return;
        }

        try
        {
            WaitForSingleObject(processHandle, ForwarderExitWaitMs);
        }
        catch
        {
        }
    }

    private static bool HasOriginallyVisibleMainWindow(GuardContext context)
    {
        lock (context.Sync)
        {
            foreach (var state in context.Windows.Values)
            {
                if (state.WasVisible
                    && !state.WasIconic
                    && !state.IsShadow
                    && state.ClassName is "OrpheusBrowserHost" or "MiniPlayer")
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool HasVisibleNetEaseWindow()
    {
        try
        {
            var pids = new HashSet<uint>();
            foreach (var process in Process.GetProcessesByName("cloudmusic"))
            {
                using (process)
                {
                    pids.Add((uint)process.Id);
                }
            }

            if (pids.Count == 0)
            {
                return false;
            }

            var found = false;
            EnumWindows(
                (handle, _) =>
                {
                    GetWindowThreadProcessId(handle, out var pid);
                    if (!pids.Contains(pid))
                    {
                        return true;
                    }

                    if (!IsWindowVisible(handle) || IsIconic(handle))
                    {
                        return true;
                    }

                    var cls = GetWindowClassName(handle);
                    if (cls is "OrpheusBrowserHost" or "MiniPlayer")
                    {
                        found = true;
                        return false;
                    }

                    return true;
                },
                IntPtr.Zero);

            return found;
        }
        catch
        {
        }

        return false;
    }

    public static void Cancel()
    {
        lock (Guard)
        {
            if (activeContext is { } context)
            {
                RestoreAll(context);
                activeContext = null;
                Monitor.PulseAll(Guard);
            }
        }
    }

    public static void Reset()
    {
        lock (Guard)
        {
            isShutDown = false;
        }
    }

    public static void Shutdown()
    {
        Thread? threadToJoin;
        lock (Guard)
        {
            isShutDown = true;
            if (activeContext is { } context)
            {
                RestoreAll(context);
                activeContext = null;
            }

            threadToJoin = guardThread;
            Monitor.PulseAll(Guard);
        }

        if (threadToJoin is not null && threadToJoin != Thread.CurrentThread)
        {
            try
            {
                threadToJoin.Join(300);
            }
            catch
            {
            }
        }
    }

    private static void GuardLoop(GuardContext context)
    {
        try
        {
            while (true)
            {
                lock (Guard)
                {
                    if (!ReferenceEquals(activeContext, context) || isShutDown)
                    {
                        return;
                    }

                    Monitor.Wait(Guard, 40);
                    if (!ReferenceEquals(activeContext, context) || isShutDown)
                    {
                        return;
                    }

                    if (Environment.TickCount64 - context.LastSeekTicks >= GuardDurationMs)
                    {
                        RestoreAll(context);
                        activeContext = null;
                        return;
                    }

                    // Keep window ghosting & focus restore serialized with Cancel()
                    // so unload can never race and leave NetEase permanently transparent.
                    BlindWindows(context);
                    RestoreFocusIfStolen(context);
                }
            }
        }
        catch
        {
            lock (Guard)
            {
                if (ReferenceEquals(activeContext, context))
                {
                    try
                    {
                        RestoreAll(context);
                    }
                    catch
                    {
                    }

                    activeContext = null;
                }
            }
        }
    }

    private static void CaptureInitialWindows(GuardContext context)
    {
        foreach (var handle in EnumerateProcessWindows(context))
        {
            var className = GetWindowClassName(handle);
            if (IsDesktopLyricsClassName(className))
            {
                // Never blind or z-reorder NetEase's floating desktop lyrics overlay.
                continue;
            }

            var exStyle = GetWindowLongPtrW(handle, GwlExStyle).ToInt64();
            lock (context.Sync)
            {
                context.Windows[handle] = new WindowState
                {
                    ClassName = className,
                    WasVisible = IsWindowVisible(handle),
                    WasIconic = IsIconic(handle),
                    OriginalExStyle = exStyle,
                    WasTopmost = (exStyle & WsExTopmost) != 0,
                    StyleCaptured = true,
                    IsShadow = IsShadowClassName(className),
                };
                CaptureLayerState(context.Windows[handle], handle);
            }
        }
    }

    private static void BlindWindows(GuardContext context)
    {
        foreach (var handle in EnumerateProcessWindows(context))
        {
            var className = GetWindowClassName(handle);
            if (IsDesktopLyricsClassName(className))
            {
                continue;
            }

            lock (context.Sync)
            {
                if (!context.Windows.ContainsKey(handle))
                {
                    // A window created/revealed by the client's show effect was
                    // not there before the seek. Treat it as originally hidden.
                    // Remember its original style so WS_EX_NOACTIVATE can be
                    // removed reliably.
                    var exStyle = GetWindowLongPtrW(handle, GwlExStyle).ToInt64();
                    context.Windows[handle] = new WindowState
                    {
                        ClassName = className,
                        WasVisible = false,
                        WasIconic = false,
                        OriginalExStyle = exStyle,
                        WasTopmost = (exStyle & WsExTopmost) != 0,
                        StyleCaptured = true,
                        IsShadow = IsShadowClassName(className),
                    };
                    CaptureLayerState(context.Windows[handle], handle);
                }

                var needsRegionBlind = false;
                if (context.Windows.TryGetValue(handle, out var state) && state.StyleCaptured)
                {
                    if (!state.AddedNoActivate)
                    {
                        var currentStyle = GetWindowLongPtrW(handle, GwlExStyle).ToInt64();
                        if ((currentStyle & WsExNoActivate) == 0)
                        {
                            SetWindowLongPtrW(handle, GwlExStyle, new IntPtr(currentStyle | WsExNoActivate));
                            if ((GetWindowLongPtrW(handle, GwlExStyle).ToInt64() & WsExNoActivate) != 0)
                            {
                                state.AddedNoActivate = true;
                            }
                        }
                    }

                    if (!state.GhostApplied && ShouldGhostWindow(handle))
                    {
                        state.GhostApplied = TryGhost(handle);
                    }

                    if (!state.RegionBlinded)
                    {
                        state.RegionBlinded = true;
                        needsRegionBlind = true;
                    }
                }

                if (needsRegionBlind)
                {
                    ApplyEmptyRegion(handle);
                }
            }
        }
    }

    private static void RestoreAll(GuardContext context)
    {
        Dictionary<IntPtr, WindowState> states;
        uint[] processIds;
        lock (context.Sync)
        {
            states = new Dictionary<IntPtr, WindowState>(context.Windows);
            processIds = context.ProcessIds.ToArray();
        }

        foreach (var pair in states)
        {
            var handle = pair.Key;
            var state = pair.Value;
            if (!IsWindow(handle))
            {
                continue;
            }

            if (state.WasVisible && !state.WasIconic)
            {
                // Originally fully visible: keep it visible, only restore pixels.
            }
            else if (state.WasIconic)
            {
                if (IsWindowVisible(handle) && !IsIconic(handle))
                {
                    ShowWindow(handle, SwMinimize);
                }
            }
            else
            {
                if (IsWindowVisible(handle))
                {
                    ShowWindow(handle, SwHide);
                }
            }
        }

        foreach (var handle in EnumerateProcessWindows(context).Concat(states.Keys).Distinct())
        {
            if (!IsWindow(handle))
            {
                continue;
            }

            var className = states.TryGetValue(handle, out var knownState) && knownState.ClassName.Length > 0
                ? knownState.ClassName
                : GetWindowClassName(handle);
            if (IsDesktopLyricsClassName(className))
            {
                continue;
            }

            var wasTopmost = knownState?.WasTopmost ?? ((GetWindowLongPtrW(handle, GwlExStyle).ToInt64() & WsExTopmost) != 0);
            if (!wasTopmost
                && (!states.TryGetValue(handle, out var state) || (state.WasVisible && !state.WasIconic))
                && context.ForegroundBefore != IntPtr.Zero
                && context.ForegroundBefore != handle
                && IsWindow(context.ForegroundBefore)
                && IsCloudmusicWindow(handle, processIds)
                && !IsCloudmusicWindow(context.ForegroundBefore, processIds))
            {
                SetWindowPos(
                    handle,
                    context.ForegroundBefore,
                    0,
                    0,
                    0,
                    0,
                    SwpNoMove | SwpNoSize | SwpNoActivate);
            }

            if (states.TryGetValue(handle, out var styleState)
                && styleState.AddedNoActivate
                && styleState.StyleCaptured
                && !styleState.GhostApplied)
            {
                SetWindowLongPtrW(handle, GwlExStyle, new IntPtr(styleState.OriginalExStyle));
                styleState.AddedNoActivate = false;
            }

            // An empty region belongs to the window until replaced. Remove it
            // only after restoring the original show state, so hidden/minimized
            // windows never flash during the final frame.
            // OrpheusShadow border windows are the exception: re-enabling
            // their region instantly restores the white frame that the seek
            // show-effect had just revealed. Keep them muted permanently.
            var isShadow = (states.TryGetValue(handle, out var shadowState) && shadowState.IsShadow)
                || IsShadowClassName(className);
            if (!isShadow)
            {
                SetWindowRgn(handle, IntPtr.Zero, true);
            }

            if (states.TryGetValue(handle, out var ghostState) && ghostState.GhostApplied)
            {
                RestoreGhost(handle, ghostState);
                ghostState.GhostApplied = false;
            }

            // SetWindowLongPtrW cannot restore WS_EX_TOPMOST on Win32; re-assert via SetWindowPos if needed.
            if (wasTopmost && (GetWindowLongPtrW(handle, GwlExStyle).ToInt64() & WsExTopmost) == 0)
            {
                SetWindowPos(handle, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
            }
        }

        if (context.LockedForeground)
        {
            LockSetForegroundWindow(LsfwUnlock);
            context.LockedForeground = false;
        }

        var foreground = GetForegroundWindow();
        if (context.ForegroundBefore != IntPtr.Zero
            && IsWindow(context.ForegroundBefore)
            && foreground != context.ForegroundBefore
            && (IsCloudmusicWindow(foreground, processIds)
                || IsShellTaskbarWindow(foreground)))
        {
            ForceForeground(context.ForegroundBefore);
        }
    }

    private static void RestoreFocusIfStolen(GuardContext context)
    {
        if (context.ForegroundBefore == IntPtr.Zero || !IsWindow(context.ForegroundBefore))
        {
            return;
        }

        var foreground = GetForegroundWindow();
        if (foreground == context.ForegroundBefore)
        {
            return;
        }

        uint[] processIds;
        lock (context.Sync)
        {
            processIds = context.ProcessIds.ToArray();
        }

        if (IsCloudmusicWindow(foreground, processIds)
            || IsShellTaskbarWindow(foreground))
        {
            ForceForeground(context.ForegroundBefore);
        }
    }

    private static void ApplyEmptyRegion(IntPtr handle)
    {
        if (handle == IntPtr.Zero || !IsWindow(handle))
        {
            return;
        }

        var region = CreateRectRgn(0, 0, 0, 0);
        if (region == IntPtr.Zero)
        {
            return;
        }

        if (SetWindowRgn(handle, region, false) == 0)
        {
            DeleteObject(region);
        }
    }

    private static List<IntPtr> EnumerateProcessWindows(GuardContext context)
    {
        uint[] processIds;
        lock (context.Sync)
        {
            processIds = context.ProcessIds.ToArray();
        }

        var handles = new List<IntPtr>();
        EnumWindows(
            (handle, _) =>
            {
                GetWindowThreadProcessId(handle, out var processId);
                if (Array.IndexOf(processIds, processId) >= 0)
                {
                    handles.Add(handle);
                }

                return true;
            },
            IntPtr.Zero);
        return handles;
    }

    private static HashSet<uint> GetNetEaseProcessIds()
    {
        var result = new HashSet<uint>();
        try
        {
            foreach (var process in Process.GetProcessesByName("cloudmusic"))
            {
                result.Add((uint)process.Id);
                process.Dispose();
            }
        }
        catch
        {
            // Fall back to identifying NetEase's top-level windows below.
        }

        if (result.Count > 0)
        {
            return result;
        }

        // Fallback only when Process.GetProcessesByName found nothing:
        // recover NetEase PID via top-level window classes with a single reused StringBuilder.
        try
        {
            var className = new StringBuilder(96);
            EnumWindows(
                (handle, _) =>
                {
                    className.Clear();
                    GetClassNameW(handle, className, className.Capacity);
                    var name = className.ToString();
                    if (name is "OrpheusBrowserHost"
                        || name.StartsWith("OrpheusShadow", StringComparison.OrdinalIgnoreCase))
                    {
                        GetWindowThreadProcessId(handle, out var processId);
                        if (processId != 0)
                        {
                            result.Add(processId);
                        }
                    }

                    return true;
                },
                IntPtr.Zero);
        }
        catch
        {
            // No window fallback available.
        }

        return result;
    }

    private static string GetWindowClassName(IntPtr handle)
    {
        try
        {
            var builder = new StringBuilder(96);
            GetClassNameW(handle, builder, builder.Capacity);
            return builder.ToString();
        }
        catch
        {
            return string.Empty;
        }
    }

    private static bool IsShadowClassName(string name) =>
        name.Contains("Shadow", StringComparison.OrdinalIgnoreCase);

    private static bool IsDesktopLyricsClassName(string name) =>
        string.Equals(name, "DesktopLyrics", StringComparison.Ordinal);

    private static void CaptureLayerState(WindowState state, IntPtr handle)
    {
        state.WasLayered = (state.OriginalExStyle & WsExLayered) != 0;
        state.HadLayeredAttributes = false;
        state.OriginalColorKey = 0;
        state.OriginalAlpha = 255;
        state.OriginalLayerFlags = LwaAlpha;
        if (state.WasLayered
            && GetLayeredWindowAttributes(handle, out var colorKey, out var alpha, out var flags))
        {
            state.HadLayeredAttributes = true;
            state.OriginalColorKey = colorKey;
            state.OriginalAlpha = alpha;
            state.OriginalLayerFlags = flags;
        }
    }

    private static bool ShouldGhostWindow(IntPtr handle)
    {
        var name = GetWindowClassName(handle);
        return name is "OrpheusBrowserHost" or "MiniPlayer"
            || IsShadowClassName(name);
    }

    private static bool TryGhost(IntPtr handle)
    {
        try
        {
            if (!IsWindow(handle))
            {
                return false;
            }

            var exStyle = GetWindowLongPtrW(handle, GwlExStyle).ToInt64();
            if ((exStyle & WsExLayered) == 0)
            {
                SetWindowLongPtrW(handle, GwlExStyle, new IntPtr(exStyle | WsExLayered));
            }

            if (!SetLayeredWindowAttributes(handle, 0, 0, LwaAlpha))
            {
                if ((exStyle & WsExLayered) == 0)
                {
                    SetWindowLongPtrW(handle, GwlExStyle, new IntPtr(exStyle));
                }

                return false;
            }

            SetWindowPos(
                handle,
                IntPtr.Zero,
                0,
                0,
                0,
                0,
                SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFramechanged);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void RestoreGhost(IntPtr handle, WindowState state)
    {
        try
        {
            if (state.WasLayered)
            {
                if (state.HadLayeredAttributes)
                {
                    SetLayeredWindowAttributes(
                        handle,
                        state.OriginalColorKey,
                        state.OriginalAlpha,
                        state.OriginalLayerFlags);
                    SetWindowLongPtrW(handle, GwlExStyle, new IntPtr(state.OriginalExStyle));
                }
                else
                {
                    SetWindowLongPtrW(handle, GwlExStyle, new IntPtr(state.OriginalExStyle & ~WsExLayered));
                    SetWindowLongPtrW(handle, GwlExStyle, new IntPtr(state.OriginalExStyle));
                }
            }
            else
            {
                SetWindowLongPtrW(handle, GwlExStyle, new IntPtr(state.OriginalExStyle));
            }

            SetWindowPos(
                handle,
                IntPtr.Zero,
                0,
                0,
                0,
                0,
                SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFramechanged);
        }
        catch
        {
            // Best-effort restore.
        }
    }

    private static void MuteShadowWindows(HashSet<uint> processIds)
    {
        try
        {
            var ids = processIds.ToArray();
            EnumWindows(
                (handle, _) =>
                {
                    GetWindowThreadProcessId(handle, out var processId);
                    if (Array.IndexOf(ids, processId) >= 0
                        && IsShadowClassName(GetWindowClassName(handle)))
                    {
                        ApplyEmptyRegion(handle);
                    }

                    return true;
                },
                IntPtr.Zero);
        }
        catch
        {
            // Border suppression is best-effort.
        }
    }

    private static bool IsCloudmusicWindow(IntPtr handle, uint[] processIds)
    {
        if (handle == IntPtr.Zero)
        {
            return false;
        }

        GetWindowThreadProcessId(handle, out var processId);
        return Array.IndexOf(processIds, processId) >= 0;
    }

    private static bool IsShellTaskbarWindow(IntPtr handle)
    {
        if (handle == IntPtr.Zero)
        {
            return false;
        }

        var className = GetWindowClassName(handle);
        return className is "Shell_TrayWnd"
            or "Shell_SecondaryTrayWnd"
            or "Windows.UI.Core.CoreWindow"
            or "ApplicationFrameWindow";
    }

    private static bool ForceForeground(IntPtr target)
    {
        if (target == IntPtr.Zero || !IsWindow(target))
        {
            return false;
        }

        if (GetForegroundWindow() == target)
        {
            return true;
        }

        var currentThread = GetCurrentThreadId();
        var targetThread = GetWindowThreadProcessId(target, out _);
        var foreground = GetForegroundWindow();
        var foregroundThread = GetWindowThreadProcessId(foreground, out _);
        var attachedForeground = foregroundThread != 0 && AttachThreadInput(currentThread, foregroundThread, true);
        var attachedTarget = targetThread != 0 && targetThread != foregroundThread
            && AttachThreadInput(currentThread, targetThread, true);
        try
        {
            BringWindowToTop(target);
            SetForegroundWindow(target);
        }
        finally
        {
            if (attachedTarget)
            {
                AttachThreadInput(currentThread, targetThread, false);
            }

            if (attachedForeground)
            {
                AttachThreadInput(currentThread, foregroundThread, false);
            }
        }

        return GetForegroundWindow() == target;
    }

    private sealed class GuardContext
    {
        public readonly object Sync = new();
        public readonly Dictionary<IntPtr, WindowState> Windows = new();
        public readonly HashSet<uint> ProcessIds = new();
        public IntPtr ForegroundBefore;
        public long LastSeekTicks;
        public bool GuardStarted;
        public bool LockedForeground;
    }

    private sealed class WindowState
    {
        public string ClassName = string.Empty;
        public bool WasVisible;
        public bool WasIconic;
        public long OriginalExStyle;
        public bool WasTopmost;
        public bool StyleCaptured;
        public bool AddedNoActivate;
        public bool IsShadow;
        public bool WasLayered;
        public bool HadLayeredAttributes;
        public uint OriginalColorKey;
        public byte OriginalAlpha;
        public uint OriginalLayerFlags;
        public bool GhostApplied;
        public bool RegionBlinded;
    }
}
