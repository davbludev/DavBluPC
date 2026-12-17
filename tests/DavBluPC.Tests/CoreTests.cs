using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DavBluPC.Core.Configuration;
using DavBluPC.Core.Models;
using DavBluPC.Core.Services;
using Xunit;

namespace DavBluPC.Tests;

public sealed class AgentRegistryTests
{
    private readonly AgentRegistry _agents = new();

    [Fact]
    public void RegisterOrUpdate_AssignsDistinctVividColorsAcrossThePalette()
    {
        var colors = Enumerable.Range(1, 10)
            .Select(i => _agents.RegisterOrUpdate($"agent-{i}").ColorHex)
            .ToArray();

        Assert.Distinct(colors, StringComparer.OrdinalIgnoreCase);
        Assert.All(colors, color =>
        {
            Assert.Matches("^#[0-9A-Fa-f]{6}$", color);
            var rgb = Convert.FromHexString(color.AsSpan(1));
            Assert.True(rgb.Max() >= 160 && rgb.Max() - rgb.Min() >= 100, $"Muted palette color {color}");
        });
    }

    [Theory]
    [InlineData("#aB12Cd")]
    [InlineData("#FF12AB34")]
    public void RegisterOrUpdate_TrimsCustomFieldsAndPreservesThemOnInvalidUpdate(string color)
    {
        var agent = _agents.RegisterOrUpdate("a", "  Writer ", $" {color} ");
        Assert.Equal("Writer", agent.Name);
        Assert.Equal(color, agent.ColorHex);

        var updated = _agents.RegisterOrUpdate("a", " ", "#12xy89");
        Assert.Equal("Writer", updated.Name);
        Assert.Equal(color, updated.ColorHex);
        Assert.Equal(updated, Assert.Single(_agents.GetAll()));
    }

    [Theory]
    [InlineData("123456")]
    [InlineData("#BAD")]
    [InlineData("#12345Z")]
    public void RegisterOrUpdate_InvalidInitialColorUsesDefaultPalette(string invalid)
    {
        var expected = new AgentRegistry().RegisterOrUpdate("default").ColorHex;
        Assert.Equal(expected, _agents.RegisterOrUpdate("a", colorHex: invalid).ColorHex);
    }

    [Fact]
    public void UpdateCursor_FirstPositionStartsAtTheTarget()
    {
        Assert.False(_agents.RegisterOrUpdate("a").HasCursorPosition);
        var moved = _agents.UpdateCursor("a", -80, 50);
        Assert.True(moved.HasCursorPosition);
        Assert.Equal((-80d, 50d), (moved.CursorX, moved.CursorY));
    }

    [Fact]
    public void UpdateCursor_PublishesMoveBadgeHighlightAndEffectTogether()
    {
        _agents.RegisterOrUpdate("a", initialCursor: new PointPx(5, 7));
        var bounds = new RectPx(-100, 40, 40, 20);
        var effect = new AgentCursorEffect(Guid.NewGuid(), bounds.Center, "click", DateTimeOffset.UnixEpoch);
        var changes = new List<AgentState>();
        _agents.Changed += () => changes.Add(Assert.Single(_agents.GetAll()));

        var moved = _agents.UpdateCursor("a", -80, 50, "click", bounds, effect);

        Assert.Equal(moved, Assert.Single(changes));
        Assert.Equal((5d, 7d), (moved.CursorX, moved.CursorY));
        Assert.Equal((-80d, 50d), (moved.TargetX, moved.TargetY));
        Assert.Equal("click", moved.CurrentAction);
        Assert.Equal(bounds, moved.HighlightBounds);
        Assert.Equal(effect, moved.LastEffect);

        var next = _agents.UpdateCursor("a", 30, 40);
        Assert.Equal((moved.TargetX, moved.TargetY), (next.CursorX, next.CursorY));
        Assert.Null(next.HighlightBounds);
    }

