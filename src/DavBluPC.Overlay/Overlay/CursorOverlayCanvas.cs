using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using DavBluPC.Core.Configuration;
using DavBluPC.Core.Models;
using DavBluPC.Core.Services;

namespace DavBluPC.Overlay.Overlay;

/// <summary>
/// Draws the cursors of all agents and the paused banner. The frame timer only runs while something is animating, and a
/// one-shot timer wakes it up to fade out idle cursors, so an idle overlay costs nothing.
/// </summary>
internal sealed class CursorOverlayCanvas : FrameworkElement
{
    private const double LabelOffsetX = 14;
    private const double LabelOffsetY = 18;
    private const double LabelGap = 3;
    private const double MaxNameWidth = 200;
    private const double MaxActionWidth = 340;
    private const double RippleMinRadius = 5;
    private const double RippleMaxRadius = 30;

    // Keeps cursors from jumping after the UI thread was busy for a while.
    private const double MaxFrameSeconds = 0.1;

    private static readonly Typeface NameTypeface = new(
        new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
    private static readonly Typeface ActionTypeface = new(
        new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    private static readonly Brush ActionBackground = FrozenBrush(0xE0, 0x11, 0x18, 0x27);
    private static readonly Brush ActionForeground = FrozenBrush(0xFF, 0xE5, 0xE7, 0xEB);
    private static readonly Brush DarkText = FrozenBrush(0xFF, 0x11, 0x18, 0x27);
    private static readonly Brush BannerBackground = FrozenBrush(0xE6, 0xB9, 0x1C, 0x1C);
    private static readonly Brush BannerAccent = FrozenBrush(0xFF, 0xFB, 0xBF, 0x24);
    private static readonly Pen BannerBorder = FrozenPen(BannerAccent, 1.5);
    private static readonly Pen PointerOutline = FrozenPen(Brushes.White, 2.5);

    // Two stacked translucent copies imitate a soft shadow; bitmap effects would be far too slow at this window size.
    private static readonly Brush ShadowBrush = FrozenBrush(0x30, 0, 0, 0);
    private static readonly Pen ShadowPenWide = FrozenPen(ShadowBrush, 5);
    private static readonly Pen ShadowPenNarrow = FrozenPen(ShadowBrush, 3);

    // The tip is at (0,0).
    private static readonly Geometry PointerGeometry = FrozenGeometry("M 0,0 L 5.6,19 L 9.6,11.2 L 18,8 Z");

    private readonly AgentRegistry _agents;
    private readonly SafetyController _safety;
    private readonly MonitorGlowSetting _glowSetting;
    private readonly MonitorGlowTracker _monitorGlow = new();
    private readonly MonitorEdgeGlowRenderer _monitorGlowRenderer = new();
    private readonly Func<RectPx, Rect> _toLocalRect;
    private readonly Func<MonitorInfo?, double> _visualScale;
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _idleHideTimer;
    private readonly TimeSpan _cursorIdleTimeout;
    private readonly Dictionary<string, CursorVisualState> _cursorsById = new(StringComparer.Ordinal);
    private readonly List<CursorVisualState> _cursors = [];

    private RectPx _bounds;
    private IReadOnlyList<MonitorInfo> _monitors = [];
    private double _dipsPerPixel = 1;
    private double _pixelsPerDip = 1;
    private long _lastFrame = Stopwatch.GetTimestamp();

    public CursorOverlayCanvas(
        AgentRegistry agents,
        SafetyController safety,
        DavBluPcOptions options,
        MonitorGlowSetting glowSetting)
    {
        _agents = agents;
        _safety = safety;
        _glowSetting = glowSetting;
        _toLocalRect = ToLocal;
        _visualScale = VisualScale;

        IsHitTestVisible = false;
        Focusable = false;

        // Timer messages arrive on ~15.6 ms system ticks; asking for slightly less than a frame keeps 60 fps from
        // degrading to every second tick.
        var frameMs = 1000.0 / Math.Clamp(options.OverlayFps, 1, 240);
        _timer = new DispatcherTimer(DispatcherPriority.Render, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(Math.Max(1, frameMs - 2)),
        };
        _timer.Tick += (_, _) => RenderFrame();

        _cursorIdleTimeout = options.CursorIdleTimeoutSeconds > 0
            ? TimeSpan.FromSeconds(options.CursorIdleTimeoutSeconds)
            : TimeSpan.Zero;
        _idleHideTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher);
        _idleHideTimer.Tick += (_, _) =>
        {
            _idleHideTimer.Stop();
            _lastFrame = Stopwatch.GetTimestamp();
            RenderFrame();
        };
    }

    /// <summary>The hotkey advertised in the paused banner, or null if there is none.</summary>
    public string? HotkeyText { get; set; } = "Ctrl+Alt+Pause";

    /// <summary>Raised when the overlay starts animating after having been idle.</summary>
    public event Action? AnimationStarted;

    /// <summary>Sets the mapping from physical pixels to the canvas, whose origin is the top-left of <paramref name="bounds"/>.</summary>
    public void SetLayout(RectPx bounds, IReadOnlyList<MonitorInfo> monitors, double dipsPerPixel)
    {
        _bounds = bounds;
        _monitors = monitors;
        _dipsPerPixel = dipsPerPixel;
        _pixelsPerDip = 1 / dipsPerPixel;
        InvalidateVisual();
    }

    /// <summary>Picks up the current agent and pause state. Must be called on the UI thread after every change.</summary>
    public void Sync()
    {
        var now = DateTimeOffset.UtcNow;

        var allAgents = _agents.GetAll();
        _monitorGlow.Sync(allAgents, _monitors, now);

        // Agents without a position have not used their cursor yet. Showing them would stack them all at (0, 0).
        var snapshot = allAgents.Where(agent => agent.HasCursorPosition).ToArray();

        _cursors.Clear();
        foreach (var agent in snapshot)
        {
            if (_cursorsById.TryGetValue(agent.AgentId, out var cursor))
            {
                cursor.Update(agent, now);
            }
            else
            {
                cursor = new CursorVisualState(agent, now);
                _cursorsById.Add(agent.AgentId, cursor);
            }

            _cursors.Add(cursor);
        }

        if (_cursorsById.Count > _cursors.Count)
        {
            foreach (var goneId in _cursorsById.Keys.Except(snapshot.Select(a => a.AgentId)).ToArray())
            {
                _cursorsById.Remove(goneId);
            }
        }

        if (!_timer.IsEnabled)
        {
            // The time spent idle must not count as animation time, or cursors would skip most of their way.
            _lastFrame = Stopwatch.GetTimestamp();
            RenderFrame();
        }
    }

    public void Stop()
    {
        _timer.Stop();
        _idleHideTimer.Stop();
    }

    protected override void OnRender(DrawingContext dc)
    {
        // Monitor edge glow sits beneath highlights, ripples, cursors, and the paused banner.
        _monitorGlowRenderer.Draw(dc, _monitorGlow.ActiveFrames, _toLocalRect, _visualScale, _dipsPerPixel, _pixelsPerDip);

        // Highlights and ripples first, so that they never cover another agent's pointer or label.
        foreach (var cursor in _cursors)
        {
            DrawHighlight(dc, cursor);
            DrawRipples(dc, cursor);
        }

        foreach (var cursor in _cursors)
        {
            DrawCursor(dc, cursor);
        }

        if (_safety.IsPaused)
        {
            DrawPausedBanner(dc);
        }
    }

    private void RenderFrame()
    {
        var elapsed = Stopwatch.GetElapsedTime(_lastFrame).TotalSeconds;
        _lastFrame = Stopwatch.GetTimestamp();

        var now = DateTimeOffset.UtcNow;
        var clampedDt = Math.Min(elapsed, MaxFrameSeconds);
        var isAnimating = false;
        foreach (var cursor in _cursors)
        {
            isAnimating |= cursor.Advance(clampedDt, now, _cursorIdleTimeout);
        }

        isAnimating |= _monitorGlow.Advance(clampedDt, now, _cursorIdleTimeout, _safety.IsPaused, _glowSetting.IsEnabled);

        InvalidateVisual();

        if (!isAnimating)
        {
            _timer.Stop();
            ScheduleIdleHide(now);
            return;
        }

        _idleHideTimer.Stop();
        if (!_timer.IsEnabled)
        {
            _timer.Start();
            AnimationStarted?.Invoke();
        }
    }

    /// <summary>Wakes the overlay up when the next cursor or monitor glow has been idle for long enough to fade out.</summary>
    private void ScheduleIdleHide(DateTimeOffset now)
    {
        _idleHideTimer.Stop();
        var cursorDeadline = _cursors.Min(cursor => cursor.NextIdleFadeUtc(_cursorIdleTimeout));
        var glowDeadline = _monitorGlow.NextIdleFadeUtc(_cursorIdleTimeout);
        DateTimeOffset? deadline = (cursorDeadline, glowDeadline) switch
        {
            (null, null) => null,
            (not null, null) => cursorDeadline,
            (null, not null) => glowDeadline,
            (not null, not null) => cursorDeadline < glowDeadline ? cursorDeadline : glowDeadline,
        };
        if (deadline is { } wakeUtc)
        {
            // DispatcherTimer only accepts intervals up to int.MaxValue ms; waking up early merely reschedules.
            _idleHideTimer.Interval = TimeSpan.FromMilliseconds(
                Math.Clamp((wakeUtc - now).TotalMilliseconds, 1, int.MaxValue));
            _idleHideTimer.Start();
        }
    }

    private void DrawHighlight(DrawingContext dc, CursorVisualState cursor)
    {
        if (cursor.CursorOpacity <= 0 || cursor.HighlightBounds is not { } bounds)
        {
            return;
        }

        var scale = VisualScale(MonitorAt(bounds.CenterX, bounds.CenterY));
        var rect = ToLocal(bounds);
        rect.Inflate(3 * scale, 3 * scale);
        var radius = 6 * scale;

        dc.PushOpacity(cursor.HighlightOpacity * cursor.CursorOpacity);
        dc.DrawRoundedRectangle(Tint(cursor, 0x22), FrozenPen(Tint(cursor, 0x44), 7 * scale), rect, radius, radius);
        dc.DrawRoundedRectangle(null, FrozenPen(cursor.Brush, 2 * scale), rect, radius, radius);
        dc.Pop();
    }

    private void DrawRipples(DrawingContext dc, CursorVisualState cursor)
    {
        foreach (var ripple in cursor.Ripples)
        {
            var scale = VisualScale(MonitorAt(ripple.Position.X, ripple.Position.Y));
            var eased = 1 - Math.Pow(1 - ripple.Progress, 3);
            var radius = (RippleMinRadius + (RippleMaxRadius - RippleMinRadius) * eased) * scale;

            dc.PushOpacity(1 - ripple.Progress);
            dc.DrawEllipse(
                Tint(cursor, 0x40),
                FrozenPen(cursor.Brush, 3 * scale),
                ToLocal(ripple.Position.X, ripple.Position.Y),
                radius,
                radius);
            dc.Pop();
        }
    }

    private void DrawCursor(DrawingContext dc, CursorVisualState cursor)
    {
        if (cursor.CursorOpacity <= 0)
        {
            return;
        }

        var isFading = cursor.CursorOpacity < 1;
        if (isFading)
        {
            dc.PushOpacity(cursor.CursorOpacity);
        }

        var monitor = MonitorAt(cursor.RenderX, cursor.RenderY);
        var scale = VisualScale(monitor);
        var tip = ToLocal(cursor.RenderX, cursor.RenderY);

        // Everything below is drawn relative to the tip, in DIPs of the monitor the cursor is on.
        dc.PushTransform(new MatrixTransform(scale, 0, 0, scale, tip.X, tip.Y));
        DrawLabel(dc, cursor, RelativeTo(tip, scale, monitor));

        dc.PushTransform(new TranslateTransform(1, 2));
        dc.DrawGeometry(null, ShadowPenWide, PointerGeometry);
        dc.DrawGeometry(ShadowBrush, ShadowPenNarrow, PointerGeometry);
        dc.Pop();

        dc.DrawGeometry(null, PointerOutline, PointerGeometry);
        dc.DrawGeometry(cursor.Brush, null, PointerGeometry);
        dc.Pop();

        if (isFading)
        {
            dc.Pop();
        }
    }

    private void DrawLabel(DrawingContext dc, CursorVisualState cursor, Rect monitor)
    {
        const double paddingX = 8;
        const double paddingY = 3;
        const double dotRadius = 3;
        const double dotSpace = 11;

        var color = cursor.Color;
        var isLight = 0.2126 * color.R + 0.7152 * color.G + 0.0722 * color.B > 200;
        var textBrush = isLight ? DarkText : Brushes.White;

        var isBusy = cursor.Agent.IsBusy;
        var name = CreateText(cursor.Agent.Name, NameTypeface, 12, textBrush, MaxNameWidth);
        var nameSize = new Size(
            name.Width + 2 * paddingX + (isBusy ? dotSpace : 0),
            name.Height + 2 * paddingY);

        FormattedText? action = null;
        var actionSize = new Size(0, 0);
        if (!string.IsNullOrWhiteSpace(cursor.Agent.CurrentAction))
        {
            action = CreateText(cursor.Agent.CurrentAction, ActionTypeface, 11, ActionForeground, MaxActionWidth);
            actionSize = new Size(action.Width + 2 * paddingX, action.Height + 2 * paddingY);
        }

        // Normally bottom-right of the tip, but flipped near the monitor edges to stay readable.
        var width = Math.Max(nameSize.Width, actionSize.Width);
        var height = nameSize.Height + (action is null ? 0 : LabelGap + actionSize.Height);
        var flipX = LabelOffsetX + width > monitor.Right;
        var top = LabelOffsetY + height > monitor.Bottom ? -height - 4 : LabelOffsetY;
        double LeftFor(double pillWidth) => flipX ? -pillWidth - 4 : LabelOffsetX;

        var nameRect = new Rect(new Point(LeftFor(nameSize.Width), top), nameSize);
        DrawPill(dc, cursor.Brush, nameRect);

        var textX = nameRect.X + paddingX;
        if (isBusy)
        {
            dc.PushOpacity(cursor.BusyPulse);
            dc.DrawEllipse(
                textBrush, null, new Point(textX + dotRadius, nameRect.Y + nameRect.Height / 2), dotRadius, dotRadius);
            dc.Pop();
            textX += dotSpace;
        }

        dc.DrawText(name, new Point(textX, nameRect.Y + paddingY));

        if (action is not null)
        {
            var actionRect = new Rect(new Point(LeftFor(actionSize.Width), nameRect.Bottom + LabelGap), actionSize);
            DrawPill(dc, ActionBackground, actionRect);
            dc.DrawText(action, new Point(actionRect.X + paddingX, actionRect.Y + paddingY));
        }
    }

    private void DrawPausedBanner(DrawingContext dc)
    {
        const double paddingX = 18;
        const double paddingY = 8;
        const double iconSpace = 20;

        var primary = _monitors.FirstOrDefault(m => m.IsPrimary);
        var area = ToLocal(primary?.Bounds ?? _bounds);
        var scale = VisualScale(primary);

        var message = HotkeyText is null
            ? "DavBluPC PAUSED — Agents blocked (resume from the tray icon)"
            : $"DavBluPC PAUSED — Agents blocked ({HotkeyText} to resume)";
        var text = CreateText(message, NameTypeface, 14, Brushes.White, maxWidth: 900);
        var width = text.Width + iconSpace + 2 * paddingX;
        var height = text.Height + 2 * paddingY;

        var left = area.X + (area.Width - width * scale) / 2;
        dc.PushTransform(new MatrixTransform(scale, 0, 0, scale, left, area.Y + 12 * scale));
        dc.DrawRoundedRectangle(BannerBackground, BannerBorder, new Rect(0, 0, width, height), 10, 10);
        dc.DrawRectangle(BannerAccent, null, new Rect(paddingX, height / 2 - 6, 4, 12));
        dc.DrawRectangle(BannerAccent, null, new Rect(paddingX + 7, height / 2 - 6, 4, 12));
        dc.DrawText(text, new Point(paddingX + iconSpace, paddingY));
        dc.Pop();
    }

    private static void DrawPill(DrawingContext dc, Brush fill, Rect rect)
    {
        var radius = Math.Min(rect.Height / 2, 10);
        dc.DrawRoundedRectangle(ShadowBrush, null, Rect.Offset(rect, 0, 1.5), radius, radius);
        dc.DrawRoundedRectangle(fill, null, rect, radius, radius);
    }

    private FormattedText CreateText(string text, Typeface typeface, double size, Brush brush, double maxWidth) => new(
        text.ReplaceLineEndings(" "),
        CultureInfo.CurrentUICulture,
        FlowDirection.LeftToRight,
        typeface,
        size,
        brush,
        _pixelsPerDip)
    {
        MaxTextWidth = maxWidth,
        MaxLineCount = 1,
        Trimming = TextTrimming.CharacterEllipsis,
    };

    private Point ToLocal(double x, double y) =>
        new((x - _bounds.X) * _dipsPerPixel, (y - _bounds.Y) * _dipsPerPixel);

    private Rect ToLocal(RectPx rect) => new(
        ToLocal(rect.X, rect.Y),
        new Size(Math.Max(0, rect.Width) * _dipsPerPixel, Math.Max(0, rect.Height) * _dipsPerPixel));

    private Rect RelativeTo(Point origin, double scale, MonitorInfo? monitor)
    {
        var area = ToLocal(monitor?.Bounds ?? _bounds);
        return new Rect(
            (area.X - origin.X) / scale, (area.Y - origin.Y) / scale, area.Width / scale, area.Height / scale);
    }

    private MonitorInfo? MonitorAt(double x, double y) => _monitors.FirstOrDefault(
        m => x >= m.Bounds.X && x < m.Bounds.Right && y >= m.Bounds.Y && y < m.Bounds.Bottom);

    /// <summary>
    /// The window has a single DPI although it spans all monitors. This factor makes cursors and labels appear in the
    /// size that is natural for the given monitor.
    /// </summary>
    private double VisualScale(MonitorInfo? monitor) =>
        monitor is { ScaleFactor: > 0 } ? monitor.ScaleFactor * _dipsPerPixel : 1;

    private static SolidColorBrush Tint(CursorVisualState cursor, byte alpha) =>
        CursorVisualState.CreateFrozenBrush(Color.FromArgb(alpha, cursor.Color.R, cursor.Color.G, cursor.Color.B));

    private static SolidColorBrush FrozenBrush(byte a, byte r, byte g, byte b) =>
        CursorVisualState.CreateFrozenBrush(Color.FromArgb(a, r, g, b));

    private static Pen FrozenPen(Brush brush, double thickness)
    {
        var pen = new Pen(brush, thickness) { LineJoin = PenLineJoin.Round };
        pen.Freeze();
        return pen;
    }

    private static Geometry FrozenGeometry(string path)
    {
        var geometry = Geometry.Parse(path);
        geometry.Freeze();
        return geometry;
    }
}
