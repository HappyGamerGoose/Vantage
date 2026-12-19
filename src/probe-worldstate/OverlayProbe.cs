// SPDX-License-Identifier: MIT
// Vantage probe — OverlayProbe.cs
//
// Live checks of what a run puts on screen and how it yields to the user:
// the status bar is shown but left out of screen captures, steps aside from a
// click aimed under it, and its Stop button works; the click ring lets clicks
// through and fades; the input watcher ignores Vantage's own pointer moves and
// keys; and an action the user interrupts is stopped before its input is sent.
// Moving the mouse during this check makes the watcher part fail.

using System.Runtime.InteropServices;
using Vantage.Services;
using Vantage.Services.Agent;

namespace Vantage.Probe;

internal static class OverlayProbe
{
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

    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT point);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT point);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int width, int height);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dest, int x, int y, int width, int height, IntPtr src, int sx, int sy, uint rop);
    [DllImport("gdi32.dll")] private static extern uint GetPixel(IntPtr dc, int x, int y);

    private const uint SRCCOPY = 0x00CC0020;
    private const uint CAPTUREBLT = 0x40000000;
    private const uint WM_LBUTTONUP = 0x0202;

    // The pixels of a rectangle, read the way Vantage takes its screenshots.
    private static uint[] Capture(RECT rect)
    {
        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        var screen = GetDC(IntPtr.Zero);
        var memory = CreateCompatibleDC(screen);
        var bitmap = CreateCompatibleBitmap(screen, width, height);
        var previous = SelectObject(memory, bitmap);
        BitBlt(memory, 0, 0, width, height, screen, rect.Left, rect.Top, SRCCOPY | CAPTUREBLT);
        var pixels = new List<uint>();
        for (var y = 2; y < height; y += Math.Max(1, height / 6))
            for (var x = 2; x < width; x += Math.Max(1, width / 24))
                pixels.Add(GetPixel(memory, x, y));
        SelectObject(memory, previous);
        DeleteObject(bitmap);
        DeleteDC(memory);
        ReleaseDC(IntPtr.Zero, screen);
        return pixels.ToArray();
    }

    /// <summary>
    /// Saves a picture of the bar in its three states, and the ring, with capture
    /// exclusion turned off for this process only, so its look can be checked.
    /// </summary>
    public static async Task<bool> LookAsync(string path)
    {
        // Vantage is per-monitor DPI aware; the probe is not, which offsets its coordinates.
        SetProcessDpiAwarenessContext(new IntPtr(-4));
        AgentOverlay.ExcludeFromCapture = false;
        var overlay = AgentOverlay.Begin(() => { });
        try
        {
            var shots = new List<(int Width, int Height, byte[] Pixels)>();
            foreach (var (text, tone) in new[]
            {
                ("Step 4 · Clicking \"Send\"", AgentOverlay.Tone.Working),
                ("Paused while you use the mouse or keyboard", AgentOverlay.Tone.Paused),
                ("About to send the message (Ctrl+Enter) in 3 · move the mouse to hold", AgentOverlay.Tone.Hold),
            })
            {
                AgentOverlay.SetStatus(text, tone);
                await Task.Delay(350);
                GetWindowRect(AgentOverlay.BarWindow, out var rect);
                if (shots.Count == 0)
                {
                    AgentOverlay.MarkPoint(rect.Left - 40, (rect.Top + rect.Bottom) / 2);
                    await Task.Delay(250);
                }
                var area = new RECT { Left = rect.Left - 70, Top = rect.Top - 10, Right = rect.Right + 10, Bottom = rect.Bottom + 10 };
                shots.Add(Grab(area));
            }
            var width = shots.Max(shot => shot.Width);
            var height = shots.Sum(shot => shot.Height);
            var pixels = new byte[width * height * 4];
            var row = 0;
            foreach (var shot in shots)
            {
                for (var y = 0; y < shot.Height; y++)
                    Buffer.BlockCopy(shot.Pixels, y * shot.Width * 4, pixels, (row + y) * width * 4, shot.Width * 4);
                row += shot.Height;
            }
            for (var i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
            using var file = File.Create(path);
            var stream = file.AsRandomAccessStream();
            var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, stream);
            encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, Windows.Graphics.Imaging.BitmapAlphaMode.Ignore,
                (uint)width, (uint)height, 96, 96, pixels);
            await encoder.FlushAsync();
            Console.WriteLine($"saved {width}x{height} to {path}");
            return true;
        }
        finally
        {
            overlay.Dispose();
            AgentOverlay.ExcludeFromCapture = true;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr context);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr dc, IntPtr bitmap, uint start, uint lines, byte[] bits, ref BITMAPINFOHEADER info, uint usage);

    private static (int Width, int Height, byte[] Pixels) Grab(RECT rect)
    {
        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        var screen = GetDC(IntPtr.Zero);
        var memory = CreateCompatibleDC(screen);
        var bitmap = CreateCompatibleBitmap(screen, width, height);
        var previous = SelectObject(memory, bitmap);
        BitBlt(memory, 0, 0, width, height, screen, rect.Left, rect.Top, SRCCOPY | CAPTUREBLT);
        SelectObject(memory, previous);
        var info = new BITMAPINFOHEADER { biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = width, biHeight = -height, biPlanes = 1, biBitCount = 32 };
        var pixels = new byte[width * height * 4];
        GetDIBits(memory, bitmap, 0, (uint)height, pixels, ref info, 0);
        DeleteObject(bitmap);
        DeleteDC(memory);
        ReleaseDC(IntPtr.Zero, screen);
        return (width, height, pixels);
    }

    public static async Task<bool> RunAsync()
    {
        GetCursorPos(out var startCursor);
        var stops = 0;
        using var watch = UserInputWatcher.Start();
        var overlay = AgentOverlay.Begin(() => Interlocked.Increment(ref stops));
        try
        {
            AgentOverlay.SetStatus("Step 1 · Checking the overlay");
            await Task.Delay(500);
            var bar = AgentOverlay.BarWindow;
            var shown = bar != IntPtr.Zero && AgentOverlay.Shown && GetWindowRect(bar, out _);
            GetWindowRect(bar, out var rect);

            // Left out of captures: the pixels where the bar sits read the same
            // with the bar shown as with it moved away.
            var withBar = Capture(rect);
            const uint SWP_NOSIZE = 0x0001, SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010;
            SetWindowPos(bar, IntPtr.Zero, rect.Left, rect.Top + 4000, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
            await Task.Delay(250);
            var withoutBar = Capture(rect);
            var differing = withBar.Zip(withoutBar).Count(pair => pair.First != pair.Second);
            var excluded = differing <= withBar.Length / 20;
            AgentOverlay.SetStatus("Step 1 · Back in place");
            await Task.Delay(250);
            GetWindowRect(bar, out rect);

            // A click aimed under the bar moves it; the click then reaches what is below.
            var centre = new POINT { X = (rect.Left + rect.Right) / 2, Y = (rect.Top + rect.Bottom) / 2 };
            var underBefore = WindowFromPoint(centre) == bar;
            Exception? guardError = null;
            try { SelfInputGuard.CheckPoint(centre.X, centre.Y); }
            catch (Exception ex) { guardError = ex; }
            GetWindowRect(bar, out var moved);
            var steppedAside = underBefore && guardError is null && moved.Top != rect.Top && WindowFromPoint(centre) != bar;

            // The guards look through the bar too: a click aimed under it is a
            // click on what is below, not on Vantage, and is not refused for that.
            var movedCentre = new POINT { X = (moved.Left + moved.Right) / 2, Y = (moved.Top + moved.Bottom) / 2 };
            var underMoved = WindowFromPoint(movedCentre) == bar;
            var target = WindowLookup.FromPoint(movedCentre.X, movedCentre.Y, 1.0);
            GetWindowRect(bar, out var movedBack);
            var lookedThrough = underMoved && movedBack.Top != moved.Top && (target is null || target.Pid != (uint)Environment.ProcessId);
            moved = movedBack;

            // The Stop button calls back.
            SetCursorPos(moved.Right - 20, (moved.Top + moved.Bottom) / 2);
            await Task.Delay(50);
            SendMessage(bar, WM_LBUTTONUP, IntPtr.Zero, IntPtr.Zero);
            await Task.Delay(300);
            var stopWorks = Volatile.Read(ref stops) == 1;
            SetCursorPos(startCursor.X, startCursor.Y);

            // The ring shows at the point, lets clicks through, and fades.
            var spot = new POINT { X = startCursor.X + 1, Y = startCursor.Y + 1 };
            AgentOverlay.MarkPoint(spot.X, spot.Y);
            await Task.Delay(200);
            var ring = AgentOverlay.RingWindow;
            var ringShown = ring != IntPtr.Zero && IsWindowVisible(ring) && GetWindowRect(ring, out var ringRect)
                && ringRect.Left < spot.X && ringRect.Right > spot.X && ringRect.Top < spot.Y && ringRect.Bottom > spot.Y;
            var ringPassesClicks = WindowFromPoint(spot) != ring;
            await Task.Delay(1600);
            var ringFaded = !IsWindowVisible(ring);

            // Vantage's own pointer moves and keys are not the user's.
            await Task.Delay(UserInputWatcher.QuietMs);
            var before = UserInputWatcher.LastInputAt;
            WindowsAutomationService.MoveMouse(
                WindowsAutomationService.GetCursorPositionLogical().X + 3,
                WindowsAutomationService.GetCursorPositionLogical().Y + 3);
            WindowsAutomationService.SendKey(Windows.System.VirtualKey.F24);
            await Task.Delay(300);
            SetCursorPos(startCursor.X, startCursor.Y);
            var ownInputIgnored = UserInputWatcher.Watching && UserInputWatcher.LastInputAt == before;

            // An action the user interrupts sends nothing more.
            var provider = new Vantage.Models.Provider { Name = "probe", BaseUrl = "http://127.0.0.1:9/v1", ApiKey = "k", DefaultModel = "m" };
            var aci = new VantageACI(LMMEngine.Create(provider), WindowsAutomationService.GetPrimaryMonitor()) { TextOnly = true };
            var (cursorX, cursorY) = WindowsAutomationService.GetCursorPositionLogical();
            UserInputWatcher.BeginAction();
            await Task.Delay(20);
            UserInputWatcher.NoteInputForTest(press: false);
            ActionResult interrupted;
            try
            {
                interrupted = await aci.ExecuteAsync(
                    CommonUtils.ParseAgentAction($"{{\"action\":\"move_mouse\",\"x\":{(cursorX > 200 ? cursorX - 60 : cursorX + 60)},\"y\":{(cursorY > 200 ? cursorY - 60 : cursorY + 60)}}}")!, CancellationToken.None);
            }
            finally
            {
                UserInputWatcher.EndAction();
            }
            var (afterX, afterY) = WindowsAutomationService.GetCursorPositionLogical();
            var takeoverOk = interrupted.Outcome == ActionOutcome.Success
                && interrupted.Description == UserTookOverException.Feedback
                && aci.UserTookOver
                && Math.Abs(afterX - cursorX) <= 1 && Math.Abs(afterY - cursorY) <= 1;

            // A click is stopped the same way, not reported as a failed click. No
            // click can be sent here: every press is refused once the user acts.
            UserInputWatcher.BeginAction();
            await Task.Delay(20);
            UserInputWatcher.NoteInputForTest(press: false);
            ActionResult clickInterrupted;
            try
            {
                clickInterrupted = await aci.ExecuteAsync(
                    CommonUtils.ParseAgentAction($"{{\"action\":\"click\",\"x\":{(cursorX > 200 ? cursorX - 60 : cursorX + 60)},\"y\":{(cursorY > 200 ? cursorY - 60 : cursorY + 60)},\"num_clicks\":2}}")!, CancellationToken.None);
            }
            finally
            {
                UserInputWatcher.EndAction();
            }
            (afterX, afterY) = WindowsAutomationService.GetCursorPositionLogical();
            var clickTakeoverOk = clickInterrupted.Outcome == ActionOutcome.Success
                && clickInterrupted.Description == UserTookOverException.Feedback
                && aci.UserTookOver
                && Math.Abs(afterX - cursorX) <= 1 && Math.Abs(afterY - cursorY) <= 1;
            if (!clickTakeoverOk) Console.WriteLine($"click: {clickInterrupted.Outcome} {clickInterrupted.Description}");

            overlay.Dispose();
            await Task.Delay(200);
            var gone = !AgentOverlay.Shown && AgentOverlay.BarWindow == IntPtr.Zero;

            Console.WriteLine(
                $"shown={shown} excluded={excluded} (differing {differing}/{withBar.Length}) steppedAside={steppedAside} lookedThrough={lookedThrough} stop={stopWorks} " +
                $"ring={ringShown} ringPassesClicks={ringPassesClicks} ringFaded={ringFaded} ownInputIgnored={ownInputIgnored} " +
                $"takeover={takeoverOk} clickTakeover={clickTakeoverOk} gone={gone}");
            if (guardError is not null) Console.WriteLine("guard: " + guardError.Message);
            return shown && excluded && steppedAside && lookedThrough && stopWorks && ringShown && ringPassesClicks && ringFaded
                && ownInputIgnored && takeoverOk && clickTakeoverOk && gone;
        }
        finally
        {
            overlay.Dispose();
            UserInputWatcher.ResetForTest();
            SetCursorPos(startCursor.X, startCursor.Y);
        }
    }
}
