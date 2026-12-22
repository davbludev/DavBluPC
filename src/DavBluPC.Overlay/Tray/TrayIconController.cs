using System.Drawing;
using System.Windows.Forms;
using System.Windows.Threading;
using DavBluPC.Core.Services;
using DavBluPC.Mcp;
using DavBluPC.Overlay.UI;

namespace DavBluPC.Overlay.Tray;

/// <summary>The notification area icon with its context menu. Create and dispose it on the UI thread.</summary>
internal sealed class TrayIconController : IDisposable
{
    private const int BalloonTimeoutMs = 3000;

    private readonly DavBluMcpServer _server;
    private readonly AgentRegistry _agents;
    private readonly SafetyController _safety;
    private readonly AutoStartSetting _autoStart;
    private readonly MonitorGlowSetting _monitorGlow;
    private readonly string? _hotkeyText;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;

    private readonly Icon _readyIcon = TrayIconFactory.Create(Color.FromArgb(0x10, 0xB9, 0x81));
    private readonly Icon _activeIcon = TrayIconFactory.Create(Color.FromArgb(0x25, 0x83, 0xFF));
    private readonly Icon _pausedIcon = TrayIconFactory.Create(Color.FromArgb(0xDC, 0x26, 0x26));
    private readonly Icon _offlineIcon = TrayIconFactory.Create(Color.FromArgb(0x6B, 0x72, 0x80));

    private readonly ContextMenuStrip _menu = new();
    private readonly ToolStripMenuItem _statusItem = new() { Enabled = false };
    private readonly ToolStripMenuItem _pauseItem = new();
    private readonly ToolStripMenuItem _autoStartItem = new("Start with Windows");
    private readonly ToolStripMenuItem _monitorGlowItem = new("Monitor Edge Glow");
    private readonly NotifyIcon _notifyIcon;

    private bool _isErrorBalloon;
    private int _refreshQueued;
    private bool _isDisposed;

    public TrayIconController(
        DavBluMcpServer server,
        AgentRegistry agents,
        SafetyController safety,
        AutoStartSetting autoStart,
        MonitorGlowSetting monitorGlow,
        string? hotkeyText)
    {
        _server = server;
        _agents = agents;
        _safety = safety;
        _autoStart = autoStart;
        _monitorGlow = monitorGlow;
        _hotkeyText = hotkeyText;

        _pauseItem.Click += (_, _) => _safety.TogglePause("Tray");
        _autoStartItem.Click += (_, _) => ToggleAutoStart();
        _monitorGlowItem.Click += (_, _) => ToggleMonitorGlow();

        _menu.Items.AddRange(
        [
            _statusItem,
            new ToolStripMenuItem("Open Dashboard / Logs", null, (_, _) => OpenDashboardRequested?.Invoke()),
            _pauseItem,
            new ToolStripMenuItem("Copy MCP URL", null, (_, _) => CopyUrl()),
            _autoStartItem,
            _monitorGlowItem,
            new ToolStripSeparator(),
            new ToolStripMenuItem("Exit", null, (_, _) => ExitRequested?.Invoke()),
        ]);

        // Settings can also be changed from the dashboard or in the Windows settings.
        _menu.Opening += (_, _) =>
        {
            _autoStartItem.Checked = _autoStart.IsEnabled;
            _monitorGlowItem.Checked = _monitorGlow.IsEnabled;
        };

        _notifyIcon = new NotifyIcon { ContextMenuStrip = _menu };
        _notifyIcon.MouseDoubleClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                OpenDashboardRequested?.Invoke();
            }
        };

        // The dashboard shows the details of an error.
        _notifyIcon.BalloonTipClicked += (_, _) =>
        {
            if (_isErrorBalloon)
            {
                OpenDashboardRequested?.Invoke();
            }
        };

        Refresh();
        _notifyIcon.Visible = true;

        _agents.Changed += QueueRefresh;
        _safety.PauseStateChanged += OnPauseStateChanged;
    }

    public event Action? OpenDashboardRequested;

    public event Action? ExitRequested;

    public void ShowInfo(string message) => ShowBalloon(message, ToolTipIcon.Info);

    public void ShowWarning(string message) => ShowBalloon(message, ToolTipIcon.Warning);

    public void ShowError(string message) => ShowBalloon(message, ToolTipIcon.Error);

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        _agents.Changed -= QueueRefresh;
        _safety.PauseStateChanged -= OnPauseStateChanged;

        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _menu.Dispose();
        _readyIcon.Dispose();
        _activeIcon.Dispose();
        _pausedIcon.Dispose();
        _offlineIcon.Dispose();
    }

    /// <summary>
    /// Updates the icon and texts. Must be called on the UI thread after the server was started, as it does not report
    /// changes of its state.
    /// </summary>
    public void Refresh()
    {
        if (_isDisposed)
        {
            return;
        }

        var isOnline = _server.IsRunning;
        var isPaused = _safety.IsPaused;
        var count = _agents.GetAll().Count;
        var countText = count == 1 ? "1 agent" : $"{count} agents";
        var hotkeySuffix = _hotkeyText is null ? "" : $" ({_hotkeyText})";

        _statusItem.Text =
            $"DavBluPC — {new Uri(_server.EndpointUrl).Authority} ({(isOnline ? countText : "server offline")})";
        _pauseItem.Text = (isPaused ? "Resume Agents" : "Pause Agents") + hotkeySuffix;

        var icon = !isOnline ? _offlineIcon
            : isPaused ? _pausedIcon
            : count > 0 ? _activeIcon
            : _readyIcon;
        if (!ReferenceEquals(_notifyIcon.Icon, icon))
        {
            _notifyIcon.Icon = icon;
        }

        var tooltip = !isOnline ? "DavBluPC — MCP server offline"
            : isPaused ? $"DavBluPC — paused ({countText})"
            : $"DavBluPC — {countText}";
        if (_notifyIcon.Text != tooltip)
        {
            _notifyIcon.Text = tooltip;
        }
    }

    /// <summary>Schedules a refresh on the UI thread. Bursts of changes from any thread collapse into one.</summary>
    private void QueueRefresh()
    {
        if (Interlocked.Exchange(ref _refreshQueued, 1) == 0)
        {
            _dispatcher.BeginInvoke(() =>
            {
                Interlocked.Exchange(ref _refreshQueued, 0);
                Refresh();
            });
        }
    }

    private void OnPauseStateChanged(bool isPaused)
    {
        QueueRefresh();
        _dispatcher.BeginInvoke(
            () => ShowInfo(isPaused ? "Agents paused. All agent input is blocked." : "Agents resumed."));
    }

    private void CopyUrl()
    {
        if (!ClipboardHelper.TrySetText(_server.EndpointUrl))
        {
            ShowWarning("The clipboard is in use by another application. Please try again.");
        }
    }

    private void ToggleAutoStart()
    {
        if (_autoStart.TrySetEnabled(!_autoStart.IsEnabled) is { } error)
        {
            ShowError($"Could not change the autostart setting: {error}");
        }
    }

    private void ToggleMonitorGlow()
    {
        if (_monitorGlow.TrySetEnabled(!_monitorGlow.IsEnabled) is { } error)
        {
            ShowError($"Could not change the monitor edge glow setting: {error}");
        }
    }

    private void ShowBalloon(string message, ToolTipIcon icon)
    {
        if (!_isDisposed)
        {
            _isErrorBalloon = icon == ToolTipIcon.Error;
            _notifyIcon.ShowBalloonTip(BalloonTimeoutMs, "DavBluPC", message, icon);
        }
    }
}
