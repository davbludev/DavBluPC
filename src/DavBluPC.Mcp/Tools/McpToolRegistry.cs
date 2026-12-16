using System.Text.Json;
using DavBluPC.Core.Models;
using DavBluPC.Core.Services;
using DavBluPC.Mcp.Protocol;

namespace DavBluPC.Mcp.Tools;

public sealed class McpToolRegistry(IEnumerable<IMcpTool> tools, AgentRegistry agents, ActionLog actionLog)
{
    private readonly Dictionary<string, IMcpTool> _tools = tools.ToDictionary(t => t.Definition.Name, StringComparer.Ordinal);
    private readonly Dictionary<string, int> _active = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    public IReadOnlyList<McpToolDefinition> ListDefinitions() => [.. _tools.Values.Select(t => t.Definition)];

    public async Task<McpToolCallResult> ExecuteAsync(
        string toolName, JsonElement? arguments, ToolExecutionContext context)
    {
        var id = context.AgentId;
        McpToolCallResult? result = null;
        try
        {
            lock (_gate)
            {
                _active[id] = _active.GetValueOrDefault(id) + 1;
                agents.SetBusy(id, true, toolName);
            }

            context.CancellationToken.ThrowIfCancellationRequested();
            result = _tools.TryGetValue(toolName, out var tool)
                ? await tool.ExecuteAsync(arguments, context).ConfigureAwait(false)
                : McpToolCallResult.Error($"Unknown tool '{toolName}'.");
        }
        catch (AgentPausedException ex)
        {
            result = McpToolCallResult.Error(ex.Message);
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            result = McpToolCallResult.Error(ex.Message);
        }
        finally
        {
            // Multiple HTTP requests from one session can overlap (in particular, waits).
            lock (_gate)
            {
                if (--_active[id] == 0)
                {
                    _active.Remove(id);
                    agents.SetBusy(id, false);
                }
            }

            // Never log arguments, screenshots, or successful result content.
            var error = result == null ? "Cancelled" : result.IsError ? result.Content.FirstOrDefault()?.TextContent : null;
            var name = agents.TryGet(id, out var agent) ? agent.Name : context.AgentName;
            actionLog.Record(new AuditEvent(DateTimeOffset.UtcNow, id, name, toolName,
                toolName.Replace('_', ' '), result is { IsError: false }, error));
        }

        return result;
    }
}
