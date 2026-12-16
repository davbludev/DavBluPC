using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace DavBluPC.Overlay.Tray;

/// <summary>Draws the tray icons: a white pointer on a colored disc.</summary>
internal static class TrayIconFactory
{
    // Large enough for high-DPI trays; Windows scales it down elsewhere.
    private const int Size = 32;

    public static Icon Create(Color color)
    {
        using var bitmap = new Bitmap(Size, Size);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;

            using var disc = new SolidBrush(color);
            graphics.FillEllipse(disc, 0.5f, 0.5f, Size - 1, Size - 1);

            PointF[] pointer = [new(10, 7), new(14.2f, 25), new(17.6f, 17.6f), new(25, 14.2f)];
            using var outline = new Pen(Color.White, 1.5f) { LineJoin = LineJoin.Round };
            graphics.FillPolygon(Brushes.White, pointer);
            graphics.DrawPolygon(outline, pointer);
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

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint handle);
}
