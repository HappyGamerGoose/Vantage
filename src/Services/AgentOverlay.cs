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
//
// Each is a picture with its own transparency, handed to Windows whole, so
// round edges stay smooth over whatever is behind them.

using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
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

    // The ring holds, then fades: 1.4 seconds in all.
    private const int RingHoldMs = 1100;
    private const int RingFadeStepMs = 30;
    private const int RingFadeSteps = 10;
    private const int Margin = 12;

    private const uint WS_POPUP = 0x80000000;
    private const uint WS_EX_TOPMOST = 0x00000008;
    private const uint WS_EX_TRANSPARENT = 0x00000020;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_LAYERED = 0x00080000;
    private const uint WS_EX_NOACTIVATE = 0x08000000;
    private const uint ULW_ALPHA = 0x2;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x11;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint SWP_HIDEWINDOW = 0x0080;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const int WM_DESTROY = 0x0002;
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
    private const int RingHoldTimer = 1;
    private const int RingFadeTimer = 2;

    private static readonly Color Surface = Color.FromArgb(0xFA, 0x1A, 0x1D, 0x24);
    private static readonly Color HoldSurface = Color.FromArgb(0xFA, 0x33, 0x17, 0x1B);
    private static readonly Color Edge = Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF);
    private static readonly Color ButtonFill = Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF);
    private static readonly Color TextColor = Color.FromArgb(0xFF, 0xF3, 0xF5, 0xF8);
    private static readonly Color QuietText = Color.FromArgb(0xFF, 0xA2, 0xA9, 0xB6);
    private static readonly Color Blue = Color.FromArgb(0xFF, 0x5C, 0x9F, 0xFF);
    private static readonly Color Amber = Color.FromArgb(0xFF, 0xF5, 0xB5, 0x3D);
    private static readonly Color Red = Color.FromArgb(0xFF, 0xFF, 0x6B, 0x70);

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
    private struct SIZE
    {
        public int Width;
        public int Height;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct BLENDFUNCTION
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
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
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr screen, ref POINT position, ref SIZE size,
        IntPtr source, ref POINT sourcePosition, uint key, ref BLENDFUNCTION blend, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint threadId, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern IntPtr SetTimer(IntPtr hwnd, IntPtr id, uint ms, IntPtr proc);
    [DllImport("user32.dll")] private static extern bool KillTimer(IntPtr hwnd, IntPtr id);
    [DllImport("user32.dll")] private static extern IntPtr LoadCursor(IntPtr instance, IntPtr name);
    [DllImport("user32.dll")] private static extern IntPtr SetCursor(IntPtr cursor);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT point);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(IntPtr hwnd, ref POINT point);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(POINT point, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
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
    private static Font? _font;
    private static Font? _boldFont;
    private static Font? _smallFont;
    private static double _scale = 1;
    private static RECT _button;
    private static int _ringFade;
    private static bool _drawFailureLogged;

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
        var (x, y) = BarSpot(rect.Right - rect.Left, rect.Bottom - rect.Top);
        SetWindowPos(bar, HwndTopmost, x, y, 0, 0, SWP_NOACTIVATE | SWP_NOSIZE | SWP_SHOWWINDOW);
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
                DropFonts();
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

    /// <summary>Where a bar of this size goes: centred, at the edge in use.</summary>
    private static (int X, int Y) BarSpot(int width, int height)
    {
        var (work, scale) = PrimaryWorkArea();
        bool atBottom;
        lock (Gate) atBottom = _atBottom;
        var margin = (int)Math.Round(Margin * scale);
        return (work.Left + (work.Right - work.Left - width) / 2,
            atBottom ? work.Bottom - height - margin : work.Top + margin);
    }

    private static void DropFonts()
    {
        _font?.Dispose();
        _boldFont?.Dispose();
        _smallFont?.Dispose();
        _font = _boldFont = _smallFont = null;
    }

    /// <summary>
    /// Draws the bar and puts it on screen. If that fails the bar is hidden, so
    /// Shown never claims that a countdown is visible when it is not.
    /// </summary>
    private static void Refresh(IntPtr bar)
    {
        try
        {
            var (work, scale) = PrimaryWorkArea();
            if (_font is null || Math.Abs(scale - _scale) > 0.01)
            {
                DropFonts();
                _scale = scale;
                _font = new Font("Segoe UI", Scaled(14), FontStyle.Regular, GraphicsUnit.Pixel);
                _boldFont = new Font("Segoe UI Semibold", Scaled(14), FontStyle.Regular, GraphicsUnit.Pixel);
                _smallFont = new Font("Segoe UI", Scaled(12), FontStyle.Regular, GraphicsUnit.Pixel);
            }
            using var picture = DrawBar(work.Right - work.Left - Scaled(40));
            var (x, y) = BarSpot(picture.Width, picture.Height);
            if (Present(bar, picture, x, y, 255))
            {
                SetWindowPos(bar, HwndTopmost, x, y, picture.Width, picture.Height, SWP_NOACTIVATE | SWP_SHOWWINDOW);
                return;
            }
            LogDrawFailure($"error={Marshal.GetLastWin32Error()}");
        }
        catch (Exception ex)
        {
            // Thrown past here it would cross into Windows and end the process.
            LogDrawFailure(ex.Message);
        }
        Hide(bar);
    }

    private static void LogDrawFailure(string detail)
    {
        if (_drawFailureLogged) return;
        _drawFailureLogged = true;
        CommonUtils.LogDiagnostic("overlay-draw-failed", detail);
    }

    private static void Hide(IntPtr hwnd) =>
        SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SWP_NOACTIVATE | SWP_NOMOVE | SWP_NOSIZE | SWP_HIDEWINDOW);

    private static Bitmap DrawBar(int widest)
    {
        string text;
        Tone tone;
        lock (Gate)
        {
            text = _text;
            tone = _tone;
        }

        using var format = new StringFormat(StringFormat.GenericTypographic)
        {
            LineAlignment = StringAlignment.Center,
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces,
        };
        const string name = "Vantage";
        const string stopText = "Stop";
        const string stopKey = "Esc";
        float nameWidth, textWidth, stopWidth, keyWidth;
        using (var scratch = new Bitmap(1, 1))
        using (var ruler = Graphics.FromImage(scratch))
        {
            ruler.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            float Measure(string value, Font font) => ruler.MeasureString(value, font, PointF.Empty, format).Width;
            // A pause or countdown needs all the room it can get.
            nameWidth = tone == Tone.Working ? Measure(name, _boldFont!) + Scaled(10) : 0;
            textWidth = Measure(text, _font!);
            stopWidth = Measure(stopText, _boldFont!);
            keyWidth = Measure(stopKey, _smallFont!);
        }

        var height = Scaled(42);
        var inset = Scaled(5);
        var textLeft = Scaled(34);
        var buttonWidth = (int)Math.Ceiling(stopWidth + keyWidth) + Scaled(32);
        // One width for most steps, so the bar does not jump about as they change.
        var needed = textLeft + (int)Math.Ceiling(nameWidth + textWidth) + Scaled(16) + buttonWidth + inset;
        var width = Math.Min(widest, Math.Clamp(needed, Scaled(460), Scaled(680)));
        _button = new RECT { Left = width - buttonWidth - inset, Top = inset, Right = width - inset, Bottom = height - inset };

        var picture = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using var graphics = Graphics.FromImage(picture);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
        graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        var accent = tone switch { Tone.Paused => Amber, Tone.Hold => Red, _ => Blue };
        var line = Math.Max(1f, (float)_scale);
        using (var shape = Rounded(line / 2, line / 2, width - line, height - line, Scaled(13)))
        using (var fill = new SolidBrush(tone == Tone.Hold ? HoldSurface : Surface))
        using (var edge = new Pen(tone == Tone.Working ? Edge : Color.FromArgb(0x90, accent), line))
        {
            graphics.FillPath(fill, shape);
            graphics.DrawPath(edge, shape);
        }

        var middle = height / 2f;
        var dotCentre = Scaled(19);
        using (var halo = new SolidBrush(Color.FromArgb(0x38, accent)))
        using (var dot = new SolidBrush(accent))
        {
            var (outer, inner) = (Scaled(7), Scaled(4));
            graphics.FillEllipse(halo, dotCentre - outer, middle - outer, outer * 2, outer * 2);
            graphics.FillEllipse(dot, dotCentre - inner, middle - inner, inner * 2, inner * 2);
        }

        using (var button = Rounded(_button.Left, _button.Top, buttonWidth, _button.Bottom - _button.Top, Scaled(9)))
        using (var fill = new SolidBrush(ButtonFill))
        {
            graphics.FillPath(fill, button);
        }

        using var ink = new SolidBrush(TextColor);
        using var quiet = new SolidBrush(QuietText);
        var textRight = _button.Left - Scaled(12);
        if (nameWidth > 0) graphics.DrawString(name, _boldFont!, ink, new RectangleF(textLeft, 0, nameWidth, height), format);
        using (var said = new SolidBrush(tone == Tone.Working ? Color.FromArgb(0xFF, 0xD5, 0xDA, 0xE3) : TextColor))
            graphics.DrawString(text, _font!, said, new RectangleF(textLeft + nameWidth, 0, Math.Max(1, textRight - textLeft - nameWidth), height), format);
        var stopLeft = _button.Left + Scaled(12);
        graphics.DrawString(stopText, _boldFont!, ink, new RectangleF(stopLeft, 0, stopWidth + 2, height), format);
        graphics.DrawString(stopKey, _smallFont!, quiet, new RectangleF(stopLeft + stopWidth + Scaled(8), 0, keyWidth + 2, height), format);
        return picture;
    }

    private static GraphicsPath Rounded(float x, float y, float width, float height, float radius)
    {
        var d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + width - d, y, d, d, 270, 90);
        path.AddArc(x + width - d, y + height - d, d, d, 0, 90);
        path.AddArc(x, y + height - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    /// <summary>Gives Windows the picture, with its transparency, as the window's whole content.</summary>
    private static bool Present(IntPtr hwnd, Bitmap picture, int x, int y, byte alpha)
    {
        var screen = GetDC(IntPtr.Zero);
        var memory = CreateCompatibleDC(screen);
        var bitmap = IntPtr.Zero;
        var previous = IntPtr.Zero;
        try
        {
            bitmap = picture.GetHbitmap(Color.FromArgb(0));
            previous = SelectObject(memory, bitmap);
            var position = new POINT { X = x, Y = y };
            var size = new SIZE { Width = picture.Width, Height = picture.Height };
            var origin = new POINT();
            var blend = new BLENDFUNCTION { SourceConstantAlpha = alpha, AlphaFormat = 1 };
            return UpdateLayeredWindow(hwnd, screen, ref position, ref size, memory, ref origin, 0, ref blend, ULW_ALPHA);
        }
        finally
        {
            if (previous != IntPtr.Zero) SelectObject(memory, previous);
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            DeleteDC(memory);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    private static IntPtr OnBarMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch ((int)msg)
        {
            case WM_APP_UPDATE:
                Refresh(hwnd);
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

    /// <summary>A blue ring with a light rim on both sides, so it shows on any colour.</summary>
    private static void ShowRing(IntPtr hwnd, byte alpha)
    {
        try
        {
            int x, y;
            lock (Gate)
            {
                x = _ringX;
                y = _ringY;
            }
            var size = Scaled(40);
            using var picture = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(picture))
            using (var rim = new Pen(Color.FromArgb(0xD0, 0xFF, 0xFF, 0xFF), (float)(6 * _scale)))
            using (var ring = new Pen(Color.FromArgb(0xFF, 0x1B, 0x62, 0xEA), (float)(3.2 * _scale)))
            {
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                var inset = (float)(4 * _scale);
                graphics.DrawEllipse(rim, inset, inset, size - inset * 2, size - inset * 2);
                graphics.DrawEllipse(ring, inset, inset, size - inset * 2, size - inset * 2);
            }
            var (left, top) = (x - size / 2, y - size / 2);
            if (Present(hwnd, picture, left, top, alpha))
            {
                SetWindowPos(hwnd, HwndTopmost, left, top, size, size, SWP_NOACTIVATE | SWP_SHOWWINDOW);
                return;
            }
            LogDrawFailure($"ring error={Marshal.GetLastWin32Error()}");
        }
        catch (Exception ex)
        {
            LogDrawFailure("ring " + ex.Message);
        }
        Hide(hwnd);
    }

    private static IntPtr OnRingMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch ((int)msg)
        {
            case WM_APP_RING:
                KillTimer(hwnd, new IntPtr(RingFadeTimer));
                _ringFade = 0;
                ShowRing(hwnd, 255);
                SetTimer(hwnd, new IntPtr(RingHoldTimer), RingHoldMs, IntPtr.Zero);
                return IntPtr.Zero;
            case WM_TIMER when wParam == new IntPtr(RingHoldTimer):
                KillTimer(hwnd, wParam);
                SetTimer(hwnd, new IntPtr(RingFadeTimer), RingFadeStepMs, IntPtr.Zero);
                return IntPtr.Zero;
            case WM_TIMER:
                if (++_ringFade < RingFadeSteps)
                {
                    ShowRing(hwnd, (byte)(255 - 255 * _ringFade / RingFadeSteps));
                    return IntPtr.Zero;
                }
                KillTimer(hwnd, wParam);
                Hide(hwnd);
                return IntPtr.Zero;
            case WM_MOUSEACTIVATE:
                return new IntPtr(MA_NOACTIVATE);
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }
}
