using System.Windows;
using System.Windows.Media;
using DavBluPC.Core.Models;
using DavBluPC.Core.Services;

namespace DavBluPC.Overlay.Overlay;

/// <summary>
/// Pure WPF vector/gradient renderer for soft inward monitor edge glows and crisp inner rims.
/// Uses frozen cached brushes and pens to avoid per-frame allocations and slow bitmap effects.
/// </summary>
internal sealed class MonitorEdgeGlowRenderer
{
    private const double BaseGlowDips = 24.0;
    private const double BaseRimDips = 2.0;
    private const int MaxCacheEntries = 64;

    private readonly Dictionary<(RgbColor Color, double RimThickness), GlowPalette> _cache = [];

    public void Draw(
        DrawingContext dc,
        IReadOnlyList<MonitorGlowFrame> frames,
        Func<RectPx, Rect> toLocal,
        Func<MonitorInfo?, double> visualScale,
        double dipsPerPixel,
        double pixelsPerDip)
    {
        for (var i = 0; i < frames.Count; i++)
        {
            var frame = frames[i];
            if (frame.EffectiveOpacity <= 0)
            {
                continue;
            }

            var rect = toLocal(frame.Monitor.Bounds);
            if (rect.Width <= 0 || rect.Height <= 0)
            {
                continue;
            }

            var scale = visualScale(frame.Monitor);
            var glowWidth = Math.Max(dipsPerPixel, Math.Round(BaseGlowDips * scale * pixelsPerDip) * dipsPerPixel);
            var rimThickness = Math.Max(dipsPerPixel, Math.Round(BaseRimDips * scale * pixelsPerDip) * dipsPerPixel);
            var maxD = Math.Floor(Math.Min(rect.Width, rect.Height) * pixelsPerDip / 2.0) * dipsPerPixel;
            var d = Math.Min(glowWidth, maxD);
            var palette = GetPalette(frame.Color, rimThickness);

            var innerW = Math.Max(0, rect.Width - 2.0 * d);
            var innerH = Math.Max(0, rect.Height - 2.0 * d);

            dc.PushOpacity(frame.EffectiveOpacity);

            // 4 non-overlapping axis-aligned edge strips.
            if (innerW > 0 && d > 0)
            {
                dc.DrawRectangle(palette.Top, null, new Rect(rect.X + d, rect.Y, innerW, d));
                dc.DrawRectangle(palette.Bottom, null, new Rect(rect.X + d, rect.Bottom - d, innerW, d));
            }

            if (innerH > 0 && d > 0)
            {
                dc.DrawRectangle(palette.Left, null, new Rect(rect.X, rect.Y + d, d, innerH));
                dc.DrawRectangle(palette.Right, null, new Rect(rect.Right - d, rect.Y + d, d, innerH));
            }

            // 4 corner squares using radial gradients centered at each inner corner for seamless rounded falloff.
            if (d > 0)
            {
                dc.DrawRectangle(palette.TopLeft, null, new Rect(rect.X, rect.Y, d, d));
                dc.DrawRectangle(palette.TopRight, null, new Rect(rect.Right - d, rect.Y, d, d));
                dc.DrawRectangle(palette.BottomLeft, null, new Rect(rect.X, rect.Bottom - d, d, d));
                dc.DrawRectangle(palette.BottomRight, null, new Rect(rect.Right - d, rect.Bottom - d, d, d));
            }

            // Crisp inner rim inset by half its stroke width so it stays flush inside the monitor bounds.
            if (rect.Width > rimThickness && rect.Height > rimThickness)
            {
                var half = rimThickness / 2.0;
                dc.DrawRectangle(
                    null,
                    palette.RimPen,
                    new Rect(rect.X + half, rect.Y + half, rect.Width - rimThickness, rect.Height - rimThickness));
            }

            dc.Pop();
        }
    }

    private GlowPalette GetPalette(RgbColor color, double rimThickness)
    {
        var key = (color, rimThickness);
        if (_cache.TryGetValue(key, out var existing))
        {
            return existing;
        }

        if (_cache.Count >= MaxCacheEntries)
        {
            _cache.Clear();
        }

        var palette = GlowPalette.Create(color, rimThickness);
        _cache.Add(key, palette);
        return palette;
    }

    private sealed class GlowPalette(
        LinearGradientBrush top,
        LinearGradientBrush bottom,
        LinearGradientBrush left,
        LinearGradientBrush right,
        RadialGradientBrush topLeft,
        RadialGradientBrush topRight,
        RadialGradientBrush bottomLeft,
        RadialGradientBrush bottomRight,
        Pen rimPen)
    {
        public LinearGradientBrush Top { get; } = top;
        public LinearGradientBrush Bottom { get; } = bottom;
        public LinearGradientBrush Left { get; } = left;
        public LinearGradientBrush Right { get; } = right;
        public RadialGradientBrush TopLeft { get; } = topLeft;
        public RadialGradientBrush TopRight { get; } = topRight;
        public RadialGradientBrush BottomLeft { get; } = bottomLeft;
        public RadialGradientBrush BottomRight { get; } = bottomRight;
        public Pen RimPen { get; } = rimPen;

        public static GlowPalette Create(RgbColor c, double rimThickness)
        {
            var rimBrush = CursorVisualState.CreateFrozenBrush(Color.FromArgb(0xE0, c.R, c.G, c.B));
            var rimPen = new Pen(rimBrush, rimThickness) { LineJoin = PenLineJoin.Miter };
            rimPen.Freeze();

            return new GlowPalette(
                Linear(c, new Point(0, 0), new Point(0, 1)),
                Linear(c, new Point(0, 1), new Point(0, 0)),
                Linear(c, new Point(0, 0), new Point(1, 0)),
                Linear(c, new Point(1, 0), new Point(0, 0)),
                Corner(c, new Point(1, 1)),
                Corner(c, new Point(0, 1)),
                Corner(c, new Point(1, 0)),
                Corner(c, new Point(0, 0)),
                rimPen);
        }

        private static LinearGradientBrush Linear(RgbColor c, Point start, Point end)
        {
            var brush = new LinearGradientBrush(
                [
                    new GradientStop(Color.FromArgb(0x88, c.R, c.G, c.B), 0.00),
                    new GradientStop(Color.FromArgb(0x38, c.R, c.G, c.B), 0.28),
                    new GradientStop(Color.FromArgb(0x10, c.R, c.G, c.B), 0.65),
                    new GradientStop(Color.FromArgb(0x00, c.R, c.G, c.B), 1.00),
                ],
                start,
                end);
            brush.Freeze();
            return brush;
        }

        private static RadialGradientBrush Corner(RgbColor c, Point center)
        {
            var brush = new RadialGradientBrush(
                [
                    new GradientStop(Color.FromArgb(0x00, c.R, c.G, c.B), 0.00),
                    new GradientStop(Color.FromArgb(0x10, c.R, c.G, c.B), 0.35),
                    new GradientStop(Color.FromArgb(0x38, c.R, c.G, c.B), 0.72),
                    new GradientStop(Color.FromArgb(0x88, c.R, c.G, c.B), 1.00),
                ])
            {
                Center = center,
                GradientOrigin = center,
                RadiusX = 1.0,
                RadiusY = 1.0,
                SpreadMethod = GradientSpreadMethod.Pad,
            };
            brush.Freeze();
            return brush;
        }
    }
}
