using System.Text.Json;
using DavBluPC.Core.Interfaces;
using DavBluPC.Core.Models;
using DavBluPC.Mcp.Protocol;
using static DavBluPC.Mcp.Tools.ToolSchema;

namespace DavBluPC.Mcp.Tools;

internal abstract class WindowTool(DesktopInput desktop, McpToolDefinition definition) : IMcpTool
{
    public McpToolDefinition Definition { get; } = definition;

    public Task<McpToolCallResult> ExecuteAsync(JsonElement? arguments, ToolExecutionContext context)
    {
        var hwnd = arguments.GetLong("hwnd", required: true)!.Value;
        return desktop.RunAsync(context, () =>
        {
            if (!Apply(hwnd, arguments))
            {
                throw new InvalidOperationException($"{Definition.Name} failed for hwnd {hwnd}.");
            }
        }, $"{Definition.Name} succeeded for hwnd {hwnd}.");
    }

    protected abstract bool Apply(long hwnd, JsonElement? args);
}

internal sealed class FocusWindowTool(DesktopInput desktop, IWindowService windows) :
    WindowTool(desktop, Define("focus_window", "Bring a window to the foreground.", Int("hwnd")))
{
    protected override bool Apply(long hwnd, JsonElement? args) => windows.FocusWindow(hwnd);
}

internal sealed class WindowActionTool(DesktopInput desktop, IWindowService windows) :
    WindowTool(desktop, Define("window_action", "Focus, minimize, maximize, restore or close a window.",
        Int("hwnd"), Choice("action", null, "focus", "minimize", "maximize", "restore", "close")))
{
    protected override bool Apply(long hwnd, JsonElement? args) =>
        windows.PerformWindowAction(hwnd, args.RequiredString("action") switch
        {
            "focus" => WindowActionKind.Focus,
            "minimize" => WindowActionKind.Minimize,
            "maximize" => WindowActionKind.Maximize,
            "restore" => WindowActionKind.Restore,
            "close" => WindowActionKind.Close,
            _ => throw new ArgumentException("Argument 'action' must be focus, minimize, maximize, restore or close.")
        });
}

internal sealed class MoveResizeWindowTool(DesktopInput desktop, IWindowService windows) :
    WindowTool(desktop, Define("move_resize_window", "Move and resize a window in physical screen pixels.",
        Int("hwnd"), Int("x"), Int("y"), Int("width", min: 1), Int("height", min: 1)))
{
    protected override bool Apply(long hwnd, JsonElement? args) =>
        windows.MoveResizeWindow(hwnd, args.GetInt("x"), args.GetInt("y"),
            args.GetInt("width", min: 1), args.GetInt("height", min: 1));
}

internal sealed class LaunchAppTool(IWindowService windows, DavBluPC.Core.Services.SafetyController safety) :
    SyncTool(Define("launch_app", "Launch an application and return its process ID.",
        Str("file_name"), Str("arguments", false), Str("working_directory", false)))
{
    protected override McpToolCallResult Execute(JsonElement? args, ToolExecutionContext context)
    {
        safety.ThrowIfPaused();
        var pid = windows.LaunchApp(args.RequiredString("file_name"), args.GetString("arguments"),
            args.GetString("working_directory"));
        return Json(new { pid });
    }
}
