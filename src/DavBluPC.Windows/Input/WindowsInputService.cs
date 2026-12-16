using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using DavBluPC.Core.Interfaces;
using DavBluPC.Core.Models;
using DavBluPC.Windows.Native;

namespace DavBluPC.Windows.Input;

/// <summary>
/// <see cref="IInputService"/> based on <c>SendInput</c>. Every event is tagged with
/// <see cref="Win32Api.DavBluPcInjectedExtraInfo"/>. Calls are not synchronized with each other, except that
/// <see cref="ReleaseAllHeldInputs"/> may be called at any time.
/// </summary>
public sealed unsafe class WindowsInputService : IInputService
{
    // Applications often query the cursor position while handling an event, so give them a moment to process it
    // before the cursor moves again.
    private const int SettleMs = 20;
    private const int BetweenClicksMs = 30;
    private const int HotkeyHoldMs = 20;

    private const int MinDragSteps = 12;
    private const int MaxDragSteps = 30;
    private const int DragHoldMs = 50;

    private const int MaxWheelNotches = 100;
    private const int TypeBatchSize = 64;

    private const int ClipboardAttempts = 20;
    private const int ClipboardRetryMs = 15;

    // Held across SendInput as well, so that the sets always match what Windows was told.
    private readonly Lock _heldGate = new();
    private readonly HashSet<(ushort Vk, bool Extended)> _heldKeys = [];
    private readonly HashSet<MouseButtonKind> _heldButtons = [];

    public PointPx GetCursorPosition() =>
        Win32Api.GetCursorPos(out var point) ? new PointPx(point.X, point.Y) : throw new Win32Exception();

    /// <exception cref="ArgumentOutOfRangeException">The position is not on any monitor.</exception>
    public void MoveMouse(int x, int y)
    {
        ThrowIfOffScreen(x, y);
        Send(CreateMove(x, y));
    }

    /// <exception cref="ArgumentOutOfRangeException">The position is not on any monitor.</exception>
    /// <exception cref="OperationCanceledException">Canceled; some of the clicks may have been made already.</exception>
    public void ClickMouse(
        int x,
        int y,
        MouseButtonKind button = MouseButtonKind.Left,
        int clickCount = 1,
        bool restoreCursor = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(clickCount, 1);
        ThrowIfOffScreen(x, y);
        var (down, up) = GetButtonFlags(button);
        cancellationToken.ThrowIfCancellationRequested();

        WithCursorRestored(restoreCursor, () =>
        {
            Send(CreateMove(x, y));
            Wait(SettleMs, cancellationToken);

            for (var i = 0; i < clickCount; i++)
            {
                if (i > 0)
                {
                    Wait(BetweenClicksMs, cancellationToken);
                }

                cancellationToken.ThrowIfCancellationRequested();

                // Repeating the position guards against the user moving the mouse in between.
                Send(CreateMove(x, y), CreateMouse(down), CreateMouse(up));
            }
        });
    }

    /// <exception cref="ArgumentOutOfRangeException">The position is not on any monitor.</exception>
    public void MouseDown(int x, int y, MouseButtonKind button = MouseButtonKind.Left)
    {
        ThrowIfOffScreen(x, y);
        PressButton(x, y, button);
    }

    /// <summary>
    /// Releases the button. Unlike the other methods this accepts any position, limiting it to the virtual screen, so
    /// that a held button can always be released.
    /// </summary>
    public void MouseUp(int x, int y, MouseButtonKind button = MouseButtonKind.Left)
    {
        lock (_heldGate)
        {
            Send(CreateMove(x, y), CreateMouse(GetButtonFlags(button).Up));
            _heldButtons.Remove(button);
        }
    }

