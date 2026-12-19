// SPDX-License-Identifier: MIT
// Vantage — Services/AgentOverlay.cs
//
// Vantage hides its own window during a run, which left the user with nothing
// on screen to show what it was doing, and its Stop button out of sight. This
// draws a small bar at the top of the screen with the current step and a Stop
// button, a ring where each click lands, and the countdown before a step that
// cannot be undone.
//
// Windows leaves both windows out of screen captures, so the model never sees
// them and they never count as a change on screen. If Windows cannot do that,
// nothing is shown at all. The ring lets clicks through; the bar steps out of
// the way of any click aimed under it. Both are plain Win32 windows on their
// own thread, so a busy UI thread never freezes them, and they never take
// focus from the app the run is working in.

using System.Runtime.InteropServices;
using Vantage.Services.Agent;

namespace Vantage.Services;

internal static class AgentOverlay
{
    public enum Tone
    {
        Working,
        Paused,
        Hold,
    }

    private const int RingVisibleMs = 1400;
    private const int Margin = 12;

    private const uint WS_POPUP = 0x80000000;
    private const uint WS_EX_TOPMOST = 0x00000008;
    private const uint WS_EX_TRANSPARENT = 0x00000020;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_LAYERED = 0x00080000;
    private const uint WS_EX_NOACTIVATE = 0x08000000;
    private const uint LWA_ALPHA = 0x2;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x11;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint SWP_HIDEWINDOW = 0x0080;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const int WM_DESTROY = 0x0002;
    private const int WM_PAINT = 0x000F;
    private const int WM_QUIT = 0x0012;
    private const int WM_SETCURSOR = 0x0020;
    private const int WM_MOUSEACTIVATE = 0x0021;
    private const int WM_TIMER = 0x0113;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_APP_UPDATE = 0x8001;
    private const int WM_APP_RING = 0x8002;
    private const int MA_NOACTIVATE = 3;
    private const int IDC_ARROW = 32512;
    private const int IDC_HAND = 32649;
    private const int DT_CENTER = 0x1;
    private const int DT_VCENTER = 0x4;
    private const int DT_SINGLELINE = 0x20;
    private const int DT_NOPREFIX = 0x800;
    private const int DT_END_ELLIPSIS = 0x8000;
    private const int TRANSPARENT = 1;
    private const int RGN_DIFF = 4;
    private const int NULL_PEN = 8;
    private const int RingTimer = 1;

    // Colours are 0x00BBGGRR.
    private const uint Background = 0x00242424;
    private const uint ButtonFill = 0x00404040;
    private const uint TextColor = 0x00F2F2F2;
    private const uint Blue = 0x00F6823B;
    private const uint Amber = 0x000B9EF5;
    private const uint Red = 0x004444EF;

    private delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public WndProc lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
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

