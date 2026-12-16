using DavBluPC.Core.Services;

namespace DavBluPC.Mcp.Protocol;

public sealed class McpSessionManager(AgentRegistry agents, ElementRefStore refStore)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, string> _sessions = new(StringComparer.Ordinal);

    public string CreateSession(string? clientName = null, string? requestedColor = null)
    {
        var sessionId = Guid.NewGuid().ToString("N");
        lock (_gate)
        {
            var agentId = Guid.NewGuid().ToString("N");
            agents.RegisterOrUpdate(agentId, clientName, requestedColor);
            _sessions.Add(sessionId, agentId);
        }

        return sessionId;
    }

    public string ResolveOrCreateAgentId(string? sessionId, string? explicitAgentId, string? clientName)
    {
        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(sessionId) && TryGetAgentId(sessionId, out var existing))
            {
                return existing;
            }

            // Stateless callers need a stable identity to reuse refs between requests.
            var id = !string.IsNullOrWhiteSpace(explicitAgentId) ? explicitAgentId
                : !string.IsNullOrWhiteSpace(sessionId) ? Guid.NewGuid().ToString("N")
                : "stateless:" + clientName;
            if (agents.TryGet(id, out _))
            {
                agents.Touch(id);
            }
            else
            {
                agents.RegisterOrUpdate(id, clientName);
            }

            if (!string.IsNullOrWhiteSpace(sessionId))
            {
                _sessions[sessionId] = id;
            }

            return id;
        }
    }

    public bool TryGetAgentId(string sessionId, out string agentId)
    {
        lock (_gate)
        {
            if (_sessions.TryGetValue(sessionId, out agentId!) && agents.TryGet(agentId, out _))
            {
                agents.Touch(agentId);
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
            if (_sessions.Remove(sessionId, out var id))
            {
                RemoveAgent(id);
            }
        }
    }

    private void RemoveAgent(string id)
    {
        foreach (var key in _sessions.Where(pair => pair.Value == id).Select(pair => pair.Key).ToArray())
        {
            _sessions.Remove(key);
        }

        refStore.ClearAgent(id);
        agents.Remove(id);
    }

    public void PruneStale(TimeSpan maxIdle)
    {
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            var snapshot = agents.GetAll();
            foreach (var agent in snapshot.Where(agent => agent.IsBusy))
            {
                agents.Touch(agent.AgentId);
            }

            agents.PruneStale(maxIdle, now);
            foreach (var id in snapshot.Select(a => a.AgentId).Concat(_sessions.Values).Distinct().ToArray())
            {
                if (!agents.TryGet(id, out _))
                {
                    RemoveAgent(id);
                }
            }
        }
    }
}
