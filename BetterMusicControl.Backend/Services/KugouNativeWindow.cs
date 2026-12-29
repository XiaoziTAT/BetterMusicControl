using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using BetterMusicControl.Core;

namespace BetterMusicControl.Services;

/// <summary>
/// Background KuGou controls that do not require foreground mouse/keyboard
/// input. Transport and playback-mode buttons are addressed with window-directed
/// messages to KuGou's own footer controls; playback mode then navigates KuGou's
/// verified native popup with posted keys. Coordinates are anchored to the
/// bottom-centre/right of the window's normal client layout, so they keep
/// working while the player is minimized.
/// </summary>
internal static class KugouNativeWindow
{
    private const uint WmCopyData = 0x004A;
    private const uint WmKeyDown = 0x0100;
    private const uint WmKeyUp = 0x0101;
    private const uint WmMouseMove = 0x0200;
    private const uint WmLButtonDown = 0x0201;
    private const uint WmLButtonUp = 0x0202;
    private const uint SmtoAbortIfHung = 0x0002;
    private const nuint CopyDataOpenLocalFile = 0x01;
    private const nuint CopyDataPlayFromWebJson = 0x14;
    // In MainAppDataExchange::OnCopyData, bit 0 (wParam & 1) and bit 1 ((wParam >> 1) & 1)
    // control DisplayKugou() window activation. Passing 0 keeps both 0x01 (local files)
    // and 0x14 (OnPlayFromWeb) 100% silent with zero window popup or focus steal.
    private const nuint CopyDataSilentFlag = 0x00;
    private const int VkHome = 0x24;
    private const int VkDown = 0x28;
    private const int VkReturn = 0x0D;
    private const string PlaybackModeWindowTitle = "播放模式";

