using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DavBluPC.Core.Configuration;
using DavBluPC.Core.Models;
using DavBluPC.Core.Services;
using DavBluPC.Mcp;
using DavBluPC.Overlay.Overlay;

namespace DavBluPC.Overlay.UI;

/// <summary>The dashboard. Closing it only hides it, unless <see cref="AllowClose"/> is set.</summary>
internal sealed partial class StatusWindow : Window
{
    private static readonly JsonSerializerOptions ConfigJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // Distance to keep from the edges of the work area.
    private const double ScreenMargin = 16;

    private static readonly Brush RunningBrush = FrozenBrush("#059669");
    private static readonly Brush PausedBrush = FrozenBrush("#DC2626");
    private static readonly Brush OfflineBrush = FrozenBrush("#6B7280");
    private static readonly Brush PauseActionBrush = FrozenBrush("#B45309");

    private readonly DavBluPcOptions _options;
    private readonly AgentRegistry _agents;
    private readonly SafetyController _safety;
    private readonly ActionLog _actionLog;
    private readonly DavBluMcpServer _server;
    private readonly AutoStartSetting _autoStart;
    private readonly MonitorGlowSetting _monitorGlow;

    private readonly ObservableCollection<LogRow> _logRows = [];
    private readonly DispatcherTimer _refreshTimer;
    private IReadOnlyList<AgentRow> _agentRows = [];
    private string? _serverError;
    private string? _autoStartError;
    private string? _monitorGlowError;

