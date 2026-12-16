namespace DavBluPC.Core.Models;

/// <summary>A point in physical virtual-screen pixels.</summary>
public readonly record struct PointPx(int X, int Y);

/// <summary>A rectangle in physical virtual-screen pixels. <see cref="Right"/> and <see cref="Bottom"/> are exclusive.</summary>
public readonly record struct RectPx(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public int CenterX => X + Width / 2;
    public int CenterY => Y + Height / 2;
    public PointPx Center => new(CenterX, CenterY);
    public bool IsEmpty => Width <= 0 || Height <= 0;
}

public sealed record MonitorInfo(
    int Index,
    string DeviceName,
    bool IsPrimary,
    RectPx Bounds,
    RectPx WorkArea,
    double ScaleFactor);

public sealed record WindowInfo(
    long Handle,
    string Title,
    string ProcessName,
    int ProcessId,
    string ClassName,
    RectPx Bounds,
    bool IsForeground,
    bool IsMinimized,
    bool IsMaximized,
    bool IsVisible);

public sealed record ScreenshotResult(
    byte[] PngBytes,
    int Width,
    int Height,
    RectPx CaptureBounds,
    double ScaleFactor);