    [Fact]
    public void PruneStale_RemovesOnlyAgentsBeyondTheIdleDeadline()
    {
        var idle = _agents.RegisterOrUpdate("idle");
        _agents.RegisterOrUpdate("active");
        // The registry stamps activity using UtcNow. Ensure the two timestamps differ even on coarse clocks.
        Assert.True(SpinWait.SpinUntil(() => DateTimeOffset.UtcNow > idle.LastActivityUtc, TimeSpan.FromSeconds(2)));
        _agents.Touch("active");
        Assert.True(_agents.TryGet("active", out var active));
        var timeout = TimeSpan.FromMinutes(5);

        Assert.Equal(1, _agents.PruneStale(timeout, active.LastActivityUtc + timeout));
        Assert.Equal(active, Assert.Single(_agents.GetAll()));
        Assert.False(_agents.TryGet("idle", out _));
        Assert.Equal(0, _agents.PruneStale(timeout, active.LastActivityUtc + timeout));
    }

    [Fact]
    public void HideIdleCursors_HidesOnlyIdleNonBusyCursorsWithoutTouchingTheAgent()
    {
        var effect = new AgentCursorEffect(Guid.NewGuid(), new PointPx(10, 20), "click", DateTimeOffset.UnixEpoch);
        var idle = _agents.UpdateCursor("idle", 10, 20, "click", new RectPx(0, 0, 20, 40), effect);
        _agents.UpdateCursor("busy", 30, 40);
        _agents.SetBusy("busy", true, "wait");
        Assert.True(_agents.TryGet("busy", out var busy));
        Assert.True(SpinWait.SpinUntil(() => DateTimeOffset.UtcNow > busy.LastActivityUtc, TimeSpan.FromSeconds(2)));
        var active = _agents.UpdateCursor("active", 50, 60);
        var changes = 0;
        _agents.Changed += () => changes++;
        var timeout = TimeSpan.FromSeconds(15);
        var now = active.LastActivityUtc + timeout;

        Assert.Equal(1, _agents.HideIdleCursors(timeout, now));
        Assert.Equal(0, _agents.HideIdleCursors(timeout, now));

        Assert.Equal(1, changes);
        Assert.Equal(
            [
                idle with { HasCursorPosition = false, HighlightBounds = null, CurrentAction = null, LastEffect = null },
                busy, active
            ],
            _agents.GetAll());

        var moved = _agents.UpdateCursor("idle", -80, 50);
        Assert.True(moved.HasCursorPosition);
        Assert.Equal((-80d, 50d), (moved.CursorX, moved.CursorY));
        Assert.Equal((-80d, 50d), (moved.TargetX, moved.TargetY));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void NonPositiveIdleTimeouts_DisableCursorHidingAndPruning(int seconds)
    {
        var agent = _agents.UpdateCursor("a", 10, 20);
        var timeout = TimeSpan.FromSeconds(seconds);
        var now = agent.LastActivityUtc + TimeSpan.FromDays(1);

        Assert.Equal(0, _agents.HideIdleCursors(timeout, now));
        Assert.Equal(0, _agents.PruneStale(timeout, now));
        Assert.Equal(agent, Assert.Single(_agents.GetAll()));
    }
}

public sealed class SafetyControllerTests
{
    [Fact]
    public void PauseResumeAndToggle_OnlyNotifyOnTransitionsAndClearTheReasonOnResume()
    {
        var safety = new SafetyController();
        var changes = new List<bool>();
        safety.PauseStateChanged += changes.Add;

        Assert.False(safety.IsPaused);
        safety.ThrowIfPaused();
        safety.Pause("manual");
        safety.Pause("meeting");
        Assert.True(safety.IsPaused);
        Assert.Equal("meeting", safety.PauseReason);
        var error = Assert.Throws<AgentPausedException>(safety.ThrowIfPaused);
        Assert.Contains("meeting", error.Message);

        safety.Resume();
        safety.Resume();
        Assert.False(safety.IsPaused);
        Assert.Null(safety.PauseReason);
        safety.ThrowIfPaused();

        Assert.True(safety.TogglePause("shortcut"));
        Assert.True(safety.IsPaused);
        Assert.Equal("shortcut", safety.PauseReason);
        Assert.False(safety.TogglePause());
        Assert.False(safety.IsPaused);
        Assert.Null(safety.PauseReason);
        Assert.Equal(new[] { true, false, true, false }, changes);
    }

