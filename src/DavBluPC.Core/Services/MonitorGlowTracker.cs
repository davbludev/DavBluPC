using System.Globalization;
using DavBluPC.Core.Models;

namespace DavBluPC.Core.Services;

/// <summary>Opaque RGB color used by the platform-agnostic monitor glow tracker.</summary>
public readonly record struct RgbColor(byte R, byte G, byte B)
{
    public static readonly RgbColor Fallback = new(0x3B, 0x82, 0xF6);

    /// <summary>Parses <c>#RRGGBB</c> or <c>#AARRGGBB</c> (ignoring alpha). Falls back to <see cref="Fallback"/>.</summary>
    public static RgbColor ParseHex(string? hex)
    {
        var digits = hex.AsSpan().Trim().TrimStart('#');
        if (digits.Length == 8)
        {
            digits = digits[2..];
        }

        return digits.Length == 6
            && uint.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var rgb)
                ? new RgbColor((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb)
                : Fallback;
    }
}

/// <summary>Computed per-monitor glow parameters for a single overlay frame.</summary>
public readonly record struct MonitorGlowFrame(
    MonitorInfo Monitor,
    RgbColor Color,
    double Opacity,
    double EffectiveOpacity);

/// <summary>
/// Pure, non-WPF state and animation tracker for per-monitor edge glow indicators.
/// </summary>
public sealed class MonitorGlowTracker
{
    public const double FadeInSeconds = 0.18;
    public const double FadeOutSeconds = 0.45;
    private const double ColorBlendRate = 15.0;
    private const double BusyBlendRate = 6.0;
    private const double ColorSnapThreshold = 0.5;
    private const double HoldPulsePeriodSeconds = 2.6;
    private const double BusyPulsePeriodDeltaSeconds = 0.8;

    private readonly Dictionary<string, AgentEntry> _agents = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MonitorState> _monitorsByDevice = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (AgentState Agent, bool AnyBusy)> _dominants = new(StringComparer.Ordinal);
    private readonly List<MonitorGlowFrame> _activeFrames = [];
    private IReadOnlyList<MonitorInfo> _monitors = [];
    private TimeSpan _lastIdleTimeout;

    public IReadOnlyList<MonitorGlowFrame> ActiveFrames => _activeFrames;

    /// <summary>Updates the agent and monitor snapshots. Only a change in <see cref="AgentState.ActivityVersion"/> wakes an idle-hidden agent.</summary>
    public void Sync(IReadOnlyList<AgentState> agents, IReadOnlyList<MonitorInfo> monitors, DateTimeOffset now)
    {
        _monitors = monitors;

        var seenMonitors = new HashSet<string>(StringComparer.Ordinal);
        foreach (var monitor in monitors)
        {
            seenMonitors.Add(monitor.DeviceName);
            if (_monitorsByDevice.TryGetValue(monitor.DeviceName, out var state))
            {
                state.Monitor = monitor;
            }
            else
            {
                _monitorsByDevice.Add(monitor.DeviceName, new MonitorState(monitor));
            }
        }

        if (_monitorsByDevice.Count > seenMonitors.Count)
        {
            foreach (var device in _monitorsByDevice.Keys.Where(k => !seenMonitors.Contains(k)).ToArray())
            {
                _monitorsByDevice.Remove(device);
            }
        }

        var seenAgents = new HashSet<string>(StringComparer.Ordinal);
        foreach (var agent in agents)
        {
            seenAgents.Add(agent.AgentId);
            if (_agents.TryGetValue(agent.AgentId, out var entry))
            {
                if (agent.ConnectedAtUtc != entry.ConnectedAtUtc)
                {
                    entry.ConnectedAtUtc = agent.ConnectedAtUtc;
                    entry.LastActivityVersion = agent.ActivityVersion;
                    entry.HiddenByIdle = false;
                }
                else if (agent.ActivityVersion != entry.LastActivityVersion)
                {
                    entry.LastActivityVersion = agent.ActivityVersion;
                    entry.HiddenByIdle = false;
                }
                else if (!entry.HiddenByIdle
                    && _lastIdleTimeout > TimeSpan.Zero
                    && !entry.Agent.IsBusy
                    && now >= entry.Agent.LastActivityUtc + _lastIdleTimeout)
                {
                    // Evaluate expiration against the previous snapshot before a passive Touch/SetBusy overwrites it.
                    entry.HiddenByIdle = true;
                }

                entry.Agent = agent;
            }
            else
            {
                // Newly tracked agents start active only if they have a valid target; idle check runs in Advance.
                _agents.Add(agent.AgentId, new AgentEntry(agent, agent.ConnectedAtUtc, agent.ActivityVersion));
            }
        }

        if (_agents.Count > seenAgents.Count)
        {
            foreach (var agentId in _agents.Keys.Where(k => !seenAgents.Contains(k)).ToArray())
            {
                _agents.Remove(agentId);
            }
        }
    }

