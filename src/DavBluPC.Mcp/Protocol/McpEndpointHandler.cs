using System.Collections.Concurrent;
using System.Text.Json;
using DavBluPC.Core.Services;
using DavBluPC.Mcp.Tools;
using Microsoft.AspNetCore.Http;

namespace DavBluPC.Mcp.Protocol;

public sealed class McpEndpointHandler(
    McpSessionManager sessions, McpToolRegistry tools, AgentRegistry agents, SafetyController safety,
    Func<string> endpointUrl, CancellationToken stopping = default)
{
    public const string ProtocolVersion = "2025-03-26";
    public static readonly string ServerVersion = typeof(DavBluMcpServer).Assembly.GetName().Version!.ToString(3);
    public const string SessionHeader = "Mcp-Session-Id";

    private readonly ConcurrentDictionary<(string Session, RequestId Id), CancellationTokenSource> _inFlight = new();

    private readonly record struct RequestId(JsonElement Value)
    {
        public bool Equals(RequestId other) => JsonElement.DeepEquals(Value, other.Value);
        public override int GetHashCode() => Value.ValueKind == JsonValueKind.String
            ? StringComparer.Ordinal.GetHashCode(Value.GetString()!) : Value.GetDouble().GetHashCode();
    }

    private static string NegotiateProtocol(JsonElement? parameters)
    {
        var offered = parameters is { } init && init.TryGetProperty("protocolVersion", out var version)
            && version.ValueKind == JsonValueKind.String ? version.GetString() : null;
        return offered is "2025-06-18" or ProtocolVersion or "2024-11-05" ? offered : ProtocolVersion;
    }

    private const string Instructions =
        "Prefer get_ui_tree to inspect Windows UI and click_element or set_element_value to act on refs. " +
        "Use take_screenshot only for visual content or an empty UI tree. " +
        "Optionally call agent_register with your name and cursor color.";

    public async Task HandleAsync(HttpContext context)
    {
        var request = context.Request;
        var response = context.Response;
        if (request.Path == "/health" && HttpMethods.IsGet(request.Method))
        {
            await response.WriteAsJsonAsync(new
            {
                status = "ok",
                paused = safety.IsPaused,
                activeAgents = agents.GetAll().Count,
                endpoint = endpointUrl(),
                version = ServerVersion
            }, context.RequestAborted);
            return;
        }

        if (request.Path != "/mcp")
        {
            response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var sessionId = request.Headers.TryGetValue(SessionHeader, out var header) ? header.ToString() : null;
        if (HttpMethods.IsDelete(request.Method))
        {
            if (sessionId != null) sessions.CloseSession(sessionId);
            response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        if (HttpMethods.IsGet(request.Method) && sessionId != null && !sessions.HasSession(sessionId))
        {
            response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (HttpMethods.IsGet(request.Method) && request.GetTypedHeaders().Accept?.Any(
                t => t.Quality != 0 && string.Equals(t.MediaType.Value, "text/event-stream",
                    StringComparison.OrdinalIgnoreCase)) == true)
        {
            await StreamAsync(context, sessionId);
            return;
        }

        if (!HttpMethods.IsPost(request.Method))
        {
            response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            response.Headers.Allow = "POST, GET, DELETE";
            return;
        }

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stopping);
        await PostAsync(context, sessionId, cancellation.Token);
    }

    private async Task StreamAsync(HttpContext context, string? sessionId)
    {
        var response = context.Response;
        response.ContentType = "text/event-stream";
        response.Headers.CacheControl = "no-cache";
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stopping);
        var ct = cancellation.Token;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        try
        {
            do
            {
                // An open stream alone must not keep the session of a forgotten client alive.
                if (sessionId != null && !sessions.HasSession(sessionId)) break;
                await response.WriteAsync(": keepalive\n\n", ct);
                await response.Body.FlushAsync(ct);
            }
            while (await timer.WaitForNextTickAsync(ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Disconnected client or server shutdown.
        }
    }

    private async Task PostAsync(HttpContext context, string? sessionId, CancellationToken ct)
    {
        JsonDocument document;
        try
        {
            document = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: ct);
        }
        catch (JsonException)
        {
            await context.Response.WriteAsJsonAsync(Failure(null, -32700, "Parse error"), ct);
            return;
        }

        using (document)
        {
            var root = document.RootElement;
            var batch = root.ValueKind == JsonValueKind.Array;
            if (batch && root.GetArrayLength() == 0)
            {
                await context.Response.WriteAsJsonAsync(Failure(null, -32600, "Invalid Request"), ct);
                return;
            }

            // Process in order so later batch calls can use a newly initialized session and refs.
            var replies = new List<JsonRpcResponse>();
            if (batch)
            {
                foreach (var item in root.EnumerateArray())
                {
                    await ProcessAsync(item);
                    if (context.Response.StatusCode == StatusCodes.Status404NotFound) return;
                }
            }
            else
            {
                await ProcessAsync(root);
                if (context.Response.StatusCode == StatusCodes.Status404NotFound) return;
            }

            if (replies.Count == 0)
            {
                context.Response.StatusCode = StatusCodes.Status202Accepted;
            }
            else
            {
                object body = batch ? replies : replies[0];
                await context.Response.WriteAsJsonAsync(body, ct);
            }

            async Task ProcessAsync(JsonElement item)
            {
                ct.ThrowIfCancellationRequested();
                var reply = await DispatchAsync(item, context, sessionId, ct);
                if (reply != null) replies.Add(reply);
                if (context.Response.Headers.TryGetValue(SessionHeader, out var created))
                {
                    sessionId = created.ToString();
                }
            }
        }
    }

    private async Task<JsonRpcResponse?> DispatchAsync(
        JsonElement item, HttpContext context, string? sessionId, CancellationToken ct)
    {
        JsonRpcRequest? request;
        try
        {
            request = item.Deserialize<JsonRpcRequest>();
        }
        catch (JsonException)
        {
            return Failure(null, -32600, "Invalid Request");
        }

        if (request?.Jsonrpc != "2.0" || string.IsNullOrWhiteSpace(request.Method) ||
            request.Id is { ValueKind: not (JsonValueKind.Number or JsonValueKind.String) })
        {
            return Failure(null, -32600, "Invalid Request");
        }

        var notification = !item.TryGetProperty("id", out _);
        var parameters = request.Params;
        var id = request.Id;
        string? sessionAgent = null;
        if (request.Method != "initialize" && sessionId != null && !sessions.TryGetAgentId(sessionId, out sessionAgent))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return null;
        }

        if (request.Method is "notifications/initialized" or "notifications/cancelled")
        {
            if (request.Method == "notifications/cancelled" && parameters is { ValueKind: JsonValueKind.Object } cancel
                && cancel.TryGetProperty("requestId", out var target)
                && target.ValueKind is JsonValueKind.String or JsonValueKind.Number
                && _inFlight.TryGetValue((sessionId ?? "", new RequestId(target)), out var pending))
            {
                try { pending.Cancel(); }
                catch (ObjectDisposedException) { /* The request completed concurrently. */ }
            }
            return null;
        }

        if (parameters is { ValueKind: not JsonValueKind.Object })
        {
            return notification ? null : Failure(id, -32602, "Invalid params");
        }

        // Concurrent clients can use the same initialize ID before they have a session.
        using var cancellation = id.HasValue && request.Method != "initialize"
            ? CancellationTokenSource.CreateLinkedTokenSource(ct) : null;
        var key = (sessionId ?? "", new RequestId(id.GetValueOrDefault()));
        if (cancellation != null && !_inFlight.TryAdd(key, cancellation))
            return Failure(id, -32600, "Request ID already in use.");

        try
        {
            object result;
            switch (request.Method)
            {
                case "initialize":
                    var clientName = parameters is { } init && init.TryGetProperty("clientInfo", out var info)
                        ? JsonArgHelper.GetString(info, "name") : null;
                    if (sessionId == null || !sessions.TryGetAgentId(sessionId, out _))
                    {
                        sessionId = sessions.CreateSession(clientName);
                    }
                    context.Response.Headers[SessionHeader] = sessionId;
                    result = new
                    {
                        protocolVersion = NegotiateProtocol(parameters),
                        capabilities = new { tools = new { listChanged = false } },
                        serverInfo = new { name = "DavBluPC", version = ServerVersion },
                        instructions = Instructions
                    };
                    break;

                case "ping":
                    result = new { };
                    break;

                case "tools/list":
                    result = new { tools = tools.ListDefinitions() };
                    break;

                case "tools/call":
                    var name = parameters.RequiredString("name");
                    JsonElement? arguments = parameters is { } call && call.TryGetProperty("arguments", out var args)
                        ? args : null;
                    if (arguments is { ValueKind: not (JsonValueKind.Object or JsonValueKind.Null) })
                    {
                        return notification ? null : Failure(id, -32602, "Tool arguments must be an object.");
                    }

                    var explicitId = parameters.GetString("agentId") ?? parameters.GetString("agent_id")
                        ?? context.Request.Headers["Mcp-Agent-Id"].FirstOrDefault();
                    var agentId = sessionAgent ?? sessions.ResolveStatelessAgentId(explicitId, parameters.GetString("clientName"));
                    var agentName = agents.TryGet(agentId, out var agent) ? agent.Name : agentId;
                    result = await tools.ExecuteAsync(name, arguments,
                        new ToolExecutionContext(agentId, agentName, cancellation?.Token ?? ct));
                    break;

                default:
                    return notification ? null : Failure(id, -32601, "Method not found");
            }

            return notification ? null : new JsonRpcResponse { Id = id, Result = result };
        }
        catch (ArgumentException ex)
        {
            return notification ? null : Failure(id, -32602, ex.Message);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellation?.IsCancellationRequested == true)
        {
            return Failure(id, -32800, "Request cancelled.");
        }
        catch (Exception)
        {
            return notification ? null : Failure(id, -32603, "Internal error");
        }
        finally
        {
            if (cancellation != null) _inFlight.TryRemove(key, out _);
        }
    }

    private static JsonRpcResponse Failure(JsonElement? id, int code, string message) =>
        new() { Id = id, Error = new JsonRpcError(code, message) };
}
