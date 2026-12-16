using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using DavBluPC.Core.Interfaces;
using DavBluPC.Core.Models;

namespace DavBluPC.Tests;

// A single timeline captures ordering even when a tool switches services mid-operation.
internal sealed class FakeDesktopServices
{
    private readonly ConcurrentQueue<DesktopCall> _calls = new();

    public FakeDesktopServices()
    {
        Windows = new(_calls);
        Uia = new(_calls, Windows.Window);
        Input = new(_calls);
        Capture = new(_calls);
    }

    public FakeWindowService Windows { get; }
    public FakeUiAutomationService Uia { get; }
    public FakeInputService Input { get; }
    public FakeScreenCaptureService Capture { get; }
    public IReadOnlyList<DesktopCall> Calls => _calls.ToArray();
    public void ClearCalls() => _calls.Clear();
}

internal abstract record DesktopCall
{
    public sealed record GetMonitors : DesktopCall;
    public sealed record GetVirtualScreenBounds : DesktopCall;
    public sealed record ListWindows(bool IncludeMinimized) : DesktopCall;
    public sealed record GetForegroundWindow : DesktopCall;
    public sealed record GetWindowByHandle(long Hwnd) : DesktopCall;
    public sealed record FocusWindow(long Hwnd) : DesktopCall;
    public sealed record PerformWindowAction(long Hwnd, WindowActionKind Action) : DesktopCall;
    public sealed record MoveResizeWindow(long Hwnd, RectPx Bounds) : DesktopCall;
    public sealed record LaunchApp(string FileName, string? Arguments, string? WorkingDirectory) : DesktopCall;

    public sealed record GetUiTree(long? Hwnd, int MaxDepth, int MaxNodes, bool IncludeOffscreen) : DesktopCall;
    public sealed record FindElements(long? Hwnd, string? Name, string? Type, string? Id, int MaxResults) : DesktopCall;
    public sealed record ReadElementText(UiElementTarget Target) : DesktopCall;
    public sealed record InvokeElement(UiElementTarget Target) : DesktopCall;
    public sealed record SetElementValue(UiElementTarget Target, string Value) : DesktopCall;
    public sealed record ToggleElement(UiElementTarget Target) : DesktopCall;
    public sealed record SelectElement(UiElementTarget Target) : DesktopCall;
    public sealed record ExpandCollapseElement(UiElementTarget Target, bool Expand) : DesktopCall;
    public sealed record ScrollElement(UiElementTarget Target, string Direction, double Amount) : DesktopCall;
    public sealed record RefreshBounds(UiElementTarget Target) : DesktopCall;

    public sealed record GetCursorPosition : DesktopCall;
    public sealed record MoveMouse(PointPx Position) : DesktopCall;
    public sealed record ClickMouse(PointPx Position, MouseButtonKind Button, int Count, bool RestoreCursor) : DesktopCall;
    public sealed record MouseDown(PointPx Position, MouseButtonKind Button) : DesktopCall;
    public sealed record MouseUp(PointPx Position, MouseButtonKind Button) : DesktopCall;
    public sealed record DragMouse(PointPx Start, PointPx End, MouseButtonKind Button, int DurationMs,
        bool RestoreCursor) : DesktopCall;
    public sealed record ScrollMouse(PointPx Position, int DeltaY, int DeltaX, bool RestoreCursor) : DesktopCall;
    public sealed record TypeText(string Text, int DelayMs) : DesktopCall;
    public sealed record PressKey(string Key) : DesktopCall;
    public sealed record KeyDown(string Key) : DesktopCall;
    public sealed record KeyUp(string Key) : DesktopCall;
    public sealed record Hotkey(IReadOnlyList<string> Keys) : DesktopCall;
    public sealed record ReleaseAllHeldInputs : DesktopCall;
    public sealed record GetClipboardText : DesktopCall;
    public sealed record SetClipboardText(string Text) : DesktopCall;

