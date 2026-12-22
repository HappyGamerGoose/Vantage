// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/ScreenGrab.cs
//
// Reads the screen and the front window through Win32, for ScreenSampler.

using System.Runtime.InteropServices;

namespace Vantage.Services.Agent;

internal static class ScreenGrab
{
    /// <summary>A small grayscale copy of the primary screen, or null when it cannot be read.</summary>
    public static ScreenFrame? Capture(int maxWidth)
    {
        IntPtr screen = IntPtr.Zero, memory = IntPtr.Zero, bitmap = IntPtr.Zero, previous = IntPtr.Zero;
        try
        {
            var geo = WindowsAutomationService.GetPrimaryMonitor();
            if (geo.PhysicalWidth <= 0 || geo.PhysicalHeight <= 0) return null;
            var width = Math.Min(maxWidth, geo.PhysicalWidth);
            var height = Math.Max(1, (int)Math.Round(width * (double)geo.PhysicalHeight / geo.PhysicalWidth));

            screen = GetDC(IntPtr.Zero);
            memory = CreateCompatibleDC(screen);
            var info = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height,
                biPlanes = 1,
                biBitCount = 32,
            };
            bitmap = CreateDIBSection(memory, ref info, 0, out var bits, IntPtr.Zero, 0);
            if (bitmap == IntPtr.Zero || bits == IntPtr.Zero) return null;
            previous = SelectObject(memory, bitmap);
            SetStretchBltMode(memory, Halftone);
            SetBrushOrgEx(memory, 0, 0, IntPtr.Zero);
            if (!StretchBlt(memory, 0, 0, width, height, screen, 0, 0, geo.PhysicalWidth, geo.PhysicalHeight, SrcCopy))
                return null;

            var pixels = new byte[width * height * 4];
            Marshal.Copy(bits, pixels, 0, pixels.Length);
            var gray = new byte[width * height];
            for (int i = 0, p = 0; i < gray.Length; i++, p += 4)
                gray[i] = (byte)((pixels[p] + (pixels[p + 1] * 5) + (pixels[p + 2] * 2)) >> 3);
            return new ScreenFrame(gray, width, height, geo.LogicalWidth, geo.LogicalHeight, geo.PhysicalWidth);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (previous != IntPtr.Zero) SelectObject(memory, previous);
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            if (memory != IntPtr.Zero) DeleteDC(memory);
            if (screen != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screen);
        }
    }

    private const int Halftone = 4;
    private const uint SrcCopy = 0x00CC0020;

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

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr handle);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr handle);
    [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(IntPtr dc, int mode);
    [DllImport("gdi32.dll")] private static extern bool SetBrushOrgEx(IntPtr dc, int x, int y, IntPtr previous);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER info, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] private static extern bool StretchBlt(IntPtr dest, int dx, int dy, int dw, int dh, IntPtr src, int sx, int sy, int sw, int sh, uint rop);
}

internal static class ForegroundWindowProbe
{
    /// <summary>The front window's rectangle, or null to fall back to the whole screen.</summary>
    public static ScreenRegion? ReadRegion()
    {
        var handle = GetForegroundWindow();
        if (handle == IntPtr.Zero || !GetWindowRect(handle, out var rect)) return null;
        return rect.Right > rect.Left && rect.Bottom > rect.Top
            ? new ScreenRegion(rect.Left, rect.Top, rect.Right, rect.Bottom)
            : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);

    public static ForegroundWindowInfo Read()
    {
        try
        {
            var handle = GetForegroundWindow();
            if (handle == IntPtr.Zero) return default;
            var buffer = new System.Text.StringBuilder(512);
            GetWindowText(handle, buffer, buffer.Capacity);
            GetWindowThreadProcessId(handle, out var pid);
            using var process = System.Diagnostics.Process.GetProcessById((int)pid);
            return new ForegroundWindowInfo(buffer.ToString(), process.ProcessName);
        }
        catch
        {
            return default;
        }
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, System.Text.StringBuilder text, int count);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
}
