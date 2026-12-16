using System.ComponentModel;
using System.Diagnostics;
using DavBluPC.Core.Interfaces;
using DavBluPC.Core.Models;
using DavBluPC.Windows.Native;

namespace DavBluPC.Windows.Windowing;

/// <summary>
/// Win32 implementation of <see cref="IWindowService"/>. Window bounds are the visible frame, without the invisible
/// resize borders. The host process must be per-monitor DPI aware for coordinates to be physical pixels. Changes to
/// windows are requested asynchronously, because a window that stopped responding would otherwise block the caller.
/// </summary>
public sealed unsafe class WindowsWindowService : IWindowService
{
    private const string OverlayWindowName = "DavBluPC_CursorOverlay";
    private const double DefaultDpi = 96;
    private const int ForegroundTimeoutMs = 200;
    private const int ShowTimeoutMs = 1000;
    private const int MoveTimeoutMs = 250;

    public IReadOnlyList<MonitorInfo> GetMonitors()
    {
        var monitors = new List<MonitorInfo>();
        Win32Api.EnumDisplayMonitors(
            0,
            0,
            (handle, _, _, _) =>
            {
                var info = new Win32Api.MONITORINFOEX { cbSize = (uint)sizeof(Win32Api.MONITORINFOEX) };
                if (Win32Api.GetMonitorInfo(handle, ref info))
                {
                    var hasDpi = Win32Api.GetDpiForMonitor(handle, Win32Api.MDT_EFFECTIVE_DPI, out var dpi, out _) >= 0;
                    monitors.Add(new MonitorInfo(
                        Index: 0,
                        DeviceName: new string(info.szDevice),
                        IsPrimary: (info.dwFlags & Win32Api.MONITORINFOF_PRIMARY) != 0,
                        Bounds: ToRect(info.rcMonitor),
                        WorkArea: ToRect(info.rcWork),
                        ScaleFactor: hasDpi && dpi > 0 ? dpi / DefaultDpi : 1.0));
                }

                return true;
            },
            0);

        // Enumeration order is unspecified, so derive indices from the layout to keep them stable between calls.
        return monitors
            .OrderByDescending(m => m.IsPrimary)
            .ThenBy(m => m.Bounds.X)
            .ThenBy(m => m.Bounds.Y)
            .Select((monitor, index) => monitor with { Index = index })
            .ToList();
    }

    public RectPx GetVirtualScreenBounds() => new(
        Win32Api.GetSystemMetrics(Win32Api.SM_XVIRTUALSCREEN),
        Win32Api.GetSystemMetrics(Win32Api.SM_YVIRTUALSCREEN),
        Win32Api.GetSystemMetrics(Win32Api.SM_CXVIRTUALSCREEN),
        Win32Api.GetSystemMetrics(Win32Api.SM_CYVIRTUALSCREEN));

    public IReadOnlyList<WindowInfo> ListWindows(bool includeMinimized = true)
    {
        var windows = new List<WindowInfo>();
        var processNames = new Dictionary<int, string>();
        var foreground = Win32Api.GetForegroundWindow();

        Win32Api.EnumWindows(
            (hwnd, _) =>
            {
                if (!Win32Api.IsWindowVisible(hwnd)
                    || IsCloaked(hwnd)
                    || (!includeMinimized && Win32Api.IsIconic(hwnd)))
                {
                    return true;
                }

                var window = Describe(hwnd, foreground, processNames);

                // Untitled windows with an area are kept: the taskbar and popup menus are among them.
                var isBlank = string.IsNullOrWhiteSpace(window.Title) && window.Bounds.IsEmpty;
                if (!isBlank && window.Title != OverlayWindowName && window.ClassName != OverlayWindowName)
                {
                    windows.Add(window);
                }

                return true;
            },
            0);

        return windows;
    }

    public WindowInfo? GetForegroundWindow()
    {
        var hwnd = Win32Api.GetForegroundWindow();
        return hwnd == 0 ? null : GetWindowByHandle(hwnd);
    }

    public WindowInfo? GetWindowByHandle(long hwnd) =>
        Win32Api.IsWindow((nint)hwnd) ? Describe((nint)hwnd, Win32Api.GetForegroundWindow(), []) : null;

