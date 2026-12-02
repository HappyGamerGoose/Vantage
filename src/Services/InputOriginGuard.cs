// SPDX-License-Identifier: MIT
// Vantage — Services/InputOriginGuard.cs
//
// While Vantage asks the user to allow a risky step, a program started earlier
// in the run could press Tab and Enter, or click, on the user's behalf. Windows
// marks input that a program sends rather than a keyboard or mouse, and this
// watches for it, so an Allow that came from a program is not taken as a yes.
// The hooks live only while the dialog is open and record nothing but whether
// the last key or button press was sent by a program.

using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Vantage.Services;

internal sealed class InputOriginGuard : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;
    private const uint LLKHF_INJECTED = 0x10;
    private const uint LLKHF_LOWER_IL_INJECTED = 0x02;
    private const uint LLMHF_INJECTED = 0x01;
    private const uint LLMHF_LOWER_IL_INJECTED = 0x02;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_MOUSEWHEEL = 0x020A;
    private const int WM_MOUSEHWHEEL = 0x020E;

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
    private volatile bool _lastInjected;
    private long _injectedPresses;

    public InputOriginGuard()
    {
        _keyboardProc = KeyboardProc;
        _mouseProc = MouseProc;
        var module = GetModuleHandle(Process.GetCurrentProcess().MainModule?.ModuleName);
        _keyboardHook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProc, module, 0);
        _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, module, 0);
    }

    /// <summary>True when at least one hook is in place.</summary>
    public bool Watching => _keyboardHook != IntPtr.Zero || _mouseHook != IntPtr.Zero;

    /// <summary>True when the latest key or button press was sent by a program.</summary>
    public bool LastPressFromProgram => _lastInjected;

    /// <summary>How many key or button presses programs sent while the dialog was open.</summary>
    public long ProgramPresses => Interlocked.Read(ref _injectedPresses);

    private IntPtr KeyboardProc(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            Record((info.flags & (LLKHF_INJECTED | LLKHF_LOWER_IL_INJECTED)) != 0);
        }
        return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    private IntPtr MouseProc(int code, IntPtr wParam, IntPtr lParam)
    {
        // Only presses count: a pointer that moves is not an answer.
        if (code >= 0 && (int)wParam is not (WM_MOUSEMOVE or WM_MOUSEWHEEL or WM_MOUSEHWHEEL))
        {
            var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            Record((info.flags & (LLMHF_INJECTED | LLMHF_LOWER_IL_INJECTED)) != 0);
        }
        return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    private void Record(bool injected)
    {
        _lastInjected = injected;
        if (injected) Interlocked.Increment(ref _injectedPresses);
    }

    public void Dispose()
    {
        if (_keyboardHook != IntPtr.Zero) UnhookWindowsHookEx(_keyboardHook);
        if (_mouseHook != IntPtr.Zero) UnhookWindowsHookEx(_mouseHook);
        _keyboardHook = IntPtr.Zero;
        _mouseHook = IntPtr.Zero;
    }
}
