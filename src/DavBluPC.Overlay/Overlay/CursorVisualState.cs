using System.Globalization;
using System.Windows.Media;
using DavBluPC.Core.Models;

namespace DavBluPC.Overlay.Overlay;

/// <summary>A click ripple in progress. <see cref="Progress"/> runs from 0 (just started) to 1 (finished).</summary>
internal readonly record struct RippleFrame(PointPx Position, double Progress);

/// <summary>
/// Interpolated on-screen state of one agent's cursor. Coordinates are physical virtual-screen pixels. Only exists for
/// agents that have a cursor position, and starts out right there. Only used on the UI thread.
/// </summary>
internal sealed class CursorVisualState
{
    private const double FollowRate = 18;
    private const double SettleDistancePx = 0.25;
    private const double PulsePeriodSeconds = 1.1;

    private static readonly TimeSpan HighlightHold = TimeSpan.FromMilliseconds(900);
    private static readonly TimeSpan HighlightFade = TimeSpan.FromMilliseconds(350);
    private static readonly TimeSpan CursorFadeDuration = TimeSpan.FromMilliseconds(450);
    private static readonly Color FallbackColor = Color.FromRgb(0x3B, 0x82, 0xF6);

    private readonly List<AgentCursorEffect> _effects = [];
    private readonly List<RippleFrame> _ripples = [];
    private Guid? _lastEffectId;
    private DateTimeOffset _highlightFadeStart;
    private bool _hiddenByIdle;

    public CursorVisualState(AgentState agent, DateTimeOffset now)
    {
        Agent = agent;
        RenderX = agent.CursorX;
        RenderY = agent.CursorY;
        SetColor(agent.ColorHex);
        ShowHighlight(agent.HighlightBounds, now);
        AddEffect(agent.LastEffect);
    }

    public AgentState Agent { get; private set; }

    public double RenderX { get; private set; }
    public double RenderY { get; private set; }
    public double TargetX => Agent.TargetX;
    public double TargetY => Agent.TargetY;

    public Color Color { get; private set; }
    public SolidColorBrush Brush { get; private set; } = Brushes.Transparent;

    /// <summary>The highlighted element, or null once its highlight has completely faded out.</summary>
    public RectPx? HighlightBounds { get; private set; }
    public double HighlightOpacity { get; private set; }

    public IReadOnlyList<RippleFrame> Ripples => _ripples;

    /// <summary>Opacity of the busy dot, pulsing while the agent is busy.</summary>
    public double BusyPulse { get; private set; } = 1;

    /// <summary>Opacity of the whole cursor. Once idling has faded it to 0, only a cursor update shows it again.</summary>
    public double CursorOpacity { get; private set; } = 1;

    /// <summary>Takes over a newer registry snapshot of the same agent.</summary>
    public void Update(AgentState agent, DateTimeOffset now)
    {
        var previous = Agent;
        Agent = agent;

        if (agent.ColorHex != previous.ColorHex)
        {
            SetColor(agent.ColorHex);
        }

        var hasNewEffect = AddEffect(agent.LastEffect);

        // The registry keeps reporting the last highlight, also for updates that have nothing to do with it (busy flag,
        // keep-alive). Only a cursor update may therefore restart it.
        var isCursorUpdate = agent.CursorVersion != previous.CursorVersion
            || hasNewEffect
            || agent.HighlightBounds != previous.HighlightBounds
            || (agent.CursorX, agent.CursorY, agent.TargetX, agent.TargetY)
                != (previous.CursorX, previous.CursorY, previous.TargetX, previous.TargetY);
        if (isCursorUpdate)
        {
            if (_hiddenByIdle || CursorOpacity <= 0)
            {
                // Reappear right at the new target instead of sliding in from where the cursor vanished.
                RenderX = agent.TargetX;
                RenderY = agent.TargetY;
            }

            _hiddenByIdle = false;
            CursorOpacity = 1;
            ShowHighlight(agent.HighlightBounds, now);
        }
    }

    /// <summary>When the cursor will start to fade out, or null if it will not or is already hidden.</summary>
    public DateTimeOffset? NextIdleFadeUtc(TimeSpan cursorIdleTimeout) =>
        cursorIdleTimeout <= TimeSpan.Zero || Agent.IsBusy || _hiddenByIdle || CursorOpacity <= 0
            ? null
            : Agent.LastActivityUtc + cursorIdleTimeout;

