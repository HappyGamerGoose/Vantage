// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/EditControl.cs
//
// Hands a whole text to the edit control that has the caret, as a paste would, but
// without the clipboard, which holds something of the user's.

using System.Runtime.InteropServices;
using System.Text;
using Vantage.Common;

namespace Vantage.Services.Agent;

internal static class EditControl
{
    private const uint WM_GETTEXTLENGTH = 0x000E;
    private const uint EM_SETSEL = 0x00B1;
    private const uint EM_REPLACESEL = 0x00C2;
    private const uint SMTO_BLOCK_ABORTIFHUNG = 0x0001 | 0x0002;
    private const uint AnswerMs = 5_000;
    private const uint GA_ROOT = 2;
    private const int GWL_STYLE = -16;
    private const int ES_READONLY = 0x0800;
    private const int ES_PASSWORD = 0x0020;

    [StructLayout(LayoutKind.Sequential)]
    private struct GUITHREADINFO
    {
        public int cbSize;
        public uint flags;
        public IntPtr hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret;
        public int left, top, right, bottom;
    }

    private delegate bool EnumProc(IntPtr window, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint thread, ref GUITHREADINFO info);
    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr parent, EnumProc callback, IntPtr param);
    [DllImport("user32.dll")]
    private static extern int GetWindowLongW(IntPtr window, int index);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendText(IntPtr window, uint message, IntPtr wParam, string lParam, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    private static extern IntPtr SendNumber(IntPtr window, uint message, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);

    /// <summary>The edit control in this window that has the caret, or the only one to be seen in it, or zero.</summary>
    public static IntPtr In(IntPtr window)
    {
        if (window == IntPtr.Zero) return IntPtr.Zero;
        var info = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
        if (GetGUIThreadInfo(NativeInterop.GetWindowThreadProcessId(window, out _), ref info) && TakesText(info.hwndFocus)
            && NativeInterop.GetAncestor(info.hwndFocus, GA_ROOT) == window) return info.hwndFocus;
        var seen = new List<IntPtr>();
        EnumChildWindows(window, (child, _) =>
        {
            if (NativeInterop.IsWindowVisible(child) && TakesText(child)) seen.Add(child);
            return true;
        }, IntPtr.Zero);
        return seen.Count == 1 ? seen[0] : IntPtr.Zero;
    }

    /// <summary>
    /// Replaces all the text in the control. True when the control was asked, which does
    /// not say that it did so: read it back.
    /// </summary>
    /// <param name="mayHoldText">False when the control should be blank: if it is not, it is another one than was meant and is left alone.</param>
    public static bool ReplaceAll(IntPtr control, string text, bool mayHoldText)
    {
        if (!TakesText(control)) return false;
        if (!mayHoldText && (SendNumber(control, WM_GETTEXTLENGTH, IntPtr.Zero, IntPtr.Zero, SMTO_BLOCK_ABORTIFHUNG, AnswerMs, out var length) == IntPtr.Zero || length.ToInt64() > 2)) return false;
        // One answer after the other, so nothing typed can come between.
        if (SendNumber(control, EM_SETSEL, IntPtr.Zero, new IntPtr(-1), SMTO_BLOCK_ABORTIFHUNG, AnswerMs, out _) == IntPtr.Zero) return false;
        SendText(control, EM_REPLACESEL, new IntPtr(1), text.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\r\n"), SMTO_BLOCK_ABORTIFHUNG, AnswerMs, out _);
        return true;
    }

    private static bool TakesText(IntPtr window)
    {
        if (window == IntPtr.Zero) return false;
        var name = new StringBuilder(64);
        if (NativeInterop.GetClassNameW(window, name, name.Capacity) == 0) return false;
        var kind = name.ToString();
        return (kind.StartsWith("RichEdit", StringComparison.OrdinalIgnoreCase) || kind.Equals("Edit", StringComparison.OrdinalIgnoreCase))
            && (GetWindowLongW(window, GWL_STYLE) & (ES_READONLY | ES_PASSWORD)) == 0;
    }
}
