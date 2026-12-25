// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/WindowLookup.cs
//
// Finds which program owns a window, by handle, by the id list_windows gives,
// by title or by a point on screen, so the guards can tell where typed and
// pasted text would land before any of it is sent.

using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Vantage.Common;

namespace Vantage.Services.Agent;

internal static class WindowLookup
{
    public static WindowTarget? FromHandle(IntPtr window)
    {
        if (window == IntPtr.Zero) return null;
        var root = NativeInterop.GetAncestor(window, NativeInterop.GA_ROOT);
        if (root != IntPtr.Zero) window = root;
        NativeInterop.GetWindowThreadProcessId(window, out var pid);
        if (pid == 0) return null;
        return new WindowTarget(ProcessName(pid), Title(window), ClassName(window), pid);
    }

    public static WindowTarget? FromId(string windowId) =>
        ComputerUseSession.TryParseWindowId(windowId.Trim(), out var handle, out var pid)
        && FromHandle(handle) is { } window && window.Pid == pid
            ? window
            : null;

    public static WindowTarget? FromTitle(string title) =>
        WindowsAppManager.FindWindowByTitle(title) is { } found ? FromHandle(found.Handle) : null;

    /// <summary>
    /// The window under a point given in the model's logical coordinates. Vantage's
    /// status bar is looked through: it steps aside before the click is sent, so a
    /// click aimed under it was taken for a click on Vantage and refused.
    /// </summary>
    public static WindowTarget? FromPoint(int x, int y, double logicalToPhysical) =>
        FromHandle(SelfInputGuard.WindowAt(
            (int)Math.Round(x * logicalToPhysical),
            (int)Math.Round(y * logicalToPhysical)));

    public static string ProcessName(uint pid)
    {
        try
        {
            using var process = Process.GetProcessById((int)pid);
            return process.ProcessName;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>The class of the window in front, or empty when none is.</summary>
    public static string ClassInFront() => NativeInterop.GetForegroundWindow() is var window && window != IntPtr.Zero ? ClassName(window) : string.Empty;

    public static string ClassName(IntPtr window)
    {
        var sb = new StringBuilder(256);
        return NativeInterop.GetClassNameW(window, sb, sb.Capacity) > 0 ? sb.ToString() : string.Empty;
    }

    private static string Title(IntPtr window)
    {
        var sb = new StringBuilder(512);
        return NativeInterop.GetWindowTextW(window, sb, sb.Capacity) > 0 ? sb.ToString() : string.Empty;
    }

    /// <summary>True when the path names a file that is already there.</summary>
    public static bool FileExists(string path)
    {
        try
        {
            return ShellDialect.Expand(path) is { } expanded && File.Exists(expanded);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// The text of a script a command would run, so the user sees and the
    /// guards check what is in it; null for a program, a missing file or one
    /// too large to show.
    /// </summary>
    public static string? ReadScript(string path)
    {
        try
        {
            if (ShellDialect.Expand(path) is not { } expanded) return null;
            var info = new FileInfo(expanded);
            if (!info.Exists || info.Length > 512_000 || !ShellDialect.IsScriptText(info)) return null;
            return SecretText.Redact(File.ReadAllText(info.FullName));
        }
        catch
        {
            return null;
        }
    }
}
