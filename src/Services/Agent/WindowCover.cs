// SPDX-License-Identifier: MIT
// Vantage — Services/Agent/WindowCover.cs
//
// Paints one window grey in the picture that is sent to the model.

using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace Vantage.Services.Agent;

/// <summary>
/// Hides the window that was in front when the task was given, when its text speaks to
/// an AI (see <see cref="WindowAtStart"/>). Leaving its text out is not enough for a
/// model that gets pictures, which reads it there. Windows on top of it stay visible.
/// </summary>
internal static class WindowCover
{
    private const long Quality = 88;
    private const float SmallestPart = 0.004f;
    private const int ExtendedFrameBounds = 9;
    private const int Cloaked = 14;
    private const int ExStyle = -20;
    private const int Transparent = 0x20, ToolWindow = 0x80, Layered = 0x80000;
    private static readonly Color Grey = Color.FromArgb(128, 128, 128);

    /// <summary>
    /// The picture of the primary screen without the window: the same one when nothing of
    /// the window is in it, or null when it cannot be hidden.
    /// </summary>
    public static byte[]? Hide(byte[] picture, IntPtr window)
    {
        try
        {
            if (window == IntPtr.Zero || Bounds(window) is not { } bounds) return null;
            var screen = WindowsAutomationService.GetPrimaryMonitor();
            return Paint(picture, new Size(screen.PhysicalWidth, screen.PhysicalHeight), bounds, Above(window));
        }
        catch (Exception ex)
        {
            CommonUtils.LogDiagnostic("window-cover-failed", ex.GetType().Name);
            return null;
        }
    }

    /// <summary>Whether any of the window can be on screen.</summary>
    public static bool IsShown(IntPtr window) => window != IntPtr.Zero && IsWindowVisible(window) && !IsIconic(window) && !IsCloaked(window);

    /// <param name="screen">The size of the screen in the pixels that the rectangles are in.</param>
    /// <param name="onTop">The windows over the hidden one.</param>
    internal static byte[] Paint(byte[] picture, Size screen, Rectangle hidden, IEnumerable<Rectangle> onTop)
    {
        using var source = new MemoryStream(picture);
        using var image = new Bitmap(source);
        RectangleF Scaled(Rectangle area) => new(
            area.X * (float)image.Width / screen.Width, area.Y * (float)image.Height / screen.Height,
            area.Width * (float)image.Width / screen.Width, area.Height * (float)image.Height / screen.Height);
        using var painted = new Bitmap(image.Width, image.Height, PixelFormat.Format24bppRgb);
        using (var graphics = Graphics.FromImage(painted))
        using (var region = new Region(Scaled(hidden)))
        using (var grey = new SolidBrush(Grey))
        {
            graphics.DrawImage(image, new Rectangle(0, 0, image.Width, image.Height));
            region.Intersect(new RectangleF(0, 0, image.Width, image.Height));
            foreach (var window in onTop) region.Exclude(Scaled(window));
            using var identity = new Matrix();
            // The edge that a maximised window leaves over holds nothing to read.
            if (region.GetRegionScans(identity).Sum(part => part.Width * part.Height) < image.Width * image.Height * SmallestPart) return picture;
            graphics.FillRegion(grey, region);
        }
        using var result = new MemoryStream();
        using var quality = new EncoderParameters(1);
        quality.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, Quality);
        painted.Save(result, ImageCodecInfo.GetImageEncoders().First(codec => codec.FormatID == ImageFormat.Jpeg.Guid), quality);
        return result.ToArray();
    }

    private static Rectangle? Bounds(IntPtr window)
    {
        if (DwmGetWindowAttribute(window, ExtendedFrameBounds, out Rect rect, Marshal.SizeOf<Rect>()) != 0 && !GetWindowRect(window, out rect)) return null;
        return rect.Right > rect.Left && rect.Bottom > rect.Top ? Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom) : null;
    }

    // Windows are listed from the front to the back.
    private static List<Rectangle> Above(IntPtr window)
    {
        var above = new List<Rectangle>();
        EnumWindows((other, _) =>
        {
            if (other == window) return false;
            if (IsShown(other) && !IsSeenThrough(other) && Bounds(other) is { } bounds) above.Add(bounds);
            return true;
        }, IntPtr.Zero);
        return above;
    }

    // Overlays of recorders, graphics drivers and Vantage itself can span the whole
    // screen and show nothing, so they hide nothing either.
    private static bool IsSeenThrough(IntPtr window)
    {
        var style = GetWindowLong(window, ExStyle);
        return (style & Transparent) != 0 || ((style & Layered) != 0 && (style & ToolWindow) != 0);
    }

    private static bool IsCloaked(IntPtr window) => DwmGetWindowAttribute(window, Cloaked, out int cloaked, sizeof(int)) == 0 && cloaked != 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    private delegate bool EnumWindowsProc(IntPtr window, IntPtr parameter);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out Rect rect);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out Rect value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);
}