    public bool FocusWindow(long hwnd)
    {
        var window = Win32Api.GetAncestor((nint)hwnd, Win32Api.GA_ROOT);
        if (window == 0 || Win32Api.IsHungAppWindow(window))
        {
            return false;
        }

        if (Win32Api.IsIconic(window))
        {
            Restore(window);
        }

        if (IsForeground(window))
        {
            return true;
        }

        ActivateAttachedToForegroundThread(window);
        if (WaitForForeground(window))
        {
            return true;
        }

        // Windows lets the process that generated the last input event change the foreground window.
        SendAltKey(keyUp: false);
        try
        {
            Win32Api.SetForegroundWindow(window);
        }
        finally
        {
            SendAltKey(keyUp: true);
        }

        return WaitForForeground(window);
    }

    /// <summary>Performs the action and returns whether the window reached the requested state.</summary>
    /// <remarks>
    /// Closing is only requested: the window may still prompt the user or refuse. All other actions fail right away if
    /// the window is hung, rather than taking effect at some later time.
    /// </remarks>
    public bool PerformWindowAction(long hwnd, WindowActionKind action)
    {
        var window = (nint)hwnd;
        if (!Win32Api.IsWindow(window))
        {
            return false;
        }

        if (action != WindowActionKind.Close && Win32Api.IsHungAppWindow(window))
        {
            return false;
        }

        switch (action)
        {
            case WindowActionKind.Focus:
                return FocusWindow(hwnd);

            case WindowActionKind.Minimize:
                return Show(window, Win32Api.SW_MINIMIZE, () => Win32Api.IsIconic(window));

            case WindowActionKind.Maximize:
                return Show(window, Win32Api.SW_MAXIMIZE, () => Win32Api.IsZoomed(window));

            case WindowActionKind.Restore:
                return Restore(window);

            case WindowActionKind.Close:
                return Win32Api.PostMessage(window, Win32Api.WM_CLOSE, 0, 0);

            default:
                throw new ArgumentOutOfRangeException(nameof(action), action, null);
        }
    }

    /// <summary>Moves the window so that its visible frame, as reported by this service, has the given bounds.</summary>
    /// <returns>False if the window is gone, hung or refused. It may still enforce its own size limits.</returns>
    public bool MoveResizeWindow(long hwnd, int x, int y, int width, int height)
    {
        var window = (nint)hwnd;
        if (width <= 0 || height <= 0 || !Win32Api.IsWindow(window) || Win32Api.IsHungAppWindow(window))
        {
            return false;
        }

        // A minimized window may come back maximized, so it can need two steps.
        for (var i = 0; i < 2 && (Win32Api.IsIconic(window) || Win32Api.IsZoomed(window)); i++)
        {
            if (!Restore(window))
            {
                return false;
            }
        }

        // Moving to a monitor with another DPI can make the window rescale itself; the second pass corrects that.
        var requested = new RectPx(x, y, width, height);
        for (var pass = 0; pass < 2; pass++)
        {
            if (!Win32Api.GetWindowRect(window, out var outer))
            {
                return false;
            }

            // SetWindowPos expects the outer rectangle, which includes the invisible resize borders.
            var visible = GetBounds(window);
            if (!Win32Api.SetWindowPos(
                    window,
                    Win32Api.HWND_TOP,
                    x - (visible.X - outer.Left),
                    y - (visible.Y - outer.Top),
                    width + (outer.Right - outer.Left - visible.Width),
                    height + (outer.Bottom - outer.Top - visible.Height),
                    Win32Api.SWP_ASYNCWINDOWPOS | Win32Api.SWP_NOZORDER | Win32Api.SWP_NOACTIVATE))
            {
                return false;
            }

            if (WaitUntil(() => GetBounds(window) == requested, MoveTimeoutMs))
            {
                return true;
            }
        }

        return !Win32Api.IsHungAppWindow(window);
    }

