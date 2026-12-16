using System.Drawing;
using System.Drawing.Drawing2D;
using System.Reflection;
using System.Runtime.InteropServices;

namespace DavBluPC.Overlay.Tray;

/// <summary>Draws the tray icon from the embedded DavBluPC emblem with a live status indicator dot.</summary>
internal static class TrayIconFactory
{
    private const int Size = 32;
    private const string EmblemResourceName = "DavBluPC.png";

    public static Icon Create(Color statusColor)
    {
        using var bitmap = new Bitmap(Size, Size);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;

            using var emblem = TryLoadEmblem();
            if (emblem is not null)
            {
                graphics.DrawImage(emblem, new Rectangle(0, 0, Size, Size));

                // Status badge dot in the bottom-right corner with a crisp dark ring for contrast.
                const float dotSize = 11f;
                const float margin = 0.5f;
                var x = Size - dotSize - margin;
                var y = Size - dotSize - margin;

                using var ring = new SolidBrush(Color.FromArgb(240, 15, 23, 42));
                graphics.FillEllipse(ring, x - 2f, y - 2f, dotSize + 4f, dotSize + 4f);

                using var dot = new SolidBrush(statusColor);
                graphics.FillEllipse(dot, x, y, dotSize, dotSize);
            }
            else
            {
                using var disc = new SolidBrush(statusColor);
                graphics.FillEllipse(disc, 0.5f, 0.5f, Size - 1, Size - 1);

                PointF[] pointer = [new(10, 7), new(14.2f, 25), new(17.6f, 17.6f), new(25, 14.2f)];
                using var outline = new Pen(Color.White, 1.5f) { LineJoin = LineJoin.Round };
                graphics.FillPolygon(Brushes.White, pointer);
                graphics.DrawPolygon(outline, pointer);
            }
        }

        var handle = bitmap.GetHicon();
        try
        {
            // Icon.FromHandle does not own the handle, whereas its clone owns a copy.
            using var borrowed = Icon.FromHandle(handle);
            return (Icon)borrowed.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    private static Bitmap? TryLoadEmblem()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(EmblemResourceName);
        if (stream is null)
        {
            return null;
        }

        using var loaded = new Bitmap(stream);
        return new Bitmap(loaded);
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint handle);
}
