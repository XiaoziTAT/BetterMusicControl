using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using BetterMusicControl.Core;

namespace BetterMusicControl.Services;

/// <summary>
/// QQ Music does not offer working SMTC callbacks for play/pause on several
/// builds. Its main window accepts the standard WM_APPCOMMAND media commands,
/// which gives us background transport control without injecting input.
/// </summary>
internal static class QqMusicWindow
{
    private const uint WmAppCommand = 0x0319;
    private const int SmtoAbortIfHung = 0x0002;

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
    private static extern nint SendMessageTimeoutW(
        nint window,
        uint message,
        nint wParam,
        nint lParam,
        uint flags,
        uint timeout,
        out nint result);

    public static bool TryControl(int processId, MediaControlKind command)
    {
        if (processId <= 0)
        {
            return false;
        }

        var appCommand = command switch
        {
            MediaControlKind.PlayPause => 14,
            MediaControlKind.Play => 14,
            MediaControlKind.Pause => 14,
            MediaControlKind.Next => 11,
            MediaControlKind.Previous => 12,
            _ => 0,
        };
        if (appCommand == 0)
        {
            return false;
        }

        try
        {
            using var process = Process.GetProcessById(processId);
            process.Refresh();
            var window = process.MainWindowHandle;
            if (window == nint.Zero)
            {
                // When QQ Music is minimized to the system tray, MainWindowHandle
                // returns 0 because the top-level window is hidden, yet it still
                // handles WM_APPCOMMAND.
                window = FindMainWindowFallback(processId);
            }

            if (window == nint.Zero)
            {
                return false;
            }

            var result = SendMessageTimeoutW(
                window,
                WmAppCommand,
                nint.Zero,
                (nint)(appCommand << 16),
                SmtoAbortIfHung,
                1000,
                out _);
            return result != nint.Zero;
        }
        catch
        {
            return false;
        }
    }

    private static nint FindMainWindowFallback(int processId)
    {
        var preferred = nint.Zero;
        var fallback = nint.Zero;
        EnumWindows((window, _) =>
        {
            if (GetWindowThreadProcessId(window, out var owner) == 0
                || owner != (uint)processId)
            {
                return true;
            }

            var className = GetClassName(window);
            if (!string.Equals(className, "TXGuiFoundation", StringComparison.Ordinal))
            {
                return true;
            }

            var title = GetWindowTitle(window);
            if (title.Contains("桌面歌词", StringComparison.Ordinal))
            {
                return true;
            }

            if (title.Contains("QQ音乐", StringComparison.OrdinalIgnoreCase))
            {
                preferred = window;
                return false;
            }

            if (fallback == nint.Zero)
            {
                fallback = window;
            }

            return true;
        }, nint.Zero);
        return preferred != nint.Zero ? preferred : fallback;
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