    /// <summary>
    /// Advances opacity, color blending, busy ramp, and breathing pulse for all monitors.
    /// Returns true while any monitor is visible or fading in; false once all monitors are fully faded out.
    /// </summary>
    public bool Advance(double dt, DateTimeOffset now, TimeSpan idleTimeout, bool isPaused, bool enabled)
    {
        dt = Math.Max(0, dt);
        _lastIdleTimeout = idleTimeout;

        foreach (var entry in _agents.Values)
        {
            if (!entry.HiddenByIdle
                && idleTimeout > TimeSpan.Zero
                && !entry.Agent.IsBusy
                && now >= entry.Agent.LastActivityUtc + idleTimeout)
            {
                entry.HiddenByIdle = true;
            }
        }

        _dominants.Clear();
        if (!isPaused && enabled && _monitors.Count > 0)
        {
            foreach (var entry in _agents.Values)
            {
                if (entry.HiddenByIdle)
                {
                    continue;
                }

                var agent = entry.Agent;
                if (agent.ActiveAllMonitors)
                {
                    for (var i = 0; i < _monitors.Count; i++)
                    {
                        MergeDominant(_monitors[i], agent);
                    }
                }
                else if (agent.ActiveBounds is { } bounds)
                {
                    if (MonitorLocator.FindMonitorForRect(_monitors, bounds) is { } monitor)
                    {
                        MergeDominant(monitor, agent);
                    }
                }
                else if (agent.HasCursorPosition)
                {
                    if (MonitorLocator.FindMonitorForPoint(_monitors, agent.TargetX, agent.TargetY) is { } monitor)
                    {
                        MergeDominant(monitor, agent);
                    }
                }
            }
        }

        _activeFrames.Clear();
        var isAnimating = false;

        foreach (var state in _monitorsByDevice.Values)
        {
            var targetActive = _dominants.TryGetValue(state.Monitor.DeviceName, out var match);
            if (targetActive)
            {
                var targetColor = RgbColor.ParseHex(match.Agent.ColorHex);
                if (state.Opacity <= 0)
                {
                    state.R = targetColor.R;
                    state.G = targetColor.G;
                    state.B = targetColor.B;
                    state.PulsePhase = 0;
                    state.BusyBlend = match.AnyBusy ? 1.0 : 0.0;
                }
                else
                {
                    var factor = 1.0 - Math.Exp(-ColorBlendRate * dt);
                    state.R = BlendChannel(state.R, targetColor.R, factor);
                    state.G = BlendChannel(state.G, targetColor.G, factor);
                    state.B = BlendChannel(state.B, targetColor.B, factor);
                    state.BusyBlend = MoveToward(state.BusyBlend, match.AnyBusy ? 1.0 : 0.0, BusyBlendRate * dt);
                }

                state.Opacity = Math.Min(1.0, state.Opacity + dt / FadeInSeconds);
            }
            else
            {
                state.BusyBlend = MoveToward(state.BusyBlend, 0.0, BusyBlendRate * dt);
                state.Opacity = Math.Max(0.0, state.Opacity - dt / FadeOutSeconds);
            }

            if (state.Opacity > 0)
            {
                var period = HoldPulsePeriodSeconds - BusyPulsePeriodDeltaSeconds * state.BusyBlend;
                state.PulsePhase = (state.PulsePhase + dt * Math.Tau / period) % Math.Tau;
                var effectiveOpacity = state.Opacity *
                    ((0.77 + 0.12 * state.BusyBlend) + (0.09 + 0.02 * state.BusyBlend) * Math.Cos(state.PulsePhase));

                var color = new RgbColor(
                    (byte)Math.Round(Math.Clamp(state.R, 0, 255)),
                    (byte)Math.Round(Math.Clamp(state.G, 0, 255)),
                    (byte)Math.Round(Math.Clamp(state.B, 0, 255)));
                _activeFrames.Add(new MonitorGlowFrame(state.Monitor, color, state.Opacity, effectiveOpacity));
                isAnimating = true;
            }
            else if (targetActive)
            {
                // First frame right after Sync() may have dt == 0; keep the timer running so the fade-in proceeds.
                isAnimating = true;
            }
        }

        return isAnimating;
    }

