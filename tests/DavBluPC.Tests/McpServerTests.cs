using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DavBluPC.Core.Configuration;
using DavBluPC.Core.Models;
using DavBluPC.Core.Services;
using DavBluPC.Mcp;
using DavBluPC.Mcp.Protocol;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging;
using Xunit;
using static DavBluPC.Tests.DesktopCall;

namespace DavBluPC.Tests;

public sealed class McpServerTests : IAsyncLifetime
{
    private const string SessionHeader = "Mcp-Session-Id";
    private static readonly TimeSpan MaxSessionIdle = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MaxCursorIdle = TimeSpan.FromSeconds(15);
    private readonly DavBluPcOptions _options = new();
    private readonly AgentRegistry _agents = new();
    private readonly SafetyController _safety = new();
    private readonly ElementRefStore _refs = new();
    private readonly FakeDesktopServices _desktop = new();
    private readonly DavBluMcpServer _server;
    private readonly WebApplication _app;
    private HttpClient _client = null!;
    private int _requestId;

    public McpServerTests()
    {
        _server = new DavBluMcpServer(_options, _agents, _safety, new InputCoordinator(_safety, _options),
            _refs, new ActionLog(_options.MaxAuditEvents), _desktop.Windows, _desktop.Uia,
            _desktop.Input, _desktop.Capture);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        _app = builder.Build();
        _server.ConfigureApp(_app);
    }

    public async Task InitializeAsync()
    {
        await _app.StartAsync();
        TestServer host = _app.GetTestServer();
        _client = host.CreateClient();
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        await _app.DisposeAsync();
        await _server.DisposeAsync();
    }

    [Fact]
    public async Task Health_ReportsCurrentPauseStateAndActiveSessionCount()
    {
        await AssertHealthAsync(paused: false, activeAgents: 0);
        await OpenSessionAsync("Writer");
        _safety.Pause();
        await AssertHealthAsync(paused: true, activeAgents: 1);
    }

