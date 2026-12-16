using System.Text.Json;
using DavBluPC.Core.Interfaces;
using DavBluPC.Core.Services;
using DavBluPC.Mcp.Protocol;
using static DavBluPC.Mcp.Tools.ToolSchema;

namespace DavBluPC.Mcp.Tools;

internal sealed class AgentRegisterTool(AgentRegistry agents) : SyncTool(Define(
    "agent_register", "Set your display name and optional virtual cursor color.",
    Str("name"), Str("color", false, "Hex color in #RRGGBB format.")))
{
    protected override McpToolCallResult Execute(JsonElement? args, ToolExecutionContext context)
    {
        var name = args.RequiredString("name");
        var color = args.GetString("color");
        if (color != null && (color.Length != 7 || color[0] != '#' || !color.Skip(1).All(char.IsAsciiHexDigit)))
        {
            return McpToolCallResult.Error("Argument 'color' must be in #RRGGBB format.");
        }

        var state = agents.RegisterOrUpdate(context.AgentId, name, color);
        return Json(new { state.AgentId, state.Name, color = state.ColorHex });
    }
}

internal sealed class AgentStatusTool(AgentRegistry agents, SafetyController safety, IWindowService windows) :
    SyncTool(Define("agent_status", "Inspect pause state, monitors, virtual screen bounds, agents and cursors."))
{
    protected override McpToolCallResult Execute(JsonElement? args, ToolExecutionContext context) => Json(new
    {
        paused = safety.IsPaused,
        safety.PauseReason,
        monitors = windows.GetMonitors(),
        virtualScreenBounds = windows.GetVirtualScreenBounds(),
        activeAgents = agents.GetAll()
    });
}