    [Fact]
    public void RecordHumanInput_RestartsThePriorityWindowWhichExpiresAtTheBoundary()
    {
        var clock = new ManualClock();
        var safety = new SafetyController(clock);
        Assert.Equal(DateTimeOffset.MinValue, safety.LastHumanInputUtc);
        Assert.False(safety.IsHumanActive(100));

        safety.RecordHumanInput();
        Assert.Equal(clock.GetUtcNow(), safety.LastHumanInputUtc);
        Assert.False(safety.IsHumanActive(0));
        clock.Advance(99);
        Assert.True(safety.IsHumanActive(100));

        safety.RecordHumanInput();
        clock.Advance(99);
        Assert.True(safety.IsHumanActive(100));
        clock.Advance(1);
        Assert.False(safety.IsHumanActive(100));
    }
}

public sealed class InputCoordinatorTests
{
    private static readonly TimeSpan TimeoutLimit = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task ExecuteHardwareAsync_HoldsExclusiveAccessAcrossAwaitsForAllAgents()
    {
        var coordinator = new InputCoordinator(new SafetyController(), new DavBluPcOptions());
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int running = 0, entered = 0;

        async Task<string> Run(string id) => await coordinator.ExecuteHardwareAsync(id, async ct =>
        {
            Assert.Equal(1, Interlocked.Increment(ref running));
            try
            {
                Interlocked.Increment(ref entered);
                await release.Task.WaitAsync(TimeoutLimit, ct);
                await Task.Yield();
                return id;
            }
            finally
            {
                Interlocked.Decrement(ref running);
            }
        });

        var first = Run("a");
        var second = Run("b");
        var third = Run("c");
        try
        {
            Assert.Equal(1, Volatile.Read(ref entered));
            Assert.False(second.IsCompleted);
            Assert.False(third.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
        }

        var results = await Task.WhenAll(first, second, third).WaitAsync(TimeoutLimit);
        Assert.Equal(new[] { "a", "b", "c" }, results);
        Assert.Equal(3, entered);
        Assert.Equal(0, running);
    }

    [Fact]
    public async Task ExecuteHardwareAsync_RejectsPausedInputBeforeCallingTheDelegate()
    {
        var safety = new SafetyController();
        var coordinator = new InputCoordinator(safety, new DavBluPcOptions());
        safety.Pause();

        await Assert.ThrowsAsync<AgentPausedException>(() =>
            coordinator.ExecuteHardwareAsync("a", _ => Task.FromException(new InvalidOperationException("Input ran"))));
    }

    [Fact]
    public async Task ExecuteHardwareAsync_RechecksPauseForQueuedAgentsAndReleasesTheLock()
    {
        var safety = new SafetyController();
        var coordinator = new InputCoordinator(safety, new DavBluPcOptions());
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = coordinator.ExecuteHardwareAsync("a", _ => release.Task);
        var queued = coordinator.ExecuteHardwareAsync("b", _ => Task.CompletedTask);

        safety.Pause();
        release.SetResult();
        await first.WaitAsync(TimeoutLimit);
        await Assert.ThrowsAsync<AgentPausedException>(() => queued.WaitAsync(TimeoutLimit));

        safety.Resume();
        await coordinator.ExecuteHardwareAsync("c", _ => Task.CompletedTask).WaitAsync(TimeoutLimit);
    }

    [Fact]
    public async Task ExecuteHardwareAsync_YieldsUntilHumanPriorityExpires()
    {
        var clock = new ManualClock();
        var safety = new SafetyController(clock);
        var options = new DavBluPcOptions { HumanPriorityMs = 40 };
        var coordinator = new InputCoordinator(safety, options, clock);
        safety.RecordHumanInput();

        var operation = coordinator.ExecuteHardwareAsync("a", _ => Task.FromResult(clock.GetUtcNow()));
        clock.Advance(options.HumanPriorityMs - 1);
        Assert.False(operation.IsCompleted);
        clock.Advance(1);

        Assert.Equal(safety.LastHumanInputUtc.AddMilliseconds(options.HumanPriorityMs),
            await operation.WaitAsync(TimeoutLimit));
    }
}

// The coordinator waits on one one-shot delay at a time. Advance drives both UTC and monotonic time.
internal sealed class ManualClock : TimeProvider
{
    private long _ticks;
    private OneShotTimer? _timer;

    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(_ticks);
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => _ticks;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        if (period != Timeout.InfiniteTimeSpan || _timer != null)
            throw new NotSupportedException("Only one outstanding one-shot timer is supported.");

