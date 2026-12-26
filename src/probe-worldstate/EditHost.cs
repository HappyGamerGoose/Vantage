// SPDX-License-Identifier: MIT
// Vantage probe — EditHost.cs
//
// A window with one edit control in a process of its own, off the screen and never
// active, to check that a whole text reaches a control of another program.

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Vantage.Services.Agent;

namespace Vantage.Probe;

internal static class EditHost
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }

    [DllImport("user32.dll")] private static extern int GetMessageW(out MSG message, IntPtr window, uint min, uint max);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(ref MSG message);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string className, string title, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr LoadLibraryW(string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessageW(IntPtr window, uint message, IntPtr wParam, StringBuilder lParam);
    [DllImport("user32.dll")] private static extern IntPtr SendMessageW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    private const uint WS_POPUP = 0x80000000, WS_VISIBLE = 0x10000000, WS_CHILD = 0x40000000, ES_MULTILINE = 0x0004, ES_AUTOVSCROLL = 0x0040, ES_READONLY = 0x0800;
    private const uint WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;

    /// <summary>Shows the window, writes its handle and stays until it is ended.</summary>
    public static void Serve(string className, bool readOnly)
    {
        LoadLibraryW("msftedit.dll");
        var window = CreateWindowExW(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE, "STATIC", "Vantage edit test", WS_POPUP | WS_VISIBLE, -4000, -4000, 300, 200, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        CreateWindowExW(0, className, "", WS_CHILD | WS_VISIBLE | ES_MULTILINE | ES_AUTOVSCROLL | (readOnly ? ES_READONLY : 0), 0, 0, 300, 200, window, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        Console.WriteLine(window.ToInt64());
        Console.Out.Flush();
        while (GetMessageW(out var message, IntPtr.Zero, 0, 0) > 0) DispatchMessageW(ref message);
    }

    /// <summary>What went wrong with this kind of control, or an empty text.</summary>
    public static string Check(string className, bool readOnly, string text)
    {
        using var host = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--edit-host {className}{(readOnly ? " read-only" : "")}") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true })!;
        try
        {
            var line = host.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();
            var control = EditControl.In(new IntPtr(long.Parse(line!)));
            if (readOnly) return control == IntPtr.Zero ? "" : "a control that cannot be written in was taken";
            if (control == IntPtr.Zero) return "no control was found";
            string Held()
            {
                var length = (int)SendMessageW(control, 0x000E, IntPtr.Zero, IntPtr.Zero);
                var held = new StringBuilder(length + 2);
                SendMessageW(control, 0x000D, new IntPtr(length + 1), held);
                return DocumentWriter.PlainLines(held.ToString());
            }
            if (!EditControl.ReplaceAll(control, text, mayHoldText: false)) return "the text was not taken";
            if (Held() != DocumentWriter.PlainLines(text)) return $"holds {Held().Length} of {text.Length} characters or others";
            if (EditControl.ReplaceAll(control, "other", mayHoldText: false) || Held() != DocumentWriter.PlainLines(text)) return "a text that should not be there was written over";
            return EditControl.ReplaceAll(control, "short", mayHoldText: true) && Held() == "short" ? "" : "the old text was not replaced";
        }
        catch (Exception ex) { return ex.GetType().Name + ": " + ex.Message; }
        finally { host.Kill(); }
    }
}
