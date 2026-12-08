using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Gleaner.UiTests;

/// <summary>
/// Screenshots of top-level windows (used by the autotest): the window frame from PrintWindow with
/// PW_RENDERFULLCONTENT (the DWM composition), the client area from a fresh paint (PrintWindow with PW_CLIENTONLY).
/// </summary>
/// <remarks>
/// PW_RENDERFULLCONTENT returns DWM's composition of the window. While the Windows session is locked that composition
/// lags behind what the window painted: consecutive captures of an idle window alternate between composed states, and
/// what native controls such as the TabControl painted can be missing (the bottom tab strip then shows as a blank band),
/// even right after a synchronous repaint (Refresh, RedrawWindow with RDW_UPDATENOW). A plain form with nothing but a
/// TabControl does the same, so this is a property of the capture, not of the app's painting. The client area is
/// therefore painted afresh into the bitmap, which is deterministic; only the frame (title bar and borders), which the
/// client paint cannot render, comes from the composition.
/// </remarks>
internal static class WindowCapture
{
    /// <summary>
    /// Renders the window into a new bitmap (cropped to the visible frame, without the invisible resize borders).
    /// Falls back to <see cref="Control.DrawToBitmap"/> when PrintWindow fails. The caller disposes the bitmap.
    /// </summary>
    public static Bitmap Capture(Control window)
    {
        ArgumentNullException.ThrowIfNull(window);
        IntPtr hwnd = window.Handle;
        if (!Native.GetWindowRect(hwnd, out var rect)) throw new Win32Exception(Marshal.GetLastWin32Error());
        int width = Math.Max(1, rect.Right - rect.Left);
        int height = Math.Max(1, rect.Bottom - rect.Top);

        var full = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        try
        {
            bool ok;
            using (var g = Graphics.FromImage(full))
            {
                g.Clear(SystemColors.Control);
                IntPtr hdc = g.GetHdc();
                try
                {
                    ok = Native.PrintWindow(hwnd, hdc, Native.PW_RENDERFULLCONTENT);
                }
                finally
                {
                    g.ReleaseHdc(hdc);
                }
            }
            if (!ok) window.DrawToBitmap(full, new Rectangle(0, 0, width, height));
            else PaintClientArea(window, new Point(rect.Left, rect.Top), full);

            var frame = GetVisibleFrame(hwnd, rect);
            if (frame is not { } crop || crop.Size == full.Size) return full;
            var cropped = full.Clone(crop, PixelFormat.Format24bppRgb);
            full.Dispose();
            return cropped;
        }
        catch
        {
            full.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Paints the client area of <paramref name="window"/> (with its child windows) afresh and copies it over the
    /// composed client pixels in <paramref name="capture"/>, a capture of the whole window whose top-left corner is at
    /// <paramref name="windowOrigin"/> on screen. Keeps the composed pixels when the paint fails.
    /// </summary>
    private static void PaintClientArea(Control window, Point windowOrigin, Bitmap capture)
    {
        var size = window.ClientSize;
        if (size.Width <= 0 || size.Height <= 0) return;
        var origin = window.PointToScreen(Point.Empty);
        var at = new Point(origin.X - windowOrigin.X, origin.Y - windowOrigin.Y);

        using var client = new Bitmap(size.Width, size.Height, PixelFormat.Format24bppRgb);
        bool ok;
        using (var g = Graphics.FromImage(client))
        {
            g.Clear(SystemColors.Control);
            IntPtr hdc = g.GetHdc();
            try
            {
                ok = Native.PrintWindow(window.Handle, hdc, Native.PW_CLIENTONLY);
            }
            finally
            {
                g.ReleaseHdc(hdc);
            }
        }
        if (!ok) return;

        using var target = Graphics.FromImage(capture);
        target.CompositingMode = CompositingMode.SourceCopy;
        target.DrawImage(client, new Rectangle(at, size), new Rectangle(Point.Empty, size), GraphicsUnit.Pixel);
    }

    /// <summary>Captures <paramref name="window"/> and saves it as PNG (the folder is created when missing).</summary>
    public static void SavePng(Control window, string path)
    {
        using var bitmap = Capture(window);
        SavePng(bitmap, path);
    }

    public static void SavePng(Bitmap bitmap, string path)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        var folder = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
        bitmap.Save(path, ImageFormat.Png);
    }

    /// <summary>The DWM frame bounds relative to the window rectangle, or null when unavailable.</summary>
    private static Rectangle? GetVisibleFrame(IntPtr hwnd, Native.RECT window)
    {
        try
        {
            int hr = Native.DwmGetWindowAttribute(hwnd, Native.DWMWA_EXTENDED_FRAME_BOUNDS, out var frame,
                Marshal.SizeOf<Native.RECT>());
            if (hr != 0) return null;
            var r = Rectangle.FromLTRB(frame.Left - window.Left, frame.Top - window.Top, frame.Right - window.Left,
                frame.Bottom - window.Top);
            var bounds = new Rectangle(0, 0, window.Right - window.Left, window.Bottom - window.Top);
            r.Intersect(bounds);
            return r.Width > 0 && r.Height > 0 ? r : null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    /// <summary>The Win32 functions of the captures (the journeys capture native dialogs with them too).</summary>
    internal static class Native
    {
        public const uint PW_CLIENTONLY = 0x00000001;
        public const uint PW_RENDERFULLCONTENT = 0x00000002;
        public const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, uint nFlags);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("dwmapi.dll")]
        public static extern int DwmGetWindowAttribute(IntPtr hWnd, int dwAttribute, out RECT pvAttribute,
            int cbAttribute);
    }
}
