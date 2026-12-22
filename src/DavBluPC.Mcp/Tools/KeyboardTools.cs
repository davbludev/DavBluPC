using System.Text.Json;
using System.Text.Json.Nodes;
using DavBluPC.Core.Services;
using DavBluPC.Mcp.Protocol;
using static DavBluPC.Mcp.Tools.ToolSchema;

namespace DavBluPC.Mcp.Tools;

internal sealed class TypeTextTool(DesktopInput desktop) : IMcpTool
{
    public McpToolDefinition Definition { get; } = Define("type_text",
        "Type text into the focused control with an optional delay between characters.",
        Str("text"), Int("delay_ms", 0, 0));

    public Task<McpToolCallResult> ExecuteAsync(JsonElement? arguments, ToolExecutionContext context)
    {
        var text = arguments.RequiredString("text", allowEmpty: true);
        var delay = arguments.GetInt("delay_ms", 0, min: 0);
        return desktop.RunAsync(context, active =>
        {
            desktop.ReportForegroundActivity(active);
            desktop.Check(active);
            desktop.Badge(active, "typing...");
            desktop.Hardware.TypeText(text, delay, active.CancellationToken);
        }, "Text typed.");
    }
}

internal sealed class SetElementValueTool(DesktopInput desktop) : IMcpTool
{
    public McpToolDefinition Definition { get; } = Define("set_element_value",
        "Set a UI element value using UI Automation. Auto clicks and types if the pattern is unsupported. " +
        "For hardware input, clear_first selects existing text before typing.",
        Str("ref_id"), Str("value"), Bool("clear_first", true), Choice("mode", "auto", "auto", "uia", "hardware"));

    public Task<McpToolCallResult> ExecuteAsync(JsonElement? arguments, ToolExecutionContext context)
    {
        var value = arguments.RequiredString("value", allowEmpty: true);
        var clear = arguments.GetBool("clear_first", true);
        return desktop.OnElementAsync(arguments, context, "set value",
            target => desktop.Uia.SetElementValue(target, value),
            (point, active) =>
            {
                desktop.Hardware.ClickMouse(point.X, point.Y, restoreCursor: desktop.Restore,
                    cancellationToken: active.CancellationToken);
                if (clear)
                {
                    desktop.Check(active);
                    desktop.Hardware.Hotkey(["ctrl", "a"]);
                }

                desktop.Badge(active, "typing...");
                desktop.Check(active);
                if (clear && value.Length == 0) desktop.Hardware.PressKey("backspace");
                else desktop.Hardware.TypeText(value, cancellationToken: active.CancellationToken);
            }, ripple: false);
    }
}

internal sealed class KeyTool(DesktopInput desktop, string name, string description, Action<string> perform) : IMcpTool
{
    public McpToolDefinition Definition { get; } = Define(name, description, Str("key"));

    public Task<McpToolCallResult> ExecuteAsync(JsonElement? arguments, ToolExecutionContext context)
    {
        var key = arguments.RequiredString("key");
        return desktop.RunAsync(context, active =>
        {
            desktop.ReportForegroundActivity(active);
            desktop.Check(active);
            perform(key);
        }, $"{name} completed.");
    }
}

internal sealed class HotkeyTool(DesktopInput desktop) : IMcpTool
{
    public McpToolDefinition Definition { get; } = Define("hotkey", "Press a key combination such as [\"ctrl\", \"c\"] or [\"win\", \"r\"].",
        new ToolParameter("keys", new JsonObject
        {
            ["type"] = "array",
            ["items"] = new JsonObject { ["type"] = "string", ["minLength"] = 1 },
            ["minItems"] = 1
        }, true));

    public Task<McpToolCallResult> ExecuteAsync(JsonElement? arguments, ToolExecutionContext context)
    {
        var keys = arguments.GetStringArray("keys");
        return desktop.RunAsync(context, active =>
        {
            desktop.ReportForegroundActivity(active);
            desktop.Check(active);
            desktop.Hardware.Hotkey(keys);
        }, "Hotkey pressed.");
    }
}

internal sealed class ClipboardGetTool(DesktopInput desktop, SafetyController safety) :
    SyncTool(Define("clipboard_get", "Read text from the clipboard."))
{
    protected override McpToolCallResult Execute(JsonElement? args, ToolExecutionContext context)
    {
        safety.ThrowIfPaused();
        return McpToolCallResult.Ok(desktop.Hardware.GetClipboardText() ?? string.Empty);
    }
}

internal sealed class ClipboardSetTool(DesktopInput desktop) : IMcpTool
{
    public McpToolDefinition Definition { get; } = Define("clipboard_set", "Write text to the clipboard.", Str("text"));

    public Task<McpToolCallResult> ExecuteAsync(JsonElement? arguments, ToolExecutionContext context)
    {
        var text = arguments.RequiredString("text", allowEmpty: true);
        return desktop.RunAsync(context, () => desktop.Hardware.SetClipboardText(text), "Clipboard updated.");
    }
}