    public sealed record CaptureFullScreen(int? MaxWidth) : DesktopCall;
    public sealed record CaptureMonitor(int MonitorIndex, int? MaxWidth) : DesktopCall;
    public sealed record CaptureWindow(long Hwnd, int? MaxWidth) : DesktopCall;
    public sealed record CaptureRegion(RectPx Region, int? MaxWidth) : DesktopCall;
}

internal sealed class FakeWindowService(ConcurrentQueue<DesktopCall> calls) : IWindowService
{
    public WindowInfo Window { get; } = new(42, "Editor", "editor", 123, "EditorWindow",
        new RectPx(10, 20, 800, 600), true, false, false, true);
    public RectPx Screen { get; set; } = new(0, 0, 1920, 1080);
    public bool IsForeground { get; set; } = true;
    public bool CanFocus { get; set; } = true;
    public int LaunchProcessId { get; set; } = 456;

    public IReadOnlyList<MonitorInfo> GetMonitors()
    {
        calls.Enqueue(new DesktopCall.GetMonitors());
        return [new MonitorInfo(0, "Display", true, Screen, Screen, 1)];
    }

    public RectPx GetVirtualScreenBounds()
    {
        calls.Enqueue(new DesktopCall.GetVirtualScreenBounds());
        return Screen;
    }

    public IReadOnlyList<WindowInfo> ListWindows(bool includeMinimized = true)
    {
        calls.Enqueue(new DesktopCall.ListWindows(includeMinimized));
        return [Window with { IsForeground = IsForeground }];
    }

    public WindowInfo? GetForegroundWindow()
    {
        calls.Enqueue(new DesktopCall.GetForegroundWindow());
        return IsForeground ? Window : null;
    }

    public WindowInfo? GetWindowByHandle(long hwnd)
    {
        calls.Enqueue(new DesktopCall.GetWindowByHandle(hwnd));
        return hwnd == Window.Handle ? Window with { IsForeground = IsForeground } : null;
    }

    public bool FocusWindow(long hwnd)
    {
        calls.Enqueue(new DesktopCall.FocusWindow(hwnd));
        if (!CanFocus || hwnd != Window.Handle) return false;
        IsForeground = true;
        return true;
    }

    public bool PerformWindowAction(long hwnd, WindowActionKind action)
    {
        calls.Enqueue(new DesktopCall.PerformWindowAction(hwnd, action));
        return hwnd == Window.Handle;
    }

    public bool MoveResizeWindow(long hwnd, int x, int y, int width, int height)
    {
        calls.Enqueue(new DesktopCall.MoveResizeWindow(hwnd, new RectPx(x, y, width, height)));
        return hwnd == Window.Handle;
    }

    public int LaunchApp(string fileName, string? arguments = null, string? workingDirectory = null)
    {
        calls.Enqueue(new DesktopCall.LaunchApp(fileName, arguments, workingDirectory));
        return LaunchProcessId;
    }
}

