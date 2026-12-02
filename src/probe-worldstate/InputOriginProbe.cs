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

    public static bool Run()
    {
        var outcome = string.Empty;
        var thread = new Thread(() =>
        {
            using var guard = new InputOriginGuard();
            var before = guard.LastPressFromProgram;
            WindowsAutomationService.SendKey(Windows.System.VirtualKey.F24);
            var until = Environment.TickCount64 + 600;
            while (Environment.TickCount64 < until)
            {
                while (PeekMessage(out var msg, IntPtr.Zero, 0, 0, 1))
                {
                    TranslateMessage(ref msg);
                    DispatchMessage(ref msg);
                }
                Thread.Sleep(10);
            }
            outcome = $"watching={guard.Watching} before={before} fromProgram={guard.LastPressFromProgram} presses={guard.ProgramPresses}";
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        Console.WriteLine(outcome);
        return outcome.StartsWith("watching=True before=False fromProgram=True", StringComparison.Ordinal);
    }
}
