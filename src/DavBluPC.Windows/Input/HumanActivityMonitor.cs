using System.ComponentModel;
using System.Runtime.InteropServices;
using DavBluPC.Core.Services;
using DavBluPC.Windows.Native;

namespace DavBluPC.Windows.Input;

/// <summary>
/// Reports physical mouse and keyboard activity to <see cref="SafetyController"/> using low-level hooks on a
/// dedicated thread. Injected input, including our own, is ignored.
/// </summary>
public sealed unsafe class HumanActivityMonitor : IDisposable
{
    private static readonly TimeSpan JoinTimeout = TimeSpan.FromSeconds(2);

    private readonly SafetyController _safety;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _started = new();

    // Windows only holds raw function pointers, so these fields keep the delegates alive while hooked.
    private readonly Win32Api.HookProc _mouseProc;
    private readonly Win32Api.HookProc _keyboardProc;

    private uint _threadId;
    private int _startError;
    private int _disposed;

    /// <exception cref="Win32Exception">The input hooks could not be installed.</exception>
    public HumanActivityMonitor(SafetyController safety)
    {
        ArgumentNullException.ThrowIfNull(safety);

        _safety = safety;
        _mouseProc = OnMouse;
        _keyboardProc = OnKeyboard;

        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "DavBluPC-InputHook",

            // Windows delivers all input through this thread, so starving it would make the user's mouse lag.
            Priority = ThreadPriority.Highest,
        };
        _thread.Start();
        _started.Wait();

        if (_startError != 0)
        {
            _thread.Join();
            _started.Dispose();
            throw new Win32Exception(_startError);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Win32Api.PostThreadMessage(_threadId, Win32Api.WM_QUIT, 0, 0);
        if (Thread.CurrentThread != _thread)
        {
            _thread.Join(JoinTimeout);
        }

        _started.Dispose();
    }

    private void Run()
    {
        // Creates this thread's message queue, so that a WM_QUIT posted right after startup is not lost.
        Win32Api.PeekMessage(out _, 0, 0, 0, Win32Api.PM_NOREMOVE);
        _threadId = Win32Api.GetCurrentThreadId();

        nint mouseHook = 0;
        nint keyboardHook = 0;
        try
        {
            var module = Win32Api.GetModuleHandle(0);
            mouseHook = Install(Win32Api.WH_MOUSE_LL, _mouseProc, module);
            if (mouseHook != 0)
            {
                keyboardHook = Install(Win32Api.WH_KEYBOARD_LL, _keyboardProc, module);
            }

            _started.Set();
            if (keyboardHook == 0)
            {
                return;
            }

            // The hooks are called from inside GetMessage; nothing is ever dispatched to a window here.
            while (Win32Api.GetMessage(out _, 0, 0, 0) > 0)
            {
            }
        }
        finally
        {
            if (keyboardHook != 0)
            {
                Win32Api.UnhookWindowsHookEx(keyboardHook);
            }

            if (mouseHook != 0)
            {
                Win32Api.UnhookWindowsHookEx(mouseHook);
            }
        }
    }

    private nint Install(int hookType, Win32Api.HookProc proc, nint module)
    {
        var hook = Win32Api.SetWindowsHookEx(hookType, proc, module, 0);
        if (hook == 0)
        {
            var error = Marshal.GetLastPInvokeError();
            _startError = error != 0 ? error : -1;
        }

        return hook;
    }

    private nint OnMouse(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0)
        {
            var data = (Win32Api.MSLLHOOKSTRUCT*)lParam;
            RecordUnlessInjected((data->flags & Win32Api.LLMHF_INJECTED) != 0, data->dwExtraInfo);
        }

        return Win32Api.CallNextHookEx(0, nCode, wParam, lParam);
    }

    private nint OnKeyboard(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0)
        {
            var data = (Win32Api.KBDLLHOOKSTRUCT*)lParam;
            RecordUnlessInjected((data->flags & Win32Api.LLKHF_INJECTED) != 0, data->dwExtraInfo);
        }

        return Win32Api.CallNextHookEx(0, nCode, wParam, lParam);
    }

    private void RecordUnlessInjected(bool injected, nint extraInfo)
    {
        if (!injected && extraInfo != Win32Api.DavBluPcInjectedExtraInfo)
        {
            _safety.RecordHumanInput();
        }
    }
}