    /// <returns>The process ID, or 0 if an already running process handled the request.</returns>
    public int LaunchApp(string fileName, string? arguments = null, string? workingDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments ?? "",
            WorkingDirectory = workingDirectory ?? "",
            UseShellExecute = true,
        });
        return process?.Id ?? 0;
    }

    private static WindowInfo Describe(nint hwnd, nint foreground, Dictionary<int, string> processNames)
    {
        Win32Api.GetWindowThreadProcessId(hwnd, out var pid);
        var processId = (int)pid;
        if (!processNames.TryGetValue(processId, out var processName))
        {
            processNames[processId] = processName = GetProcessName(processId);
        }

        return new WindowInfo(
            Handle: hwnd,
            Title: Win32Api.GetWindowText(hwnd),
            ProcessName: processName,
            ProcessId: processId,
            ClassName: Win32Api.GetClassName(hwnd),
            Bounds: GetBounds(hwnd),
            IsForeground: hwnd == foreground,
            IsMinimized: Win32Api.IsIconic(hwnd),
            IsMaximized: Win32Api.IsZoomed(hwnd),
            IsVisible: Win32Api.IsWindowVisible(hwnd));
    }

    private static string GetProcessName(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            // The process exited in the meantime or may not be queried.
            return string.Empty;
        }
    }

    private static RectPx GetBounds(nint hwnd)
    {
        Win32Api.RECT rect;
        if (Win32Api.DwmGetWindowAttribute(
                hwnd, Win32Api.DWMWA_EXTENDED_FRAME_BOUNDS, &rect, sizeof(Win32Api.RECT)) < 0
            && !Win32Api.GetWindowRect(hwnd, out rect))
        {
            return default;
        }

        return ToRect(rect);
    }

    private static bool IsCloaked(nint hwnd)
    {
        int cloaked;
        return Win32Api.DwmGetWindowAttribute(hwnd, Win32Api.DWMWA_CLOAKED, &cloaked, sizeof(int)) >= 0 && cloaked != 0;
    }

    /// <summary>Requests a show state and returns whether it was reached in time.</summary>
    private static bool Show(nint window, int command, Func<bool> isReached)
    {
        Win32Api.ShowWindowAsync(window, command);
        return WaitUntil(isReached, ShowTimeoutMs);
    }

    private static bool Restore(nint window)
    {
        // A minimized window may legitimately come back maximized.
        var wasMinimized = Win32Api.IsIconic(window);
        return Show(
            window,
            Win32Api.SW_RESTORE,
            () => wasMinimized ? !Win32Api.IsIconic(window) : !Win32Api.IsZoomed(window));
    }

    private static bool WaitUntil(Func<bool> condition, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 >= deadline)
            {
                return false;
            }

            Thread.Sleep(10);
        }

        return true;
    }

    private static void ActivateAttachedToForegroundThread(nint window)
    {
        // AttachThreadInput requires a message queue, which thread-pool threads do not have by default.
        Win32Api.PeekMessage(out _, 0, 0, 0, Win32Api.PM_NOREMOVE);

        var currentThread = Win32Api.GetCurrentThreadId();
        var foreground = Win32Api.GetForegroundWindow();
        var foregroundThread = Win32Api.GetWindowThreadProcessId(foreground, out _);

        // Sharing the input queue of a hung thread would make this one hang as well.
        var attached = foregroundThread != 0
            && foregroundThread != currentThread
            && !Win32Api.IsHungAppWindow(foreground)
            && Win32Api.AttachThreadInput(currentThread, foregroundThread, true);
        try
        {
            Win32Api.SetWindowPos(
                window,
                Win32Api.HWND_TOP,
                0,
                0,
                0,
                0,
                Win32Api.SWP_ASYNCWINDOWPOS
                    | Win32Api.SWP_NOMOVE
                    | Win32Api.SWP_NOSIZE
                    | Win32Api.SWP_NOACTIVATE);
            Win32Api.SetForegroundWindow(window);
        }
        finally
        {
            if (attached)
            {
                Win32Api.AttachThreadInput(currentThread, foregroundThread, false);
            }
        }
    }

    private static bool WaitForForeground(nint window) => WaitUntil(() => IsForeground(window), ForegroundTimeoutMs);

    /// <summary>Also true when the foreground window is a dialog owned by <paramref name="window"/>.</summary>
    private static bool IsForeground(nint window)
    {
        var foreground = Win32Api.GetForegroundWindow();
        return foreground != 0
            && (foreground == window || Win32Api.GetAncestor(foreground, Win32Api.GA_ROOTOWNER) == window);
    }

    private static void SendAltKey(bool keyUp)
    {
        var input = new Win32Api.INPUT { type = Win32Api.INPUT_KEYBOARD };
        input.u.ki = new Win32Api.KEYBDINPUT
        {
            wVk = Win32Api.VK_MENU,
            wScan = (ushort)Win32Api.MapVirtualKey(Win32Api.VK_MENU, Win32Api.MAPVK_VK_TO_VSC),
            dwFlags = keyUp ? Win32Api.KEYEVENTF_KEYUP : 0,
            dwExtraInfo = Win32Api.DavBluPcInjectedExtraInfo,
        };
        Win32Api.SendInput(1, &input, sizeof(Win32Api.INPUT));
    }

    private static RectPx ToRect(Win32Api.RECT rect) =>
        new(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
}
