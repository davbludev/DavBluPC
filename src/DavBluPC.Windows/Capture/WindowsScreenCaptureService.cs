using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using DavBluPC.Core.Interfaces;
using DavBluPC.Core.Models;
using DavBluPC.Windows.Native;

namespace DavBluPC.Windows.Capture;

/// <summary>GDI based implementation of <see cref="IScreenCaptureService"/>.</summary>
public sealed class WindowsScreenCaptureService : IScreenCaptureService
{
    // No alpha channel: GDI leaves it at zero, which would turn parts of the PNG transparent.
    private const PixelFormat CaptureFormat = PixelFormat.Format32bppRgb;

    private readonly IWindowService _windowService;

    public WindowsScreenCaptureService(IWindowService windowService)
    {
        ArgumentNullException.ThrowIfNull(windowService);
        _windowService = windowService;
    }

    public ScreenshotResult CaptureFullScreen(int? maxWidth = 1600) =>
        CaptureRegion(_windowService.GetVirtualScreenBounds(), maxWidth);

    public ScreenshotResult CaptureMonitor(int monitorIndex, int? maxWidth = 1600)
    {
        var monitor = _windowService.GetMonitors().FirstOrDefault(m => m.Index == monitorIndex)
            ?? throw new ArgumentOutOfRangeException(nameof(monitorIndex), monitorIndex, "There is no such monitor.");
        return CaptureRegion(monitor.Bounds, maxWidth);
    }

    /// <summary>
    /// Captures a window even if it is covered by others. If it does not support that, its area of the screen is
    /// captured instead.
    /// </summary>
    public ScreenshotResult CaptureWindow(long hwnd, int? maxWidth = 1600)
    {
        ValidateMaxWidth(maxWidth);

        var window = _windowService.GetWindowByHandle(hwnd)
            ?? throw new ArgumentException($"Window 0x{hwnd:X} does not exist.", nameof(hwnd));
        if (window.IsMinimized)
        {
            throw new InvalidOperationException("The window is minimized. Restore it before capturing it.");
        }

        using var bitmap = TryPrintWindow((nint)hwnd, window.Bounds);
        return bitmap is null
            ? CaptureRegion(window.Bounds, maxWidth)
            : CreateResult(bitmap, window.Bounds, maxWidth);
    }

    /// <summary>Captures the part of <paramref name="region"/> that lies on the virtual screen.</summary>
    public ScreenshotResult CaptureRegion(RectPx region, int? maxWidth = 1600)
    {
        ValidateMaxWidth(maxWidth);

        var visible = Rectangle.Intersect(ToRectangle(region), ToRectangle(_windowService.GetVirtualScreenBounds()));
        if (visible.Width <= 0 || visible.Height <= 0)
        {
            throw new ArgumentException("The region is empty or entirely off-screen.", nameof(region));
        }

        using var bitmap = new Bitmap(visible.Width, visible.Height, CaptureFormat);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.CopyFromScreen(visible.Location, Point.Empty, visible.Size, CopyPixelOperation.SourceCopy);
        }

        return CreateResult(bitmap, new RectPx(visible.X, visible.Y, visible.Width, visible.Height), maxWidth);
    }

    /// <summary>Renders the window off-screen, cropped to its visible frame. Returns null if it renders nothing.</summary>
    private static Bitmap? TryPrintWindow(nint hwnd, RectPx visibleBounds)
    {
        if (visibleBounds.IsEmpty || !Win32Api.GetWindowRect(hwnd, out var outer))
        {
            return null;
        }

        // PrintWindow draws the whole window, including the invisible resize borders around the visible frame.
        var outerSize = new Size(outer.Right - outer.Left, outer.Bottom - outer.Top);
        var crop = ToRectangle(visibleBounds);
        crop.Offset(-outer.Left, -outer.Top);
        if (!new Rectangle(Point.Empty, outerSize).Contains(crop))
        {
            return null;
        }

        using var bitmap = new Bitmap(outerSize.Width, outerSize.Height, CaptureFormat);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            var hdc = graphics.GetHdc();
            try
            {
                if (!Win32Api.PrintWindow(hwnd, hdc, Win32Api.PW_RENDERFULLCONTENT))
                {
                    return null;
                }
            }
            finally
            {
                graphics.ReleaseHdc(hdc);
            }
        }

        // Some windows report success without drawing anything.
        return IsBlack(bitmap) ? null : bitmap.Clone(crop, CaptureFormat);
    }

    private static unsafe bool IsBlack(Bitmap bitmap)
    {
        var data = bitmap.LockBits(new Rectangle(Point.Empty, bitmap.Size), ImageLockMode.ReadOnly, CaptureFormat);
        try
        {
            for (var y = 0; y < data.Height; y++)
            {
                foreach (var pixel in new ReadOnlySpan<uint>((byte*)data.Scan0 + (long)y * data.Stride, data.Width))
                {
                    if ((pixel & 0x00FFFFFF) != 0)
                    {
                        return false;
                    }
                }
            }

            return true;
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }

    private static ScreenshotResult CreateResult(Bitmap bitmap, RectPx captureBounds, int? maxWidth)
    {
        if (maxWidth is not { } limit || bitmap.Width <= limit)
        {
            return new ScreenshotResult(EncodePng(bitmap), bitmap.Width, bitmap.Height, captureBounds, 1.0);
        }

        var scale = (double)limit / bitmap.Width;
        using var scaled = new Bitmap(limit, Math.Max(1, (int)Math.Round(bitmap.Height * scale)), CaptureFormat);
        using (var graphics = Graphics.FromImage(scaled))
        using (var attributes = new ImageAttributes())
        {
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;

            // Without mirroring, the filter blends the outermost pixels with the empty area around the image.
            attributes.SetWrapMode(WrapMode.TileFlipXY);
            graphics.DrawImage(
                bitmap,
                new Rectangle(Point.Empty, scaled.Size),
                0,
                0,
                bitmap.Width,
                bitmap.Height,
                GraphicsUnit.Pixel,
                attributes);
        }

        return new ScreenshotResult(EncodePng(scaled), scaled.Width, scaled.Height, captureBounds, scale);
    }

    private static byte[] EncodePng(Bitmap bitmap)
    {
        using var stream = new MemoryStream();
        bitmap.Save(stream, ImageFormat.Png);
        return stream.ToArray();
    }

    private static void ValidateMaxWidth(int? maxWidth)
    {
        if (maxWidth is { } limit)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit, nameof(maxWidth));
        }
    }

    private static Rectangle ToRectangle(RectPx rect) => new(rect.X, rect.Y, rect.Width, rect.Height);
}