internal sealed class FakeUiAutomationService(ConcurrentQueue<DesktopCall> calls, WindowInfo window)
    : IUiAutomationService
{
    public UiElementNode Button { get; } = new("e1", "Button", "Save", "save", "Button", null,
        new RectPx(100, 200, 80, 30), true, false, false, null, null, ["Invoke"], []);
    public UiElementNode Edit { get; } = new("e2", "Edit", "Title", "title", "Edit", "old title",
        new RectPx(40, 70, 200, 40), true, false, true, null, null, ["Value"], []);

    public ElementActionResult InvokeResult { get; set; } = new(true, "Invoke", "Activated");
    public ElementActionResult SetValueResult { get; set; } = new(true, "Value", "Updated");
    public static ElementActionResult Unsupported(string pattern) =>
        new(false, pattern, "Pattern unsupported", ShouldFallbackToHardware: true);
    public Func<UiElementTarget, RectPx?> BoundsFor { get; set; } = target => target.Bounds;

    private UiElementTarget Target(UiElementNode node) =>
        new(node.RefId, window.Handle, [1, int.Parse(node.RefId.AsSpan(1), System.Globalization.CultureInfo.InvariantCulture)],
            node.Bounds, node.Name, node.ControlType, node.Patterns, DateTimeOffset.UnixEpoch);

    public UiTreeSnapshot GetUiTree(long? windowHandle, int maxDepth, int maxNodes, bool includeOffscreen,
        out IReadOnlyList<UiElementTarget> targets)
    {
        calls.Enqueue(new DesktopCall.GetUiTree(windowHandle, maxDepth, maxNodes, includeOffscreen));
        var root = new UiElementNode("e0", "Window", window.Title, "", window.ClassName, null, window.Bounds,
            true, false, false, null, null, [], [Button, Edit]);
        targets = [Target(root), Target(Button), Target(Edit)];
        return new UiTreeSnapshot(window, root, targets.Count, false, DateTimeOffset.UnixEpoch);
    }

    public IReadOnlyList<UiElementNode> FindElements(long? windowHandle, string? nameContains, string? controlType,
        string? automationId, int maxResults, out IReadOnlyList<UiElementTarget> targets)
    {
        calls.Enqueue(new DesktopCall.FindElements(windowHandle, nameContains, controlType, automationId, maxResults));
        var matches = new[] { Button, Edit }
            .Where(n => nameContains == null || n.Name.Contains(nameContains, StringComparison.OrdinalIgnoreCase))
            .Where(n => controlType == null || n.ControlType == controlType)
            .Where(n => automationId == null || n.AutomationId == automationId)
            .Take(maxResults).ToArray();
        targets = matches.Select(Target).ToArray();
        return matches;
    }

    public string? ReadElementText(UiElementTarget target)
    {
        calls.Enqueue(new DesktopCall.ReadElementText(target));
        return target.RefId == Edit.RefId ? Edit.Value : target.Name;
    }

    public ElementActionResult InvokeElement(UiElementTarget target)
    {
        calls.Enqueue(new DesktopCall.InvokeElement(target));
        return InvokeResult;
    }

    public ElementActionResult SetElementValue(UiElementTarget target, string value)
    {
        calls.Enqueue(new DesktopCall.SetElementValue(target, value));
        return SetValueResult;
    }

    public ElementActionResult ToggleElement(UiElementTarget target)
    {
        calls.Enqueue(new DesktopCall.ToggleElement(target));
        return new(true, "Toggle", "Toggled");
    }

    public ElementActionResult SelectElement(UiElementTarget target)
    {
        calls.Enqueue(new DesktopCall.SelectElement(target));
        return new(true, "SelectionItem", "Selected");
    }

    public ElementActionResult ExpandCollapseElement(UiElementTarget target, bool expand)
    {
        calls.Enqueue(new DesktopCall.ExpandCollapseElement(target, expand));
        return new(true, "ExpandCollapse", expand ? "Expanded" : "Collapsed");
    }

    public ElementActionResult ScrollElement(UiElementTarget target, string direction, double amount = 1)
    {
        calls.Enqueue(new DesktopCall.ScrollElement(target, direction, amount));
        return new(true, "Scroll", "Scrolled");
    }

    public RectPx? RefreshBounds(UiElementTarget target)
    {
        calls.Enqueue(new DesktopCall.RefreshBounds(target));
        return BoundsFor(target);
    }
}

internal sealed class FakeInputService(ConcurrentQueue<DesktopCall> calls) : IInputService
{
    public PointPx Cursor { get; set; } = new(7, 11);
    public string? Clipboard { get; set; }
    public Action<CancellationToken>? DuringInput { get; set; }