    private static readonly JsonSerializerOptions PlayFromWebJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private delegate bool EnumWindowsProc(nint window, nint parameter);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, nint parameter);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowExW(nint parent, nint childAfter, string? className, string? windowTitle);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint window);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SendMessageTimeoutW(
        nint window,
        uint message,
        nuint wParam,
        ref CopyDataStruct lParam,
        uint flags,
        uint timeoutMs,
        out nint result);

    [StructLayout(LayoutKind.Sequential)]
    private struct CopyDataStruct
    {
        public nuint DwData;
        public uint CbData;
        public nint LpData;
    }

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint window, StringBuilder className, int maximumCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(nint window, StringBuilder title, int maximumCount);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint window);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(nint window, out Rect rect);

    [DllImport("user32.dll")]
    private static extern bool GetWindowPlacement(nint window, ref WindowPlacement placement);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(nint window, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);

    internal const int MaxReplaceQueueTracks = 500;

    internal static (int SliceStart, int SliceCount, int AdjustedStart) ComputeWebQueueSlice(
        int totalWebTracks,
        int mappedStart)
    {
        if (totalWebTracks <= 0)
        {
            return (0, 0, -1);
        }

        var clampedStart = Math.Clamp(mappedStart, 0, totalWebTracks - 1);
        if (totalWebTracks <= MaxReplaceQueueTracks)
        {
            return (0, totalWebTracks, clampedStart);
        }

        var sliceStart = Math.Clamp(clampedStart - MaxReplaceQueueTracks / 2, 0, totalWebTracks - MaxReplaceQueueTracks);
        return (sliceStart, MaxReplaceQueueTracks, clampedStart - sliceStart);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPlacement
    {
        public uint Length;
        public uint Flags;
        public uint ShowCommand;
        public Point MinimumPosition;
        public Point MaximumPosition;
        public Rect NormalPosition;
    }

    public static bool HasMainWindow(int processId) =>
        processId > 0 && FindMainWindow(processId) != nint.Zero;

    /// <summary>
    /// Plays any local audio file (e.g. an imported MP3/FLAC in another KuGou
    /// playlist) silently in the background via KuGou's official TaskListener
    /// WM_COPYDATA handler (dwData = 0x01, wParam = 0 so DisplayKugou is skipped).
    /// </summary>
    public static bool TryPlayLocalFile(int processId, string filePath)
    {
        if (processId <= 0
            || string.IsNullOrWhiteSpace(filePath)
            || !File.Exists(filePath))
        {
            return false;
        }

        var taskWindow = FindTaskListenerWindow(processId);
        if (taskWindow == nint.Zero)
        {
            return false;
        }

        var bytes = Encoding.Unicode.GetBytes(filePath.Trim() + '\0');
        return SendCopyData(taskWindow, CopyDataOpenLocalFile, CopyDataSilentFlag, bytes);
    }

    /// <summary>
    /// Plays any online KuGou track directly across playlists with zero window
    /// popup or focus steal via KuGou's TaskListener WM_COPYDATA OnPlayFromWeb
    /// handler (dwData = 0x14, wParam = 0, UTF-8 JSON with "Files" array).
    /// Passing wParam = 0 keeps KuGou's DisplayKugou guard false so the player
    /// never restores or flashes over the game window.
    /// </summary>
    /// <summary>
    /// Replaces KuGou's active play queue with <paramref name="tracks"/> and
    /// immediately starts playing the track at <paramref name="startIndex"/>
    /// silently (zero window popup or focus steal) via TaskListener WM_COPYDATA
    /// OnPlayFromWeb (dwData = 0x14, wParam = 0).
    ///
    /// Verified against kugou.dll PlaylistControler::ParserWebJson:
    /// - "SourcePath" must carry a "songlist_*" key so Clear takes effect.
    /// - Every "QueueInfo" field is read via DictionaryValue::GetString() and
    ///   compared against "1" (strings, not JSON booleans/integers).
    /// </summary>
    public static bool TryReplaceQueueAndPlay(
        int processId,
        string playlistKey,
        IReadOnlyList<KugouPlayTarget> tracks,
        int startIndex)
    {
        if (processId <= 0 || tracks is null || tracks.Count == 0)
        {
            return false;
        }

        var clampedIndex = Math.Clamp(startIndex, 0, tracks.Count - 1);
        var clicked = tracks[clampedIndex];
        // Purely local files without MixSongId/FileHash cannot be queued by
        // OnPlayFromWeb; let the caller fall back to TryPlayLocalFile.
        if (clicked.MixSongId == 0 && string.IsNullOrWhiteSpace(clicked.FileHash))
        {
            return false;
        }

        var taskWindow = FindTaskListenerWindow(processId);
        if (taskWindow == nint.Zero)
        {
            return false;
        }

        // Collect all web-addressable tracks while preserving exact clicked index.
        var webTracks = new List<KugouPlayTarget>(tracks.Count);
        var mappedStart = -1;
        for (var i = 0; i < tracks.Count; i++)
        {
            var track = tracks[i];
            if (track.MixSongId == 0 && string.IsNullOrWhiteSpace(track.FileHash))
            {
                continue;
            }

            if (i == clampedIndex)
            {
                mappedStart = webTracks.Count;
            }

            webTracks.Add(track);
        }

        if (webTracks.Count == 0 || mappedStart < 0)
        {
            return false;
        }

        // Bound payload size cleanly for very large playlists (500+ songs) by
        // taking a contiguous window centered around the clicked track so
        // WM_COPYDATA stays instant on every machine.
        var (sliceStart, sliceCount, adjustedStart) = ComputeWebQueueSlice(webTracks.Count, mappedStart);
        var files = new List<Dictionary<string, object>>(sliceCount);
        for (var i = 0; i < sliceCount; i++)
        {
            files.Add(BuildWebFileEntry(webTracks[sliceStart + i]));
        }

        var safeKeyBuilder = new StringBuilder(playlistKey?.Length ?? 8);
        if (!string.IsNullOrWhiteSpace(playlistKey))
        {
            foreach (var ch in playlistKey)
            {
                if (char.IsLetterOrDigit(ch) || ch == '_')
                {
                    safeKeyBuilder.Append(ch);
                }
            }
        }

        var safeKey = safeKeyBuilder.Length > 0 ? safeKeyBuilder.ToString() : "custom";
        var payload = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["Source"] = "0",
            ["SourceFile"] = string.Empty,
            ["SourcePath"] = "songlist_" + safeKey,
            ["op_source"] = string.Empty,
            ["Files"] = files,
            ["QueueInfo"] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Clear"] = "1",
                ["Play"] = "1",
                ["PlayAll"] = "1",
                ["Insert"] = "0",
                ["Force"] = "1",
                ["Index"] = adjustedStart.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["AddToDefaultList"] = "0",
            },
        };

        var json = JsonSerializer.Serialize(payload, PlayFromWebJsonOptions);
        var bytes = Encoding.UTF8.GetBytes(json);
        return SendCopyData(taskWindow, CopyDataPlayFromWebJson, CopyDataSilentFlag, bytes);
    }

    public static bool TryPlayOnlineSong(
        int processId,
        uint mixSongId,
        string? fileHash,
        string? songName,
        string? singerName)
    {
        if (processId <= 0 || (mixSongId == 0 && string.IsNullOrWhiteSpace(fileHash)))
        {
            return false;
        }

        var taskWindow = FindTaskListenerWindow(processId);
        if (taskWindow == nint.Zero)
        {
            return false;
        }

        var fileEntry = BuildWebFileEntry(new KugouPlayTarget(
            mixSongId,
            fileHash ?? string.Empty,
            string.Empty,
            songName ?? string.Empty,
            singerName ?? string.Empty));

        var payload = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["Source"] = "0",
            ["SourceFile"] = string.Empty,
            ["SourcePath"] = string.Empty,
            ["op_source"] = string.Empty,
            ["Files"] = new[] { fileEntry },
        };

        var json = JsonSerializer.Serialize(payload, PlayFromWebJsonOptions);
        var bytes = Encoding.UTF8.GetBytes(json);
        return SendCopyData(taskWindow, CopyDataPlayFromWebJson, CopyDataSilentFlag, bytes);
    }

    private static Dictionary<string, object> BuildWebFileEntry(KugouPlayTarget track)
    {
        var fileEntry = new Dictionary<string, object>(StringComparer.Ordinal);
        var cleanTitle = track.Title?.Trim() ?? string.Empty;
        var cleanArtist = track.Artist?.Trim() ?? string.Empty;
        var displayArtist = cleanArtist.Replace(" / ", "、", StringComparison.Ordinal);

        if (cleanTitle.Length > 0)
        {
            fileEntry["filename"] = displayArtist.Length > 0
                ? $"{displayArtist} - {cleanTitle}"
                : cleanTitle;
            fileEntry["songname"] = cleanTitle;
        }

        if (!string.IsNullOrWhiteSpace(track.FileHash))
        {
            fileEntry["hash"] = track.FileHash.Trim();
        }

        if (track.MixSongId > 0)
        {
            fileEntry["mixsongid"] = track.MixSongId;
        }

        var singers = BuildSingerInfo(cleanArtist);
        if (singers.Count > 0)
        {
            fileEntry["singerinfo"] = singers;
        }

        return fileEntry;
    }

    private static List<Dictionary<string, string>> BuildSingerInfo(string artist)
    {
        var list = new List<Dictionary<string, string>>();
        if (string.IsNullOrWhiteSpace(artist))
        {
            return list;
        }

        var parts = artist.Split(
            [" / ", "、", "/", "，", ","],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var part in parts)
        {
            if (part.Length > 0)
            {
                list.Add(new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["singername"] = part,
                });
            }
        }

        return list;
    }

    private static bool SendCopyData(nint targetWindow, nuint dwData, nuint wParam, byte[] payloadBytes)
    {
        if (targetWindow == nint.Zero || payloadBytes.Length == 0)
        {
            return false;
        }

        var ptr = Marshal.AllocHGlobal(payloadBytes.Length);
        try
        {
            Marshal.Copy(payloadBytes, 0, ptr, payloadBytes.Length);
            var cds = new CopyDataStruct
            {
                DwData = dwData,
                CbData = (uint)payloadBytes.Length,
                LpData = ptr,
            };
            var ok = SendMessageTimeoutW(
                targetWindow,
                WmCopyData,
                wParam,
                ref cds,
                SmtoAbortIfHung,
                2500,
                out var lResult);
            return ok != nint.Zero && lResult != nint.Zero;
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    private static nint FindTaskListenerWindow(int processId)
    {
        // Primary: KuGou's MainAppDataExchange creates a message-only window
        // of class "TaskListener" under HWND_MESSAGE (-3).
        var hwndMessage = (nint)(-3);
        var cur = nint.Zero;
        while ((cur = FindWindowExW(hwndMessage, cur, "TaskListener", null)) != nint.Zero)
        {
            if (GetWindowThreadProcessId(cur, out var owner) != 0 && owner == (uint)processId)
            {
                return cur;
            }
        }

        // Secondary: read the published HWND from KuGou's Local\KuGouDataExchange
        // shared memory mapping (verified against the target processId).
        try
        {
            using var mmf = MemoryMappedFile.OpenExisting("Local\\KuGouDataExchange", MemoryMappedFileRights.Read);
            using var accessor = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            var capacity = accessor.Capacity;
            if (capacity >= 18)
            {
                var readLen = (int)Math.Min(32L, capacity);
                var buf = new byte[readLen];
                accessor.ReadArray(0, buf, 0, buf.Length);
                if (readLen >= 22)
                {
                    var rawHandle64 = (nint)BitConverter.ToInt64(buf, 14);
                    if (rawHandle64 != nint.Zero
                        && IsWindow(rawHandle64)
                        && GetWindowThreadProcessId(rawHandle64, out var owner64) != 0
                        && owner64 == (uint)processId)
                    {
                        return rawHandle64;
                    }
                }

                var rawHandle32 = (nint)BitConverter.ToUInt32(buf, 14);
                if (rawHandle32 != nint.Zero
                    && IsWindow(rawHandle32)
                    && GetWindowThreadProcessId(rawHandle32, out var owner32) != 0
                    && owner32 == (uint)processId)
                {
                    return rawHandle32;
                }
            }
        }
        catch
        {
        }

        return nint.Zero;
    }

    private static double GetWindowDpiScale(nint window)
    {
        try
        {
            var dpi = GetDpiForWindow(window);
            if (dpi is >= 72 and <= 480)
            {
                return dpi / 96.0;
            }
        }
        catch
        {
        }

        return 1.0;
    }

    public static bool TryControl(int processId, MediaControlKind command)
    {
        if (processId <= 0)
        {
            return false;
        }

        var mainWindow = FindMainWindow(processId);
        if (mainWindow == nint.Zero
            || !TryGetEffectiveClientSize(mainWindow, out var width, out var height))
        {
            return false;
        }

        var dpiScale = GetWindowDpiScale(mainWindow);
        if (width < (int)Math.Round(480 * dpiScale)
            || height < (int)Math.Round(200 * dpiScale))
        {
            return false;
        }

        // Footer transport controls in KuGou 20.1.x: previous / play-pause /
        // next, vertically 39 logical px above the bottom of the client area.
        var center = width / 2;
        var y = height - (int)Math.Round(39 * dpiScale);
        var x = command switch
        {
            MediaControlKind.PlayPause or MediaControlKind.Play or MediaControlKind.Pause => center,
            MediaControlKind.Next => center + (int)Math.Round(54 * dpiScale),
            MediaControlKind.Previous => center - (int)Math.Round(52 * dpiScale),
            _ => -1,
        };
        return x > 0 && y > 0 && Click(mainWindow, x, y);
    }

    private static bool Click(nint window, int x, int y)
    {
        var lParam = (nint)((y << 16) | (x & 0xFFFF));
        var move = PostMessageW(window, WmMouseMove, nint.Zero, lParam);
        var down = PostMessageW(window, WmLButtonDown, (nint)1, lParam);
        var up = PostMessageW(window, WmLButtonUp, nint.Zero, lParam);
        return move && down && up;
    }

    public static bool TrySetPlaybackMode(int processId, string mode)
    {
        var itemIndex = mode switch
        {
            "order" => 0,
            "cycle" => 1,
            "random" => 2,
            "single" => 3,
            _ => -1,
        };
        if (itemIndex < 0)
        {
            return false;
        }

        var mainWindow = FindMainWindow(processId);
        if (mainWindow == nint.Zero)
        {
            return false;
        }

        var popup = FindPlaybackModePopup(processId);
        if (popup == nint.Zero)
        {
            if (!OpenPlaybackModePopup(mainWindow))
            {
                return false;
            }

            for (var attempt = 0; attempt < 25 && popup == nint.Zero; attempt++)
            {
                Thread.Sleep(40);
                popup = FindPlaybackModePopup(processId);
            }
        }

        if (popup == nint.Zero)
        {
            return false;
        }

        // Let the freshly-created native menu finish its own initialization
        // before keyboard navigation is delivered.
        Thread.Sleep(60);
        PostKey(popup, VkHome);
        for (var i = 0; i < itemIndex; i++)
        {
            PostKey(popup, VkDown);
        }

        PostKey(popup, VkReturn);

        for (var attempt = 0; attempt < 25; attempt++)
        {
            Thread.Sleep(40);
            if (!IsWindowVisible(popup) || FindPlaybackModePopup(processId) == nint.Zero)
            {
                return true;
            }
        }

        return false;
    }

    private static bool OpenPlaybackModePopup(nint mainWindow)
    {
        if (!TryGetEffectiveClientSize(mainWindow, out var width, out var height))
        {
            return false;
        }

        var dpiScale = GetWindowDpiScale(mainWindow);
        if (width < (int)Math.Round(480 * dpiScale) || height < (int)Math.Round(200 * dpiScale))
        {
            return false;
        }

        // KuGou 20.1.x anchors this icon 254 logical px from the right and 39 logical px from
        // the bottom. If a future layout moves it, no popup appears and the
        // method fails closed without clicking random content.
        var x = width - (int)Math.Round(254 * dpiScale);
        var y = height - (int)Math.Round(39 * dpiScale);
        return x > 0 && y > 0 && Click(mainWindow, x, y);
    }

    private static bool TryGetEffectiveClientSize(nint window, out int width, out int height)
    {
        // When not minimized (including when maximized), GetClientRect gives
        // the actual current client area where footer controls are rendered.
        if (!IsIconic(window) && GetClientRect(window, out var clientRect))
        {
            width = clientRect.Right - clientRect.Left;
            height = clientRect.Bottom - clientRect.Top;
            if (width > 0 && height > 0)
            {
                return true;
            }
        }

        // When minimized, GetClientRect returns 0x0, so fall back to the
        // restored normal-position layout that KuGou keeps for hit-testing.
        var placement = new WindowPlacement
        {
            Length = (uint)Marshal.SizeOf<WindowPlacement>(),
        };
        if (GetWindowPlacement(window, ref placement))
        {
            width = placement.NormalPosition.Right - placement.NormalPosition.Left;
            height = placement.NormalPosition.Bottom - placement.NormalPosition.Top;
            if (width > 0 && height > 0)
            {
                return true;
            }
        }

        width = 0;
        height = 0;
        return false;
    }

    private static void PostKey(nint window, int virtualKey)
    {
        PostMessageW(window, WmKeyDown, (nint)virtualKey, nint.Zero);
        PostMessageW(window, WmKeyUp, (nint)virtualKey, nint.Zero);
        Thread.Sleep(45);
    }

    private static nint FindMainWindow(int processId)
    {
        var visibleResult = nint.Zero;
        var hiddenFallback = nint.Zero;
        EnumWindows((window, _) =>
        {
            if (GetWindowThreadProcessId(window, out var owner) == 0
                || owner != (uint)processId
                || GetClassName(window) != "kugou_ui")
            {
                return true;
            }

            var title = GetWindowTitle(window);
            if (!title.Contains("酷狗音乐", StringComparison.Ordinal)
                || title.Contains("桌面歌词", StringComparison.Ordinal))
            {
                return true;
            }

            if (IsWindowVisible(window))
            {
                visibleResult = window;
                return false;
            }

            if (hiddenFallback == nint.Zero)
            {
                hiddenFallback = window;
            }

            return true;
        }, nint.Zero);
        return visibleResult != nint.Zero ? visibleResult : hiddenFallback;
    }

    private static nint FindPlaybackModePopup(int processId)
    {
        var result = nint.Zero;
        EnumWindows((window, _) =>
        {
            if (GetWindowThreadProcessId(window, out var owner) == 0
                || owner != (uint)processId
                || !IsWindowVisible(window)
                || GetWindowTitle(window) != PlaybackModeWindowTitle)
            {
                return true;
            }

            result = window;
            return false;
        }, nint.Zero);
        return result;
    }

    private static string GetClassName(nint window)
    {
        var buffer = new StringBuilder(256);
        return GetClassNameW(window, buffer, buffer.Capacity) > 0 ? buffer.ToString() : string.Empty;
    }

    private static string GetWindowTitle(nint window)
    {
        var buffer = new StringBuilder(512);
        return GetWindowTextW(window, buffer, buffer.Capacity) > 0 ? buffer.ToString() : string.Empty;
    }
}
