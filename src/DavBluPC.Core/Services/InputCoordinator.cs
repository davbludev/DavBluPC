using DavBluPC.Core.Configuration;

namespace DavBluPC.Core.Services;

/// <summary>
/// Serializes hardware input across agents and yields to the human when they are using the mouse or keyboard.
/// Calls are not reentrant: an action must not call back into <c>ExecuteHardwareAsync</c>.
/// </summary>
public sealed class InputCoordinator
{
    private const int WaitSliceMs = 40;
    private const int WaitGraceMs = 500;
    private const int MaxWaitMs = 3000;

    private readonly SemaphoreSlim _hardwareLock = new(1, 1);
    private readonly SafetyController _safety;
    private readonly DavBluPcOptions _options;
    private readonly TimeProvider _timeProvider;

    public InputCoordinator(SafetyController safety, DavBluPcOptions options, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(safety);
        ArgumentNullException.ThrowIfNull(options);

        _safety = safety;
        _options = options;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Runs <paramref name="action"/> with exclusive access to hardware input.</summary>
    /// <exception cref="AgentPausedException">Agent control is, or becomes, paused before the action starts.</exception>
    public async Task<T> ExecuteHardwareAsync<T>(
        string agentId,
        Func<CancellationToken, Task<T>> action,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentNullException.ThrowIfNull(action);

        _safety.ThrowIfPaused();
        await _hardwareLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await WaitForHumanIdleAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            _safety.ThrowIfPaused();
            return await action(ct).ConfigureAwait(false);
        }
        finally
        {
            _hardwareLock.Release();
        }
    }

    /// <inheritdoc cref="ExecuteHardwareAsync{T}"/>
    public Task ExecuteHardwareAsync(
        string agentId,
        Func<CancellationToken, Task> action,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(action);

        return ExecuteHardwareAsync<bool>(
            agentId,
            async token =>
            {
                await action(token).ConfigureAwait(false);
                return true;
            },
            ct);
    }

    /// <summary>Waits until the human is idle, but never longer than the cap so agents cannot starve.</summary>
    private async Task WaitForHumanIdleAsync(CancellationToken ct)
    {
        var maxWait = TimeSpan.FromMilliseconds(Math.Min((long)_options.HumanPriorityMs + WaitGraceMs, MaxWaitMs));
        var slice = TimeSpan.FromMilliseconds(WaitSliceMs);
        var start = _timeProvider.GetTimestamp();

        while (_options.HumanPriorityMs > 0 && _safety.IsHumanActive(_options.HumanPriorityMs))
        {
            ct.ThrowIfCancellationRequested();
            _safety.ThrowIfPaused();

            var remaining = maxWait - _timeProvider.GetElapsedTime(start);
            if (remaining <= TimeSpan.Zero)
            {
                return;
            }

            await Task.Delay(remaining < slice ? remaining : slice, _timeProvider, ct).ConfigureAwait(false);
        }
    }
}