    [StructLayout(LayoutKind.Sequential)]
    private struct PAINTSTRUCT
    {
        public IntPtr hdc;
        public int fErase;
        public RECT rcPaint;
        public int fRestore;
        public int fIncUpdate;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] rgbReserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint key, byte alpha, uint flags);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(IntPtr hwnd, IntPtr region, bool redraw);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool InvalidateRect(IntPtr hwnd, IntPtr rect, bool erase);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint threadId, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern IntPtr BeginPaint(IntPtr hwnd, out PAINTSTRUCT ps);
    [DllImport("user32.dll")] private static extern bool EndPaint(IntPtr hwnd, ref PAINTSTRUCT ps);
    [DllImport("user32.dll")] private static extern int FillRect(IntPtr hdc, ref RECT rect, IntPtr brush);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int DrawText(IntPtr hdc, string text, int count, ref RECT rect, int format);
    [DllImport("user32.dll")] private static extern IntPtr SetTimer(IntPtr hwnd, IntPtr id, uint ms, IntPtr proc);
    [DllImport("user32.dll")] private static extern bool KillTimer(IntPtr hwnd, IntPtr id);
    [DllImport("user32.dll")] private static extern IntPtr LoadCursor(IntPtr instance, IntPtr name);
    [DllImport("user32.dll")] private static extern IntPtr SetCursor(IntPtr cursor);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT point);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(IntPtr hwnd, ref POINT point);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(POINT point, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateSolidBrush(uint color);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern IntPtr GetStockObject(int obj);
    [DllImport("gdi32.dll")] private static extern bool Ellipse(IntPtr hdc, int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] private static extern bool RoundRect(IntPtr hdc, int left, int top, int right, int bottom, int width, int height);
    [DllImport("gdi32.dll")] private static extern int SetBkMode(IntPtr hdc, int mode);
    [DllImport("gdi32.dll")] private static extern uint SetTextColor(IntPtr hdc, uint color);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateEllipticRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] private static extern int CombineRgn(IntPtr dest, IntPtr src1, IntPtr src2, int mode);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFont(int height, int width, int escapement, int orientation, int weight,
        uint italic, uint underline, uint strikeOut, uint charSet, uint outPrecision, uint clipPrecision,
        uint quality, uint pitchAndFamily, string face);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);

    private static readonly IntPtr HwndTopmost = new(-1);
    private static readonly object Gate = new();
    private static readonly WndProc BarProc = OnBarMessage;
    private static readonly WndProc RingProc = OnRingMessage;
    private static bool _classesRegistered;
    private static int _users;
    private static Thread? _thread;
    private static uint _threadId;
    private static volatile IntPtr _bar;
    private static volatile IntPtr _ring;
    private static Action? _onStop;

    // Read and written under Gate; drawn on the overlay thread.
    private static string _text = "Starting";
    private static Tone _tone = Tone.Working;
    private static bool _atBottom;
    private static int _ringX;
    private static int _ringY;

    // Touched only on the overlay thread.
    private static IntPtr _font;
    private static IntPtr _boldFont;
    private static double _scale = 1;
    private static RECT _button;

    /// <summary>True while the bar is on screen.</summary>
    public static bool Shown => _bar != IntPtr.Zero && IsWindowVisible(_bar);

    /// <summary>
    /// Shows the overlay until the returned lease is disposed. <paramref name="onStop"/>
    /// runs, on a pool thread, when the user presses the bar's Stop button.
    /// </summary>
    public static IDisposable Begin(Action onStop)
    {
        lock (Gate)
        {
            _onStop = onStop;
            _text = "Starting";
            _tone = Tone.Working;
            if (_users++ == 0) StartThread();
        }
        Post(WM_APP_UPDATE);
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

    public static void SetStatus(string text, Tone tone = Tone.Working)
    {
        lock (Gate)
        {
            _text = text;
            _tone = tone;
        }
        Post(WM_APP_UPDATE);
    }

    /// <summary>Shows the ring where the pointer is about to act, in physical screen pixels.</summary>
    public static void MarkPoint(int physicalX, int physicalY)
    {
        if (_ring == IntPtr.Zero) return;
        lock (Gate)
        {
            _ringX = physicalX;
            _ringY = physicalY;
        }
        if (_ring != IntPtr.Zero) PostMessage(_ring, WM_APP_RING, IntPtr.Zero, IntPtr.Zero);
    }

    public static bool IsOverlay(IntPtr hwnd) => hwnd != IntPtr.Zero && (hwnd == _bar || hwnd == _ring);

    // For the live checks. Only the probe turns capture exclusion off, to take
    // a picture of the bar; Vantage never does.
    internal static bool ExcludeFromCapture { get; set; } = true;
    internal static IntPtr BarWindow => _bar;
    internal static IntPtr RingWindow => _ring;

    /// <summary>
    /// Moves the bar to the other edge of the screen when a point Vantage is
    /// about to click or point at is under it. The model cannot see the bar, so
    /// it may aim there, and a click on it would land in Vantage instead.
    /// </summary>
    public static void KeepClearOf(int physicalX, int physicalY)
    {
        var bar = _bar;
        if (bar == IntPtr.Zero || !IsWindowVisible(bar) || !GetWindowRect(bar, out var rect)) return;
        var margin = (int)Math.Round(Margin * _scale);
        if (physicalX < rect.Left - margin || physicalX > rect.Right + margin
            || physicalY < rect.Top - margin || physicalY > rect.Bottom + margin) return;
        lock (Gate) _atBottom = !_atBottom;
        // Called from the run's thread: SetWindowPos waits for the overlay thread
        // to move the window, so the bar is gone before the click is sent.
        PlaceBar(bar);
    }

    private static void Post(int message)
    {
        var bar = _bar;
        if (bar != IntPtr.Zero) PostMessage(bar, (uint)message, IntPtr.Zero, IntPtr.Zero);
    }

    private static void StartThread()
    {
        var ready = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            _threadId = GetCurrentThreadId();
            try
            {
                if (!CreateWindows())
                {
                    ready.Set();
                    return;
                }
                ready.Set();
                while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
                {
                    TranslateMessage(ref msg);
                    DispatchMessage(ref msg);
                }
            }
            catch (Exception ex)
            {
                CommonUtils.LogDiagnostic("overlay-failed", ex.Message);
            }
            finally
            {
                var bar = _bar;
                var ring = _ring;
                _bar = IntPtr.Zero;
                _ring = IntPtr.Zero;
                if (bar != IntPtr.Zero) DestroyWindow(bar);
                if (ring != IntPtr.Zero) DestroyWindow(ring);
                if (_font != IntPtr.Zero) DeleteObject(_font);
                if (_boldFont != IntPtr.Zero) DeleteObject(_boldFont);
                _font = _boldFont = IntPtr.Zero;
                ready.Set();
            }
        })
        {
            IsBackground = true,
            Name = "Vantage overlay",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait(TimeSpan.FromSeconds(2));
        _thread = thread;
    }

    private static void StopThread()
    {
        var thread = _thread;
        _thread = null;
        _onStop = null;
        if (thread is null) return;
        PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        thread.Join(TimeSpan.FromSeconds(1));
    }

    private static bool CreateWindows()
    {
        var instance = GetModuleHandle(null);
        if (!_classesRegistered)
        {
            var bar = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = BarProc,
                hInstance = instance,
                hCursor = LoadCursor(IntPtr.Zero, new IntPtr(IDC_ARROW)),
                lpszClassName = "VantageAgentBar",
            };
            var ring = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = RingProc,
                hInstance = instance,
                hbrBackground = CreateSolidBrush(Blue),
                lpszClassName = "VantageAgentRing",
            };
            if (RegisterClassEx(ref bar) == 0 || RegisterClassEx(ref ring) == 0)
            {
                CommonUtils.LogDiagnostic("overlay-class-failed", $"error={Marshal.GetLastWin32Error()}");
                return false;
            }
            _classesRegistered = true;
        }

        const uint common = WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_LAYERED;
        var barWindow = CreateWindowEx(common, "VantageAgentBar", string.Empty, WS_POPUP, 0, 0, 1, 1, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
        var ringWindow = CreateWindowEx(common | WS_EX_TRANSPARENT, "VantageAgentRing", string.Empty, WS_POPUP, 0, 0, 1, 1, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
        if (barWindow == IntPtr.Zero || ringWindow == IntPtr.Zero)
        {
            CommonUtils.LogDiagnostic("overlay-window-failed", $"error={Marshal.GetLastWin32Error()}");
            if (barWindow != IntPtr.Zero) DestroyWindow(barWindow);
            if (ringWindow != IntPtr.Zero) DestroyWindow(ringWindow);
            return false;
        }
        // Shown only if Windows keeps it out of screenshots. Older Windows would
        // capture it, and the model would see Vantage's bar over the app.
        if (ExcludeFromCapture
            && (!SetWindowDisplayAffinity(barWindow, WDA_EXCLUDEFROMCAPTURE) || !SetWindowDisplayAffinity(ringWindow, WDA_EXCLUDEFROMCAPTURE)))
        {
            CommonUtils.LogDiagnostic("overlay-capture-exclusion-failed", $"error={Marshal.GetLastWin32Error()}");
            DestroyWindow(barWindow);
            DestroyWindow(ringWindow);
            return false;
        }
        SetLayeredWindowAttributes(barWindow, 0, 255, LWA_ALPHA);
        SetLayeredWindowAttributes(ringWindow, 0, 220, LWA_ALPHA);
        _bar = barWindow;
        _ring = ringWindow;
        return true;
    }

    private static (RECT Work, double Scale) PrimaryWorkArea()
    {
        var monitor = MonitorFromPoint(new POINT(), 1);
        var info = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
        GetMonitorInfo(monitor, ref info);
        var scale = GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0 && dpi > 0 ? dpi / 96.0 : 1.0;
        return (info.rcWork, scale);
    }

    private static int Scaled(double value) => (int)Math.Round(value * _scale);

    private static void PlaceBar(IntPtr bar)
    {
        var (work, scale) = PrimaryWorkArea();
        bool atBottom;
        lock (Gate) atBottom = _atBottom;
        var width = Math.Min((int)Math.Round(680 * scale), work.Right - work.Left - (int)Math.Round(40 * scale));
        var height = (int)Math.Round(40 * scale);
        var x = work.Left + (work.Right - work.Left - width) / 2;
        var y = atBottom ? work.Bottom - height - (int)Math.Round(Margin * scale) : work.Top + (int)Math.Round(Margin * scale);
        SetWindowPos(bar, HwndTopmost, x, y, width, height, SWP_NOACTIVATE | SWP_SHOWWINDOW);
    }

    private static void Refresh(IntPtr bar)
    {
        var (_, scale) = PrimaryWorkArea();
        if (_font == IntPtr.Zero || Math.Abs(scale - _scale) > 0.01)
        {
            _scale = scale;
            if (_font != IntPtr.Zero) DeleteObject(_font);
            if (_boldFont != IntPtr.Zero) DeleteObject(_boldFont);
            _font = CreateFont(-Scaled(14), 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");
            _boldFont = CreateFont(-Scaled(14), 0, 0, 0, 600, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");
        }
        PlaceBar(bar);
        if (GetWindowRect(bar, out var rect))
        {
            var width = rect.Right - rect.Left;
            var height = rect.Bottom - rect.Top;
            // The window owns the region once it is set.
            SetWindowRgn(bar, CreateRoundRectRgn(0, 0, width + 1, height + 1, Scaled(14), Scaled(14)), true);
            var buttonWidth = Scaled(96);
            var inset = Scaled(6);
            _button = new RECT { Left = width - buttonWidth - inset, Top = inset, Right = width - inset, Bottom = height - inset };
        }
        InvalidateRect(bar, IntPtr.Zero, true);
    }

    private static IntPtr OnBarMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch ((int)msg)
        {
            case WM_APP_UPDATE:
                Refresh(hwnd);
                return IntPtr.Zero;
            case WM_PAINT:
                Paint(hwnd);
                return IntPtr.Zero;
            case WM_MOUSEACTIVATE:
                // A click on the bar must leave the app the run works in in front.
                return new IntPtr(MA_NOACTIVATE);
            case WM_SETCURSOR:
                SetCursor(LoadCursor(IntPtr.Zero, new IntPtr(OverButton(hwnd) ? IDC_HAND : IDC_ARROW)));
                return new IntPtr(1);
            case WM_LBUTTONUP:
                if (OverButton(hwnd))
                {
                    Action? stop;
                    lock (Gate) stop = _onStop;
                    if (stop is not null)
                    {
                        SetStatus("Stopping");
                        _ = Task.Run(stop);
                    }
                }
                return IntPtr.Zero;
            case WM_DESTROY:
                return IntPtr.Zero;
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private static bool OverButton(IntPtr hwnd)
    {
        if (!GetCursorPos(out var point) || !ScreenToClient(hwnd, ref point)) return false;
        return point.X >= _button.Left && point.X < _button.Right && point.Y >= _button.Top && point.Y < _button.Bottom;
    }

    private static void Paint(IntPtr hwnd)
    {
        var dc = BeginPaint(hwnd, out var ps);
        try
        {
            if (!GetWindowRect(hwnd, out var rect)) return;
            var client = new RECT { Right = rect.Right - rect.Left, Bottom = rect.Bottom - rect.Top };
            string text;
            Tone tone;
            lock (Gate)
            {
                text = _text;
                tone = _tone;
            }

            var background = CreateSolidBrush(Background);
            FillRect(dc, ref client, background);
            DeleteObject(background);

            var nullPen = GetStockObject(NULL_PEN);
            var oldPen = SelectObject(dc, nullPen);
            var dot = CreateSolidBrush(tone switch { Tone.Paused => Amber, Tone.Hold => Red, _ => Blue });
            var oldBrush = SelectObject(dc, dot);
            var size = Scaled(10);
            var dotLeft = Scaled(14);
            var dotTop = (client.Bottom - size) / 2;
            Ellipse(dc, dotLeft, dotTop, dotLeft + size, dotTop + size);
            var button = CreateSolidBrush(ButtonFill);
            SelectObject(dc, button);
            RoundRect(dc, _button.Left, _button.Top, _button.Right, _button.Bottom, Scaled(10), Scaled(10));
            SelectObject(dc, oldBrush);
            SelectObject(dc, oldPen);
            DeleteObject(dot);
            DeleteObject(button);

            SetBkMode(dc, TRANSPARENT);
            SetTextColor(dc, TextColor);
            var oldFont = SelectObject(dc, _boldFont);
            var label = new RECT { Left = dotLeft + size + Scaled(10), Top = 0, Right = _button.Left - Scaled(10), Bottom = client.Bottom };
            // A pause or countdown needs all the room it can get.
            DrawText(dc, tone == Tone.Working ? "Vantage · " + text : text, -1, ref label, DT_VCENTER | DT_SINGLELINE | DT_NOPREFIX | DT_END_ELLIPSIS);
            SelectObject(dc, _font);
            var stop = _button;
            DrawText(dc, "Stop  (Esc)", -1, ref stop, DT_CENTER | DT_VCENTER | DT_SINGLELINE | DT_NOPREFIX);
            SelectObject(dc, oldFont);
        }
        finally
        {
            EndPaint(hwnd, ref ps);
        }
    }

    private static IntPtr OnRingMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch ((int)msg)
        {
            case WM_APP_RING:
            {
                int x, y;
                lock (Gate)
                {
                    x = _ringX;
                    y = _ringY;
                }
                var size = Scaled(34);
                var thickness = Math.Max(3, Scaled(4));
                var outer = CreateEllipticRgn(0, 0, size + 1, size + 1);
                var inner = CreateEllipticRgn(thickness, thickness, size - thickness + 1, size - thickness + 1);
                CombineRgn(outer, outer, inner, RGN_DIFF);
                DeleteObject(inner);
                SetWindowRgn(hwnd, outer, false);
                SetWindowPos(hwnd, HwndTopmost, x - size / 2, y - size / 2, size, size, SWP_NOACTIVATE | SWP_SHOWWINDOW);
                InvalidateRect(hwnd, IntPtr.Zero, true);
                SetTimer(hwnd, new IntPtr(RingTimer), RingVisibleMs, IntPtr.Zero);
                return IntPtr.Zero;
            }
            case WM_TIMER:
                KillTimer(hwnd, new IntPtr(RingTimer));
                SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SWP_NOACTIVATE | SWP_NOMOVE | SWP_NOSIZE | SWP_HIDEWINDOW);
                return IntPtr.Zero;
            case WM_MOUSEACTIVATE:
                return new IntPtr(MA_NOACTIVATE);
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }
}
