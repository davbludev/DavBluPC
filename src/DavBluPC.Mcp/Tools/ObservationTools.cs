using System.Diagnostics;
using System.Text.Json;
using DavBluPC.Core.Interfaces;
using DavBluPC.Core.Models;
using DavBluPC.Core.Services;
using DavBluPC.Mcp.Protocol;
using static DavBluPC.Mcp.Tools.ToolSchema;

namespace DavBluPC.Mcp.Tools;

internal sealed class ListWindowsTool(IWindowService windows) : SyncTool(Define(
    "list_windows", "List window handles (hwnd), titles, processes, physical bounds and states.",
    Bool("include_minimized", true)))
{
    protected override McpToolCallResult Execute(JsonElement? args, ToolExecutionContext context) =>
        Json(windows.ListWindows(args.GetBool("include_minimized", true)).Select(Describe));

    internal static object Describe(WindowInfo window) => new
    {
        hwnd = window.Handle,
        window.Title,
        window.ProcessName,
        window.ProcessId,
        window.ClassName,
        window.Bounds,
        window.IsForeground,
        window.IsMinimized,
        window.IsMaximized,
        window.IsVisible
    };
}

internal sealed class GetUiTreeTool(IUiAutomationService uia, ElementRefStore refs) : SyncTool(Define(
    "get_ui_tree", "Primary way to inspect Windows UI — fast, structured, no screenshots needed. " +
    "Omit hwnd for the foreground window. Use returned refs with read_element, click_element or set_element_value.",
    Int("hwnd", required: false), Int("max_depth", 6, 0, 12), Int("max_nodes", 250, 1, 600),
    Bool("include_offscreen", false)))
{
    protected override McpToolCallResult Execute(JsonElement? args, ToolExecutionContext context)
    {
        var snapshot = uia.GetUiTree(args.GetLong("hwnd"),
            Math.Min(12, args.GetInt("max_depth", 6, min: 0)),
            Math.Min(600, args.GetInt("max_nodes", 250, min: 1)),
            args.GetBool("include_offscreen", false), out var targets);
        refs.StoreTargets(context.AgentId, targets);
        return McpToolCallResult.Ok(UiTreeFormatter.Format(snapshot));
    }
}

internal static class ElementQuery
{
    public static ToolParameter[] Filters() =>
    [
        Int("hwnd", required: false), Str("name", false, "Substring of the element name."),
        Str("control_type", false), Str("automation_id", false)
    ];

    public static McpToolCallResult? Find(IUiAutomationService uia, ElementRefStore refs,
        string agentId, JsonElement? args, int limit)
    {
        var nodes = uia.FindElements(args.GetLong("hwnd"), args.GetString("name"),
            args.GetString("control_type"), args.GetString("automation_id"), limit, out var targets);
        if (nodes.Count == 0) return null;

        refs.StoreTargets(agentId, targets);
        return McpToolCallResult.Ok(UiTreeFormatter.FormatFlatList(nodes));
    }

    public static UiElementTarget Resolve(this ElementRefStore refs, string agentId, JsonElement? args)
    {
        var id = args.RequiredString("ref_id");
        return refs.TryResolve(agentId, id, out var target) ? target :
            throw new ArgumentException($"Unknown or expired ref_id '{id}'. Run get_ui_tree or find_elements again.");
    }
}

internal sealed class FindElementsTool(IUiAutomationService uia, ElementRefStore refs) : SyncTool(Define(
    "find_elements", "Find UI elements by name substring, control type or automation ID and return their refs.",
    [.. ElementQuery.Filters(), Int("max_results", 25, 1, ElementRefStore.MaxRefsPerAgent)]))
{
    protected override McpToolCallResult Execute(JsonElement? args, ToolExecutionContext context) =>
        ElementQuery.Find(uia, refs, context.AgentId, args,
            Math.Min(ElementRefStore.MaxRefsPerAgent, args.GetInt("max_results", 25, min: 1)))
        ?? McpToolCallResult.Ok("No matching elements.");
}

internal sealed class ReadElementTool(IUiAutomationService uia, ElementRefStore refs) : SyncTool(Define(
    "read_element", "Read the full text or value of a UI element by ref.", Str("ref_id")))
{
    protected override McpToolCallResult Execute(JsonElement? args, ToolExecutionContext context) =>
        uia.ReadElementText(refs.Resolve(context.AgentId, args)) is { } text
            ? McpToolCallResult.Ok(text)
            : McpToolCallResult.Error("Could not read the element. Refresh its ref with get_ui_tree.");
}