    public StatusWindow(
        DavBluPcOptions options,
        AgentRegistry agents,
        SafetyController safety,
        ActionLog actionLog,
        DavBluMcpServer server,
        AutoStartSetting autoStart,
        MonitorGlowSetting monitorGlow)
    {
        _options = options;
        _agents = agents;
        _safety = safety;
        _actionLog = actionLog;
        _server = server;
        _autoStart = autoStart;
        _monitorGlow = monitorGlow;

        InitializeComponent();
        LogList.ItemsSource = _logRows;
        EndpointText.Text = server.EndpointUrl;

        // Polling a few times per second while visible bounds the UI work regardless of how busy the agents are, and the
        // "last seen" column needs a timer anyway.
        _refreshTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(250),
        };
        _refreshTimer.Tick += (_, _) => Refresh();
        IsVisibleChanged += OnIsVisibleChanged;
        _autoStart.Changed += OnAutoStartChanged;
        _monitorGlow.Changed += OnMonitorGlowChanged;
    }

    /// <summary>Set when the application exits, so that the window really closes.</summary>
    public bool AllowClose { get; set; }

    /// <summary>Why the MCP server could not be started, or null.</summary>
    public string? ServerError
    {
        get => _serverError;
        set
        {
            _serverError = value;
            RefreshStatus();
        }
    }

    /// <summary>Shows the window and brings it to the front.</summary>
    public void ShowAndActivate()
    {
        if (!IsVisible)
        {
            FitToWorkArea();
        }

        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        // Purely cosmetic dark title bar; failure is irrelevant.
        const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        var enabled = 1;
        _ = DwmSetWindowAttribute(
            new WindowInteropHelper(this).Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref enabled, sizeof(int));
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!AllowClose)
        {
            e.Cancel = true;
            Hide();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _autoStart.Changed -= OnAutoStartChanged;
        _monitorGlow.Changed -= OnMonitorGlowChanged;
        _refreshTimer.Stop();
        base.OnClosed(e);
    }

    /// <summary>
    /// Shrinks the window if necessary. On small or highly scaled screens it would otherwise be centered with its title
    /// bar above the top edge.
    /// </summary>
    private void FitToWorkArea()
    {
        var workArea = SystemParameters.WorkArea;
        var maxWidth = Math.Max(1, workArea.Width - 2 * ScreenMargin);
        var maxHeight = Math.Max(1, workArea.Height - 2 * ScreenMargin);

        // The minimum size takes precedence over the size, so it has to fit as well.
        MinWidth = Math.Min(MinWidth, maxWidth);
        MinHeight = Math.Min(MinHeight, maxHeight);
        Width = Math.Min(Width, maxWidth);
        Height = Math.Min(Height, maxHeight);
    }

    /// <summary>Follows changes made in the tray menu while the dashboard is open.</summary>
    private void OnAutoStartChanged()
    {
        _autoStartError = null;
        AutoStartCheckBox.IsChecked = _autoStart.IsEnabled;
        RefreshStatus();
    }

    private void OnMonitorGlowChanged()
    {
        _monitorGlowError = null;
        MonitorGlowCheckBox.IsChecked = _monitorGlow.IsEnabled;
        RefreshStatus();
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible)
        {
            AutoStartCheckBox.IsChecked = _autoStart.IsEnabled;
            MonitorGlowCheckBox.IsChecked = _monitorGlow.IsEnabled;
            Refresh();
            _refreshTimer.Start();
        }
        else
        {
            _refreshTimer.Stop();
        }
    }

    private void Refresh()
    {
        RefreshStatus();
        RefreshAgents();
        RefreshLog();
    }

    private void RefreshStatus()
    {
        var isPaused = _safety.IsPaused;
        (StatusText.Text, StatusPill.Background) = isPaused ? ("Paused", PausedBrush)
            : _server.IsRunning ? ("Running", RunningBrush)
            : ("Server offline", OfflineBrush);

        PauseButton.Content = isPaused ? "Resume Agents" : "Pause Agents";
        PauseButton.Background = isPaused ? RunningBrush : PauseActionBrush;

        string?[] errors = [_autoStartError, _monitorGlowError, _serverError];
        var message = string.Join(Environment.NewLine, errors.Where(e => e is not null));
        MessageText.Text = message;
        MessageText.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RefreshAgents()
    {
        var now = DateTimeOffset.UtcNow;
        AgentRow[] rows = [.. _agents.GetAll().Select(agent => AgentRow.Create(agent, now))];

        // Rows are value-equal records; skipping no-op updates keeps tooltips alive.
        if (!rows.SequenceEqual(_agentRows))
        {
            _agentRows = rows;
            AgentList.ItemsSource = rows;
        }

        AgentCountText.Text = rows.Length.ToString(CultureInfo.CurrentCulture);
        NoAgentsText.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshLog()
    {
        var recent = _actionLog.GetRecent(Math.Max(1, _options.MaxAuditEvents));
        if (recent.Count == 0)
        {
            _logRows.Clear();
            return;
        }

        // Both lists are ordered newest first, so only the events above the newest known one have to be inserted.
        var newestKnown = _logRows.FirstOrDefault()?.Event;
        foreach (var evt in recent.TakeWhile(evt => !ReferenceEquals(evt, newestKnown)).Reverse())
        {
            _logRows.Insert(0, new LogRow(evt));
        }

        while (_logRows.Count > recent.Count)
        {
            _logRows.RemoveAt(_logRows.Count - 1);
        }
    }

    private void OnPauseClick(object sender, RoutedEventArgs e)
    {
        _safety.TogglePause("Dashboard");
        RefreshStatus();
    }

    private void OnAutoStartClick(object sender, RoutedEventArgs e)
    {
        // The checkbox itself is updated by OnAutoStartChanged.
        var error = _autoStart.TrySetEnabled(AutoStartCheckBox.IsChecked == true);
        _autoStartError = error is null ? null : $"Could not change the autostart setting: {error}";
        RefreshStatus();
    }

    private void OnMonitorGlowClick(object sender, RoutedEventArgs e)
    {
        // The checkbox itself is updated by OnMonitorGlowChanged.
        var error = _monitorGlow.TrySetEnabled(MonitorGlowCheckBox.IsChecked == true);
        _monitorGlowError = error is null ? null : $"Could not change the monitor edge glow setting: {error}";
        RefreshStatus();
    }

    private void OnCopyUrlClick(object sender, RoutedEventArgs e) =>
        CopyWithFeedback(CopyUrlButton, _server.EndpointUrl);

    private void OnCopyConfigClick(object sender, RoutedEventArgs e) =>
        CopyWithFeedback(CopyConfigButton, CreateClientConfigJson(_server.EndpointUrl, _options.AuthToken));

    private void OnClearLogClick(object sender, RoutedEventArgs e)
    {
        _actionLog.Clear();
        RefreshLog();
    }

    private static string CreateClientConfigJson(string endpointUrl, string? authToken)
    {
        var server = new JsonObject { ["type"] = "http", ["url"] = endpointUrl };
        if (!string.IsNullOrEmpty(authToken))
        {
            server["headers"] = new JsonObject { ["Authorization"] = $"Bearer {authToken}" };
        }

        var config = new JsonObject { ["mcpServers"] = new JsonObject { ["davblupc"] = server } };
        return config.ToJsonString(ConfigJsonOptions);
    }

    private static async void CopyWithFeedback(Button button, string text)
    {
        // Remembered on first use, because the button may still show the feedback of a previous click.
        button.Tag ??= button.Content;
        button.Content = ClipboardHelper.TrySetText(text) ? "Copied!" : "Clipboard busy";
        await Task.Delay(1500);
        button.Content = button.Tag;
    }

    private static SolidColorBrush FrozenBrush(string hex) =>
        CursorVisualState.CreateFrozenBrush(CursorVisualState.ParseColor(hex));

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);

    private sealed record AgentRow(
        string Name, string AgentId, string ColorHex, string Position, string Action, string LastSeen)
    {
        // Computed, because brushes have reference equality and would make every row look changed.
        public Brush ColorBrush => FrozenBrush(ColorHex);

        public static AgentRow Create(AgentState agent, DateTimeOffset now)
        {
            var idle = now - agent.LastActivityUtc;
            return new AgentRow(
                agent.Name,
                agent.AgentId,
                agent.ColorHex,
                agent.HasCursorPosition
                    ? string.Create(CultureInfo.InvariantCulture, $"{agent.TargetX:0}, {agent.TargetY:0}")
                    : "—",
                agent.CurrentAction ?? (agent.IsBusy ? "working…" : "idle"),
                idle.TotalSeconds < 2 ? "just now"
                    : idle.TotalMinutes < 1 ? $"{(int)idle.TotalSeconds}s ago"
                    : $"{(int)idle.TotalMinutes}m ago");
        }
    }

    private sealed record LogRow(AuditEvent Event)
    {
        public string Time { get; } = Event.TimestampUtc.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        public string Agent => Event.AgentName;
        public string Tool => Event.ToolName;
        public bool Success => Event.Success;
        public string Details => string.IsNullOrEmpty(Event.Error) ? Event.Summary : $"{Event.Summary} — {Event.Error}";
    }
}
