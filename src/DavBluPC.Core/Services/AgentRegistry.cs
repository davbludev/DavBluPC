using System.Diagnostics.CodeAnalysis;
using DavBluPC.Core.Models;

namespace DavBluPC.Core.Services;

/// <summary>Thread-safe registry of connected agents and their on-screen cursor state.</summary>
public sealed class AgentRegistry
{
    private static readonly string[] Palette =
    [
        "#3B82F6", "#EF4444", "#10B981", "#F59E0B", "#A855F7",
        "#EC4899", "#06B6D4", "#F97316", "#84CC16", "#6366F1",
    ];

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _agents = new(StringComparer.Ordinal);
    private long _nextSequence;

    /// <summary>Raised after any state change, always outside the internal lock.</summary>
    public event Action? Changed;

    /// <summary>
    /// Registers an agent, or updates the supplied fields of an existing one. A missing or invalid color falls back to
    /// the palette for new agents and leaves the current color untouched for existing ones.
    /// </summary>
    public AgentState RegisterOrUpdate(
        string agentId,
        string? name = null,
        string? colorHex = null,
        PointPx? initialCursor = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);

        AgentState state;
        lock (_gate)
        {
            if (_agents.TryGetValue(agentId, out var entry))
            {
                state = entry.State with
                {
                    Name = string.IsNullOrWhiteSpace(name) ? entry.State.Name : name.Trim(),
                    ColorHex = NormalizeColor(colorHex) ?? entry.State.ColorHex,
                    LastActivityUtc = DateTimeOffset.UtcNow,
                };

                if (initialCursor is { } cursor)
                {
                    state = state with
                    {
                        CursorX = cursor.X,
                        CursorY = cursor.Y,
                        TargetX = cursor.X,
                        TargetY = cursor.Y,
                        HasCursorPosition = true,
                        CursorVersion = state.CursorVersion + 1,
                    };
                }

                entry.State = state;
            }
            else
            {
                state = AddLocked(agentId, name, colorHex, initialCursor?.X ?? 0, initialCursor?.Y ?? 0, hasCursorPosition: initialCursor.HasValue);
            }
        }

