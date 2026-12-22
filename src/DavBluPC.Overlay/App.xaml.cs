using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Windows;
using System.Windows.Threading;
using DavBluPC.Core.Configuration;
using DavBluPC.Core.Services;
using DavBluPC.Mcp;
using DavBluPC.Overlay.Overlay;
using DavBluPC.Overlay.Tray;
using DavBluPC.Overlay.UI;
using DavBluPC.Windows.Automation;
using DavBluPC.Windows.Capture;
using DavBluPC.Windows.Input;
using DavBluPC.Windows.SystemIntegration;
using DavBluPC.Windows.Windowing;

namespace DavBluPC.Overlay;

/// <summary>Composition root: wires all services together and controls their lifetime.</summary>
internal sealed partial class App : Application
{
    private const string MutexName = "Local\\DavBluPC_SingleInstance_Mutex";
    private const string ShowDashboardEventName = "Local\\DavBluPC_ShowDashboard_Event";

    private static readonly TimeSpan ServerStopTimeout = TimeSpan.FromSeconds(5);

    private Mutex? _singleInstance;
    private EventWaitHandle? _showDashboardEvent;
    private RegisteredWaitHandle? _showDashboardWait;
    private Exception? _loggedException;
    private SafetyController? _safety;
    private WindowsInputService? _input;
    private HumanActivityMonitor? _humanActivity;
    private DavBluMcpServer? _server;
    private CursorOverlayWindow? _overlayWindow;
    private StatusWindow? _statusWindow;
    private GlobalHotkeyWindow? _hotkey;
    private TrayIconController? _tray;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        try
        {
            if (!TryBecomeSingleInstance())
            {
                Shutdown();
                return;
            }

            await StartAsync(StartupArguments.Parse(e.Args));
        }
        catch (Exception ex)
        {
            AppLog.Error("DavBluPC could not be started.", ex);
            MessageBox.Show(
                $"DavBluPC could not be started.\n\n{ex.Message}", "DavBluPC", MessageBoxButton.OK, MessageBoxImage.Error);
            RequestExit(exitCode: 1);
        }
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        if (!e.Cancel)
        {
            AllowWindowsToClose();
        }
    }

    /// <summary>Runs after <see cref="Application.Shutdown()"/> has closed all windows.</summary>
    protected override void OnExit(ExitEventArgs e)
    {
        _showDashboardWait?.Unregister(null);
        _tray?.Dispose();
        _hotkey?.Dispose();

        // Without the hotkey the user could no longer stop the agents while the server drains its last requests. The
        // low-level input hooks go before the server because this thread is about to block.
        _safety?.Pause("DavBluPC is shutting down");
        _input?.ReleaseAllHeldInputs();
        _humanActivity?.Dispose();
        StopServer();

        // A request that was already past the pause check may have pressed something in the meantime.
        _input?.ReleaseAllHeldInputs();

        _showDashboardEvent?.Dispose();
        if (_singleInstance is not null)
        {
            _singleInstance.ReleaseMutex();
            _singleInstance.Dispose();
        }

        base.OnExit(e);
    }

    /// <summary>Returns false if another instance is running already, after asking it to show its dashboard.</summary>
    private bool TryBecomeSingleInstance()
    {
        // Created before the mutex, so that the event always exists once another instance can find the mutex. A signal
        // that arrives during startup stays pending until this instance starts listening.
        _showDashboardEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowDashboardEventName);

        var mutex = new Mutex(true, MutexName, out var createdNew);
        if (createdNew)
        {
            _singleInstance = mutex;
            return true;
        }

        mutex.Dispose();

        // Windows only lets the running instance come to the front if this one, which the user just started, agrees.
        const uint ASFW_ANY = unchecked((uint)-1);
        AllowSetForegroundWindow(ASFW_ANY);
        _showDashboardEvent.Set();
        return false;
    }

    private async Task StartAsync(StartupArguments arguments)
    {
        var options = DavBluPcOptions.Load();
        if (arguments.Port is { } port)
        {
            options.Port = port;
        }

        var agents = new AgentRegistry();
        var safety = _safety = new SafetyController();
        var coordinator = new InputCoordinator(safety, options);
        var refStore = new ElementRefStore();
        var actionLog = new ActionLog(options.MaxAuditEvents);

        var windows = new WindowsWindowService();
        var automation = new WindowsUiAutomationService(windows);
        var input = _input = new WindowsInputService();
        var capture = new WindowsScreenCaptureService(windows);
        var autoStartManager = new AutoStartManager();
        var autoStart = new AutoStartSetting(autoStartManager, options);
        var monitorGlow = new MonitorGlowSetting(options);
        if (options.AutoStart)
        {
            RepairAutoStart(autoStartManager);
        }

        // Nothing may stay pressed while the agent that would release it is blocked.
        safety.PauseStateChanged += paused =>
        {
            if (paused)
            {
                input.ReleaseAllHeldInputs();
            }
        };

        try
        {
            _humanActivity = new HumanActivityMonitor(safety);
        }
        catch (Exception ex)
        {
            AppLog.Warning("The input hooks could not be installed. Agents will not yield to human input.", ex);
        }

        _server = new DavBluMcpServer(
            options, agents, safety, coordinator, refStore, actionLog, windows, automation, input, capture);

        // The pause controls must be in place before the first agent can connect.
        _hotkey = new GlobalHotkeyWindow();
        _hotkey.HotkeyPressed += () => safety.TogglePause("Hotkey");

        _overlayWindow = new CursorOverlayWindow(agents, safety, windows, options, monitorGlow) { HotkeyText = _hotkey.HotkeyText };
        _overlayWindow.Show();

        _statusWindow = new StatusWindow(options, agents, safety, actionLog, _server, autoStart, monitorGlow);

        _tray = new TrayIconController(_server, agents, safety, autoStart, monitorGlow, _hotkey.HotkeyText);
        _tray.OpenDashboardRequested += _statusWindow.ShowAndActivate;
        _tray.ExitRequested += () => RequestExit();

        _showDashboardWait = ThreadPool.RegisterWaitForSingleObject(
            _showDashboardEvent!,
            (_, _) => Dispatcher.BeginInvoke(_statusWindow.ShowAndActivate),
            state: null,
            Timeout.Infinite,
            executeOnlyOnce: false);

        if (arguments.ShowDashboard)
        {
            _statusWindow.ShowAndActivate();
        }

        if (_hotkey.HotkeyText is null)
        {
            _tray.ShowWarning("The pause hotkey is in use by another application. Use this icon to pause agents.");
        }

        await StartServerAsync(_server, _statusWindow, _tray);
    }

    private static async Task StartServerAsync(DavBluMcpServer server, StatusWindow statusWindow, TrayIconController tray)
    {
        try
        {
            await server.StartAsync();
            tray.Refresh();
        }
        catch (Exception ex)
        {
            // Typically the port is taken. Stay alive so that the user can read the reason in the dashboard.
            var message = $"The MCP server could not be started at {server.EndpointUrl}: {ex.Message}";
            AppLog.Error(message, ex);
            statusWindow.ServerError = message;
            tray.Refresh();
            tray.ShowError(message);
        }
    }

    /// <summary>The application may have been moved since autostart was enabled, e.g. by installing it.</summary>
    private static void RepairAutoStart(AutoStartManager autoStart)
    {
        try
        {
            if (Environment.ProcessPath is { } executablePath)
            {
                autoStart.RepairPath(executablePath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            AppLog.Warning("The autostart entry could not be updated.", ex);
        }
    }

    private void StopServer()
    {
        if (_server is not { } server)
        {
            return;
        }

        // Runs on the thread pool because the UI thread is blocked and cannot run continuations.
        var stopping = Task.Run(async () =>
        {
            using var timeout = new CancellationTokenSource(ServerStopTimeout);
            await server.StopAsync(timeout.Token).ConfigureAwait(false);
            await server.DisposeAsync().ConfigureAwait(false);
        });

        try
        {
            stopping.Wait(ServerStopTimeout);
        }
        catch (AggregateException)
        {
            // The process ends in a moment and takes the server down with it.
        }
    }

    private void RequestExit(int exitCode = 0)
    {
        AllowWindowsToClose();
        Shutdown(exitCode);
    }

    private void AllowWindowsToClose()
    {
        _overlayWindow?.AllowClose();
        if (_statusWindow is not null)
        {
            _statusWindow.AllowClose = true;
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // Left unhandled, so it arrives at OnUnhandledException as well and ends the process.
        _loggedException = e.Exception;
        AppLog.Error("Unhandled exception on the UI thread.", e.Exception);
    }

    private void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (!ReferenceEquals(e.ExceptionObject, _loggedException))
        {
            AppLog.Error("Unhandled exception.", e.ExceptionObject as Exception);
        }

        // Keys and buttons stay pressed system-wide when the process dies.
        _input?.ReleaseAllHeldInputs();
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);

    /// <summary>
    /// Without <c>--show</c> the application starts silently in the tray, since the autostart entry has no arguments.
    /// </summary>
    private sealed record StartupArguments(bool ShowDashboard, int? Port)
    {
        /// <exception cref="ArgumentException">The port is missing or invalid.</exception>
        public static StartupArguments Parse(string[] args)
        {
            var result = new StartupArguments(ShowDashboard: false, Port: null);
            for (var i = 0; i < args.Length; i++)
            {
                result = args[i].ToLowerInvariant() switch
                {
                    "--minimized" => result with { ShowDashboard = false },
                    "--show" => result with { ShowDashboard = true },
                    "--port" => result with { Port = ParsePort(++i < args.Length ? args[i] : null) },
                    _ => result,
                };
            }

            return result;
        }

        private static int ParsePort(string? text) =>
            int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is > 0 and <= 65535
                ? port
                : throw new ArgumentException($"'--port' requires a number between 1 and 65535, but got '{text}'.");
    }
}
