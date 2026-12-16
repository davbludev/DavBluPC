using DavBluPC.Core.Models;

namespace DavBluPC.Core.Services;

/// <summary>Thread-safe in-memory audit log that keeps only the most recent events.</summary>
/// <param name="maxEvents">Number of events to retain; values below 1 are treated as 1.</param>
public sealed class ActionLog(int maxEvents = 250)
{
    private readonly int _capacity = Math.Max(1, maxEvents);
    private readonly Lock _gate = new();

    // Queue<T> is a ring buffer internally and, unlike a preallocated array, only grows as far as needed.
    private readonly Queue<AuditEvent> _events = new();

    /// <summary>Raised for every recorded event, always outside the internal lock.</summary>
    public event Action<AuditEvent>? EventRecorded;

    public void Record(AuditEvent evt)
    {
        ArgumentNullException.ThrowIfNull(evt);

        lock (_gate)
        {
            if (_events.Count == _capacity)
            {
                _events.Dequeue();
            }

            _events.Enqueue(evt);
        }

        EventRecorded?.Invoke(evt);
    }

    /// <summary>Returns up to <paramref name="count"/> events, newest first.</summary>
    public IReadOnlyList<AuditEvent> GetRecent(int count = 100)
    {
        lock (_gate)
        {
            return [.. _events.Reverse().Take(count)];
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _events.Clear();
        }
    }
}
