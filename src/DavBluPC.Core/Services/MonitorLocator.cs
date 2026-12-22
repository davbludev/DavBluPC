using DavBluPC.Core.Models;

namespace DavBluPC.Core.Services;

/// <summary>Pure geometry helpers for resolving which monitor(s) an agent is operating on.</summary>
public static class MonitorLocator
{
    /// <summary>
    /// Returns the monitor containing (<paramref name="x"/>, <paramref name="y"/>), or the nearest monitor by squared
    /// Euclidean distance to its bounds if the point lies outside all monitors. Returns null if <paramref name="monitors"/>
    /// is empty.
    /// </summary>
    public static MonitorInfo? FindMonitorForPoint(IReadOnlyList<MonitorInfo> monitors, double x, double y)
    {
        if (monitors.Count == 0)
        {
            return null;
        }

        foreach (var monitor in monitors)
        {
            var bounds = monitor.Bounds;
            if (x >= bounds.X && x < bounds.Right && y >= bounds.Y && y < bounds.Bottom)
            {
                return monitor;
            }
        }

        MonitorInfo? nearest = null;
        var bestDistanceSq = double.PositiveInfinity;
        foreach (var monitor in monitors)
        {
            var bounds = monitor.Bounds;
            var dx = x < bounds.X ? bounds.X - x : x > bounds.Right ? x - bounds.Right : 0;
            var dy = y < bounds.Y ? bounds.Y - y : y > bounds.Bottom ? y - bounds.Bottom : 0;
            var distanceSq = dx * dx + dy * dy;
            if (distanceSq < bestDistanceSq)
            {
                bestDistanceSq = distanceSq;
                nearest = monitor;
            }
        }

        return nearest;
    }

    /// <summary>
    /// Returns the monitor with the largest positive intersection area with <paramref name="rect"/>. If
    /// <paramref name="rect"/> is empty or disjoint from all monitors, falls back to <see cref="FindMonitorForPoint"/>
    /// at its origin (when empty) or center.
    /// </summary>
    public static MonitorInfo? FindMonitorForRect(IReadOnlyList<MonitorInfo> monitors, RectPx rect)
    {
        if (monitors.Count == 0)
        {
            return null;
        }

        if (rect.IsEmpty)
        {
            return FindMonitorForPoint(monitors, rect.X, rect.Y);
        }

        MonitorInfo? best = null;
        long bestArea = 0;
        foreach (var monitor in monitors)
        {
            var bounds = monitor.Bounds;
            var left = Math.Max(rect.X, bounds.X);
            var top = Math.Max(rect.Y, bounds.Y);
            var right = Math.Min(rect.Right, bounds.Right);
            var bottom = Math.Min(rect.Bottom, bounds.Bottom);
            if (right > left && bottom > top)
            {
                var area = (long)(right - left) * (bottom - top);
                if (area > bestArea)
                {
                    bestArea = area;
                    best = monitor;
                }
            }
        }

        return best ?? FindMonitorForPoint(monitors, rect.CenterX, rect.CenterY);
    }

    /// <summary>Resolves the monitor(s) currently targeted by <paramref name="agent"/>.</summary>
    public static IReadOnlyList<MonitorInfo> ResolveAgentMonitors(AgentState agent, IReadOnlyList<MonitorInfo> monitors)
    {
        if (monitors.Count == 0)
        {
            return [];
        }

        if (agent.ActiveAllMonitors)
        {
            return monitors;
        }

        if (agent.ActiveBounds is { } bounds)
        {
            return FindMonitorForRect(monitors, bounds) is { } match ? [match] : [];
        }

        if (agent.HasCursorPosition)
        {
            return FindMonitorForPoint(monitors, agent.TargetX, agent.TargetY) is { } match ? [match] : [];
        }

        return [];
    }
}
