using DavBluPC.Core.Models;

namespace DavBluPC.Core.Interfaces;

/// <summary>Captures the screen as PNG, limited to <c>maxWidth</c> pixels wide unless it is null.</summary>
public interface IScreenCaptureService
{
    ScreenshotResult CaptureFullScreen(int? maxWidth = 1600);

    ScreenshotResult CaptureMonitor(int monitorIndex, int? maxWidth = 1600);

    ScreenshotResult CaptureWindow(long hwnd, int? maxWidth = 1600);

    ScreenshotResult CaptureRegion(RectPx region, int? maxWidth = 1600);
}
