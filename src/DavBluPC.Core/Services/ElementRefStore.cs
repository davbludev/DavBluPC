using System.Diagnostics.CodeAnalysis;
using DavBluPC.Core.Models;

namespace DavBluPC.Core.Services;

/// <summary>
/// Thread-safe, bounded map of element refs to automation targets, kept separately per agent. The most recent
/// <see cref="MaxSnapshotsPerAgent"/> stored batches stay resolvable, so a search does not invalidate an earlier tree.
/// </summary>
public sealed class ElementRefStore
{
    public const int MaxSnapshotsPerAgent = 3;

    /// <summary>
    /// Hard cap on refs per agent. Refs from the oldest snapshots are evicted first; if a single batch exceeds the cap,
    /// only its first entries are kept, so callers should not hand out more refs than this in one snapshot.
    /// </summary>
    public const int MaxRefsPerAgent = 1000;

    private readonly Lock _gate = new();

    // Per agent: snapshots ordered oldest to newest. A ref lives only in the newest snapshot that contained it.
    private readonly Dictionary<string, List<Dictionary<string, UiElementTarget>>> _agents = new(StringComparer.Ordinal);

    /// <summary>Stores one snapshot's targets. Refs that already exist are replaced by the new targets.</summary>
    public void StoreTargets(string agentId, IReadOnlyList<UiElementTarget> targets, bool clearExisting = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentNullException.ThrowIfNull(targets);

        var snapshot = new Dictionary<string, UiElementTarget>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in targets)
        {
            if (snapshot.Count < MaxRefsPerAgent || snapshot.ContainsKey(target.RefId))
            {
                snapshot[target.RefId] = target;
            }
        }

        lock (_gate)
        {
            if (clearExisting)
            {
                _agents.Remove(agentId);
            }

            // An empty result (e.g. a search without matches) must not push out a useful snapshot.
            if (snapshot.Count == 0)
            {
                return;
            }

            if (!_agents.TryGetValue(agentId, out var snapshots))
            {
                _agents[agentId] = snapshots = [];
            }

            foreach (var older in snapshots)
            {
                foreach (var refId in snapshot.Keys)
                {
                    older.Remove(refId);
                }
            }

            snapshots.RemoveAll(older => older.Count == 0);
            snapshots.Add(snapshot);
            Trim(snapshots);
        }
    }

    /// <summary>Looks up a ref (case-insensitively) among the agent's recent snapshots.</summary>
    public bool TryResolve(string agentId, string refId, [MaybeNullWhen(false)] out UiElementTarget target)
    {
        ArgumentNullException.ThrowIfNull(agentId);
        ArgumentNullException.ThrowIfNull(refId);

        lock (_gate)
        {
            if (_agents.TryGetValue(agentId, out var snapshots))
            {
                foreach (var snapshot in snapshots)
                {
                    if (snapshot.TryGetValue(refId, out target))
                    {
                        return true;
                    }
                }
            }
        }

        target = null;
        return false;
    }

    public void ClearAgent(string agentId)
    {
        ArgumentNullException.ThrowIfNull(agentId);

        lock (_gate)
        {
            _agents.Remove(agentId);
        }
    }

    private static void Trim(List<Dictionary<string, UiElementTarget>> snapshots)
    {
        if (snapshots.Count > MaxSnapshotsPerAgent)
        {
            snapshots.RemoveRange(0, snapshots.Count - MaxSnapshotsPerAgent);
        }

        var excess = snapshots.Sum(s => s.Count) - MaxRefsPerAgent;
        while (excess > 0)
        {
            var oldest = snapshots[0];
            if (oldest.Count <= excess)
            {
                excess -= oldest.Count;
                snapshots.RemoveAt(0);
                continue;
            }

            foreach (var refId in oldest.Keys.Take(excess).ToArray())
            {
                oldest.Remove(refId);
            }

            excess = 0;
        }
    }
}
