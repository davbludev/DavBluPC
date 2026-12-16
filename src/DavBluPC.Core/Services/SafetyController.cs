namespace DavBluPC.Core.Services;

/// <summary>Thrown when an agent attempts an action while the user has paused agent control.</summary>
public sealed class AgentPausedException : Exception
{
    private const string DefaultMessage = "Agent control is paused by the user.";

    public AgentPausedException()
        : base(DefaultMessage)
    {
    }

    /// <param name="reason">Optional pause reason, appended to the default message.</param>
    public AgentPausedException(string? reason)
        : base(string.IsNullOrWhiteSpace(reason) ? DefaultMessage : $"{DefaultMessage} Reason: {reason}")
    {
    }
}

/// <summary>Thread-safe pause switch and tracker of the most recent human input.</summary>
public sealed class SafetyController(TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private bool _isPaused;
    private string? _pauseReason;

    // UTC ticks; 0 (DateTimeOffset.MinValue) means no human input was seen yet. Accessed lock-free because
    // RecordHumanInput is meant to be callable from latency-sensitive low-level input hooks.
    private long _lastHumanInputTicks;

    /// <summary>Raised with the new state when it actually changes, always outside the internal lock.</summary>
    public event Action<bool>? PauseStateChanged;

    public bool IsPaused
    {
        get
        {
            lock (_gate)
            {
                return _isPaused;
            }
        }
    }

    /// <summary>The reason given for the current pause, or null when not paused or none was given.</summary>
    public string? PauseReason
    {
        get
        {
            lock (_gate)
            {
                return _pauseReason;
            }
        }
    }

    /// <summary>Time of the last recorded human input, or <see cref="DateTimeOffset.MinValue"/> if there was none.</summary>
    public DateTimeOffset LastHumanInputUtc => new(Interlocked.Read(ref _lastHumanInputTicks), TimeSpan.Zero);

    /// <summary>Pauses agent control. If already paused, only a non-null <paramref name="reason"/> is applied.</summary>
    public void Pause(string? reason = null)
    {
        lock (_gate)
        {
            if (_isPaused)
            {
                _pauseReason = reason ?? _pauseReason;
                return;
            }

            _isPaused = true;
            _pauseReason = reason;
        }

        PauseStateChanged?.Invoke(true);
    }

    public void Resume()
    {
        lock (_gate)
        {
            if (!_isPaused)
            {
                return;
            }

            _isPaused = false;
            _pauseReason = null;
        }

        PauseStateChanged?.Invoke(false);
    }

    /// <summary>Atomically flips the pause state and returns the new <see cref="IsPaused"/> value.</summary>
    public bool TogglePause(string? reason = null)
    {
        bool paused;
        lock (_gate)
        {
            paused = !_isPaused;
            _isPaused = paused;
            _pauseReason = paused ? reason : null;
        }

        PauseStateChanged?.Invoke(paused);
        return paused;
    }

    public void RecordHumanInput() =>
        Interlocked.Exchange(ref _lastHumanInputTicks, _timeProvider.GetUtcNow().UtcTicks);

    /// <summary>Whether human input was recorded less than <paramref name="priorityWindowMs"/> milliseconds ago.</summary>
    public bool IsHumanActive(int priorityWindowMs) =>
        priorityWindowMs > 0
        && _timeProvider.GetUtcNow() - LastHumanInputUtc < TimeSpan.FromMilliseconds(priorityWindowMs);

    /// <exception cref="AgentPausedException">Agent control is currently paused.</exception>
    public void ThrowIfPaused()
    {
        string? reason;
        lock (_gate)
        {
            if (!_isPaused)
            {
                return;
            }

            reason = _pauseReason;
        }

        throw new AgentPausedException(reason);
    }
}