        Changed?.Invoke();
        return state;
    }

    public bool Remove(string agentId)
    {
        ArgumentNullException.ThrowIfNull(agentId);

        lock (_gate)
        {
            if (!_agents.Remove(agentId))
            {
                return false;
            }
        }

        Changed?.Invoke();
        return true;
    }

    public bool TryGet(string agentId, [MaybeNullWhen(false)] out AgentState state)
    {
        ArgumentNullException.ThrowIfNull(agentId);

        lock (_gate)
        {
            state = _agents.TryGetValue(agentId, out var entry) ? entry.State : null;
            return state is not null;
        }
    }

    /// <summary>Returns all agents ordered by connection time (registration order breaks ties).</summary>
    public IReadOnlyList<AgentState> GetAll()
    {
        lock (_gate)
        {
            return [.. _agents.Values
                .OrderBy(e => e.State.ConnectedAtUtc)
                .ThenBy(e => e.Sequence)
                .Select(e => e.State)];
        }
    }

    /// <summary>
    /// Starts a cursor move from the previous target to the new one, registering the agent if it is unknown.
    /// A null <paramref name="action"/> or <paramref name="effect"/> keeps the current one, whereas a null
    /// <paramref name="highlight"/> clears the highlight because it belonged to the previous target.
    /// </summary>
    public AgentState UpdateCursor(
        string agentId,
        double targetX,
        double targetY,
        string? action = null,
        RectPx? highlight = null,
        AgentCursorEffect? effect = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);

        AgentState state;
        lock (_gate)
        {
            // A newly registered agent appears directly at its target.
            var current = _agents.TryGetValue(agentId, out var entry)
                ? entry.State
                : AddLocked(agentId, name: null, colorHex: null, targetX, targetY, hasCursorPosition: true);

            state = current with
            {
                CursorX = current.HasCursorPosition ? current.TargetX : targetX,
                CursorY = current.HasCursorPosition ? current.TargetY : targetY,
                TargetX = targetX,
                TargetY = targetY,
                CurrentAction = action ?? current.CurrentAction,
                HighlightBounds = highlight,
                LastEffect = effect ?? current.LastEffect,
                LastActivityUtc = DateTimeOffset.UtcNow,
                HasCursorPosition = true,
                CursorVersion = current.CursorVersion + 1,
                ActiveBounds = null,
                ActiveAllMonitors = false,
                ActivityVersion = current.ActivityVersion + 1,
            };

            _agents[agentId].State = state;
        }

        Changed?.Invoke();
        return state;
    }

    /// <summary>
    /// Records non-cursor monitor activity (e.g., keyboard, window, UIA inspection, or screenshot) for an agent,
    /// registering the agent without a cursor position if it is unknown.
    /// </summary>
    public AgentState ReportActivity(string agentId, RectPx? bounds, bool allMonitors = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);

        RectPx? normalizedBounds = bounds is { IsEmpty: false } b ? b : null;

        AgentState state;
        lock (_gate)
        {
            var current = _agents.TryGetValue(agentId, out var entry)
                ? entry.State
                : AddLocked(agentId, name: null, colorHex: null, 0, 0, hasCursorPosition: false);

            state = current with
            {
                ActiveBounds = normalizedBounds,
                ActiveAllMonitors = allMonitors,
                LastActivityUtc = DateTimeOffset.UtcNow,
                ActivityVersion = current.ActivityVersion + 1,
            };

            _agents[agentId].State = state;
        }

        Changed?.Invoke();
        return state;
    }

    /// <summary>
    /// Sets the busy flag; unknown agents are ignored. While busy, a null <paramref name="action"/> keeps the current
    /// action; when becoming idle it clears it.
    /// </summary>
    public void SetBusy(string agentId, bool isBusy, string? action = null) =>
        UpdateExisting(agentId, state => state with
        {
            IsBusy = isBusy,
            CurrentAction = action ?? (isBusy ? state.CurrentAction : null),
        });

    /// <summary>Refreshes the agent's last-activity time; unknown agents are ignored.</summary>
    public void Touch(string agentId) => UpdateExisting(agentId, static state => state);

    /// <summary>
    /// Removes agents idle for longer than <paramref name="maxIdle"/> and returns how many were removed. A non-positive
    /// timeout removes nothing.
    /// </summary>
    public int PruneStale(TimeSpan maxIdle, DateTimeOffset? nowUtc = null)
    {
        if (maxIdle <= TimeSpan.Zero)
        {
            return 0;
        }

        int removed;
        lock (_gate)
        {
            var now = nowUtc ?? DateTimeOffset.UtcNow;
            string[] stale = [.. _agents.Values
                .Where(e => now - e.State.LastActivityUtc > maxIdle)
                .Select(e => e.State.AgentId)];

            foreach (var agentId in stale)
            {
                _agents.Remove(agentId);
            }

            removed = stale.Length;
        }

        if (removed > 0)
        {
            Changed?.Invoke();
        }

        return removed;
    }

    /// <summary>
    /// Hides the cursors of agents that are not busy and have been idle for longer than <paramref name="maxIdle"/>, and
    /// returns how many were hidden. The agents stay registered and their last-activity time is left untouched. A
    /// non-positive timeout hides nothing.
    /// </summary>
    public int HideIdleCursors(TimeSpan maxIdle, DateTimeOffset? nowUtc = null)
    {
        if (maxIdle <= TimeSpan.Zero)
        {
            return 0;
        }

        var hidden = 0;
        lock (_gate)
        {
            var now = nowUtc ?? DateTimeOffset.UtcNow;
            foreach (var entry in _agents.Values.Where(
                e => (e.State.HasCursorPosition || e.State.ActiveBounds.HasValue || e.State.ActiveAllMonitors)
                    && !e.State.IsBusy
                    && now - e.State.LastActivityUtc > maxIdle))
            {
                entry.State = entry.State with
                {
                    HasCursorPosition = false,
                    HighlightBounds = null,
                    CurrentAction = null,
                    LastEffect = null,
                    ActiveBounds = null,
                    ActiveAllMonitors = false,
                };
                hidden++;
            }
        }

        if (hidden > 0)
        {
            Changed?.Invoke();
        }

        return hidden;
    }

    private void UpdateExisting(string agentId, Func<AgentState, AgentState> update)
    {
        ArgumentNullException.ThrowIfNull(agentId);

        lock (_gate)
        {
            if (!_agents.TryGetValue(agentId, out var entry))
            {
                return;
            }

            entry.State = update(entry.State) with { LastActivityUtc = DateTimeOffset.UtcNow };
        }

        Changed?.Invoke();
    }

    private AgentState AddLocked(string agentId, string? name, string? colorHex, double x, double y, bool hasCursorPosition = false)
    {
        var now = DateTimeOffset.UtcNow;
        var state = new AgentState(
            agentId,
            string.IsNullOrWhiteSpace(name) ? NextDefaultNameLocked() : name.Trim(),
            NormalizeColor(colorHex) ?? NextPaletteColorLocked(),
            CursorX: x,
            CursorY: y,
            TargetX: x,
            TargetY: y,
            CurrentAction: null,
            HighlightBounds: null,
            ConnectedAtUtc: now,
            LastActivityUtc: now,
            IsBusy: false,
            LastEffect: null,
            HasCursorPosition: hasCursorPosition);

        _agents.Add(agentId, new Entry(_nextSequence++, state));
        return state;
    }

    /// <summary>Returns "Agent N" with the lowest N not currently in use.</summary>
    private string NextDefaultNameLocked()
    {
        var used = _agents.Values.Select(e => e.State.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var number = 1; ; number++)
        {
            var candidate = $"Agent {number}";
            if (!used.Contains(candidate))
            {
                return candidate;
            }
        }
    }

    /// <summary>Returns the first unused palette color or, once all are taken, the least used one.</summary>
    private string NextPaletteColorLocked() =>
        Palette.MinBy(color => _agents.Values.Count(
            e => e.State.ColorHex.Equals(color, StringComparison.OrdinalIgnoreCase)))!;

    /// <summary>Returns the trimmed color if it is #RRGGBB or #AARRGGBB; otherwise null.</summary>
    private static string? NormalizeColor(string? colorHex)
    {
        var color = colorHex?.Trim();
        return color is ['#', .. var digits] && digits.Length is 6 or 8 && digits.All(char.IsAsciiHexDigit)
            ? color
            : null;
    }

    private sealed class Entry(long sequence, AgentState state)
    {
        public long Sequence { get; } = sequence;
        public AgentState State { get; set; } = state;
    }
}