    /// <summary>
    /// Drags between two positions. The button is released in any case; if the drag is interrupted, that happens
    /// wherever the cursor is at that moment.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">One of the positions is not on any monitor.</exception>
    /// <exception cref="OperationCanceledException">
    /// Canceled, or interrupted by <see cref="ReleaseAllHeldInputs"/>.
    /// </exception>
    public void DragMouse(
        int fromX,
        int fromY,
        int toX,
        int toY,
        MouseButtonKind button = MouseButtonKind.Left,
        int durationMs = 250,
        bool restoreCursor = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(durationMs);
        ThrowIfOffScreen(fromX, fromY);
        ThrowIfOffScreen(toX, toY);
        cancellationToken.ThrowIfCancellationRequested();

        WithCursorRestored(restoreCursor, () =>
        {
            Send(CreateMove(fromX, fromY));
            Wait(SettleMs, cancellationToken);
            try
            {
                PressButton(fromX, fromY, button);
                Wait(DragHoldMs, cancellationToken);

                var steps = Math.Clamp(durationMs / 12, MinDragSteps, MaxDragSteps);
                var stopwatch = Stopwatch.StartNew();
                for (var step = 1; step <= steps; step++)
                {
                    var t = (double)step / steps;
                    var eased = t * t * (3 - 2 * t);

                    // The path may cross areas without a monitor, e.g. between monitors of different heights.
                    DragStep(
                        (int)Math.Round(fromX + ((double)toX - fromX) * eased),
                        (int)Math.Round(fromY + ((double)toY - fromY) * eased));

                    // Pace against the clock, because sleeping alone overshoots noticeably at this scale.
                    var remainingMs = (int)(durationMs * t - stopwatch.ElapsedMilliseconds);
                    if (remainingMs > 0)
                    {
                        Wait(remainingMs, cancellationToken);
                    }
                }

                // Let the drop target react to the final position before the button is released.
                Wait(DragHoldMs, cancellationToken);
                DragStep(toX, toY);
                ReleaseButton(button);
            }
            finally
            {
                // Only still held if something above failed, so do not hide that error behind another one.
                TryReleaseButton(button);
            }
        });

        void DragStep(int x, int y)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_heldGate)
            {
                if (!_heldButtons.Contains(button))
                {
                    throw new OperationCanceledException("The drag was interrupted because all held inputs were released.");
                }

                Send(CreateMove(x, y));
            }
        }
    }

    /// <summary>
    /// Scrolls at the given position. Deltas are raw wheel units (120 per notch) and limited to 100 notches; positive
    /// values scroll up and to the right.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The position is not on any monitor.</exception>
    public void ScrollMouse(int x, int y, int deltaY, int deltaX = 0, bool restoreCursor = true)
    {
        ThrowIfOffScreen(x, y);

        // Send single notches, because some applications only evaluate the sign of the delta.
        var inputs = new List<Win32Api.INPUT>();
        AddWheel(inputs, Win32Api.MOUSEEVENTF_WHEEL, deltaY);
        AddWheel(inputs, Win32Api.MOUSEEVENTF_HWHEEL, deltaX);
        if (inputs.Count == 0)
        {
            return;
        }

        WithCursorRestored(restoreCursor, () =>
        {
            Send(CreateMove(x, y));
            Thread.Sleep(SettleMs);
            Send(CollectionsMarshal.AsSpan(inputs));
        });
    }

    /// <exception cref="OperationCanceledException">Canceled; part of the text may have been typed already.</exception>
    public void TypeText(string text, int delayBetweenCharsMs = 0, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentOutOfRangeException.ThrowIfNegative(delayBetweenCharsMs);

        var batch = new List<Win32Api.INPUT>(TypeBatchSize + 4);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            switch (c)
            {
                case '\r' when i + 1 < text.Length && text[i + 1] == '\n':
                    continue;

                case '\r' or '\n':
                    batch.Add(CreateKey(Win32Api.VK_RETURN, false, keyUp: false));
                    batch.Add(CreateKey(Win32Api.VK_RETURN, false, keyUp: true));
                    break;

                case '\t':
                    batch.Add(CreateKey(Win32Api.VK_TAB, false, keyUp: false));
                    batch.Add(CreateKey(Win32Api.VK_TAB, false, keyUp: true));
                    break;

                default:
                    batch.Add(CreateUnicode(c, keyUp: false));
                    batch.Add(CreateUnicode(c, keyUp: true));
                    break;
            }

            // Both halves of a surrogate pair must arrive together.
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                continue;
            }

            if (delayBetweenCharsMs > 0 || batch.Count >= TypeBatchSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Send(CollectionsMarshal.AsSpan(batch));
                batch.Clear();

                // Even without a requested delay, pause between batches so the target can keep up.
                if (i + 1 < text.Length)
                {
                    Wait(Math.Max(1, delayBetweenCharsMs), cancellationToken);
                }
            }
        }

        if (batch.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Send(CollectionsMarshal.AsSpan(batch));
        }
    }

    public void PressKey(string key) => Hotkey([key]);

    public void KeyDown(string key) => PressKey(KeyMapper.Map(key));

    public void KeyUp(string key)
    {
        var mapped = KeyMapper.Map(key);
        if (!TryReleaseKey(mapped))
        {
            throw CreateSendException();
        }
    }

    public void Hotkey(IReadOnlyList<string> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);

        // Resolve all names first, so that an unknown key fails before anything is pressed.
        var mapped = keys.Select(KeyMapper.Map).ToArray();
        var pressed = 0;
        try
        {
            foreach (var key in mapped)
            {
                PressKey(key);
                pressed++;
            }

            Thread.Sleep(HotkeyHoldMs);
        }
        finally
        {
            // Release one by one and ignore failures, so that one failure cannot leave the other keys stuck.
            while (pressed > 0)
            {
                TryReleaseKey(mapped[--pressed]);
            }
        }
    }

    /// <summary>
    /// Releases everything that is still held down by this service. Never throws; whatever Windows refuses to release,
    /// e.g. while the desktop is locked, is tried again by the next call.
    /// </summary>
    public void ReleaseAllHeldInputs()
    {
        lock (_heldGate)
        {
            foreach (var button in _heldButtons.ToArray())
            {
                TryReleaseButton(button);
            }

            foreach (var key in _heldKeys.ToArray())
            {
                TryReleaseKey(key);
            }
        }
    }

    /// <summary>Returns the clipboard text, or null if the clipboard holds no text.</summary>
    /// <exception cref="Win32Exception">The clipboard stayed locked by another application.</exception>
    public string? GetClipboardText()
    {
        OpenClipboard();
        try
        {
            var handle = Win32Api.GetClipboardData(Win32Api.CF_UNICODETEXT);
            if (handle == 0)
            {
                return null;
            }

            var data = Win32Api.GlobalLock(handle);
            if (data is null)
            {
                return null;
            }

            try
            {
                // Bounded by the block size, as other applications do not always terminate their data.
                var text = new ReadOnlySpan<char>(data, checked((int)(Win32Api.GlobalSize(handle) / sizeof(char))));
                var end = text.IndexOf('\0');
                return (end < 0 ? text : text[..end]).ToString();
            }
            finally
            {
                Win32Api.GlobalUnlock(handle);
            }
        }
        finally
        {
            Win32Api.CloseClipboard();
        }
    }

    /// <exception cref="Win32Exception">The clipboard could not be opened or written.</exception>
    public void SetClipboardText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var handle = Win32Api.GlobalAlloc(Win32Api.GMEM_MOVEABLE, ((nuint)text.Length + 1) * sizeof(char));
        if (handle == 0)
        {
            throw new Win32Exception();
        }

        try
        {
            var data = Win32Api.GlobalLock(handle);
            if (data is null)
            {
                throw new Win32Exception();
            }

            var buffer = new Span<char>(data, text.Length + 1);
            text.CopyTo(buffer);
            buffer[^1] = '\0';
            Win32Api.GlobalUnlock(handle);

            OpenClipboard();
            try
            {
                if (!Win32Api.EmptyClipboard() || Win32Api.SetClipboardData(Win32Api.CF_UNICODETEXT, handle) == 0)
                {
                    throw new Win32Exception();
                }

                // The system owns the memory from now on.
                handle = 0;
            }
            finally
            {
                Win32Api.CloseClipboard();
            }
        }
        finally
        {
            if (handle != 0)
            {
                Win32Api.GlobalFree(handle);
            }
        }
    }

    private void PressButton(int x, int y, MouseButtonKind button)
    {
        lock (_heldGate)
        {
            Send(CreateMove(x, y), CreateMouse(GetButtonFlags(button).Down));
            _heldButtons.Add(button);
        }
    }

    private void ReleaseButton(MouseButtonKind button)
    {
        if (!TryReleaseButton(button))
        {
            throw CreateSendException();
        }
    }

    /// <summary>Releases the button at the current position. Does nothing if it is not held.</summary>
    private bool TryReleaseButton(MouseButtonKind button)
    {
        lock (_heldGate)
        {
            if (!_heldButtons.Contains(button))
            {
                return true;
            }

            if (!TrySend([CreateMouse(GetButtonFlags(button).Up)]))
            {
                return false;
            }

            _heldButtons.Remove(button);
            return true;
        }
    }

    private void PressKey((ushort Vk, bool Extended) key)
    {
        lock (_heldGate)
        {
            Send(CreateKey(key.Vk, key.Extended, keyUp: false));
            _heldKeys.Add(key);
        }
    }

    /// <summary>Releases the key, even if it was not pressed by this service.</summary>
    private bool TryReleaseKey((ushort Vk, bool Extended) key)
    {
        lock (_heldGate)
        {
            if (!TrySend([CreateKey(key.Vk, key.Extended, keyUp: true)]))
            {
                return false;
            }

            _heldKeys.Remove(key);
            return true;
        }
    }

    /// <summary>Windows would silently move such a position to the nearest screen edge and thus hit something else.</summary>
    private static void ThrowIfOffScreen(int x, int y)
    {
        if (Win32Api.MonitorFromPoint(new Win32Api.POINT { X = x, Y = y }, Win32Api.MONITOR_DEFAULTTONULL) == 0)
        {
            throw new ArgumentOutOfRangeException(
                paramName: null, $"The position ({x}, {y}) is not on any monitor. Use physical screen coordinates.");
        }
    }

    /// <summary>Sleeps, but returns early by throwing when the operation is canceled.</summary>
    private static void Wait(int milliseconds, CancellationToken cancellationToken)
    {
        if (!cancellationToken.CanBeCanceled)
        {
            Thread.Sleep(milliseconds);
        }
        else if (cancellationToken.WaitHandle.WaitOne(milliseconds))
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private static void OpenClipboard()
    {
        for (var attempt = 1; !Win32Api.OpenClipboard(0); attempt++)
        {
            if (attempt == ClipboardAttempts)
            {
                throw new Win32Exception();
            }

            Thread.Sleep(ClipboardRetryMs);
        }
    }

    private static void WithCursorRestored(bool restore, Action action)
    {
        Win32Api.POINT saved = default;
        var canRestore = restore && Win32Api.GetCursorPos(out saved);
        try
        {
            action();
        }
        finally
        {
            if (canRestore)
            {
                Thread.Sleep(SettleMs);
                if (!TrySend([CreateMove(saved.X, saved.Y)]))
                {
                    Win32Api.SetCursorPos(saved.X, saved.Y);
                }
            }
        }
    }

    private static void AddWheel(List<Win32Api.INPUT> inputs, uint flag, int delta)
    {
        const int MaxDelta = MaxWheelNotches * Win32Api.WHEEL_DELTA;
        var remaining = Math.Clamp(delta, -MaxDelta, MaxDelta);
        while (remaining != 0)
        {
            var part = Math.Clamp(remaining, -Win32Api.WHEEL_DELTA, Win32Api.WHEEL_DELTA);
            inputs.Add(CreateMouse(flag, mouseData: part));
            remaining -= part;
        }
    }

    /// <summary>Flags for the logical button: SendInput acts on physical ones, which the user may have swapped.</summary>
    private static (uint Down, uint Up) GetButtonFlags(MouseButtonKind button)
    {
        if (button is MouseButtonKind.Left or MouseButtonKind.Right
            && Win32Api.GetSystemMetrics(Win32Api.SM_SWAPBUTTON) != 0)
        {
            button = button == MouseButtonKind.Left ? MouseButtonKind.Right : MouseButtonKind.Left;
        }

        return button switch
        {
            MouseButtonKind.Left => (Win32Api.MOUSEEVENTF_LEFTDOWN, Win32Api.MOUSEEVENTF_LEFTUP),
            MouseButtonKind.Right => (Win32Api.MOUSEEVENTF_RIGHTDOWN, Win32Api.MOUSEEVENTF_RIGHTUP),
            MouseButtonKind.Middle => (Win32Api.MOUSEEVENTF_MIDDLEDOWN, Win32Api.MOUSEEVENTF_MIDDLEUP),
            _ => throw new ArgumentOutOfRangeException(nameof(button), button, null),
        };
    }

    private static Win32Api.INPUT CreateMove(int x, int y) => CreateMouse(
        Win32Api.MOUSEEVENTF_MOVE | Win32Api.MOUSEEVENTF_ABSOLUTE | Win32Api.MOUSEEVENTF_VIRTUALDESK,
        ToAbsolute(x, Win32Api.SM_XVIRTUALSCREEN, Win32Api.SM_CXVIRTUALSCREEN),
        ToAbsolute(y, Win32Api.SM_YVIRTUALSCREEN, Win32Api.SM_CYVIRTUALSCREEN));

    /// <summary>
    /// Converts a pixel coordinate to the 0..65535 range spanning the virtual screen. Windows maps it back with
    /// <c>absolute * size / 65536</c>, rounding down, so this rounds up in order to hit the exact pixel.
    /// </summary>
    private static int ToAbsolute(int pixel, int originMetric, int sizeMetric)
    {
        long size = Math.Max(1, Win32Api.GetSystemMetrics(sizeMetric));
        var offset = Math.Clamp((long)pixel - Win32Api.GetSystemMetrics(originMetric), 0, size - 1);
        return (int)((offset * 65536 + size - 1) / size);
    }

    private static Win32Api.INPUT CreateMouse(uint flags, int dx = 0, int dy = 0, int mouseData = 0)
    {
        var input = new Win32Api.INPUT { type = Win32Api.INPUT_MOUSE };
        input.u.mi = new Win32Api.MOUSEINPUT
        {
            dx = dx,
            dy = dy,
            mouseData = unchecked((uint)mouseData),
            dwFlags = flags,
            dwExtraInfo = Win32Api.DavBluPcInjectedExtraInfo,
        };
        return input;
    }

    private static Win32Api.INPUT CreateKey(ushort virtualKey, bool isExtended, bool keyUp) => CreateKeyboard(
        virtualKey,
        (ushort)Win32Api.MapVirtualKey(virtualKey, Win32Api.MAPVK_VK_TO_VSC),
        (isExtended ? Win32Api.KEYEVENTF_EXTENDEDKEY : 0) | (keyUp ? Win32Api.KEYEVENTF_KEYUP : 0));

    private static Win32Api.INPUT CreateUnicode(char c, bool keyUp) =>
        CreateKeyboard(0, c, Win32Api.KEYEVENTF_UNICODE | (keyUp ? Win32Api.KEYEVENTF_KEYUP : 0));

    private static Win32Api.INPUT CreateKeyboard(ushort virtualKey, ushort scanCode, uint flags)
    {
        var input = new Win32Api.INPUT { type = Win32Api.INPUT_KEYBOARD };
        input.u.ki = new Win32Api.KEYBDINPUT
        {
            wVk = virtualKey,
            wScan = scanCode,
            dwFlags = flags,
            dwExtraInfo = Win32Api.DavBluPcInjectedExtraInfo,
        };
        return input;
    }

    private static void Send(params ReadOnlySpan<Win32Api.INPUT> inputs)
    {
        if (!TrySend(inputs))
        {
            throw CreateSendException();
        }
    }

    private static Win32Exception CreateSendException() => new(
        Marshal.GetLastPInvokeError(),
        "Windows rejected the synthetic input. The desktop may be locked or showing a secure prompt.");

    private static bool TrySend(ReadOnlySpan<Win32Api.INPUT> inputs)
    {
        fixed (Win32Api.INPUT* p = inputs)
        {
            return Win32Api.SendInput((uint)inputs.Length, p, sizeof(Win32Api.INPUT)) == (uint)inputs.Length;
        }
    }
}
