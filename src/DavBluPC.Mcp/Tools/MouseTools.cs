using System.Text.Json;
using DavBluPC.Core.Configuration;
using DavBluPC.Core.Interfaces;
using DavBluPC.Core.Models;
using DavBluPC.Core.Services;
using DavBluPC.Mcp.Protocol;
using static DavBluPC.Mcp.Tools.ToolSchema;

namespace DavBluPC.Mcp.Tools;

// Shared by pointer and keyboard tools so focus, clicks and keystrokes can form one hardware operation.
internal sealed class DesktopInput(
    DavBluPcOptions options, AgentRegistry agents, SafetyController safety, InputCoordinator coordinator,
    ElementRefStore refs, IWindowService windows, IUiAutomationService uia, IInputService input)
{
    private readonly Lock _pauseGate = new();
    private CancellationTokenSource _pause = new();

    public IInputService Hardware => input;
    public IUiAutomationService Uia => uia;
    public bool Restore => options.RestoreHumanCursor;

    public void OnPauseStateChanged(bool paused)
    {
        if (!paused) return;

        // Cancel active and queued operations before release can wait on the input service.
        CancellationTokenSource previous;
        lock (_pauseGate)
        {
            previous = _pause;
            _pause = new();
        }
        try
        {
            using (previous) previous.Cancel();
        }
        finally
        {
            input.ReleaseAllHeldInputs();
        }
    }

    public void Check(ToolExecutionContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        safety.ThrowIfPaused();
    }

    public void Badge(ToolExecutionContext context, string action) => agents.SetBusy(context.AgentId, true, action);

    public void ReportActivity(ToolExecutionContext context, RectPx? bounds, bool allMonitors = false) =>
        agents.ReportActivity(context.AgentId, bounds, allMonitors);

    public void ReportWindowActivity(ToolExecutionContext context, long hwnd)
    {
        if (hwnd != 0 && windows.GetWindowByHandle(hwnd)?.Bounds is { IsEmpty: false } bounds)
        {
            agents.ReportActivity(context.AgentId, bounds);
        }
    }

    public void ReportForegroundActivity(ToolExecutionContext context)
    {
        if (windows.GetForegroundWindow()?.Bounds is { IsEmpty: false } bounds)
        {
            agents.ReportActivity(context.AgentId, bounds);
            return;
        }

        if (agents.TryGet(context.AgentId, out var state) && state.HasCursorPosition)
        {
            agents.ReportActivity(
                context.AgentId,
                new RectPx((int)Math.Round(state.TargetX), (int)Math.Round(state.TargetY), 1, 1));
            return;
        }

        var monitors = windows.GetMonitors();
        var target = monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors.FirstOrDefault();
        if (target is { Bounds.IsEmpty: false })
        {
            agents.ReportActivity(context.AgentId, target.Bounds);
        }
    }

    public void Cursor(ToolExecutionContext context, PointPx point, string action,
        string? effect = null, RectPx? highlight = null)
    {
        Check(context);
        agents.UpdateCursor(context.AgentId, point.X, point.Y, action, highlight, effect == null
            ? null : new AgentCursorEffect(Guid.NewGuid(), point, effect, DateTimeOffset.UtcNow));
    }

    public Task<McpToolCallResult> RunAsync(ToolExecutionContext context, Action action, string message) =>
        RunAsync(context, _ => action(), message);

    public Task<McpToolCallResult> RunAsync(ToolExecutionContext context, Action<ToolExecutionContext> action,
        string message) => RunHardwareAsync(context, active =>
        {
            action(active);
            return McpToolCallResult.Ok(message);
        });

    private async Task<McpToolCallResult> RunHardwareAsync(ToolExecutionContext context,
        Func<ToolExecutionContext, McpToolCallResult> action)
    {
        CancellationTokenSource linked;
        lock (_pauseGate)
        {
            Check(context);
            linked = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, _pause.Token);
        }
        using (linked)
        {
            try
            {
                return await coordinator.ExecuteHardwareAsync(context.AgentId, token =>
                {
                    var active = context with { CancellationToken = token };
                    var result = action(active);
                    Check(active);
                    return Task.FromResult(result);
                }, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested &&
                !context.CancellationToken.IsCancellationRequested)
            {
                throw new AgentPausedException(safety.PauseReason);
            }
        }
    }

    public async Task<McpToolCallResult> OnElementAsync(JsonElement? args, ToolExecutionContext context, string badge,
        Func<UiElementTarget, ElementActionResult?> tryUia, Action<PointPx, ToolExecutionContext> hardware, bool ripple)
    {
        Check(context);
        var mode = args.GetString("mode", "auto") switch
        {
            "auto" => InputExecutionMode.Auto,
            "uia" => InputExecutionMode.UiaOnly,
            "hardware" => InputExecutionMode.HardwareOnly,
            _ => throw new ArgumentException("Argument 'mode' must be auto, uia or hardware.")
        };

        var target = refs.Resolve(context.AgentId, args);
        McpToolCallResult Stale() => McpToolCallResult.Error(
            $"Element '{args.RequiredString("ref_id")}' is no longer available. Call get_ui_tree again.");
        var bounds = uia.RefreshBounds(target);
        if (bounds is { IsEmpty: false } pending)
            Cursor(context, pending.Center, $"{badge}...", highlight: pending);

        Check(context);
        var result = mode == InputExecutionMode.HardwareOnly ? null : tryUia(target);
        Check(context);
        if (result?.Success == true)
        {
            var actualBounds = result.TargetBounds is { IsEmpty: false } rb
                ? rb
                : bounds is { IsEmpty: false } b
                    ? b
                    : (RectPx?)null;
            if (actualBounds is { } actual)
                Cursor(context, actual.Center, badge, ripple ? "click" : null, actual);
            else if (target.WindowHandle != 0)
                ReportWindowActivity(context, target.WindowHandle);
            return McpToolCallResult.Ok($"{result.MethodUsed} succeeded. {result.Message}");
        }

        if (bounds is null) return Stale();
        if (mode == InputExecutionMode.UiaOnly || result is { ShouldFallbackToHardware: false })
            return McpToolCallResult.Error(result?.Message ?? "No compatible UI Automation pattern for this action.");

        return await RunHardwareAsync(context, active =>
        {
            var hwnd = target.WindowHandle;
            if (hwnd != 0 && windows.GetForegroundWindow()?.Handle != hwnd && !windows.FocusWindow(hwnd))
            {
                throw new InvalidOperationException("Could not focus the target window.");
            }

            // Waiting for the user or restoring the window may have moved the target.
            if (uia.RefreshBounds(target) is not { } current) return Stale();
            if (current.IsEmpty) throw new InvalidOperationException("The element has no clickable bounds.");
            Cursor(active, current.Center, $"{badge}...", highlight: current);
            hardware(current.Center, active);
            Cursor(active, current.Center, badge, "click", current);
            return McpToolCallResult.Ok($"{badge} completed using hardware input.");
        }).ConfigureAwait(false);
    }
}

