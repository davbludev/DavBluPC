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

    [Fact]
    public void ReportActivity_SetsActiveBoundsAndVersionWithoutSettingCursorPosition()
    {
        var bounds = new RectPx(-100, 20, 400, 300);
        var first = _agents.ReportActivity("a", bounds);
        Assert.False(first.HasCursorPosition);
        Assert.Equal(bounds, first.ActiveBounds);
        Assert.False(first.ActiveAllMonitors);
        Assert.Equal(1, first.ActivityVersion);
        Assert.Equal((0d, 0d, 0d, 0d), (first.CursorX, first.CursorY, first.TargetX, first.TargetY));

        var all = _agents.ReportActivity("a", new RectPx(50, 60, 70, 80), allMonitors: true);
        Assert.False(all.HasCursorPosition);
        Assert.Equal(new RectPx(50, 60, 70, 80), all.ActiveBounds);
        Assert.True(all.ActiveAllMonitors);
        Assert.Equal(2, all.ActivityVersion);

        var moved = _agents.UpdateCursor("a", 25, 35, "click");
        Assert.True(moved.HasCursorPosition);
        Assert.Null(moved.ActiveBounds);
        Assert.False(moved.ActiveAllMonitors);
        Assert.Equal(3, moved.ActivityVersion);
    }

    [Fact]
    public void HideIdleCursors_ClearsActiveBoundsAndAllMonitorsWithoutCursorPosition()
    {
        var boundsAgent = _agents.ReportActivity("bounds", new RectPx(10, 20, 100, 80));
        var allAgent = _agents.ReportActivity("all", null, allMonitors: true);
        var busyAgent = _agents.ReportActivity("busy", new RectPx(0, 0, 50, 50));
        _agents.SetBusy("busy", true, "working");
        var timeout = TimeSpan.FromSeconds(15);
        var now = busyAgent.LastActivityUtc + timeout + TimeSpan.FromSeconds(1);

        Assert.Equal(2, _agents.HideIdleCursors(timeout, now));
        Assert.Equal(0, _agents.HideIdleCursors(timeout, now));

        Assert.True(_agents.TryGet("bounds", out var boundsAfter));
        Assert.Null(boundsAfter.ActiveBounds);
        Assert.False(boundsAfter.ActiveAllMonitors);
        Assert.Equal(boundsAgent.ActivityVersion, boundsAfter.ActivityVersion);

        Assert.True(_agents.TryGet("all", out var allAfter));
        Assert.Null(allAfter.ActiveBounds);
        Assert.False(allAfter.ActiveAllMonitors);
        Assert.Equal(allAgent.ActivityVersion, allAfter.ActivityVersion);

        Assert.True(_agents.TryGet("busy", out var busyAfter));
        Assert.Equal(new RectPx(0, 0, 50, 50), busyAfter.ActiveBounds);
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
                CursorIdleTimeoutSeconds = 7, ShowMonitorEdgeGlow = false, OverlayFps = 30, MaxAuditEvents = 12
            };
            Assert.Equal(15, new DavBluPcOptions().CursorIdleTimeoutSeconds);
            Assert.True(new DavBluPcOptions().ShowMonitorEdgeGlow);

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

public sealed class MonitorLocatorTests
{
    private static readonly MonitorInfo Left = new(0, "LEFT", false, new RectPx(-1920, 0, 1920, 1080), new RectPx(-1920, 0, 1920, 1040), 1.0);
    private static readonly MonitorInfo Primary = new(1, "PRIMARY", true, new RectPx(0, 0, 2560, 1440), new RectPx(0, 0, 2560, 1400), 1.25);
    private static readonly MonitorInfo[] Monitors = [Left, Primary];

    [Fact]
    public void FindMonitorForPoint_HandlesContainmentNegativeCoordsAndOffscreenNearest()
    {
        Assert.Null(MonitorLocator.FindMonitorForPoint([], 0, 0));
        Assert.Equal(Left, MonitorLocator.FindMonitorForPoint(Monitors, -100, 500));
        Assert.Equal(Primary, MonitorLocator.FindMonitorForPoint(Monitors, 0, 0));
        Assert.Equal(Left, MonitorLocator.FindMonitorForPoint(Monitors, -2100, 500));
        Assert.Equal(Primary, MonitorLocator.FindMonitorForPoint(Monitors, 3000, 1600));
    }

