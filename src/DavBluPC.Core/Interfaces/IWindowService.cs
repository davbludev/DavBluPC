using DavBluPC.Core.Models;

namespace DavBluPC.Core.Interfaces;

/// <summary>Enumerates monitors and windows and performs window management.</summary>
public interface IWindowService
{
    IReadOnlyList<MonitorInfo> GetMonitors();

    RectPx GetVirtualScreenBounds();

    IReadOnlyList<WindowInfo> ListWindows(bool includeMinimized = true);

    WindowInfo? GetForegroundWindow();

    WindowInfo? GetWindowByHandle(long hwnd);

    bool FocusWindow(long hwnd);

    bool PerformWindowAction(long hwnd, WindowActionKind action);

    bool MoveResizeWindow(long hwnd, int x, int y, int width, int height);

    /// <summary>Starts an application and returns its process ID.</summary>
    int LaunchApp(string fileName, string? arguments = null, string? workingDirectory = null);
}
