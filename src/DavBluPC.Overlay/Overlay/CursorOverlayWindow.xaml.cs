using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using DavBluPC.Core.Configuration;
using DavBluPC.Core.Interfaces;
using DavBluPC.Core.Models;
using DavBluPC.Core.Services;
using Microsoft.Win32;

namespace DavBluPC.Overlay.Overlay;

/// <summary>
/// Transparent, click-through, never-activated window that covers the whole virtual desktop and hosts the
/// <see cref="CursorOverlayCanvas"/>.
/// </summary>
internal sealed partial class CursorOverlayWindow : Window
{
    private readonly AgentRegistry _agents;
    private readonly SafetyController _safety;
    private readonly IWindowService _windows;
    private readonly MonitorGlowSetting _glowSetting;
    private readonly CursorOverlayCanvas _canvas;

    private nint _hwnd;
    private RectPx _bounds;
    private int _syncQueued;
    private bool _allowClose;

    public CursorOverlayWindow(
        AgentRegistry agents,
        SafetyController safety,
        IWindowService windows,
        DavBluPcOptions options,
        MonitorGlowSetting glowSetting)
    {
        _agents = agents;
        _safety = safety;
        _windows = windows;
        _glowSetting = glowSetting;
        _canvas = new CursorOverlayCanvas(agents, safety, options, glowSetting);

        InitializeComponent();
        Content = _canvas;
    }

    /// <summary>The hotkey advertised in the paused banner, or null if there is none.</summary>
    public string? HotkeyText
    {
        get => _canvas.HotkeyText;
        set => _canvas.HotkeyText = value;
    }

    /// <summary>Lets the window be closed. Until then it ignores requests, as nothing would ever show it again.</summary>
    public void AllowClose() => _allowClose = true;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        var source = (HwndSource)PresentationSource.FromVisual(this)!;
        _hwnd = source.Handle;
        source.AddHook(WndProc);

        var exStyle = NativeMethods.GetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE);
        NativeMethods.SetWindowLongPtr(
            _hwnd,
            NativeMethods.GWL_EXSTYLE,
            exStyle
                | NativeMethods.WS_EX_LAYERED
                | NativeMethods.WS_EX_TRANSPARENT
                | NativeMethods.WS_EX_TOPMOST
                | NativeMethods.WS_EX_NOACTIVATE
                | NativeMethods.WS_EX_TOOLWINDOW);

        // Agents must not mistake the cursors and the paused banner for a part of the applications they look at.
        if (!NativeMethods.SetWindowDisplayAffinity(_hwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE))
        {
            AppLog.Warning(
                "The cursor overlay could not be excluded from screenshots.",
                new Win32Exception(Marshal.GetLastPInvokeError()));
        }

        _agents.Changed += QueueSync;
        _safety.PauseStateChanged += OnPauseStateChanged;
        _glowSetting.Changed += QueueSync;
        _canvas.AnimationStarted += BringToTop;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

        CoverVirtualScreen();
        QueueSync();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        Dispatcher.BeginInvoke(CoverVirtualScreen);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!_allowClose)
        {
            e.Cancel = true;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _agents.Changed -= QueueSync;
        _safety.PauseStateChanged -= OnPauseStateChanged;
        _glowSetting.Changed -= QueueSync;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        _canvas.Stop();
        _hwnd = 0;
        base.OnClosed(e);
    }

    /// <summary>Aligns the window with the physical bounds of the virtual screen.</summary>
    private void CoverVirtualScreen()
    {
        if (_hwnd == 0)
        {
            return;
        }

        _bounds = _windows.GetVirtualScreenBounds();
        if (_bounds.IsEmpty)
        {
            return;
        }

        // Positioning in physical pixels avoids the ambiguity of DIPs across monitors with different DPI; WPF updates
        // Left, Top, Width and Height from the resulting window messages.
        NativeMethods.SetWindowPos(
            _hwnd,
            NativeMethods.HWND_TOPMOST,
            _bounds.X,
            _bounds.Y,
            _bounds.Width,
            _bounds.Height,
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_FRAMECHANGED);

        var fromDevice = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice;
        _canvas.SetLayout(_bounds, _windows.GetMonitors(), fromDevice?.M11 ?? 1);
        QueueSync();
    }

    /// <summary>Other topmost windows may have been placed above the overlay in the meantime.</summary>
    private void BringToTop()
    {
        if (_hwnd != 0)
        {
            NativeMethods.SetWindowPos(
                _hwnd,
                NativeMethods.HWND_TOPMOST,
                0,
                0,
                0,
                0,
                NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE);
        }
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        // WPF resizes the window to the suggested rectangle. Substituting our own keeps the desktop covered and prevents
        // a ping-pong of DPI changes between monitors.
        if (msg == NativeMethods.WM_DPICHANGED && !_bounds.IsEmpty)
        {
            var rect = new NativeMethods.RECT(_bounds.X, _bounds.Y, _bounds.Right, _bounds.Bottom);
            Marshal.StructureToPtr(rect, lParam, fDeleteOld: false);
        }

        return 0;
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(CoverVirtualScreen);

    private void OnPauseStateChanged(bool isPaused)
    {
        QueueSync();
        if (isPaused)
        {
            Dispatcher.BeginInvoke(BringToTop);
        }
    }

    /// <summary>Schedules a sync on the UI thread. Bursts of changes from any thread collapse into one.</summary>
    private void QueueSync()
    {
        if (Interlocked.Exchange(ref _syncQueued, 1) == 0)
        {
            Dispatcher.BeginInvoke(() =>
            {
                Interlocked.Exchange(ref _syncQueued, 0);
                _canvas.Sync();
            });
        }
    }

    private static class NativeMethods
    {
        public const int GWL_EXSTYLE = -20;
        public const nint WS_EX_TOPMOST = 0x00000008;
        public const nint WS_EX_TRANSPARENT = 0x00000020;
        public const nint WS_EX_TOOLWINDOW = 0x00000080;
        public const nint WS_EX_LAYERED = 0x00080000;
        public const nint WS_EX_NOACTIVATE = 0x08000000;

        public const nint HWND_TOPMOST = -1;
        public const uint SWP_NOSIZE = 0x0001;
        public const uint SWP_NOMOVE = 0x0002;
        public const uint SWP_NOACTIVATE = 0x0010;
        public const uint SWP_FRAMECHANGED = 0x0020;

        public const int WM_DPICHANGED = 0x02E0;

        public const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetWindowDisplayAffinity(nint hwnd, uint affinity);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
        public static extern nint GetWindowLongPtr(nint hwnd, int index);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
        public static extern nint SetWindowLongPtr(nint hwnd, int index, nint newValue);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int cx, int cy, uint flags);

        [StructLayout(LayoutKind.Sequential)]
        public readonly struct RECT(int left, int top, int right, int bottom)
        {
            public readonly int Left = left;
            public readonly int Top = top;
            public readonly int Right = right;
            public readonly int Bottom = bottom;
        }
    }
}
