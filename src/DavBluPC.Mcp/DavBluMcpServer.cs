using System.Net;
using DavBluPC.Core.Configuration;
using DavBluPC.Core.Interfaces;
using DavBluPC.Core.Services;
using DavBluPC.Mcp.Protocol;
using DavBluPC.Mcp.Tools;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DavBluPC.Mcp;

public sealed class DavBluMcpServer : IAsyncDisposable
{
    private readonly DavBluPcOptions _options;
    private readonly AgentRegistry _agents;
    private readonly SafetyController _safety;
    private readonly DesktopInput _desktop;
    private readonly McpSessionManager _sessions;
    private readonly McpToolRegistry _tools;
    private readonly IPAddress _address;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private volatile WebApplication? _app;
    private Task? _cleanup;
    private bool _disposed;

    public DavBluMcpServer(
        DavBluPcOptions options,
        AgentRegistry agents,
        SafetyController safety,
        InputCoordinator coordinator,
        ElementRefStore refStore,
        ActionLog actionLog,
        IWindowService windows,
        IUiAutomationService uia,
        IInputService input,
        IScreenCaptureService capture)
    {
        _options = options;
        _agents = agents;
        _safety = safety;
        _sessions = new McpSessionManager(agents, refStore, input);
        _address = IPAddress.TryParse(options.Host, out var ip) && ip.Equals(IPAddress.IPv6Loopback)
            ? IPAddress.IPv6Loopback : IPAddress.Loopback;
        EndpointUrl = new UriBuilder("http", _address.ToString(), options.Port, "/mcp").ToString();

        var desktop = new DesktopInput(options, agents, safety, coordinator, refStore, windows, uia, input);
        _desktop = desktop;
        _safety.PauseStateChanged += desktop.OnPauseStateChanged;
        _tools = new McpToolRegistry(
        [
            new AgentRegisterTool(agents),
            new AgentStatusTool(agents, safety, windows),
            new ListWindowsTool(windows),
            new GetUiTreeTool(uia, refStore, agents),
            new FindElementsTool(uia, refStore, agents, windows),
            new ReadElementTool(uia, refStore, agents),
            new WaitForWindowTool(windows),
            new WaitForElementTool(uia, refStore, agents, windows),
            new TakeScreenshotTool(capture, agents),
            new MouseMoveTool(desktop),
            new MouseClickTool(desktop),
            new MouseButtonTool(desktop, down: true),
            new MouseButtonTool(desktop, down: false),
            new MouseDragTool(desktop),
            new MouseScrollTool(desktop),
            new ClickElementTool(desktop),
            new TypeTextTool(desktop),
            new SetElementValueTool(desktop),
            new KeyTool(desktop, "press_key", "Press and release a key.", input.PressKey),
            new HotkeyTool(desktop),
            new KeyTool(desktop, "key_down", "Press and hold a key.", input.KeyDown),
            new KeyTool(desktop, "key_up", "Release a key.", input.KeyUp),
            new ClipboardGetTool(desktop, safety),
            new ClipboardSetTool(desktop),
            new FocusWindowTool(desktop, windows),
            new WindowActionTool(desktop, windows),
            new MoveResizeWindowTool(desktop, windows),
            new LaunchAppTool(windows, safety, desktop)
        ], agents, actionLog);
    }

    public bool IsRunning => _app != null;

    public string EndpointUrl { get; private set; }

    /// <summary>Install the same HTTP pipeline in Kestrel or an in-memory TestHost.</summary>
    public void ConfigureApp(IApplicationBuilder app)
    {
        var lifetime = app.ApplicationServices.GetService<IHostApplicationLifetime>();
        var handler = new McpEndpointHandler(_sessions, _tools, _agents, _safety,
            () => EndpointUrl, lifetime?.ApplicationStopping ?? default);
        app.UseMiddleware<McpSecurityMiddleware>(_options);
        app.Run(handler.HandleAsync);
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        await _lifecycle.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_app != null) return;

            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders().AddSimpleConsole().SetMinimumLevel(LogLevel.Warning);
            builder.WebHost.ConfigureKestrel(kestrel =>
            {
                // Ignore externally configured endpoints. Only the selected loopback listener is allowed.
                kestrel.Configure(new ConfigurationBuilder().Build());
                kestrel.Listen(_address, _options.Port);
            });

            var app = builder.Build();
            try
            {
                ConfigureApp(app);
                await app.StartAsync(ct).ConfigureAwait(false);
                EndpointUrl = app.Urls.Single().TrimEnd('/') + "/mcp";
                _cleanup = PruneAsync(app.Lifetime.ApplicationStopping);
                _app = app;
            }
            catch
            {
                await app.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task PruneAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                // The extra second lets the overlay finish its fade-out before the registry drops the cursor.
                var cursorIdle = _options.CursorIdleTimeoutSeconds > 0
                    ? TimeSpan.FromSeconds(_options.CursorIdleTimeoutSeconds) + TimeSpan.FromSeconds(1)
                    : (TimeSpan?)null;
                _sessions.PruneStale(TimeSpan.FromSeconds(_options.AgentIdleTimeoutSeconds), cursorIdle);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Host shutdown.
        }
    }

    public Task StopAsync(CancellationToken ct = default) => StopCoreAsync(false, ct);

    public ValueTask DisposeAsync() => new(StopCoreAsync(true, CancellationToken.None));

    private async Task StopCoreAsync(bool dispose, CancellationToken ct)
    {
        await _lifecycle.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _disposed |= dispose;
            if (_app is not { } app) return;
            _app = null;
            try
            {
                await app.StopAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                await app.DisposeAsync().ConfigureAwait(false);
                if (_cleanup != null) await _cleanup.ConfigureAwait(false);
                _cleanup = null;
            }
        }
        finally
        {
            if (dispose) _safety.PauseStateChanged -= _desktop.OnPauseStateChanged;
            _lifecycle.Release();
        }
    }
}
