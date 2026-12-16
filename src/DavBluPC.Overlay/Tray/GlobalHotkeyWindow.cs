using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace DavBluPC.Overlay.Tray;

/// <summary>Message-only window that owns the global pause hotkey. Create and dispose it on the UI thread.</summary>
internal sealed class GlobalHotkeyWindow : NativeWindow, IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const nint HWND_MESSAGE = -3;

    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_NOREPEAT = 0x4000;

    private const uint VK_CANCEL = 0x03;
    private const uint VK_PAUSE = 0x13;
    private const uint VK_P = 0x50;

    private const int PauseId = 1;
    private const int BreakId = 2;
    private const int FallbackId = 3;

    private readonly List<int> _registeredIds = [];

    public GlobalHotkeyWindow()
    {
        CreateHandle(new CreateParams { Caption = "DavBluPC_Hotkey", Parent = HWND_MESSAGE });

        // While Ctrl is held down, keyboards report the Pause key as Break (VK_CANCEL). Both codes are needed: VK_CANCEL
        // for the physical key and VK_PAUSE for remapped or software keyboards.
        var pauseRegistered = Register(PauseId, MOD_CONTROL | MOD_ALT, VK_PAUSE);
        var breakRegistered = Register(BreakId, MOD_CONTROL | MOD_ALT, VK_CANCEL);

        if (pauseRegistered && breakRegistered)
        {
            HotkeyText = "Ctrl+Alt+Pause";
        }
        else if (Register(FallbackId, MOD_CONTROL | MOD_ALT | MOD_SHIFT, VK_P))
        {
            HotkeyText = "Ctrl+Alt+Shift+P";
        }
        else if (breakRegistered)
        {
            HotkeyText = "Ctrl+Alt+Pause";
        }
    }

    public event Action? HotkeyPressed;

    /// <summary>Display text of the hotkey that works, or null if none could be registered.</summary>
    public string? HotkeyText { get; }

    public void Dispose()
    {
        if (Handle == 0)
        {
            return;
        }

        foreach (var id in _registeredIds)
        {
            UnregisterHotKey(Handle, id);
        }

        _registeredIds.Clear();
        DestroyHandle();
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY)
        {
            HotkeyPressed?.Invoke();
            return;
        }

        base.WndProc(ref m);
    }

    private bool Register(int id, uint modifiers, uint virtualKey)
    {
        if (!RegisterHotKey(Handle, id, modifiers | MOD_NOREPEAT, virtualKey))
        {
            return false;
        }

        _registeredIds.Add(id);
        return true;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint virtualKey);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(nint hwnd, int id);
}