    [Fact]
    public void FindMonitorForRect_PrefersLargestIntersectionAndFallsBackToNearestCenter()
    {
        Assert.Null(MonitorLocator.FindMonitorForRect([], new RectPx(0, 0, 10, 10)));
        Assert.Equal(Left, MonitorLocator.FindMonitorForRect(Monitors, new RectPx(-300, 100, 400, 200)));
        Assert.Equal(Primary, MonitorLocator.FindMonitorForRect(Monitors, new RectPx(-100, 100, 400, 200)));
        Assert.Equal(Primary, MonitorLocator.FindMonitorForRect(Monitors, new RectPx(4000, 200, 200, 200)));
        Assert.Equal(Left, MonitorLocator.FindMonitorForRect(Monitors, new RectPx(-50, 100, 0, 0)));

        // Intersection area exceeding int.MaxValue must use 64-bit math.
        var hugeA = new MonitorInfo(2, "HUGE_A", false, new RectPx(0, 0, 60000, 60000), new RectPx(0, 0, 60000, 60000), 1.0);
        var hugeB = new MonitorInfo(3, "HUGE_B", false, new RectPx(60000, 0, 60000, 60000), new RectPx(60000, 0, 60000, 60000), 1.0);
        Assert.Equal(hugeB, MonitorLocator.FindMonitorForRect([hugeA, hugeB], new RectPx(10000, 0, 110000, 60000)));
    }

    [Fact]
    public void ResolveAgentMonitors_HandlesAllModesAndEmptyMonitors()
    {
        var now = DateTimeOffset.UnixEpoch;
        var baseAgent = new AgentState("a", "A", "#3B82F6", 0, 0, -50, 100, null, null, now, now, false, null, HasCursorPosition: false);

        Assert.Empty(MonitorLocator.ResolveAgentMonitors(baseAgent with { ActiveAllMonitors = true }, []));
        Assert.Empty(MonitorLocator.ResolveAgentMonitors(baseAgent, Monitors));
        Assert.Equal(Monitors, MonitorLocator.ResolveAgentMonitors(baseAgent with { ActiveAllMonitors = true }, Monitors));
        Assert.Equal([Primary], MonitorLocator.ResolveAgentMonitors(baseAgent with { ActiveBounds = new RectPx(10, 10, 50, 50) }, Monitors));
        Assert.Equal([Left], MonitorLocator.ResolveAgentMonitors(baseAgent with { HasCursorPosition = true }, Monitors));
    }
}

public sealed class MonitorGlowTrackerTests
{
    private static readonly MonitorInfo Left = new(0, "LEFT", false, new RectPx(-1920, 0, 1920, 1080), new RectPx(-1920, 0, 1920, 1040), 1.0);
    private static readonly MonitorInfo Right = new(1, "RIGHT", true, new RectPx(0, 0, 1920, 1080), new RectPx(0, 0, 1920, 1040), 1.0);
    private static readonly MonitorInfo[] Monitors = [Left, Right];

    private static AgentState MakeAgent(
        string id,
        string colorHex,
        DateTimeOffset lastActivity,
        RectPx? activeBounds = null,
        bool allMonitors = false,
        bool isBusy = false,
        long activityVersion = 1) =>
        new(id, id, colorHex, 0, 0, 0, 0, null, null, DateTimeOffset.UnixEpoch, lastActivity, isBusy, null,
            HasCursorPosition: false, CursorVersion: 0, ActiveBounds: activeBounds,
            ActiveAllMonitors: allMonitors, ActivityVersion: activityVersion);

