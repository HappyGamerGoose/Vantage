// SPDX-License-Identifier: MIT
// Vantage probe — InputOriginProbe.cs
//
// Starts the input-origin watch the approval dialog uses, sends one F24 key
// press the way a background script would, and checks the watch saw it come
// from a program. F24 has no effect in ordinary apps.

using System.Runtime.InteropServices;
using Vantage.Services;

namespace Vantage.Probe;

internal static class InputOriginProbe
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [DllImport("user32.dll")]
    private static extern bool PeekMessage(out MSG msg, IntPtr hWnd, uint min, uint max, uint remove);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG msg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref MSG msg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(uint exStyle, string className, string title, uint style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr window);

    private static void Pump(int milliseconds)
    {
        var until = Environment.TickCount64 + milliseconds;
        while (Environment.TickCount64 < until)
        {
            while (PeekMessage(out var msg, IntPtr.Zero, 0, 0, 1))
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
            Thread.Sleep(10);
        }
    }

    public static bool Run()
    {
        var outcome = string.Empty;
        var thread = new Thread(() =>
        {
            using var guard = new InputOriginGuard();
            var before = guard.LastPressFromProgram;
            Pump(150);
            var noInput = guard.WhyNotTheUser() ?? "none";
            WindowsAutomationService.SendKey(Windows.System.VirtualKey.F24);
            Pump(600);
            var afterProgram = guard.WhyNotTheUser() ?? "none";
            outcome = $"watching={guard.Watching} before={before} fromProgram={guard.LastPressFromProgram} presses={guard.ProgramPresses}\n" +
                      $"noInput=\"{noInput}\"\nafterProgram=\"{afterProgram}\"";
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        Console.WriteLine(outcome);
        // Before the key, the verdict depends on what the person at the PC happens
        // to press; after a program's key it must always refuse.
        var watchOk = outcome.StartsWith("watching=True before=False fromProgram=True", StringComparison.Ordinal)
            && outcome.Contains("afterProgram=\"A program sent input", StringComparison.Ordinal);

        // A small topmost window owned by this process stands in for Vantage's
        // own window: a click aimed at it must be refused before it is sent.
        const uint WS_POPUP = 0x80000000, WS_VISIBLE = 0x10000000, WS_BORDER = 0x00800000;
        const uint WS_EX_TOPMOST = 0x8, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
        var refused = false;
        string error = string.Empty;
        var window = CreateWindowEx(WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE, "BUTTON", "Vantage self-input test",
            WS_POPUP | WS_VISIBLE | WS_BORDER, 60, 60, 240, 120, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        try
        {
            Pump(200);
            static bool Refuses(Action send)
            {
                try { send(); return false; }
                catch (InvalidOperationException ex) { return ex.Message.Contains("Vantage's own window", StringComparison.Ordinal); }
            }
            var point = Refuses(() => SelfInputGuard.CheckPoint(180, 120));
            var click = Refuses(() => WindowsAppManager.Click(180, 120));
            var elsewhere = !Refuses(() => SelfInputGuard.CheckPoint(900, 700));
            error = $"point={point} click={click} elsewhere={elsewhere}";
            refused = point && click && elsewhere;
        }
        finally
        {
            DestroyWindow(window);
        }
        Console.WriteLine($"windowCreated={window != IntPtr.Zero} clickRefused={refused} ({error})");
        return watchOk && window != IntPtr.Zero && refused;
    }
}