    /// <summary>
    /// Advances all animations. Returns false if nothing will change until the next <see cref="Update"/> or
    /// <see cref="NextIdleFadeUtc"/>. A non-positive <paramref name="cursorIdleTimeout"/> never hides the cursor.
    /// </summary>
    public bool Advance(double dt, DateTimeOffset now, TimeSpan cursorIdleTimeout)
    {
        var fadingCursor = AdvanceCursorFade(now, cursorIdleTimeout);
        var moving = AdvancePosition(dt);
        var rippling = AdvanceRipples(now);
        var highlighting = AdvanceHighlight(now);

        BusyPulse = Agent.IsBusy
            ? 0.65 + 0.35 * Math.Cos(now.ToUnixTimeMilliseconds() / 1000.0 % PulsePeriodSeconds / PulsePeriodSeconds * Math.Tau)
            : 1;

        return moving || rippling || highlighting || fadingCursor || (!_hiddenByIdle && Agent.IsBusy);
    }

    /// <summary>
    /// Parses <c>#RRGGBB</c> or <c>#AARRGGBB</c>. Alpha is ignored so that no agent can make its cursor invisible.
    /// </summary>
    public static Color ParseColor(string? hex)
    {
        var digits = hex.AsSpan().TrimStart('#');
        if (digits.Length == 8)
        {
            digits = digits[2..];
        }

        return digits.Length == 6
            && uint.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var rgb)
                ? Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb)
                : FallbackColor;
    }

    public static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private void SetColor(string hex)
    {
        Color = ParseColor(hex);
        Brush = CreateFrozenBrush(Color);
    }

    private bool AddEffect(AgentCursorEffect? effect)
    {
        if (effect is null || effect.Id == _lastEffectId)
        {
            return false;
        }

        _lastEffectId = effect.Id;
        _effects.Add(effect);
        return true;
    }

    private void ShowHighlight(RectPx? bounds, DateTimeOffset now)
    {
        if (bounds is { IsEmpty: false })
        {
            HighlightBounds = bounds;
            _highlightFadeStart = now + HighlightHold;
        }
        else if (_highlightFadeStart > now)
        {
            // The cursor moved on to something without bounds: let the old highlight fade right away.
            _highlightFadeStart = now;
        }
    }

    private bool AdvanceCursorFade(DateTimeOffset now, TimeSpan cursorIdleTimeout)
    {
        if (_hiddenByIdle)
        {
            CursorOpacity = 0;
            return false;
        }

        if (cursorIdleTimeout <= TimeSpan.Zero || Agent.IsBusy)
        {
            CursorOpacity = 1;
            return false;
        }

        var fadeStart = Agent.LastActivityUtc + cursorIdleTimeout;
        if (now < fadeStart)
        {
            CursorOpacity = 1;
            return false;
        }

        CursorOpacity = Math.Clamp(1 - (now - fadeStart) / CursorFadeDuration, 0, 1);
        if (CursorOpacity > 0)
        {
            return true;
        }

        _hiddenByIdle = true;
        HighlightBounds = null;
        return false;
    }

    private bool AdvancePosition(double dt)
    {
        if (RenderX == TargetX && RenderY == TargetY)
        {
            return false;
        }

        var factor = 1 - Math.Exp(-FollowRate * dt);
        RenderX += (TargetX - RenderX) * factor;
        RenderY += (TargetY - RenderY) * factor;

        if (Math.Abs(TargetX - RenderX) < SettleDistancePx && Math.Abs(TargetY - RenderY) < SettleDistancePx)
        {
            RenderX = TargetX;
            RenderY = TargetY;
        }

        return true;
    }

    private bool AdvanceRipples(DateTimeOffset now)
    {
        _ripples.Clear();
        for (var i = _effects.Count - 1; i >= 0; i--)
        {
            var effect = _effects[i];
            var progress = (now - effect.CreatedAtUtc).TotalMilliseconds / Math.Max(1, effect.DurationMs);
            if (progress >= 1)
            {
                _effects.RemoveAt(i);
            }
            else
            {
                _ripples.Add(new RippleFrame(effect.Position, Math.Max(0, progress)));
            }
        }

        return _ripples.Count > 0;
    }

    private bool AdvanceHighlight(DateTimeOffset now)
    {
        if (HighlightBounds is null)
        {
            return false;
        }

        HighlightOpacity = Math.Clamp(1 - (now - _highlightFadeStart) / HighlightFade, 0, 1);
        if (HighlightOpacity > 0)
        {
            return true;
        }

        HighlightBounds = null;
        return false;
    }
}
