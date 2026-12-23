using System.Runtime.InteropServices;

namespace PrivateNetRouting.Core.SystemOps;

/// <summary>A top-level window on the screen and the process it belongs to.</summary>
public sealed record DesktopWindow(nint Handle, int ProcessId);

/// <summary>The windows the user sees and the one that has the focus; no special rights.</summary>
public interface IDesktopWindows
{
    /// <summary>Main windows on the screen: visible, not minimized, no dialogs, tool windows or helpers.</summary>
    IReadOnlyList<DesktopWindow> OnScreen();

    /// <summary>The process that has the focus; 0 — nobody.</summary>
    int ForegroundProcessId();

    /// <summary>
    /// Gives the window the focus. Windows allows it only to the process that has the focus
    /// itself; false — refused.
    /// </summary>
    bool Activate(nint handle);
}

public sealed class DesktopWindows : IDesktopWindows
{
    private const uint GetOwner = 4; // GW_OWNER
    private const int ExtendedStyle = -20; // GWL_EXSTYLE
    private const long ToolWindow = 0x80; // WS_EX_TOOLWINDOW
    private const int Cloaked = 14; // DWMWA_CLOAKED

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    public IReadOnlyList<DesktopWindow> OnScreen()
    {
        var windows = new List<DesktopWindow>();
        EnumWindows(
            (hwnd, lParam) =>
            {
                if (IsMainWindowOnScreen(hwnd))
                {
                    GetWindowThreadProcessId(hwnd, out var processId);
                    windows.Add(new DesktopWindow(hwnd, (int)processId));
                }

                return true;
            },
            0);
        return windows;
    }

    public int ForegroundProcessId()
    {
        var window = GetForegroundWindow();
        if (window == 0)
        {
            return 0;
        }

        GetWindowThreadProcessId(window, out var processId);
        return (int)processId;
    }

    public bool Activate(nint handle) => SetForegroundWindow(handle);

    private static bool IsMainWindowOnScreen(nint hwnd) =>
        IsWindowVisible(hwnd)
        && !IsIconic(hwnd)
        && GetWindow(hwnd, GetOwner) == 0
        && (GetWindowLongPtr(hwnd, ExtendedStyle) & ToolWindow) == 0
        && GetWindowRect(hwnd, out var rect) && rect.Right > rect.Left && rect.Bottom > rect.Top
        // a cloaked window counts as visible for the system, but is not drawn
        && !(DwmGetWindowAttribute(hwnd, Cloaked, out var cloaked, sizeof(int)) == 0 && cloaked != 0);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc callback, nint lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint hwnd);

    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint hwnd, uint command);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(nint hwnd, int index);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hwnd, out Rect rect);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out int value, int size);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hwnd);
}
