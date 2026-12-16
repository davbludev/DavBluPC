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
    public IInputService Hardware => input;
    public IUiAutomationService Uia => uia;
    public bool Restore => options.RestoreHumanCursor;

    public void Check(ToolExecutionContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        safety.ThrowIfPaused();
    }

    public void Badge(ToolExecutionContext context, string action) => agents.SetBusy(context.AgentId, true, action);

    public void Cursor(ToolExecutionContext context, PointPx point, string action,
        string? effect = null, RectPx? highlight = null)
    {
        Check(context);
        agents.UpdateCursor(context.AgentId, point.X, point.Y, action, highlight, effect == null
            ? null : new AgentCursorEffect(Guid.NewGuid(), point, effect, DateTimeOffset.UtcNow));
    }

    public Task<McpToolCallResult> RunAsync(ToolExecutionContext context, Action action, string message) =>
        coordinator.ExecuteHardwareAsync(context.AgentId, _ =>
        {
            action();
            return Task.FromResult(McpToolCallResult.Ok(message));
        }, context.CancellationToken);

    public Task<McpToolCallResult> OnElementAsync(JsonElement? args, ToolExecutionContext context, string badge,
        Func<UiElementTarget, ElementActionResult?> tryUia, Action<PointPx> hardware, bool ripple)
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
        var bounds = uia.RefreshBounds(target) ?? target.Bounds;
        Cursor(context, bounds.Center, badge, ripple ? "click" : null, bounds);

        if (mode != InputExecutionMode.HardwareOnly)
        {
            ElementActionResult? result;
            try
            {
                Check(context);
                result = tryUia(target);
            }
            catch (Exception ex) when (mode == InputExecutionMode.Auto &&
                ex is not AgentPausedException and not OperationCanceledException)
            {
                result = null;
            }

            if (result?.Success == true)
            {
                return Task.FromResult(McpToolCallResult.Ok($"{result.MethodUsed} succeeded. {result.Message}"));
            }

            if (mode == InputExecutionMode.UiaOnly)
            {
                return Task.FromResult(McpToolCallResult.Error(result?.Message ??
                    "No compatible UI Automation pattern for this action."));
            }
        }

        return RunAsync(context, () =>
        {
            var hwnd = target.WindowHandle;
            if (hwnd != 0 && windows.GetForegroundWindow()?.Handle != hwnd && !windows.FocusWindow(hwnd))
            {
                throw new InvalidOperationException("Could not focus the target window.");
            }

            // Waiting for the user or restoring the window may have moved the target.
            var current = uia.RefreshBounds(target) ?? bounds;
            if (current.IsEmpty) throw new InvalidOperationException("The element has no clickable bounds.");
            Cursor(context, current.Center, badge, "click", current);
            hardware(current.Center);
        }, $"{badge} completed using hardware input.");
    }
}

internal abstract class MouseTool(DesktopInput desktop, string name, string description,
    params ToolParameter[] extra) : IMcpTool
{
    public McpToolDefinition Definition { get; } = Define(name, description, [Int("x"), Int("y"), .. extra]);

    public Task<McpToolCallResult> ExecuteAsync(JsonElement? arguments, ToolExecutionContext context)
    {
        var point = new PointPx(arguments.GetInt("x"), arguments.GetInt("y"));
        return desktop.RunAsync(context, () => Apply(arguments, context, point), $"{name} at ({point.X}, {point.Y}).");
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
        Desktop.Cursor(context, point, "move");
        Desktop.Hardware.MoveMouse(point.X, point.Y);
    }
}

internal sealed class MouseClickTool(DesktopInput desktop) :
    MouseTool(desktop, "mouse_click", "Click at physical screen coordinates.", Button(), Int("clicks", 1, 1))
{
    protected override void Apply(JsonElement? args, ToolExecutionContext context, PointPx point)
    {
        var button = ParseButton(args);
        var clicks = args.GetInt("clicks", 1, min: 1);
        Desktop.Cursor(context, point, "click", "click");
        Desktop.Hardware.ClickMouse(point.X, point.Y, button, clicks, restoreCursor: Desktop.Restore);
    }
}

internal sealed class MouseButtonTool(DesktopInput desktop, bool down) : MouseTool(desktop,
    down ? "mouse_down" : "mouse_up", down ? "Press and hold a mouse button." : "Release a mouse button.", Button())
{
    protected override void Apply(JsonElement? args, ToolExecutionContext context, PointPx point)
    {
        var button = ParseButton(args);
        Desktop.Cursor(context, point, down ? "mouse down" : "mouse up", "click");
        if (down) Desktop.Hardware.MouseDown(point.X, point.Y, button);
        else Desktop.Hardware.MouseUp(point.X, point.Y, button);
    }
}

internal sealed class MouseDragTool(DesktopInput desktop) : IMcpTool
{
    public McpToolDefinition Definition { get; } = Define("mouse_drag", "Drag between physical screen coordinates.",
        Int("from_x"), Int("from_y"), Int("to_x"), Int("to_y"), MouseTool.Button(), Int("duration_ms", 250, 0));

    public Task<McpToolCallResult> ExecuteAsync(JsonElement? arguments, ToolExecutionContext context)
    {
        var start = new PointPx(arguments.GetInt("from_x"), arguments.GetInt("from_y"));
        var end = new PointPx(arguments.GetInt("to_x"), arguments.GetInt("to_y"));
        var duration = arguments.GetInt("duration_ms", 250, min: 0);
        var button = MouseTool.ParseButton(arguments);

        return desktop.RunAsync(context, () =>
        {
            desktop.Cursor(context, start, "drag", "click");
            desktop.Cursor(context, end, "drag");
            desktop.Hardware.DragMouse(start.X, start.Y, end.X, end.Y, button, duration, restoreCursor: desktop.Restore);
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
        Desktop.Cursor(context, point, "scroll", "scroll");
        Desktop.Hardware.ScrollMouse(point.X, point.Y, dy, dx, restoreCursor: Desktop.Restore);
    }
}

internal sealed class ClickElementTool(DesktopInput desktop) : IMcpTool
{
    public McpToolDefinition Definition { get; } = Define("click_element",
        "Click a UI ref. Auto prefers UI Automation for single left clicks, then uses hardware if needed. " +
        "Use uia to avoid hardware input.", Str("ref_id"), MouseTool.Button(), Int("clicks", 1, 1),
        Choice("mode", "auto", "auto", "uia", "hardware"));

    public Task<McpToolCallResult> ExecuteAsync(JsonElement? arguments, ToolExecutionContext context)
    {
        var button = MouseTool.ParseButton(arguments);
        var clicks = arguments.GetInt("clicks", 1, min: 1);
        return desktop.OnElementAsync(arguments, context, "click",
            target => button == MouseButtonKind.Left && clicks == 1 ? Activate(target) : null,
            p => desktop.Hardware.ClickMouse(p.X, p.Y, button, clicks, restoreCursor: desktop.Restore), ripple: true);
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
