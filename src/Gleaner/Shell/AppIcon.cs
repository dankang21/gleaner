using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using Gleaner.Util;

namespace Gleaner.Shell;

/// <summary>The application glyph (a downward arrow into a tray, in a rounded square), drawn at runtime.</summary>
internal static class AppIcon
{
    private static readonly Color Top = Color.FromArgb(52, 152, 96);
    private static readonly Color Bottom = Color.FromArgb(22, 92, 58);

    /// <summary>Creates an icon of <paramref name="size"/> pixels. The returned icon owns its handle (dispose it).</summary>
    public static Icon Create(int size)
    {
        size = Math.Clamp(size, 16, 256);
        using var bitmap = Render(size);
        IntPtr hicon = bitmap.GetHicon();
        try
        {
            using var borrowed = Icon.FromHandle(hicon);
            // Clone copies the icon into a handle the new Icon owns, so the GDI+ handle can be destroyed right away.
            return (Icon)borrowed.Clone();
        }
        finally
        {
            NativeMethods.DestroyIcon(hicon);
        }
    }

    public static Bitmap Render(int size)
    {
        var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bitmap);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Transparent);

        float s = size;
        float inset = Math.Max(0.5f, s * 0.04f);
        var rect = new RectangleF(inset, inset, s - 2 * inset, s - 2 * inset);
        using (var path = RoundedRectangle(rect, s * 0.22f))
        using (var brush = new LinearGradientBrush(rect, Top, Bottom, LinearGradientMode.Vertical))
        {
            g.FillPath(brush, path);
        }

        float cx = s / 2f;
        float shaft = Math.Max(2f, s * 0.17f);
        float top = s * 0.17f;
        float headTop = s * 0.44f;
        float tip = s * 0.70f;
        float headHalf = s * 0.27f;
        var arrow = new[]
        {
            new PointF(cx - shaft / 2, top),
            new PointF(cx + shaft / 2, top),
            new PointF(cx + shaft / 2, headTop),
            new PointF(cx + headHalf, headTop),
            new PointF(cx, tip),
            new PointF(cx - headHalf, headTop),
            new PointF(cx - shaft / 2, headTop),
        };
        g.FillPolygon(Brushes.White, arrow);

        float barHeight = Math.Max(1.5f, s * 0.08f);
        g.FillRectangle(Brushes.White, s * 0.24f, s * 0.77f, s * 0.52f, barHeight);
        return bitmap;
    }

    private static GraphicsPath RoundedRectangle(RectangleF r, float radius)
    {
        float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        var path = new GraphicsPath();
        path.AddArc(r.Left, r.Top, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