    [Theory]
    [InlineData("Origin", "https://evil.example")]
    [InlineData("Host", "evil.example")]
    public async Task Security_RejectsNonLoopbackAuthorities(string header, string value)
    {
        using var request = Post(new { jsonrpc = "2.0", id = 1, method = "initialize" });
        request.Headers.Add(header, value);

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(_agents.GetAll());
    }

    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    [InlineData("wrong-token", HttpStatusCode.Unauthorized)]
    [InlineData("test-secret", HttpStatusCode.OK)]
    public async Task Security_RequiresConfiguredBearerTokenOnlyOnMcp(string? token, HttpStatusCode expected)
    {
        _options.AuthToken = "test-secret";
        await AssertHealthAsync(paused: false, activeAgents: 0);
        using var request = Post(new { jsonrpc = "2.0", id = 1, method = "ping" });
        if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var response = await _client.SendAsync(request);

        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.Unauthorized)
        {
            Assert.Equal("Bearer", Assert.Single(response.Headers.WwwAuthenticate).Scheme);
        }
        else
        {
            var body = await ReadJsonAsync(response);
            Assert.Equal(JsonValueKind.Object, body.GetProperty("result").ValueKind);
        }
    }

    [Theory]
    [InlineData("2025-06-18", "2025-06-18")]
    [InlineData("2025-03-26", "2025-03-26")]
    [InlineData("2024-11-05", "2024-11-05")]
    [InlineData("unknown", "2025-03-26")]
    public async Task Initialize_NegotiatesProtocolAdvertisesToolsAndRegistersTheClient(string offered, string expected)
    {
        var (session, result) = await InitializeClientAsync("Writer", offered);

        Assert.False(string.IsNullOrWhiteSpace(session));
        Assert.Equal(expected, result.GetProperty("protocolVersion").GetString());
        var server = result.GetProperty("serverInfo");
        Assert.Equal("DavBluPC", server.GetProperty("name").GetString());
        Assert.Equal("1.0.0", server.GetProperty("version").GetString());
        var tools = result.GetProperty("capabilities").GetProperty("tools");
        Assert.False(tools.GetProperty("listChanged").GetBoolean());
        Assert.Equal("Writer", Assert.Single(_agents.GetAll()).Name);
    }

    [Fact]
    public async Task ToolsList_AdvertisesAll28ToolsWithObjectInputSchemas()
    {
        string[] expected =
        [
            "agent_register", "agent_status", "list_windows", "get_ui_tree", "find_elements", "read_element",
            "wait_for_window", "wait_for_element", "take_screenshot", "mouse_move", "mouse_click", "mouse_down",
            "mouse_up", "mouse_drag", "mouse_scroll", "click_element", "type_text", "set_element_value",
            "press_key", "hotkey", "key_down", "key_up", "clipboard_get", "clipboard_set", "focus_window",
            "window_action", "move_resize_window", "launch_app"
        ];
        var session = await OpenSessionAsync();
        var (result, _) = await RpcAsync("tools/list", new { }, session);
        var tools = result.GetProperty("tools").EnumerateArray().ToArray();

        Assert.Equal(expected.Order(StringComparer.Ordinal),
            tools.Select(t => t.GetProperty("name").GetString()!).Order(StringComparer.Ordinal));
        Assert.All(tools, tool =>
        {
            Assert.False(string.IsNullOrWhiteSpace(tool.GetProperty("description").GetString()));
            var schema = tool.GetProperty("inputSchema");
            Assert.Equal("object", schema.GetProperty("type").GetString());
            Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
            var properties = schema.GetProperty("properties");
            var required = schema.GetProperty("required").EnumerateArray().Select(r => r.GetString()!).ToArray();
            Assert.Distinct(required);
            Assert.All(required, name => Assert.True(properties.TryGetProperty(name, out _), name));
            Assert.All(properties.EnumerateObject(), property => AssertParameterSchema(property.Value));
        });
    }

    private static void AssertParameterSchema(JsonElement schema)
    {
        var type = schema.GetProperty("type").GetString();
        Assert.Contains(type, new[] { "string", "integer", "boolean", "array" });
        if (type == "array") AssertParameterSchema(schema.GetProperty("items"));

        if (schema.TryGetProperty("enum", out var choices))
        {
            Assert.Equal("string", type);
            var values = choices.EnumerateArray().Select(c => c.GetString()).ToArray();
            Assert.NotEmpty(values);
            Assert.Distinct(values);
            if (schema.TryGetProperty("default", out var choice)) Assert.Contains(choice.GetString(), values);
        }

        if (!schema.TryGetProperty("default", out var fallback)) return;
        switch (type)
        {
            case "string":
                Assert.Equal(JsonValueKind.String, fallback.ValueKind);
                break;
            case "boolean":
                Assert.True(fallback.ValueKind is JsonValueKind.True or JsonValueKind.False);
                break;
            case "integer":
                var min = schema.TryGetProperty("minimum", out var lower) ? lower.GetInt32() : int.MinValue;
                var max = schema.TryGetProperty("maximum", out var upper) ? upper.GetInt32() : int.MaxValue;
                Assert.InRange(fallback.GetInt32(), min, max);
                break;
        }
    }

    [Fact]
    public async Task ConcurrentSessions_RegisterAndCustomizeIndependentAgents()
    {
        var sessions = await Task.WhenAll(OpenSessionAsync("Agent A"), OpenSessionAsync("Agent B"));
        Assert.NotEqual(sessions[0], sessions[1]);
        var a = Assert.Single(_agents.GetAll(), agent => agent.Name == "Agent A");
        var b = Assert.Single(_agents.GetAll(), agent => agent.Name == "Agent B");
        Assert.NotEqual(a.AgentId, b.AgentId);
        Assert.NotEqual(a.ColorHex, b.ColorHex);

        await Task.WhenAll(
            RegisterAsync(sessions[0], a.AgentId, "Writer", "#ED1234"),
            RegisterAsync(sessions[1], b.AgentId, "Reader", "#2345EE"));

        await AssertHealthAsync(paused: false, activeAgents: 2);
    }

    private async Task RegisterAsync(string session, string agentId, string name, string color)
    {
        var content = await CallToolAsync(session, "agent_register", new { name, color });
        var reply = JsonSerializer.Deserialize<JsonElement>(ReadText(content));
        Assert.Equal(agentId, reply.GetProperty("agentId").GetString());
        Assert.Equal(name, reply.GetProperty("name").GetString());
        Assert.Equal(color, reply.GetProperty("color").GetString());
        Assert.True(_agents.TryGet(agentId, out var updated));
        Assert.Equal(name, updated.Name);
        Assert.Equal(color, updated.ColorHex);
    }

    [Fact]
    public async Task GetUiTree_DefaultsToEightLevelsAndCapsDepthAtTwenty()
    {
        var session = await OpenSessionAsync();
        await CallToolAsync(session, "get_ui_tree");
        await CallToolAsync(session, "get_ui_tree", new { max_depth = 50 });
        AssertCalls(new GetUiTree(null, 8, 250, false), new GetUiTree(null, 20, 250, false));
    }

    [Fact]
    public async Task GetUiTree_StoresRefsAndAutoClickInvokesWithoutMovingTheHumanCursor()
    {
        var session = await OpenSessionAsync();
        var humanCursor = _desktop.Input.Cursor;
        var content = await CallToolAsync(session, "get_ui_tree", new { hwnd = 42, max_depth = 4, max_nodes = 50 });
        var tree = ReadText(content);
        Assert.Contains("Window \"Editor\"", tree);
        Assert.Contains("  [e1] Button \"Save\" id=\"save\" [Invoke] (100,200 80x30)", tree);
        Assert.Contains("  [e2] Edit \"Title\"", tree);
        var button = Resolve("e1");
        Assert.Equal(_desktop.Uia.Button.Bounds, button.Bounds);
        Assert.Equal(_desktop.Uia.Edit.Bounds, Resolve("e2").Bounds);

        var currentBounds = new RectPx(330, 440, 70, 36);
        _desktop.Uia.BoundsFor = _ => currentBounds;
        var result = await CallToolAsync(session, "click_element", new { ref_id = "e1", mode = "auto" });

        Assert.Contains("Invoke succeeded", ReadText(result));
        AssertCalls(new GetUiTree(42, 4, 50, false), new RefreshBounds(button), new InvokeElement(button));
        Assert.Equal(humanCursor, _desktop.Input.Cursor);
        AssertClickCursor(currentBounds);
    }

    [Theory]
    [InlineData("hardware")]
    [InlineData("auto")]
    public async Task ClickElement_HardwareOrUnsupportedInvokeClicksUpdatedBoundsAndRestoresCursor(string mode)
    {
        var (session, button) = await OpenWithTargetAsync("e1");
        var humanCursor = _desktop.Input.Cursor;
        _desktop.Uia.InvokeResult = FakeUiAutomationService.Unsupported("Invoke");
        _desktop.Windows.IsForeground = false;
        var focusedBounds = new RectPx(280, 80, 100, 60);
        _desktop.Uia.BoundsFor = target => _desktop.Windows.IsForeground ? focusedBounds : target.Bounds;

        var content = await CallToolAsync(session, "click_element", new { ref_id = "e1", mode });

        Assert.Contains("hardware", ReadText(content));
        var expected = new List<DesktopCall> { new RefreshBounds(button) };
        if (mode == "auto") expected.Add(new InvokeElement(button));
        expected.AddRange([
            new GetForegroundWindow(), new FocusWindow(button.WindowHandle), new RefreshBounds(button),
            new ClickMouse(focusedBounds.Center, MouseButtonKind.Left, 1, RestoreCursor: true)
        ]);
        Assert.Equal<DesktopCall>(expected, _desktop.Calls);
        Assert.Equal(humanCursor, _desktop.Input.Cursor);
        AssertClickCursor(focusedBounds);
    }

    [Fact]
    public async Task CancelledNotification_StopsOnlyTheMatchingSessionRequest()
    {
        var session = await OpenSessionAsync();
        var other = await OpenSessionAsync("Other");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _agents.Changed += () =>
        {
            if (_agents.GetAll().Any(a => a.CurrentAction == "wait_for_window")) started.TrySetResult();
        };
        const string id = "привет";
        using var request = Post(new
        {
            jsonrpc = "2.0", id, method = "tools/call",
            @params = new { name = "wait_for_window", arguments = new { title_contains = "missing", timeout_ms = 30000 } }
        }, session);
        var waiting = _client.SendAsync(request);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var notification = new { jsonrpc = "2.0", method = "notifications/cancelled", @params = new { requestId = id } };
        using var unrelated = Post(notification, other);
        using var ignored = await _client.SendAsync(unrelated);
        Assert.Equal(HttpStatusCode.Accepted, ignored.StatusCode);
        Assert.False(waiting.IsCompleted);
        using var cancel = Post(notification, session);
        using var accepted = await _client.SendAsync(cancel);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        using var response = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        var body = await ReadJsonAsync(response);
        Assert.Equal(id, body.GetProperty("id").GetString());
        Assert.Equal(-32800, body.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Theory]
    [InlineData("click_element", "e1", false)]
    [InlineData("click_element", "e1", true)]
    [InlineData("set_element_value", "e2", false)]
    [InlineData("set_element_value", "e2", true)]
    public async Task StaleElement_NeverUsesCachedBoundsForHardware(string tool, string id, bool staleAfterFocus)
    {
        var (session, _) = await OpenWithTargetAsync(id);
        _desktop.Uia.InvokeResult = FakeUiAutomationService.Unsupported("Invoke");
        _desktop.Uia.SetValueResult = FakeUiAutomationService.Unsupported("Value");
        _desktop.Windows.IsForeground = false;
        _desktop.Uia.BoundsFor = target => staleAfterFocus && !_desktop.Windows.IsForeground ? target.Bounds : null;

        var error = await CallToolAsync(session, tool, ElementArguments(id), expectError: true);

        Assert.Equal($"Element '{id}' is no longer available. Call get_ui_tree again.", ReadText(error));
        Assert.DoesNotContain(_desktop.Calls, c => c is ClickMouse or TypeText or Hotkey or PressKey);
        Assert.Equal(staleAfterFocus ? 2 : 1, _desktop.Calls.OfType<RefreshBounds>().Count());
        Assert.Null(Assert.Single(_agents.GetAll()).LastEffect);
    }

    [Theory]
    [InlineData("click_element", "e1", "Timed out after delivery")]
    [InlineData("set_element_value", "e2", "Read-only")]
    public async Task Auto_NonRetryableUiaFailureReturnsErrorWithoutHardware(string tool, string id, string message)
    {
        var (session, _) = await OpenWithTargetAsync(id);
        _desktop.Uia.InvokeResult = new(false, "Invoke", message, ShouldFallbackToHardware: false);
        _desktop.Uia.SetValueResult = new(false, "Value", message, ShouldFallbackToHardware: false);

        var error = await CallToolAsync(session, tool, ElementArguments(id), expectError: true);

        Assert.Equal(message, ReadText(error));
        Assert.DoesNotContain(_desktop.Calls, c => c is GetForegroundWindow or ClickMouse or TypeText or Hotkey);
        Assert.Null(Assert.Single(_agents.GetAll()).LastEffect);
    }

    private static object ElementArguments(string id) =>
        id == "e1" ? new { ref_id = id } : new { ref_id = id, value = "new title" };

    [Fact]
    public async Task ClickElement_UiaOnlyReturnsTheFailureWithoutHardwareFallback()
    {
        var (session, button) = await OpenWithTargetAsync("e1");
        _desktop.Uia.InvokeResult = new(false, "Invoke", "Activation failed");

        var error = await CallToolAsync(session, "click_element", new { ref_id = "e1", mode = "uia" },
            expectError: true);

        Assert.Equal("Activation failed", ReadText(error));
        AssertCalls(new RefreshBounds(button), new InvokeElement(button));
    }

    [Fact]
    public async Task SetElementValue_UsesTheValuePatternWithoutHardwareWhenAvailable()
    {
        var (session, edit) = await OpenWithTargetAsync("e2");

        var content = await CallToolAsync(session, "set_element_value", new { ref_id = "e2", value = "new title" });

        Assert.Contains("Value succeeded", ReadText(content));
        AssertCalls(new RefreshBounds(edit), new SetElementValue(edit, "new title"));
    }

    [Fact]
    public async Task SetElementValue_UnsupportedUiaClicksSelectsAllAndTypesInOrder()
    {
        var (session, edit) = await OpenWithTargetAsync("e2");
        _desktop.Uia.SetValueResult = FakeUiAutomationService.Unsupported("Value");
        const string value = "New title ✓";

        var content = await CallToolAsync(session, "set_element_value", new { ref_id = "e2", value, mode = "auto" });

        Assert.Contains("hardware", ReadText(content));
        Assert.Collection(_desktop.Calls,
            call => Assert.Equal(new RefreshBounds(edit), call),
            call => Assert.Equal(new SetElementValue(edit, value), call),
            call => Assert.IsType<GetForegroundWindow>(call),
            call => Assert.Equal(new RefreshBounds(edit), call),
            call => Assert.Equal(new ClickMouse(edit.Bounds.Center, MouseButtonKind.Left, 1, RestoreCursor: true), call),
            call => Assert.Equal(new[] { "ctrl", "a" }, Assert.IsType<Hotkey>(call).Keys),
            call => Assert.Equal(new TypeText(value, 0), call));
    }

    [Fact]
    public async Task TakeScreenshot_ReturnsTheCapturedPngAsAnMcpImage()
    {
        var session = await OpenSessionAsync();
        var content = await CallToolAsync(session, "take_screenshot", new { max_width = 800 });

        var image = Assert.Single(content.EnumerateArray(), block => block.GetProperty("type").GetString() == "image");
        Assert.Equal("image/png", image.GetProperty("mimeType").GetString());
        Assert.Equal(_desktop.Capture.Screenshot.PngBytes, image.GetProperty("data").GetBytesFromBase64());
        AssertCalls(new CaptureFullScreen(800));
    }

    [Theory]
    [InlineData("mouse_click", """{"x":1,"y":2}""")]
    [InlineData("mouse_drag", """{"from_x":1,"from_y":2,"to_x":3,"to_y":4}""")]
    [InlineData("type_text", """{"text":"hello"}""")]
    public async Task PauseDuringInput_CancelsImmediatelyAndReleasesHeldInputs(string tool, string json)
    {
        var session = await OpenSessionAsync();
        _desktop.Input.DuringInput = _ => _safety.Pause();

        var error = await CallToolAsync(session, tool, JsonSerializer.Deserialize<JsonElement>(json), expectError: true);

        Assert.Contains("paused", ReadText(error), StringComparison.OrdinalIgnoreCase);
        if (tool == "type_text")
        {
            AssertCalls(new GetForegroundWindow(), new ReleaseAllHeldInputs());
        }
        else
        {
            AssertCalls(new ReleaseAllHeldInputs());
        }
        Assert.Null(Assert.Single(_agents.GetAll()).LastEffect);
    }

    [Theory]
    [InlineData("mouse_move", """{"x":1,"y":2}""")]
    [InlineData("mouse_click", """{"x":1,"y":2}""")]
    [InlineData("mouse_down", """{"x":1,"y":2}""")]
    [InlineData("mouse_up", """{"x":1,"y":2}""")]
    [InlineData("mouse_drag", """{"from_x":1,"from_y":2,"to_x":3,"to_y":4}""")]
    [InlineData("mouse_scroll", """{"x":1,"y":2,"delta_y":1}""")]
    [InlineData("click_element", """{"ref_id":"e1","mode":"auto"}""")]
    [InlineData("set_element_value", """{"ref_id":"e2","value":"title"}""")]
    [InlineData("type_text", """{"text":"hello"}""")]
    [InlineData("press_key", """{"key":"enter"}""")]
    [InlineData("key_down", """{"key":"shift"}""")]
    [InlineData("key_up", """{"key":"shift"}""")]
    [InlineData("hotkey", """{"keys":["ctrl","c"]}""")]
    [InlineData("clipboard_get", "{}")]
    [InlineData("clipboard_set", """{"text":"hello"}""")]
    [InlineData("focus_window", """{"hwnd":42}""")]
    [InlineData("window_action", """{"hwnd":42,"action":"minimize"}""")]
    [InlineData("move_resize_window", """{"hwnd":42,"x":1,"y":2,"width":300,"height":200}""")]
    [InlineData("launch_app", """{"file_name":"editor.exe"}""")]
    public async Task PausedTools_ReturnPauseErrorWithoutAnyDesktopCalls(string tool, string json)
    {
        var session = await OpenSessionAsync();
        await CallToolAsync(session, "get_ui_tree");
        _safety.Pause();
        _desktop.ClearCalls();

        var error = await CallToolAsync(session, tool, JsonSerializer.Deserialize<JsonElement>(json), expectError: true);

        Assert.Contains("paused", ReadText(error), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(_desktop.Calls);
    }

    [Fact]
    public async Task DifferentSession_CannotUseAnotherAgentsElementRefs()
    {
        var (owner, _) = await OpenWithTargetAsync("e1");
        var other = await OpenSessionAsync("Other");

        var error = await CallToolAsync(other, "click_element", new { ref_id = "e1" }, expectError: true);

        Assert.Contains("Unknown or expired ref_id", ReadText(error));
        Assert.Empty(_desktop.Calls);
        await CallToolAsync(owner, "click_element", new { ref_id = "e1" });
        Assert.Single(_desktop.Calls.OfType<InvokeElement>());
    }

    [Fact]
    public async Task UnknownSession_ReturnsNotFoundForPostAndGetWithoutCreatingAnAgent()
    {
        using var post = Post(new
        {
            jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = "get_ui_tree" }
        }, "expired");
        using var postResponse = await _client.SendAsync(post);
        Assert.Equal(HttpStatusCode.NotFound, postResponse.StatusCode);

        using var get = new HttpRequestMessage(HttpMethod.Get, "/mcp");
        get.Headers.Add(SessionHeader, "expired");
        get.Headers.Accept.ParseAdd("text/event-stream");
        using var getResponse = await _client.SendAsync(get, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.NotFound, getResponse.StatusCode);
        Assert.Empty(_agents.GetAll());
        Assert.Empty(_desktop.Calls);
    }

    [Fact]
    public async Task DeleteSession_RemovesOnlyItsAgentCursorAndStoredRefs()
    {
        var (session, _) = await OpenWithTargetAsync("e1");
        await CallToolAsync(session, "click_element", new { ref_id = "e1" });
        var agent = Assert.Single(_agents.GetAll());
        Assert.NotNull(agent.HighlightBounds);
        await OpenSessionAsync("Other");
        using var request = new HttpRequestMessage(HttpMethod.Delete, "/mcp");
        request.Headers.Add(SessionHeader, session);

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Single(_desktop.Calls.OfType<ReleaseAllHeldInputs>());
        Assert.False(_agents.TryGet(agent.AgentId, out _));
        Assert.False(_refs.TryResolve(agent.AgentId, "e1", out _));
        Assert.Equal("Other", Assert.Single(_agents.GetAll()).Name);
        using var expired = Post(new { jsonrpc = "2.0", id = 1, method = "ping" }, session);
        using var expiredResponse = await _client.SendAsync(expired);
        Assert.Equal(HttpStatusCode.NotFound, expiredResponse.StatusCode);
    }

    [Fact]
    public async Task SseStream_DoesNotCountAsAgentActivity()
    {
        var session = await OpenSessionAsync();
        var before = Assert.Single(_agents.GetAll());
        WaitForClockAfter(before.LastActivityUtc);
        using var get = new HttpRequestMessage(HttpMethod.Get, "/mcp");
        get.Headers.Add(SessionHeader, session);
        get.Headers.Accept.ParseAdd("text/event-stream");

        using var response = await _client.SendAsync(get, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
        Assert.Equal(": keepalive", await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Equal(before, Assert.Single(_agents.GetAll()));
    }

    [Fact]
    public async Task OnlyToolCalls_CountAsAgentActivity()
    {
        var session = await OpenSessionAsync();
        var before = Assert.Single(_agents.GetAll());
        WaitForClockAfter(before.LastActivityUtc);

        await RpcAsync("ping", new { }, session);
        await RpcAsync("tools/list", new { }, session);
        Assert.Equal(before, Assert.Single(_agents.GetAll()));

        await CallToolAsync(session, "list_windows");
        Assert.True(Assert.Single(_agents.GetAll()).LastActivityUtc > before.LastActivityUtc);
    }

    [Fact]
    public void PruneStale_RemovesIdleSessionsWithTheirAgentAndRefsAndReleasesHeldInputs()
    {
        var sessions = new McpSessionManager(_agents, _refs, _desktop.Input);
        var session = sessions.CreateSession("Writer");
        Assert.True(sessions.TryGetAgentId(session, out var agentId));
        var stateless = sessions.ResolveStatelessAgentId("stateless", null);
        _desktop.Uia.GetUiTree(null, 1, 10, false, out var targets);
        _refs.StoreTargets(agentId, targets);
        _desktop.ClearCalls();
        var now = DateTimeOffset.UtcNow;

        sessions.PruneStale(MaxSessionIdle, nowUtc: now + MaxSessionIdle / 2);
        sessions.PruneStale(TimeSpan.Zero, nowUtc: now + 2 * MaxSessionIdle);
        Assert.True(sessions.HasSession(session));
        Assert.True(_agents.TryGet(stateless, out _));
        Assert.Empty(_desktop.Calls);

        sessions.PruneStale(MaxSessionIdle, nowUtc: now + 2 * MaxSessionIdle);

        Assert.False(sessions.HasSession(session));
        Assert.False(sessions.TryGetAgentId(session, out _));
        Assert.Empty(_agents.GetAll());
        Assert.False(_refs.TryResolve(agentId, "e1", out _));
        AssertCalls(new ReleaseAllHeldInputs());
    }

    [Fact]
    public void PruneStale_KeepsBusyAgentsAliveAndRestartsTheirSessionTimeout()
    {
        var sessions = new McpSessionManager(_agents, _refs, _desktop.Input);
        var session = sessions.CreateSession("Writer");
        Assert.True(sessions.TryGetAgentId(session, out var agentId));
        _agents.UpdateCursor(agentId, 10, 20);
        _agents.SetBusy(agentId, true, "wait_for_window");
        var later = DateTimeOffset.UtcNow + 2 * MaxSessionIdle;

        sessions.PruneStale(MaxSessionIdle, MaxCursorIdle, later);

        Assert.True(Assert.Single(_agents.GetAll()).HasCursorPosition);
        _agents.SetBusy(agentId, false);
        sessions.PruneStale(MaxSessionIdle, nowUtc: later + MaxSessionIdle);
        Assert.True(sessions.HasSession(session));
        Assert.Empty(_desktop.Calls);

        sessions.PruneStale(MaxSessionIdle, nowUtc: later + MaxSessionIdle + TimeSpan.FromTicks(1));
        Assert.False(sessions.HasSession(session));
        AssertCalls(new ReleaseAllHeldInputs());
    }

    [Fact]
    public void PruneStale_HidesIdleCursorButKeepsThePingedSession()
    {
        var sessions = new McpSessionManager(_agents, _refs, _desktop.Input);
        var session = sessions.CreateSession("Writer");
        Assert.True(sessions.TryGetAgentId(session, out var agentId));
        var shown = _agents.UpdateCursor(agentId, 10, 20);
        WaitForClockAfter(shown.LastActivityUtc);

        // What a ping does. Without it, the session would be just past its timeout as well.
        Assert.True(sessions.TryGetAgentId(session, out _));
        sessions.PruneStale(MaxSessionIdle, MaxCursorIdle, shown.LastActivityUtc + MaxSessionIdle + TimeSpan.FromTicks(1));

        Assert.True(sessions.HasSession(session));
        Assert.Equal(shown with { HasCursorPosition = false }, Assert.Single(_agents.GetAll()));
        Assert.Empty(_desktop.Calls);

        WaitForClockAfter(shown.LastActivityUtc);
        Assert.True(sessions.TryGetAgentId(session, out _, touchAgent: true));
        Assert.True(Assert.Single(_agents.GetAll()).LastActivityUtc > shown.LastActivityUtc);
    }

    [Fact]
    public void PruneStale_DefersInputReleaseWhileAnotherAgentIsBusyThenReleasesWhenIdle()
    {
        var sessions = new McpSessionManager(_agents, _refs, _desktop.Input);
        var idleSession = sessions.CreateSession("Idle");
        var busySession = sessions.CreateSession("Busy");
        Assert.True(sessions.TryGetAgentId(busySession, out var busyAgentId));
        _agents.SetBusy(busyAgentId, true, "mouse_drag");
        var later = DateTimeOffset.UtcNow + 2 * MaxSessionIdle;

        sessions.PruneStale(MaxSessionIdle, nowUtc: later);

        Assert.False(sessions.HasSession(idleSession));
        Assert.True(sessions.HasSession(busySession));
        Assert.Empty(_desktop.Calls);

        _agents.SetBusy(busyAgentId, false);
        sessions.PruneStale(MaxSessionIdle, nowUtc: later + TimeSpan.FromSeconds(1));

        Assert.True(sessions.HasSession(busySession));
        AssertCalls(new ReleaseAllHeldInputs());
    }

    [Fact]
    public async Task Reinitialize_ExistingSession_DoesNotTouchAgentActivity()
    {
        var session = await OpenSessionAsync();
        var before = Assert.Single(_agents.GetAll());
        WaitForClockAfter(before.LastActivityUtc);

        using var request = Post(new
        {
            jsonrpc = "2.0",
            id = 2,
            method = "initialize",
            @params = new { protocolVersion = McpEndpointHandler.ProtocolVersion, clientInfo = new { name = "Client" } }
        }, session);
        using var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(session, response.Headers.GetValues(SessionHeader).Single());
        Assert.Equal(before, Assert.Single(_agents.GetAll()));
    }

    [Fact]
    public async Task TakeScreenshot_ReportsAllMonitorsForScreenAndBoundsOtherwise()
    {
        var session = await OpenSessionAsync();
        await CallToolAsync(session, "take_screenshot", new { mode = "screen" });
        var screen = Assert.Single(_agents.GetAll());
        Assert.True(screen.ActiveAllMonitors);
        Assert.Equal(_desktop.Capture.Screenshot.CaptureBounds, screen.ActiveBounds);
        Assert.False(screen.HasCursorPosition);
        Assert.Equal(1, screen.ActivityVersion);

        await CallToolAsync(session, "take_screenshot", new { mode = "window", hwnd = 42 });
        var window = Assert.Single(_agents.GetAll());
        Assert.False(window.ActiveAllMonitors);
        Assert.Equal(_desktop.Capture.Screenshot.CaptureBounds, window.ActiveBounds);
        Assert.False(window.HasCursorPosition);
        Assert.Equal(2, window.ActivityVersion);

        await CallToolAsync(session, "take_screenshot", new { mode = "monitor", monitor_index = 0 });
        var monitor = Assert.Single(_agents.GetAll());
        Assert.False(monitor.ActiveAllMonitors);
        Assert.Equal(_desktop.Capture.Screenshot.CaptureBounds, monitor.ActiveBounds);
        Assert.Equal(3, monitor.ActivityVersion);

        await CallToolAsync(session, "take_screenshot", new { mode = "region", x = 10, y = 20, width = 100, height = 80 });
        var region = Assert.Single(_agents.GetAll());
        Assert.False(region.ActiveAllMonitors);
        Assert.Equal(_desktop.Capture.Screenshot.CaptureBounds, region.ActiveBounds);
        Assert.Equal(4, region.ActivityVersion);
    }

    [Theory]
    [InlineData("minimize")]
    [InlineData("close")]
    public async Task WindowAction_MinimizeAndCloseCaptureBoundsBeforeAction(string action)
    {
        var session = await OpenSessionAsync();
        await CallToolAsync(session, "window_action", new { hwnd = 42, action });

        var expectedAction = action == "minimize" ? WindowActionKind.Minimize : WindowActionKind.Close;
        AssertCalls(new GetWindowByHandle(42), new PerformWindowAction(42, expectedAction));
        Assert.Equal(_desktop.Windows.Window.Bounds, Assert.Single(_agents.GetAll()).ActiveBounds);
    }

    [Fact]
    public async Task ClickElement_EmptyResultTargetBoundsFallsBackToRefreshedBounds()
    {
        var (session, button) = await OpenWithTargetAsync("e1");
        _desktop.Uia.InvokeResult = new(true, "Invoke", "Activated", TargetBounds: new RectPx(0, 0, 0, 0));
        _desktop.ClearCalls();

        await CallToolAsync(session, "click_element", new { ref_id = "e1", mode = "uia" });

        AssertClickCursor(button.Bounds);
        Assert.True(Assert.Single(_agents.GetAll()).ActivityVersion > 0);
        AssertCalls(new RefreshBounds(button), new InvokeElement(button));
    }

    [Theory]
    [InlineData("get_ui_tree", "{}")]
    [InlineData("find_elements", """{"name":"Save"}""")]
    [InlineData("find_elements", """{"name":"Missing","hwnd":42}""")]
    [InlineData("find_elements", """{"name":"Missing"}""")]
    [InlineData("wait_for_element", """{"name":"Save","timeout_ms":100}""")]
    [InlineData("wait_for_element", """{"name":"Missing","timeout_ms":0}""")]
    [InlineData("type_text", """{"text":"hello"}""")]
    [InlineData("press_key", """{"key":"enter"}""")]
    [InlineData("key_down", """{"key":"shift"}""")]
    [InlineData("key_up", """{"key":"shift"}""")]
    [InlineData("hotkey", """{"keys":["ctrl","c"]}""")]
    [InlineData("focus_window", """{"hwnd":42}""")]
    [InlineData("window_action", """{"hwnd":42,"action":"focus"}""")]
    [InlineData("window_action", """{"hwnd":42,"action":"minimize"}""")]
    [InlineData("window_action", """{"hwnd":42,"action":"maximize"}""")]
    [InlineData("window_action", """{"hwnd":42,"action":"restore"}""")]
    [InlineData("window_action", """{"hwnd":42,"action":"close"}""")]
    [InlineData("move_resize_window", """{"hwnd":42,"x":5,"y":15,"width":400,"height":300}""")]
    [InlineData("launch_app", """{"file_name":"editor.exe"}""")]
    public async Task IncludedNonCursorTools_ReportActivityWithoutMovingCursor(string tool, string json)
    {
        var session = await OpenSessionAsync();
        var expectError = tool == "wait_for_element" && json.Contains("Missing", StringComparison.Ordinal);

        await CallToolAsync(session, tool, JsonSerializer.Deserialize<JsonElement>(json), expectError);

        var agent = Assert.Single(_agents.GetAll());
        Assert.False(agent.HasCursorPosition);
        Assert.False(agent.ActiveAllMonitors);
        Assert.True(agent.ActivityVersion > 0, $"{tool} should increment ActivityVersion.");
        var expectedBounds = tool switch
        {
            "find_elements" when json.Contains("Save", StringComparison.Ordinal) => _desktop.Uia.Button.Bounds,
            "wait_for_element" when json.Contains("Save", StringComparison.Ordinal) => _desktop.Uia.Button.Bounds,
            "move_resize_window" => new RectPx(5, 15, 400, 300),
            _ => _desktop.Windows.Window.Bounds,
        };
        Assert.Equal(expectedBounds, agent.ActiveBounds);
    }

    [Fact]
    public async Task ReadElement_ReportsElementBoundsWithoutMovingCursor()
    {
        var (session, button) = await OpenWithTargetAsync("e1");
        var beforeVersion = Assert.Single(_agents.GetAll()).ActivityVersion;

        await CallToolAsync(session, "read_element", new { ref_id = "e1" });

        var agent = Assert.Single(_agents.GetAll());
        Assert.False(agent.HasCursorPosition);
        Assert.Equal(button.Bounds, agent.ActiveBounds);
        Assert.False(agent.ActiveAllMonitors);
        Assert.Equal(beforeVersion + 1, agent.ActivityVersion);
    }

    [Theory]
    [InlineData("agent_register", """{"name":"Named"}""")]
    [InlineData("agent_status", "{}")]
    [InlineData("list_windows", "{}")]
    [InlineData("wait_for_window", """{"title_contains":"Editor","timeout_ms":100}""")]
    [InlineData("clipboard_get", "{}")]
    [InlineData("clipboard_set", """{"text":"abc"}""")]
    public async Task ExcludedTools_DoNotTriggerMonitorGlowActivity(string tool, string json)
    {
        var session = await OpenSessionAsync();
        await CallToolAsync(session, "get_ui_tree");
        var before = Assert.Single(_agents.GetAll());

        await CallToolAsync(session, tool, JsonSerializer.Deserialize<JsonElement>(json));

        var agent = Assert.Single(_agents.GetAll());
        Assert.Equal(before.ActivityVersion, agent.ActivityVersion);
        Assert.Equal(before.ActiveBounds, agent.ActiveBounds);
        Assert.Equal(before.ActiveAllMonitors, agent.ActiveAllMonitors);
        Assert.False(agent.HasCursorPosition);
    }

    /// <summary>Makes any later activity timestamp distinguishable, even on coarse clocks.</summary>
    private static void WaitForClockAfter(DateTimeOffset time) =>
        Assert.True(SpinWait.SpinUntil(() => DateTimeOffset.UtcNow > time, TimeSpan.FromSeconds(2)));

    private async Task AssertHealthAsync(bool paused, int activeAgents)
    {
        using var response = await _client.GetAsync("/health");
        var json = await ReadJsonAsync(response);
        Assert.Equal("ok", json.GetProperty("status").GetString());
        Assert.Equal(paused, json.GetProperty("paused").GetBoolean());
        Assert.Equal(activeAgents, json.GetProperty("activeAgents").GetInt32());
    }

    private void AssertCalls(params DesktopCall[] expected) => Assert.Equal<DesktopCall>(expected, _desktop.Calls);

    private void AssertClickCursor(RectPx bounds)
    {
        var agent = Assert.Single(_agents.GetAll());
        Assert.True(agent.HasCursorPosition);
        Assert.Equal((double)bounds.CenterX, agent.TargetX);
        Assert.Equal((double)bounds.CenterY, agent.TargetY);
        Assert.Equal(bounds, agent.HighlightBounds);
        var effect = Assert.IsType<AgentCursorEffect>(agent.LastEffect);
        Assert.Equal("click", effect.EffectType);
        Assert.Equal(bounds.Center, effect.Position);
        Assert.False(agent.IsBusy);
    }

    private UiElementTarget Resolve(string id)
    {
        var agent = Assert.Single(_agents.GetAll());
        Assert.True(_refs.TryResolve(agent.AgentId, id, out var target), $"Missing ref {id}");
        return target;
    }

    private async Task<(string Session, UiElementTarget Target)> OpenWithTargetAsync(string id)
    {
        var session = await OpenSessionAsync();
        await CallToolAsync(session, "get_ui_tree");
        _desktop.ClearCalls();
        return (session, Resolve(id));
    }

    private async Task<string> OpenSessionAsync(string name = "Writer")
    {
        var (session, _) = await InitializeClientAsync(name);
        using var request = Post(new { jsonrpc = "2.0", method = "notifications/initialized" }, session);
        using var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return session;
    }

    private async Task<(string Session, JsonElement Result)> InitializeClientAsync(string name,
        string protocolVersion = "2025-03-26")
    {
        var (result, session) = await RpcAsync("initialize", new
        {
            protocolVersion,
            capabilities = new { },
            clientInfo = new { name, version = "1.0" }
        });
        Assert.False(string.IsNullOrWhiteSpace(session), $"Missing {SessionHeader}");
        return (session, result);
    }

    private async Task<JsonElement> CallToolAsync(string session, string name, object? arguments = null,
        bool expectError = false)
    {
        var (result, _) = await RpcAsync("tools/call", new { name, arguments = arguments ?? new { } }, session);
        Assert.True(result.GetProperty("isError").GetBoolean() == expectError, $"{name} returned {result}");
        var content = result.GetProperty("content");
        Assert.NotEmpty(content.EnumerateArray());
        return content;
    }

    private static string ReadText(JsonElement content)
    {
        var block = Assert.Single(content.EnumerateArray());
        Assert.Equal("text", block.GetProperty("type").GetString());
        return Assert.IsType<string>(block.GetProperty("text").GetString());
    }

    private async Task<(JsonElement Result, string? Session)> RpcAsync(string method, object parameters,
        string? session = null)
    {
        var id = Interlocked.Increment(ref _requestId);
        using var request = Post(new { jsonrpc = "2.0", id, method, @params = parameters }, session);
        using var response = await _client.SendAsync(request);
        var body = await ReadJsonAsync(response);
        Assert.Equal("2.0", body.GetProperty("jsonrpc").GetString());
        Assert.Equal(id, body.GetProperty("id").GetInt32());
        Assert.False(body.TryGetProperty("error", out var error), $"{method} failed with {error}");
        var created = response.Headers.TryGetValues(SessionHeader, out var values) ? Assert.Single(values) : null;
        return (body.GetProperty("result"), created);
    }

    private static HttpRequestMessage Post(object body, string? session = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = JsonContent.Create(body) };
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        if (session != null) request.Headers.Add(SessionHeader, session);
        return request;
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }
}