internal abstract class WaitTool(string name, string description, int intervalMs, params ToolParameter[] filters)
    : IMcpTool
{
    public McpToolDefinition Definition { get; } = Define(name, description,
        [.. filters, Int("timeout_ms", 5000, 0, 30000)]);

    public async Task<McpToolCallResult> ExecuteAsync(JsonElement? arguments, ToolExecutionContext context)
    {
        var timeout = Math.Min(30000, arguments.GetInt("timeout_ms", 5000, min: 0));
        var timer = Stopwatch.StartNew();
        do
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (Poll(arguments, context) is { } match) return match;

            var remaining = timeout - timer.ElapsedMilliseconds;
            if (remaining <= 0) break;
            await Task.Delay((int)Math.Min(remaining, intervalMs), context.CancellationToken).ConfigureAwait(false);
        }
        while (timer.ElapsedMilliseconds < timeout);

        return McpToolCallResult.Error($"Timed out after {timeout} ms without a match.");
    }

    protected abstract McpToolCallResult? Poll(JsonElement? args, ToolExecutionContext context);
}

internal sealed class WaitForWindowTool(IWindowService windows) : WaitTool(
    "wait_for_window", "Wait for a window matching a title substring and/or process name.", 150,
    Str("title_contains", false), Str("process_name", false))
{
    protected override McpToolCallResult? Poll(JsonElement? args, ToolExecutionContext context)
    {
        var title = args.GetString("title_contains");
        var process = args.GetString("process_name");
        var match = windows.ListWindows().FirstOrDefault(w =>
            (title == null || w.Title.Contains(title, StringComparison.OrdinalIgnoreCase)) &&
            (process == null || w.ProcessName.Equals(process, StringComparison.OrdinalIgnoreCase)));

        return match == null ? null :
            McpToolCallResult.Ok(JsonSerializer.Serialize(ListWindowsTool.Describe(match), JsonSerializerOptions.Web));
    }
}

internal sealed class WaitForElementTool(IUiAutomationService uia, ElementRefStore refs) : WaitTool(
    "wait_for_element", "Wait for a matching UI element and return its ref.", 200, ElementQuery.Filters())
{
    protected override McpToolCallResult? Poll(JsonElement? args, ToolExecutionContext context) =>
        ElementQuery.Find(uia, refs, context.AgentId, args, 1);
}

internal sealed class TakeScreenshotTool(IScreenCaptureService capture) : SyncTool(Define(
    "take_screenshot", "Fallback tool ONLY when UI Automation tree is empty or visual inspection " +
    "(canvas/game/image) is required. Prefer get_ui_tree first. Defaults to window with hwnd, otherwise screen. " +
    "Monitor requires monitor_index. Region requires x, y, width and height in physical pixels.",
    Choice("mode", null, "screen", "monitor", "window", "region") with { Required = false },
    Int("hwnd", required: false), Int("monitor_index", required: false),
    Int("x", required: false), Int("y", required: false), Int("width", min: 1, required: false),
    Int("height", min: 1, required: false), Int("max_width", 1600, 1)))
{
    protected override McpToolCallResult Execute(JsonElement? args, ToolExecutionContext context)
    {
        var maxWidth = args.GetInt("max_width", 1600, min: 1);
        var mode = args.GetString("mode") ?? (args.GetLong("hwnd") != null ? "window" : "screen");
        var shot = mode switch
        {
            "screen" => capture.CaptureFullScreen(maxWidth),
            "monitor" => capture.CaptureMonitor(args.GetInt("monitor_index"), maxWidth),
            "window" => capture.CaptureWindow(args.GetLong("hwnd", required: true)!.Value, maxWidth),
            "region" => capture.CaptureRegion(new RectPx(args.GetInt("x"), args.GetInt("y"),
                args.GetInt("width", min: 1), args.GetInt("height", min: 1)), maxWidth),
            _ => throw new ArgumentException("Argument 'mode' must be screen, monitor, window or region.")
        };

        var bounds = shot.CaptureBounds;
        return McpToolCallResult.OkImage(shot.PngBytes, $"{shot.Width}x{shot.Height} PNG, " +
            $"screen origin ({bounds.X}, {bounds.Y}), physical size {bounds.Width}x{bounds.Height}.");
    }
}