    /// <summary>Returns the earliest idle fade deadline across non-hidden, non-busy agents targeting a monitor.</summary>
    public DateTimeOffset? NextIdleFadeUtc(TimeSpan idleTimeout)
    {
        if (idleTimeout <= TimeSpan.Zero || _monitors.Count == 0)
        {
            return null;
        }

        DateTimeOffset? earliest = null;
        foreach (var entry in _agents.Values)
        {
            if (entry.HiddenByIdle || entry.Agent.IsBusy)
            {
                continue;
            }

            if (MonitorLocator.ResolveAgentMonitors(entry.Agent, _monitors).Count == 0)
            {
                continue;
            }

            var deadline = entry.Agent.LastActivityUtc + idleTimeout;
            if (earliest is null || deadline < earliest)
            {
                earliest = deadline;
            }
        }

        return earliest;
    }

    private static int ComparePriority(AgentState candidate, AgentState current)
    {
        if (candidate.IsBusy != current.IsBusy)
        {
            return candidate.IsBusy ? 1 : -1;
        }

        var timeCmp = candidate.LastActivityUtc.CompareTo(current.LastActivityUtc);
        if (timeCmp != 0)
        {
            return timeCmp;
        }

        return candidate.ActivityVersion.CompareTo(current.ActivityVersion);
    }

    private static double BlendChannel(double current, byte target, double factor)
    {
        var next = current + (target - current) * factor;
        return Math.Abs(target - next) <= ColorSnapThreshold ? target : next;
    }

    private static double MoveToward(double current, double target, double maxDelta) =>
        Math.Abs(target - current) <= maxDelta ? target : current + Math.Sign(target - current) * maxDelta;

    private void MergeDominant(MonitorInfo monitor, AgentState agent)
    {
        if (_dominants.TryGetValue(monitor.DeviceName, out var existing))
        {
            var anyBusy = existing.AnyBusy || agent.IsBusy;
            var winner = ComparePriority(agent, existing.Agent) > 0 ? agent : existing.Agent;
            _dominants[monitor.DeviceName] = (winner, anyBusy);
        }
        else
        {
            _dominants.Add(monitor.DeviceName, (agent, agent.IsBusy));
        }
    }

    private sealed class AgentEntry(AgentState agent, DateTimeOffset connectedAtUtc, long lastActivityVersion)
    {
        public AgentState Agent { get; set; } = agent;
        public DateTimeOffset ConnectedAtUtc { get; set; } = connectedAtUtc;
        public long LastActivityVersion { get; set; } = lastActivityVersion;
        public bool HiddenByIdle { get; set; }
    }

    private sealed class MonitorState(MonitorInfo monitor)
    {
        public MonitorInfo Monitor { get; set; } = monitor;
        public double Opacity { get; set; }
        public double R { get; set; } = RgbColor.Fallback.R;
        public double G { get; set; } = RgbColor.Fallback.G;
        public double B { get; set; } = RgbColor.Fallback.B;
        public double BusyBlend { get; set; }
        public double PulsePhase { get; set; }
    }
}