    [Fact]
    public void Advance_StartsWithDtZeroThenFadesInAndBreathes()
    {
        var tracker = new MonitorGlowTracker();
        var now = DateTimeOffset.UnixEpoch;
        var agent = MakeAgent("a", "#EF4444", now, activeBounds: new RectPx(100, 100, 200, 200));

        tracker.Sync([agent], Monitors, now);
        Assert.True(tracker.Advance(0, now, TimeSpan.FromSeconds(15), isPaused: false, enabled: true));
        Assert.Empty(tracker.ActiveFrames);

        Assert.True(tracker.Advance(0.09, now, TimeSpan.FromSeconds(15), isPaused: false, enabled: true));
        var mid = Assert.Single(tracker.ActiveFrames);
        Assert.Equal(Right, mid.Monitor);
        Assert.Equal(new RgbColor(0xEF, 0x44, 0x44), mid.Color);
        Assert.InRange(mid.Opacity, 0.45, 0.55);

        Assert.True(tracker.Advance(0.15, now, TimeSpan.FromSeconds(15), isPaused: false, enabled: true));
        var full = Assert.Single(tracker.ActiveFrames);
        Assert.Equal(1.0, full.Opacity);
        Assert.InRange(full.EffectiveOpacity, 0.67, 0.87);

        // Hold pulse reaches trough around half of 2.6s (1.3s total elapsed).
        Assert.True(tracker.Advance(1.06, now, TimeSpan.FromSeconds(15), isPaused: false, enabled: true));
        var trough = Assert.Single(tracker.ActiveFrames);
        Assert.InRange(trough.EffectiveOpacity, 0.66, 0.72);

        // Busy pulse uses 1.8s period and higher amplitude/mean (0.89 +/- 0.11 => [0.78, 1.00]).
        var busyTracker = new MonitorGlowTracker();
        var busyAgent = agent with { IsBusy = true };
        busyTracker.Sync([busyAgent], Monitors, now);
        Assert.True(busyTracker.Advance(0.25, now, TimeSpan.FromSeconds(15), isPaused: false, enabled: true));
        Assert.True(busyTracker.Advance(0.65, now, TimeSpan.FromSeconds(15), isPaused: false, enabled: true));
        var busyTrough = Assert.Single(busyTracker.ActiveFrames);
        Assert.InRange(busyTrough.EffectiveOpacity, 0.77, 0.80);
    }

    [Fact]
    public void Advance_FadesOutAtIdleTimeoutAndPassiveUpdatesDoNotWakeIt()
    {
        var tracker = new MonitorGlowTracker();
        var t0 = DateTimeOffset.UnixEpoch;
        var timeout = TimeSpan.FromSeconds(15);
        var agent = MakeAgent("a", "#10B981", t0, activeBounds: new RectPx(100, 100, 200, 200), activityVersion: 1);

        tracker.Sync([agent], Monitors, t0);
        Assert.True(tracker.Advance(0.25, t0, timeout, isPaused: false, enabled: true));
        Assert.Equal(t0 + timeout, tracker.NextIdleFadeUtc(timeout));

        // Hit idle deadline: passive SetBusy / Touch after idle must NOT wake the glow.
        var tIdle = t0 + timeout;
        Assert.True(tracker.Advance(0.20, tIdle, timeout, isPaused: false, enabled: true));
        Assert.Null(tracker.NextIdleFadeUtc(timeout));
        var fading = Assert.Single(tracker.ActiveFrames);
        Assert.InRange(fading.Opacity, 0.5, 0.6);

        var passiveTouch = agent with { LastActivityUtc = tIdle + TimeSpan.FromMilliseconds(200), IsBusy = true };
        tracker.Sync([passiveTouch], Monitors, tIdle + TimeSpan.FromMilliseconds(200));
        Assert.False(tracker.Advance(0.30, tIdle + TimeSpan.FromMilliseconds(500), timeout, isPaused: false, enabled: true));
        Assert.Empty(tracker.ActiveFrames);

        // New ActivityVersion wakes the glow back up.
        var activeAgain = passiveTouch with { ActivityVersion = 2 };
        tracker.Sync([activeAgain], Monitors, tIdle + TimeSpan.FromSeconds(1));
        Assert.True(tracker.Advance(0.20, tIdle + TimeSpan.FromSeconds(1), timeout, isPaused: false, enabled: true));
        Assert.Equal(1.0, Assert.Single(tracker.ActiveFrames).Opacity);
    }