    private void CheckCancellation(CancellationToken cancellationToken)
    {
        DuringInput?.Invoke(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
    }

    public PointPx GetCursorPosition()
    {
        calls.Enqueue(new DesktopCall.GetCursorPosition());
        return Cursor;
    }

    public void MoveMouse(int x, int y)
    {
        calls.Enqueue(new DesktopCall.MoveMouse(new PointPx(x, y)));
        Cursor = new(x, y);
    }

    public void ClickMouse(int x, int y, MouseButtonKind button = MouseButtonKind.Left, int clickCount = 1,
        bool restoreCursor = true, CancellationToken cancellationToken = default)
    {
        CheckCancellation(cancellationToken);
        calls.Enqueue(new DesktopCall.ClickMouse(new(x, y), button, clickCount, restoreCursor));
        if (!restoreCursor) Cursor = new(x, y);
    }

    public void MouseDown(int x, int y, MouseButtonKind button = MouseButtonKind.Left)
    {
        calls.Enqueue(new DesktopCall.MouseDown(new(x, y), button));
        Cursor = new(x, y);
    }

    public void MouseUp(int x, int y, MouseButtonKind button = MouseButtonKind.Left)
    {
        calls.Enqueue(new DesktopCall.MouseUp(new(x, y), button));
        Cursor = new(x, y);
    }

    public void DragMouse(int fromX, int fromY, int toX, int toY, MouseButtonKind button = MouseButtonKind.Left,
        int durationMs = 250, bool restoreCursor = true, CancellationToken cancellationToken = default)
    {
        CheckCancellation(cancellationToken);
        calls.Enqueue(new DesktopCall.DragMouse(new(fromX, fromY), new(toX, toY), button, durationMs, restoreCursor));
        if (!restoreCursor) Cursor = new(toX, toY);
    }

    public void ScrollMouse(int x, int y, int deltaY, int deltaX = 0, bool restoreCursor = true)
    {
        calls.Enqueue(new DesktopCall.ScrollMouse(new(x, y), deltaY, deltaX, restoreCursor));
        if (!restoreCursor) Cursor = new(x, y);
    }

    public void TypeText(string text, int delayBetweenCharsMs = 0, CancellationToken cancellationToken = default)
    {
        CheckCancellation(cancellationToken);
        calls.Enqueue(new DesktopCall.TypeText(text, delayBetweenCharsMs));
    }

    public void PressKey(string key) => calls.Enqueue(new DesktopCall.PressKey(key));
    public void KeyDown(string key) => calls.Enqueue(new DesktopCall.KeyDown(key));
    public void KeyUp(string key) => calls.Enqueue(new DesktopCall.KeyUp(key));
    public void Hotkey(IReadOnlyList<string> keys) => calls.Enqueue(new DesktopCall.Hotkey(keys.ToArray()));
    public void ReleaseAllHeldInputs() => calls.Enqueue(new DesktopCall.ReleaseAllHeldInputs());

    public string? GetClipboardText()
    {
        calls.Enqueue(new DesktopCall.GetClipboardText());
        return Clipboard;
    }

    public void SetClipboardText(string text)
    {
        calls.Enqueue(new DesktopCall.SetClipboardText(text));
        Clipboard = text;
    }
}

internal sealed class FakeScreenCaptureService(ConcurrentQueue<DesktopCall> calls) : IScreenCaptureService
{
    // A 1x1 PNG keeps the MCP payload realistic without loading a graphics library.
    public ScreenshotResult Screenshot { get; set; } = new(
        Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="),
        1, 1, new RectPx(0, 0, 1, 1), 1);

    public ScreenshotResult CaptureFullScreen(int? maxWidth = 1600)
    {
        calls.Enqueue(new DesktopCall.CaptureFullScreen(maxWidth));
        return Screenshot;
    }

    public ScreenshotResult CaptureMonitor(int monitorIndex, int? maxWidth = 1600)
    {
        calls.Enqueue(new DesktopCall.CaptureMonitor(monitorIndex, maxWidth));
        return Screenshot;
    }

    public ScreenshotResult CaptureWindow(long hwnd, int? maxWidth = 1600)
    {
        calls.Enqueue(new DesktopCall.CaptureWindow(hwnd, maxWidth));
        return Screenshot;
    }

    public ScreenshotResult CaptureRegion(RectPx region, int? maxWidth = 1600)
    {
        calls.Enqueue(new DesktopCall.CaptureRegion(region, maxWidth));
        return Screenshot;
    }
}
