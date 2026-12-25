using System.Runtime.InteropServices;
using System.Text;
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
    private const uint WmKeyDown = 0x0100;
    private const uint WmKeyUp = 0x0101;
    private const uint WmMouseMove = 0x0200;
    private const uint WmLButtonDown = 0x0201;
    private const uint WmLButtonUp = 0x0202;
    private const int VkHome = 0x24;
    private const int VkDown = 0x28;
    private const int VkReturn = 0x0D;
    private const string PlaybackModeWindowTitle = "播放模式";

    private delegate bool EnumWindowsProc(nint window, nint parameter);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, nint parameter);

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

    public static bool TryControl(int processId, MediaControlKind command)
    {
        if (processId <= 0)
        {
            return false;
        }

        var mainWindow = FindMainWindow(processId);
        if (mainWindow == nint.Zero
            || !TryGetEffectiveClientSize(mainWindow, out var width, out var height)
            || width < 480
            || height < 200)
        {
            return false;
        }

        // Footer transport controls in KuGou 20.1.x: previous / play-pause /
        // next, vertically 39 px above the bottom of the client area.
        var center = width / 2;
        var y = height - 39;
        var x = command switch
        {
            MediaControlKind.PlayPause or MediaControlKind.Play or MediaControlKind.Pause => center,
            MediaControlKind.Next => center + 54,
            MediaControlKind.Previous => center - 52,
            _ => -1,
        };
        return x > 0 && Click(mainWindow, x, y);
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

        if (width < 480 || height < 200)
        {
            return false;
        }

        // KuGou 20.1.x anchors this icon 254 px from the right and 39 px from
        // the bottom. If a future layout moves it, no popup appears and the
        // method fails closed without clicking random content.
        var x = width - 254;
        var y = height - 39;
        return Click(mainWindow, x, y);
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
        var result = nint.Zero;
        EnumWindows((window, _) =>
        {
            if (GetWindowThreadProcessId(window, out var owner) == 0
                || owner != (uint)processId
                || !IsWindowVisible(window)
                || GetClassName(window) != "kugou_ui")
            {
                return true;
            }

            var title = GetWindowTitle(window);
            if (title.Contains("酷狗音乐", StringComparison.Ordinal)
                && !title.Contains("桌面歌词", StringComparison.Ordinal))
            {
                result = window;
                return false;
            }

            return true;
        }, nint.Zero);
        return result;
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
