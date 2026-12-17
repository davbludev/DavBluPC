using DavBluPC.Core.Interfaces;
using DavBluPC.Core.Services;

namespace DavBluPC.Mcp.Protocol;

public sealed class McpSessionManager(AgentRegistry agents, ElementRefStore refStore, IInputService input)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, SessionEntry> _sessions = new(StringComparer.Ordinal);
    private bool _pendingInputRelease;

    public string CreateSession(string? clientName = null, string? requestedColor = null)
    {
        var sessionId = Guid.NewGuid().ToString("N");
        lock (_gate)
        {
            var agentId = Guid.NewGuid().ToString("N");
            agents.RegisterOrUpdate(agentId, clientName, requestedColor);
            _sessions.Add(sessionId, new SessionEntry(agentId, DateTimeOffset.UtcNow));
        }

        return sessionId;
    }

    public string ResolveStatelessAgentId(string? explicitAgentId, string? clientName)
    {
        lock (_gate)
        {
            // Stateless callers need a stable identity to reuse refs between requests.
            var id = !string.IsNullOrWhiteSpace(explicitAgentId) ? explicitAgentId
                : "stateless:" + clientName;
            if (agents.TryGet(id, out _))
            {
                agents.Touch(id);
            }
            else
            {
                agents.RegisterOrUpdate(id, clientName);
            }

            return id;
        }
    }

    /// <summary>Returns whether the session exists, without counting as activity of the session or its agent.</summary>
    public bool HasSession(string sessionId)
    {
        lock (_gate)
        {
            return _sessions.TryGetValue(sessionId, out var entry) && agents.TryGet(entry.AgentId, out _);
        }
    }

    /// <summary>
    /// Resolves the session's agent and keeps the session alive. The agent's own last-activity time, which keeps its
    /// cursor visible, is only refreshed if <paramref name="touchAgent"/> is set.
    /// </summary>
    public bool TryGetAgentId(string sessionId, out string agentId, bool touchAgent = false)
    {
        lock (_gate)
        {
            if (_sessions.TryGetValue(sessionId, out var entry) && agents.TryGet(entry.AgentId, out _))
            {
                entry.LastSeenUtc = DateTimeOffset.UtcNow;
                if (touchAgent) agents.Touch(entry.AgentId);
                agentId = entry.AgentId;
                return true;
            }

            agentId = string.Empty;
            return false;
        }
    }

    public void CloseSession(string sessionId)
    {
        lock (_gate)
        {
            if (!_sessions.Remove(sessionId, out var entry)) return;
            RemoveAgent(entry.AgentId);
            _pendingInputRelease = false;
        }
        input.ReleaseAllHeldInputs();
    }

    private void RemoveAgent(string id)
    {
        foreach (var key in _sessions.Where(pair => pair.Value.AgentId == id).Select(pair => pair.Key).ToArray())
        {
            _sessions.Remove(key);
        }

        refStore.ClearAgent(id);
        agents.Remove(id);
    }

    /// <summary>
    /// Closes sessions without requests, and removes stateless agents without activity, for longer than
    /// <paramref name="maxSessionIdle"/>. Also hides cursors idle for longer than <paramref name="maxCursorIdle"/>. Busy
    /// agents are kept alive; a null or non-positive timeout disables the respective cleanup.
    /// </summary>
    public void PruneStale(TimeSpan maxSessionIdle, TimeSpan? maxCursorIdle = null, DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var shouldReleaseInputs = false;
        lock (_gate)
        {
            var removedAny = false;
            var snapshot = agents.GetAll();
            var busyIds = snapshot.Where(agent => agent.IsBusy).Select(agent => agent.AgentId).ToHashSet(StringComparer.Ordinal);
            var hasBusyAgents = busyIds.Count > 0;
            foreach (var id in busyIds)
            {
                agents.Touch(id);
            }

            foreach (var entry in _sessions.Values.Where(entry => busyIds.Contains(entry.AgentId)))
            {
                entry.LastSeenUtc = now;
            }

            foreach (var id in _sessions.Values.Select(entry => entry.AgentId).Distinct().ToArray())
            {
                if (!agents.TryGet(id, out _))
                {
                    RemoveAgent(id);
                }
            }

            if (maxSessionIdle > TimeSpan.Zero)
            {
                var expiredIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (sessionId, entry) in _sessions.ToArray())
                {
                    if (!busyIds.Contains(entry.AgentId) && now - entry.LastSeenUtc > maxSessionIdle)
                    {
                        _sessions.Remove(sessionId);
                        expiredIds.Add(entry.AgentId);
                    }
                }

                var referencedIds = _sessions.Values.Select(entry => entry.AgentId).ToHashSet(StringComparer.Ordinal);
                foreach (var agent in snapshot)
                {
                    if (!busyIds.Contains(agent.AgentId) && !referencedIds.Contains(agent.AgentId)
                        && (expiredIds.Contains(agent.AgentId) || now - agent.LastActivityUtc > maxSessionIdle))
                    {
                        RemoveAgent(agent.AgentId);
                        removedAny = true;
                    }
                }
            }

            if (maxCursorIdle is { } cursorIdle && cursorIdle > TimeSpan.Zero)
            {
                agents.HideIdleCursors(cursorIdle, now);
            }

            if (removedAny) _pendingInputRelease = true;
            if (_pendingInputRelease && !hasBusyAgents)
            {
                _pendingInputRelease = false;
                shouldReleaseInputs = true;
            }
        }

        if (shouldReleaseInputs) input.ReleaseAllHeldInputs();
    }

    private sealed class SessionEntry(string agentId, DateTimeOffset lastSeenUtc)
    {
        public string AgentId { get; } = agentId;
        public DateTimeOffset LastSeenUtc { get; set; } = lastSeenUtc;
    }
}