internal abstract class MouseTool(DesktopInput desktop, string name, string description,
    params ToolParameter[] extra) : IMcpTool
{
    public McpToolDefinition Definition { get; } = Define(name, description, [Int("x"), Int("y"), .. extra]);

    public Task<McpToolCallResult> ExecuteAsync(JsonElement? arguments, ToolExecutionContext context)
    {
        var point = new PointPx(arguments.GetInt("x"), arguments.GetInt("y"));
        return desktop.RunAsync(context, active => Apply(arguments, active, point), $"{name} at ({point.X}, {point.Y}).");
    }

    protected abstract void Apply(JsonElement? args, ToolExecutionContext context, PointPx point);

    internal static ToolParameter Button() => Choice("button", "left", "left", "right", "middle");

    internal static MouseButtonKind ParseButton(JsonElement? args) => args.GetString("button", "left") switch
    {
        "left" => MouseButtonKind.Left,
        "right" => MouseButtonKind.Right,
        "middle" => MouseButtonKind.Middle,
        _ => throw new ArgumentException("Argument 'button' must be left, right or middle.")
    };

    protected DesktopInput Desktop => desktop;
}

internal sealed class MouseMoveTool(DesktopInput desktop) :
    MouseTool(desktop, "mouse_move", "Move the virtual and hardware cursors to physical screen coordinates.")
{
    protected override void Apply(JsonElement? args, ToolExecutionContext context, PointPx point)
    {
        Desktop.Hardware.MoveMouse(point.X, point.Y);
        Desktop.Cursor(context, point, "move");
    }
}