        return _timer = new OneShotTimer(this, callback, state, _ticks + dueTime.Ticks);
    }

    public void Advance(int milliseconds)
    {
        _ticks += TimeSpan.FromMilliseconds(milliseconds).Ticks;
        if (_timer is { } timer && timer.Deadline <= _ticks)
        {
            _timer = null;
            timer.Fire();
        }
    }

    private sealed class OneShotTimer(ManualClock clock, TimerCallback callback, object? state, long deadline) : ITimer
    {
        public long Deadline => deadline;
        public void Fire() => callback(state);
        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();

        public void Dispose()
        {
            if (clock._timer == this) clock._timer = null;
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

public sealed class ElementRefStoreTests
{
    private readonly ElementRefStore _store = new();

    private static UiElementTarget Target(string id, long hwnd) =>
        new(id, hwnd, [1, 2], new RectPx(10, 20, 30, 40), "Save", "Button", ["Invoke"], DateTimeOffset.UnixEpoch);

    [Fact]
    public void TryResolve_IgnoresRefCaseButIsolatesAgentsEvenWhenIdsDifferOnlyInCase()
    {
        var first = Target("e1", 11);
        var second = Target("e1", 22);
        _store.StoreTargets("a", [first, Target("e2", 11)]);
        _store.StoreTargets("A", [second]);

        Assert.True(_store.TryResolve("a", "E1", out var resolved));
        Assert.Equal(first, resolved);
        Assert.False(_store.TryResolve("A", "e2", out _));

        _store.ClearAgent("a");
        Assert.False(_store.TryResolve("a", "e1", out _));
        Assert.False(_store.TryResolve("a", "e2", out _));
        Assert.True(_store.TryResolve("A", "E1", out var remaining));
        Assert.Equal(second, remaining);
    }

    [Fact]
    public void StoreTargets_ReplacesReusedRefsAndEvictsOnlyTheOldestSnapshot()
    {
        _store.StoreTargets("a", [Target("e1", 11), Target("old", 11)]);
        var replacement = Target("E1", 22);
        _store.StoreTargets("a", [replacement]);
        for (var i = 2; i < ElementRefStore.MaxSnapshotsPerAgent; i++)
            _store.StoreTargets("a", [Target($"e{i}", 22)]);

        _store.StoreTargets("a", []);
        Assert.True(_store.TryResolve("a", "old", out _));
        _store.StoreTargets("a", [Target("new", 33)]);
        Assert.False(_store.TryResolve("a", "old", out _));
        Assert.True(_store.TryResolve("a", "e1", out var resolved));
        Assert.Equal(replacement, resolved);
    }
}

public sealed class ActionLogTests
{
    [Fact]
    public void GetRecent_AfterMultipleWrapsKeepsOnlyTheNewestEventsInReverseInsertionOrder()
    {
        var options = new DavBluPcOptions { MaxAuditEvents = 3 };
        var log = new ActionLog(options.MaxAuditEvents);
        var events = Enumerable.Range(1, 8)
            .Select(i => new AuditEvent(DateTimeOffset.UnixEpoch, "a", "Writer", "click", $"event {i}", true))
            .ToArray();
        foreach (var entry in events) log.Record(entry);

        Assert.Equal(new[] { events[7], events[6], events[5] }, log.GetRecent());
        Assert.Equal(new[] { events[7], events[6] }, log.GetRecent(2));
        log.Clear();
        Assert.Empty(log.GetRecent());
    }
}

public sealed class UiTreeFormatterTests
{
    [Fact]
    public void Format_IncludesWindowMetadataIndentedRefsPatternsFlagsAndBounds()
    {
        var window = new WindowInfo(42, "Editor", "editor", 123, "Window", new RectPx(-10, 20, 800, 600),
            true, false, false, true);
        var child = new UiElementNode("e2", "CheckBox", "Auto\n  save", "save", "Box", "yes",
            new RectPx(10, 20, 30, 40), false, true, false, true, true, ["Toggle", "Value"], []);
        var root = new UiElementNode("e1", "Window", "Editor", "", "Window", null, window.Bounds,
            true, false, true, null, null, [], [child]);
        var tree = new UiTreeSnapshot(window, root, 2, true, DateTimeOffset.UnixEpoch);

        Assert.Equal(
            "Window \"Editor\" process=editor pid=123 hwnd=42 (-10,20 800x600) nodes=2 (truncated)\n" +
            "[e1] Window \"Editor\" focused (-10,20 800x600)\n" +
            "  [e2] CheckBox \"Auto save\" id=\"save\" val=\"yes\" [Toggle,Value] disabled offscreen checked selected (10,20 30x40)",
            UiTreeFormatter.Format(tree));
    }

    [Theory]
    [InlineData(80, "")]
    [InlineData(81, "…")]
    public void FormatFlatList_TruncatesOnlyValuesBeyondTheLimit(int length, string suffix)
    {
        var node = new UiElementNode("e1", "Edit", "Title", "", "Edit", new string('x', length),
            new RectPx(1, 2, 3, 4), true, false, false, null, null, ["Value"], []);

        Assert.Equal($"[e1] Edit \"Title\" val=\"{new string('x', 80)}{suffix}\" [Value] (1,2 3x4)",
            UiTreeFormatter.FormatFlatList([node]));
    }
}

public sealed class DavBluPcOptionsTests
{
    [Fact]
    public void SaveAndLoad_RoundTripAllSettingsAndRecomputeUrls()
    {
        var directory = Directory.CreateTempSubdirectory("DavBluPC.Tests-");
        try
        {
            var path = Path.Combine(directory.FullName, "settings", "config.json");
            var options = new DavBluPcOptions
            {
                Host = "localhost", Port = 23456, AuthToken = "test-token", AutoStart = true,
                HumanPriorityMs = 350, RestoreHumanCursor = false, AgentIdleTimeoutSeconds = 42,
                CursorIdleTimeoutSeconds = 7, OverlayFps = 30, MaxAuditEvents = 12
            };
            Assert.Equal(15, new DavBluPcOptions().CursorIdleTimeoutSeconds);

            options.Save(path);
            var loaded = DavBluPcOptions.Load(path);

            Assert.Equivalent(options, loaded, strict: true);
            Assert.Equal("http://localhost:23456/mcp", loaded.McpEndpointUrl);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void Load_MissingFileReturnsDefaultsWithoutCreatingIt()
    {
        var path = Path.Combine(Path.GetTempPath(), $"DavBluPC.Tests-{Guid.NewGuid():N}.json");
        Assert.Equivalent(new DavBluPcOptions(), DavBluPcOptions.Load(path), strict: true);
        Assert.False(File.Exists(path));
    }
}
