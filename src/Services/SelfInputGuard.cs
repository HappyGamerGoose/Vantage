// SPDX-License-Identifier: MIT
// Vantage — Services/SelfInputGuard.cs
//
// Vantage's own window holds its safety settings and its providers, so input
// the agent sends must never reach it. The checks before each action read the
// screen as it was; this one runs just before every synthetic key or click is
// sent, so a batch that alt-tabs or clicks its way to Vantage is stopped at
// the step that would have landed there.

using System.Runtime.InteropServices;
using Vantage.Common;

namespace Vantage.Services;

internal static class SelfInputGuard
{
    private static readonly uint OwnPid = (uint)Environment.ProcessId;

    public const string Refusal =
        "nothing was sent: Vantage's own window is in front or under the pointer, and it is never part of a task. " +
        "Switch to the app the task needs with focus_app or launch_app.";

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT point);

    private static uint PidOf(IntPtr window)
    {
        if (window == IntPtr.Zero) return 0;
        var root = NativeInterop.GetAncestor(window, NativeInterop.GA_ROOT);
        NativeInterop.GetWindowThreadProcessId(root != IntPtr.Zero ? root : window, out var pid);
        return pid;
    }

    /// <summary>Throws when keys would go to Vantage's own window.</summary>
    public static void CheckKeys()
    {
        if (PidOf(NativeInterop.GetForegroundWindow()) == OwnPid) throw new InvalidOperationException(Refusal);
    }

    /// <summary>Throws when a click at this point, in physical screen pixels, would land in Vantage's own window.</summary>
    public static void CheckPoint(int physicalX, int physicalY)
    {
        if (PidOf(WindowAt(physicalX, physicalY)) == OwnPid)
            throw new InvalidOperationException(Refusal);
    }

    /// <summary>
    /// The window a click at this point, in physical screen pixels, would reach.
    /// The status bar is Vantage's, but the model cannot see it and never meant
    /// to click it: it steps aside, and the click goes to what is under it.
    /// </summary>
    public static IntPtr WindowAt(int physicalX, int physicalY)
    {
        var point = new NativeInterop.POINT { X = physicalX, Y = physicalY };
        var window = NativeInterop.WindowFromPoint(point);
        if (AgentOverlay.IsOverlay(window))
        {
            AgentOverlay.KeepClearOf(physicalX, physicalY);
            window = NativeInterop.WindowFromPoint(point);
        }
        return window;
    }

    /// <summary>Throws when a click where the pointer is now would land in Vantage's own window.</summary>
    public static void CheckCursor()
    {
        if (GetCursorPos(out var point)) CheckPoint(point.X, point.Y);
    }
}