internal sealed class MouseClickTool(DesktopInput desktop) :
    MouseTool(desktop, "mouse_click", "Click at physical screen coordinates.", Button(), Int("clicks", 1, 1, 10))
{
    protected override void Apply(JsonElement? args, ToolExecutionContext context, PointPx point)
    {
        var button = ParseButton(args);
        var clicks = args.GetInt("clicks", 1, min: 1, max: 10);
        Desktop.Cursor(context, point, "click...");
        Desktop.Hardware.ClickMouse(point.X, point.Y, button, clicks, Desktop.Restore, context.CancellationToken);
        Desktop.Cursor(context, point, "click", "click");
    }
}

internal sealed class MouseButtonTool(DesktopInput desktop, bool down) : MouseTool(desktop,
    down ? "mouse_down" : "mouse_up", down ? "Press and hold a mouse button." : "Release a mouse button.", Button())
{
    protected override void Apply(JsonElement? args, ToolExecutionContext context, PointPx point)
    {
        var button = ParseButton(args);
        if (down) Desktop.Hardware.MouseDown(point.X, point.Y, button);
        else Desktop.Hardware.MouseUp(point.X, point.Y, button);
        Desktop.Cursor(context, point, down ? "mouse down" : "mouse up", "click");
    }
}

internal sealed class MouseDragTool(DesktopInput desktop) : IMcpTool
{
    public McpToolDefinition Definition { get; } = Define("mouse_drag", "Drag between physical screen coordinates.",
        Int("from_x"), Int("from_y"), Int("to_x"), Int("to_y"), MouseTool.Button(), Int("duration_ms", 250, 0, 5000));

    public Task<McpToolCallResult> ExecuteAsync(JsonElement? arguments, ToolExecutionContext context)
    {
        var start = new PointPx(arguments.GetInt("from_x"), arguments.GetInt("from_y"));
        var end = new PointPx(arguments.GetInt("to_x"), arguments.GetInt("to_y"));
        var duration = arguments.GetInt("duration_ms", 250, min: 0, max: 5000);
        var button = MouseTool.ParseButton(arguments);

        return desktop.RunAsync(context, active =>
        {
            desktop.Cursor(active, start, "drag...");
            desktop.Hardware.DragMouse(start.X, start.Y, end.X, end.Y, button, duration, desktop.Restore,
                active.CancellationToken);
            desktop.Cursor(active, end, "drag", "click");
        }, $"Dragged to ({end.X}, {end.Y}).");
    }
}

internal sealed class MouseScrollTool(DesktopInput desktop) : MouseTool(desktop, "mouse_scroll",
    "Scroll in notches (120 wheel units each). Positive delta_y scrolls up, negative down. Positive delta_x scrolls right.",
    Int("delta_y"), Int("delta_x", 0))
{
    protected override void Apply(JsonElement? args, ToolExecutionContext context, PointPx point)
    {
        var dy = checked(args.GetInt("delta_y") * 120);
        var dx = checked(args.GetInt("delta_x", 0) * 120);
        Desktop.Hardware.ScrollMouse(point.X, point.Y, dy, dx, restoreCursor: Desktop.Restore);
        Desktop.Cursor(context, point, "scroll", "scroll");
    }
}

internal sealed class ClickElementTool(DesktopInput desktop) : IMcpTool
{
    public McpToolDefinition Definition { get; } = Define("click_element",
        "Click a UI ref. Auto prefers UI Automation for single left clicks, then uses hardware if needed. " +
        "Use uia to avoid hardware input.", Str("ref_id"), MouseTool.Button(), Int("clicks", 1, 1, 10),
        Choice("mode", "auto", "auto", "uia", "hardware"));

    public Task<McpToolCallResult> ExecuteAsync(JsonElement? arguments, ToolExecutionContext context)
    {
        var button = MouseTool.ParseButton(arguments);
        var clicks = arguments.GetInt("clicks", 1, min: 1, max: 10);
        return desktop.OnElementAsync(arguments, context, "click",
            target => button == MouseButtonKind.Left && clicks == 1 ? Activate(target) : null,
            (p, active) => desktop.Hardware.ClickMouse(p.X, p.Y, button, clicks, desktop.Restore,
                active.CancellationToken), ripple: true);
    }

    private ElementActionResult? Activate(UiElementTarget target)
    {
        bool Has(string pattern) => target.Patterns.Contains(pattern, StringComparer.OrdinalIgnoreCase);

        if (Has("Invoke")) return desktop.Uia.InvokeElement(target);
        if (Has("Toggle")) return desktop.Uia.ToggleElement(target);
        if (Has("SelectionItem")) return desktop.Uia.SelectElement(target);
        if (Has("ExpandCollapse")) return desktop.Uia.ExpandCollapseElement(target, true);
        return null;
    }
}