    [Fact]
    public void Advance_MultiAgentPriorityPrefersBusyThenRecencyThenVersionAndBlendsColor()
    {
        var tracker = new MonitorGlowTracker();
        var t0 = DateTimeOffset.UnixEpoch;
        var timeout = TimeSpan.FromSeconds(15);
        var a = MakeAgent("a", "#0000FF", t0, activeBounds: new RectPx(10, 10, 100, 100), isBusy: true, activityVersion: 10);
        var b = MakeAgent("b", "#FF0000", t0.AddSeconds(2), activeBounds: new RectPx(10, 10, 100, 100), isBusy: false, activityVersion: 1);

        tracker.Sync([a, b], Monitors, t0.AddSeconds(2));
        tracker.Advance(0.25, t0.AddSeconds(2), timeout, isPaused: false, enabled: true);
        Assert.Equal(new RgbColor(0x00, 0x00, 0xFF), Assert.Single(tracker.ActiveFrames).Color);

        // Once 'a' is no longer busy, more recent 'b' wins even though 'a' has higher ActivityVersion.
        tracker.Sync([a with { IsBusy = false }, b], Monitors, t0.AddSeconds(2));
        tracker.Advance(0.05, t0.AddSeconds(2), timeout, isPaused: false, enabled: true);
        var blending = Assert.Single(tracker.ActiveFrames).Color;
        Assert.InRange(blending.R, (byte)1, (byte)254);
        Assert.InRange(blending.B, (byte)1, (byte)254);

        tracker.Advance(0.5, t0.AddSeconds(2), timeout, isPaused: false, enabled: true);
        Assert.Equal(new RgbColor(0xFF, 0x00, 0x00), Assert.Single(tracker.ActiveFrames).Color);

        // Equal busy & timestamp: higher ActivityVersion wins.
        var c = b with { AgentId = "c", ColorHex = "#00FF00", ActivityVersion = 2 };
        tracker.Sync([a with { IsBusy = false }, b, c], Monitors, t0.AddSeconds(2));
        tracker.Advance(0.6, t0.AddSeconds(2), timeout, isPaused: false, enabled: true);
        Assert.Equal(new RgbColor(0x00, 0xFF, 0x00), Assert.Single(tracker.ActiveFrames).Color);
    }

    [Fact]
    public void Sync_PassiveUpdateAfterDeadlineBeforeOverdueAdvanceStillExpiresAndReRegisterResets()
    {
        var tracker = new MonitorGlowTracker();
        var t0 = DateTimeOffset.UnixEpoch;
        var timeout = TimeSpan.FromSeconds(15);
        var agent = MakeAgent("a", "#10B981", t0, activeBounds: new RectPx(10, 10, 100, 100), activityVersion: 1);

        tracker.Sync([agent], Monitors, t0);
        Assert.True(tracker.Advance(0.25, t0, timeout, isPaused: false, enabled: true));

        // Passive Touch arrives past deadline before Advance has run for that deadline.
        var past = t0 + timeout + TimeSpan.FromMilliseconds(50);
        tracker.Sync([agent with { LastActivityUtc = past }], Monitors, past);
        Assert.False(tracker.Advance(0.50, past + TimeSpan.FromMilliseconds(500), timeout, isPaused: false, enabled: true));
        Assert.Empty(tracker.ActiveFrames);

        // Removing and re-registering the same AgentId (new ConnectedAtUtc) resets HiddenByIdle even with same version.
        var reregistered = agent with { ConnectedAtUtc = past.AddSeconds(1), LastActivityUtc = past.AddSeconds(1) };
        tracker.Sync([reregistered], Monitors, past.AddSeconds(1));
        Assert.True(tracker.Advance(0.20, past.AddSeconds(1), timeout, isPaused: false, enabled: true));
        Assert.Equal(1.0, Assert.Single(tracker.ActiveFrames).Opacity);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void Advance_PausedOrDisabledFadesOutAndReturnsFalse(bool isPaused, bool enabled)
    {
        var tracker = new MonitorGlowTracker();
        var t0 = DateTimeOffset.UnixEpoch;
        var agent = MakeAgent("a", "#3B82F6", t0, allMonitors: true);
        tracker.Sync([agent], Monitors, t0);
        tracker.Advance(0.25, t0, TimeSpan.FromSeconds(15), isPaused: false, enabled: true);
        Assert.Equal(2, tracker.ActiveFrames.Count);

        Assert.True(tracker.Advance(0.20, t0, TimeSpan.FromSeconds(15), isPaused, enabled));
        Assert.All(tracker.ActiveFrames, frame => Assert.InRange(frame.Opacity, 0.5, 0.6));

        Assert.False(tracker.Advance(0.30, t0, TimeSpan.FromSeconds(15), isPaused, enabled));
        Assert.Empty(tracker.ActiveFrames);
    }
}
