// SPDX-License-Identifier: MIT
// Vantage — Services/UserInputWatcher.cs
//
// The user's own mouse and keyboard always win over the agent's. Before this,
// only holding Escape stopped a run, and everything else the user did was
// ignored: the agent could click on a screen the user had just changed, pull
// the pointer away from them, or mix its keys into what they were typing.
//
// While a run is going, low-level hooks note when the user really moves the
// mouse, clicks, scrolls or presses a key. Input a program sends carries
// Windows' injected mark and is ignored, and the pointer moves Vantage makes
// itself never reach the hooks at all. The run pauses while the user is busy,
// looks again before acting on a screen the user may have changed, and stops
// an action partway rather than fight the user for the pointer. The hooks keep
// nothing but the time of the last input.

using System.Runtime.InteropServices;
using Vantage.Services.Agent;

namespace Vantage.Services;

internal static class UserInputWatcher
{
    /// <summary>How long the mouse and keyboard must be left alone before the run goes on.</summary>
    public const int QuietMs = 1200;

    // A resting mouse sends nothing, but a touchpad under a palm can send a
    // pixel or two. A hand that means to use the mouse moves it further.
    private const int MovePixels = 6;

    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;
    private const int WM_QUIT = 0x0012;
    private const uint VK_ESCAPE = 0x1B;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_MOUSEWHEEL = 0x020A;
    private const int WM_XBUTTONDOWN = 0x020B;
    private const int WM_MOUSEHWHEEL = 0x020E;
    private const uint LLKHF_INJECTED = 0x10;
    private const uint LLKHF_LOWER_IL_INJECTED = 0x02;
    private const uint LLMHF_INJECTED = 0x01;
    private const uint LLMHF_LOWER_IL_INJECTED = 0x02;

    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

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
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out MSG msg, IntPtr hWnd, uint min, uint max);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessage(uint threadId, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);

    private static readonly object Gate = new();
    private static readonly HookProc KeyboardProc = OnKeyboard;
    private static readonly HookProc MouseProc = OnMouse;
    private static int _users;
    private static Thread? _thread;
    private static uint _threadId;
    private static volatile bool _watching;

    // Environment.TickCount64 of the last input; 0 means none yet.
    private static long _lastPress;
    private static long _lastMove;
    private static long _actionStartedAt = long.MaxValue;

    // 1 once the user pressed Escape, until it is taken. A quick tap is over
    // before the next look at the keyboard, and it must stop the run all the same.
    private static int _escape;

    // Where the user's pointer last was, touched only on the hook thread.
    private static int _anchorX;
    private static int _anchorY;
    private static bool _anchored;
    private static DateTime _anchoredAt;

    /// <summary>True while the hooks are in place.</summary>
    public static bool Watching => _watching;

    public static long Now => Environment.TickCount64;

    /// <summary>When the user last moved, clicked, scrolled or pressed a key; 0 when never.</summary>
    public static long LastInputAt => Math.Max(Interlocked.Read(ref _lastPress), Interlocked.Read(ref _lastMove));

    public static bool ActedSince(long at) => LastInputAt > at;

    /// <summary>True when the user clicked, scrolled or pressed a key, not only moved the mouse.</summary>
    public static bool PressedSince(long at) => Interlocked.Read(ref _lastPress) > at;

    /// <summary>True once for each time the user pressed Escape.</summary>
    public static bool TakeEscape() => Interlocked.Exchange(ref _escape, 0) != 0;

    /// <summary>Watches until the returned lease is disposed. Runs that overlap share one watcher.</summary>
    public static IDisposable Start()
    {
        lock (Gate)
        {
            if (_users++ == 0) StartThread();
        }
        return new Lease();
    }

    private sealed class Lease : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (Gate)
            {
                if (--_users == 0) StopThread();
            }
        }
    }

    private static void StartThread()
    {
        Interlocked.Exchange(ref _lastPress, 0);
        Interlocked.Exchange(ref _lastMove, 0);
        Interlocked.Exchange(ref _escape, 0);
        _anchored = false;
        var ready = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            _threadId = GetCurrentThreadId();
            var module = GetModuleHandle(null);
            var keyboard = SetWindowsHookEx(WH_KEYBOARD_LL, KeyboardProc, module, 0);
            var mouse = SetWindowsHookEx(WH_MOUSE_LL, MouseProc, module, 0);
            _watching = keyboard != IntPtr.Zero || mouse != IntPtr.Zero;
            if (!_watching) CommonUtils.LogDiagnostic("user-input-watch-unavailable", $"error={Marshal.GetLastWin32Error()}");
            ready.Set();
            try
            {
                // Low-level hooks are called through this thread's message loop.
                while (GetMessage(out _, IntPtr.Zero, 0, 0) > 0) { }
            }
            finally
            {
                if (keyboard != IntPtr.Zero) UnhookWindowsHookEx(keyboard);
                if (mouse != IntPtr.Zero) UnhookWindowsHookEx(mouse);
                _watching = false;
            }
        })
        {
            IsBackground = true,
            Name = "Vantage user input watcher",
        };
        thread.Start();
        ready.Wait(TimeSpan.FromSeconds(2));
        _thread = thread;
    }

    private static void StopThread()
    {
        var thread = _thread;
        _thread = null;
        if (thread is null) return;
        PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        thread.Join(TimeSpan.FromSeconds(1));
        Interlocked.Exchange(ref _actionStartedAt, long.MaxValue);
    }

    private static IntPtr OnKeyboard(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            var message = wParam.ToInt32();
            if (message is WM_KEYDOWN or WM_SYSKEYDOWN)
            {
                var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                if ((info.flags & (LLKHF_INJECTED | LLKHF_LOWER_IL_INJECTED)) == 0)
                {
                    Interlocked.Exchange(ref _lastPress, Now);
                    if (info.vkCode == VK_ESCAPE) Interlocked.Exchange(ref _escape, 1);
                }
            }
        }
        return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    private static IntPtr OnMouse(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            var injected = (info.flags & (LLMHF_INJECTED | LLMHF_LOWER_IL_INJECTED)) != 0;
            // A program moved the pointer: the user's next move is measured from there,
            // or a nudge after it would look like a long move.
            if (injected && wParam.ToInt32() == WM_MOUSEMOVE) Anchor(info.pt.X, info.pt.Y);
            if (!injected)
            {
                switch (wParam.ToInt32())
                {
                    case WM_MOUSEMOVE:
                        NoteMove(info.pt.X, info.pt.Y);
                        break;
                    case WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN or WM_XBUTTONDOWN or WM_MOUSEWHEEL or WM_MOUSEHWHEEL:
                        Interlocked.Exchange(ref _lastPress, Now);
                        break;
                }
            }
        }
        return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    private static void NoteMove(int x, int y)
    {
        // After Vantage moves the pointer, the user's next move is reported from
        // where Vantage left it, so a nudge would look like a long move. The first
        // move after any input of Vantage's only sets the starting point.
        if (!_anchored || WindowsAutomationService.LastSyntheticInputAt > _anchoredAt)
        {
            Anchor(x, y);
            return;
        }
        var dx = x - _anchorX;
        var dy = y - _anchorY;
        if (dx * dx + dy * dy < MovePixels * MovePixels) return;
        Interlocked.Exchange(ref _lastMove, Now);
        Anchor(x, y);
    }

    private static void Anchor(int x, int y)
    {
        _anchorX = x;
        _anchorY = y;
        _anchored = true;
        _anchoredAt = DateTime.UtcNow;
    }

    /// <summary>
    /// Waits until the user has left the mouse and keyboard alone for <see cref="QuietMs"/>.
    /// <paramref name="onWaiting"/> runs once if it has to wait. Returns true when it waited.
    /// </summary>
    public static async Task<bool> WaitUntilQuietAsync(Action? onWaiting, CancellationToken ct)
    {
        var waited = false;
        while (true)
        {
            var last = LastInputAt;
            if (last == 0 || Now - last >= QuietMs) return waited;
            if (!waited)
            {
                waited = true;
                onWaiting?.Invoke();
            }
            await Task.Delay(100, ct);
        }
    }

    /// <summary>Marks the start of an action, so input from now on stops it partway.</summary>
    public static void BeginAction() => Interlocked.Exchange(ref _actionStartedAt, Now);

    public static void EndAction() => Interlocked.Exchange(ref _actionStartedAt, long.MaxValue);

    /// <summary>
    /// Called before every key, click and pointer move Vantage sends. Once the
    /// user has used the mouse or keyboard during an action, the rest of it is not sent.
    /// </summary>
    public static void ThrowIfUserTookOver()
    {
        var started = Interlocked.Read(ref _actionStartedAt);
        if (started != long.MaxValue && LastInputAt > started) throw new UserTookOverException();
    }

    /// <summary>For the headless checks: input as if the user gave it.</summary>
    internal static void NoteInputForTest(bool press)
    {
        if (press) Interlocked.Exchange(ref _lastPress, Now);
        else Interlocked.Exchange(ref _lastMove, Now);
    }

    internal static void ResetForTest()
    {
        Interlocked.Exchange(ref _lastPress, 0);
        Interlocked.Exchange(ref _lastMove, 0);
        Interlocked.Exchange(ref _actionStartedAt, long.MaxValue);
    }
}

/// <summary>The user used the mouse or keyboard while an action was being sent.</summary>
internal sealed class UserTookOverException : InvalidOperationException
{
    public const string Feedback =
        "NOT DONE: stopped partway, because the user used the mouse or keyboard while it ran, and the user's own input always comes first. " +
        "Part of it may already have happened: check the new screenshot before going on, and do not redo what is already there.";

    public UserTookOverException()
        : base("the user used the mouse or keyboard, so the rest was not sent")
    {
    }
}
