// SPDX-License-Identifier: MIT
// Vantage — Services/InputOriginGuard.cs
//
// While Vantage asks the user to allow a risky step, a program started earlier
// in the run could press Tab and Enter, click, move the pointer onto Allow just
// before the user clicks, or invoke the button through UI Automation without
// any input at all. Windows marks input that a program sends rather than a
// keyboard or mouse, and this watches the dialog's input with low-level hooks
// so that only an Allow the user really gave is taken as a yes. The hooks live
// only while the dialog is open and keep nothing but the facts below.

using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Vantage.Services;

internal sealed class InputOriginGuard : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;
    private const uint LLKHF_INJECTED = 0x10;
    private const uint LLKHF_LOWER_IL_INJECTED = 0x02;
    private const uint LLKHF_UP = 0x80;
    private const uint LLMHF_INJECTED = 0x01;
    private const uint LLMHF_LOWER_IL_INJECTED = 0x02;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_MOUSEWHEEL = 0x020A;
    private const int WM_MOUSEHWHEEL = 0x020E;
    // How far the pointer may be from where the user last moved it when they press.
    private const int JumpPixels = 40;

    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public int x;
        public int y;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    // Kept in fields so the collector cannot free them while Windows holds them.
    private readonly HookProc _keyboardProc;
    private readonly HookProc _mouseProc;
    private IntPtr _keyboardHook;
    private IntPtr _mouseHook;

    private long _programInputs;
    private volatile bool _sawPress;
    private volatile bool _lastPressFromProgram;
    private volatile bool _lastPressWasMouse;
    private volatile bool _lastMouseJumped;
    private volatile bool _navigated;
    private bool _sawMove;
    private int _moveX;
    private int _moveY;
    // When the user last pressed or released a key or button, and which, so an
    // Allow that comes long after it, or from a key that cannot press a button,
    // is not taken as theirs.
    private long _lastUserTick;
    private volatile uint _lastUserKey;
    private volatile int _lastUserButton;
    private const uint VK_RETURN = 0x0D;
    private const uint VK_SPACE = 0x20;
    private const int WM_LBUTTONUP = 0x0202;
    // A button is clicked as the key or mouse button goes down or up, so the
    // Allow follows the user's input within moments.
    private const long RecentMs = 1000;

    public InputOriginGuard()
    {
        _keyboardProc = KeyboardProc;
        _mouseProc = MouseProc;
        var module = GetModuleHandle(Process.GetCurrentProcess().MainModule?.ModuleName);
        _keyboardHook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProc, module, 0);
        _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, module, 0);
    }

    /// <summary>True when both hooks are in place.</summary>
    public bool Watching => _keyboardHook != IntPtr.Zero && _mouseHook != IntPtr.Zero;

    /// <summary>True when the latest key or button press was sent by a program.</summary>
    public bool LastPressFromProgram => _lastPressFromProgram;

    /// <summary>Key presses, clicks and pointer moves that programs sent while the dialog was open.</summary>
    public long ProgramPresses => Interlocked.Read(ref _programInputs);

    /// <summary>
    /// Why the Allow just given cannot be taken as the user's, or null when it can.
    /// </summary>
    public string? WhyNotTheUser()
    {
        if (!Watching) return null;
        if (ProgramPresses > 0) return "A program sent input to this dialog while it was open, so Allow is off for this step.";
        if (!_sawPress) return "Allow was pressed without any mouse or keyboard input, so it did not come from you. Click Allow once yourself.";
        if (_lastPressFromProgram) return "That Allow came from a program, not from your own mouse or keyboard, so it was ignored.";
        // Something can press Allow through UI Automation without any input, at
        // any time after the user clicked elsewhere in the dialog or pressed Tab.
        if (Environment.TickCount64 - Interlocked.Read(ref _lastUserTick) > RecentMs
            || (_lastPressWasMouse ? _lastUserButton is not (WM_LBUTTONDOWN or WM_LBUTTONUP) : _lastUserKey is not (VK_RETURN or VK_SPACE)))
            return "Allow was not clicked or pressed by you just then, so it was ignored. Click Allow yourself, or select it and press Enter.";
        if (_lastPressWasMouse && _lastMouseJumped)
            return "The pointer was moved onto Allow by something other than your mouse, so the click was ignored. Move the pointer to Allow and click again.";
        if (!_lastPressWasMouse && !_navigated)
            return "Allow had the keyboard focus without you moving it there, so the key was ignored. Press Tab until Allow is selected, or click it.";
        return null;
    }

    private IntPtr KeyboardProc(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            var injected = (info.flags & (LLKHF_INJECTED | LLKHF_LOWER_IL_INJECTED)) != 0;
            if (injected) Interlocked.Increment(ref _programInputs);
            else
            {
                if ((info.flags & LLKHF_UP) == 0 && info.vkCode is 0x09 or (>= 0x25 and <= 0x28)) _navigated = true;
                _lastUserKey = info.vkCode;
                Interlocked.Exchange(ref _lastUserTick, Environment.TickCount64);
            }
            _sawPress = true;
            _lastPressFromProgram = injected;
            _lastPressWasMouse = false;
        }
        return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    private IntPtr MouseProc(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            var message = (int)wParam;
            var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            var injected = (info.flags & (LLMHF_INJECTED | LLMHF_LOWER_IL_INJECTED)) != 0;
            if (message == WM_MOUSEMOVE)
            {
                if (injected) Interlocked.Increment(ref _programInputs);
                else
                {
                    _sawMove = true;
                    _moveX = info.x;
                    _moveY = info.y;
                }
            }
            else if (message is not (WM_MOUSEWHEEL or WM_MOUSEHWHEEL))
            {
                if (injected) Interlocked.Increment(ref _programInputs);
                else
                {
                    _lastUserButton = message;
                    Interlocked.Exchange(ref _lastUserTick, Environment.TickCount64);
                }
                if (message is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN)
                {
                    // A pointer moved by a program, as SetCursorPos does, sends no move
                    // to the hook, so the press is far from where the user left it.
                    _lastMouseJumped = !injected && (!_sawMove
                        || Math.Abs(info.x - _moveX) > JumpPixels || Math.Abs(info.y - _moveY) > JumpPixels);
                }
                _sawPress = true;
                _lastPressFromProgram = injected;
                _lastPressWasMouse = true;
            }
        }
        return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    public void Dispose()
    {
        if (_keyboardHook != IntPtr.Zero) UnhookWindowsHookEx(_keyboardHook);
        if (_mouseHook != IntPtr.Zero) UnhookWindowsHookEx(_mouseHook);
        _keyboardHook = IntPtr.Zero;
        _mouseHook = IntPtr.Zero;
    }
}
