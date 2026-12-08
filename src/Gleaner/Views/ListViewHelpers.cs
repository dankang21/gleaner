using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using Gleaner.Util;

namespace Gleaner.Views;

/// <summary>ListView helpers shared by the views and dialogs.</summary>
internal static class ListViewHelpers
{
    /// <summary>A details list: full-row select, selection kept visible without focus, double buffered.</summary>
    public static ListView CreateDetailsList(bool multiSelect = true, bool virtualMode = false)
    {
        var list = new ListView
        {
            View = View.Details,
            FullRowSelect = true,
            HideSelection = false,
            MultiSelect = multiSelect,
            VirtualMode = virtualMode,
            Dock = DockStyle.Fill,
            ShowItemToolTips = true,
            AllowColumnReorder = false,
        };
        UiUtil.EnableDoubleBuffering(list);
        KeepColumnsScaled(list);
        return list;
    }

    /// <summary>
    /// Adds a column whose width is given in 96-DPI pixels. ListView does not scale column widths itself (neither on
    /// auto-scaling nor on DPI changes), so the width is converted to the list's current DPI here.
    /// </summary>
    public static ColumnHeader AddColumn(ListView list, string text, int logicalWidth,
        HorizontalAlignment align = HorizontalAlignment.Left)
    {
        var column = new ColumnHeader
        {
            Text = text,
            Width = list.LogicalToDeviceUnits(logicalWidth),
            TextAlign = align,
        };
        list.Columns.Add(column);
        return column;
    }

    /// <summary>Rescales the column widths when the list moves to a monitor with another DPI (PerMonitorV2).</summary>
    private static void KeepColumnsScaled(ListView list)
    {
        int dpi = list.DeviceDpi;
        list.DpiChangedAfterParent += (_, _) =>
        {
            int now = list.DeviceDpi;
            if (now != dpi && dpi > 0 && list.Columns.Count > 0)
            {
                list.BeginUpdate();
                try
                {
                    foreach (ColumnHeader column in list.Columns)
                    {
                        column.Width = Math.Max(1, (int)Math.Round(column.Width * (double)now / dpi));
                    }
                }
                finally
                {
                    list.EndUpdate();
                }
            }
            dpi = now;
        };
    }

    /// <summary>
    /// Keeps <paramref name="column"/> as wide as the space the other columns leave, when the list is resized and when
    /// the user resizes another column. While the list has no vertical scroll bar its width is left free: the bar
    /// appears when rows are added, and the native list then shows a horizontal scroll bar before any size event lets
    /// the column shrink.
    /// </summary>
    public static void FillColumn(ListView list, int column, int minLogicalWidth = 80)
    {
        bool busy = false;
        void Fit()
        {
            if (busy || !list.IsHandleCreated || column >= list.Columns.Count) return;
            int available = list.ClientSize.Width;
            if (available <= 0) return;
            busy = true;
            try
            {
                if (!HasVerticalScrollBar(list)) available -= SystemInformation.GetVerticalScrollBarWidthForDpi(list.DeviceDpi);
                int others = 0;
                for (int i = 0; i < list.Columns.Count; i++)
                {
                    if (i != column) others += list.Columns[i].Width;
                }
                int width = Math.Max(list.LogicalToDeviceUnits(minLogicalWidth), available - others);
                if (list.Columns[column].Width != width) list.Columns[column].Width = width;
            }
            finally
            {
                busy = false;
            }
        }
        list.ClientSizeChanged += (_, _) => Fit();
        list.HandleCreated += (_, _) => Fit();
        list.ColumnWidthChanged += (_, e) =>
        {
            if (e.ColumnIndex != column) Fit();
        };
    }

    private static bool HasVerticalScrollBar(ListView list) =>
        (Win32.GetWindowLong(list.Handle, Win32.GWL_STYLE) & Win32.WS_VSCROLL) != 0;

    /// <summary>True when the last row is at least partly inside the visible client area (or the list is empty).</summary>
    public static bool IsLastRowVisible(ListView list)
    {
        int count = list.VirtualMode ? list.VirtualListSize : list.Items.Count;
        if (count == 0 || !list.IsHandleCreated) return true;
        Rectangle row = list.GetItemRect(count - 1);
        return row.Top < list.ClientSize.Height;
    }

    /// <summary>Selected indices in ascending order (works in virtual mode).</summary>
    public static int[] SelectedIndices(ListView list)
    {
        var selected = list.SelectedIndices;
        var result = new int[selected.Count];
        selected.CopyTo(result, 0);
        Array.Sort(result);
        return result;
    }

    /// <summary>
    /// Owner-draws <paramref name="column"/> as a progress bar (via <paramref name="getProgress"/>, null = default
    /// drawing); everything else keeps the default drawing.
    /// </summary>
    public static void UseProgressColumn(ListView list, int column, Func<ListViewItem, (double Fraction, Color Bar)?> getProgress)
    {
        list.OwnerDraw = true;
        list.DrawColumnHeader += (_, e) => e.DrawDefault = true;
        // In details view the row is drawn cell by cell: DrawDefault on the whole item would suppress DrawSubItem.
        list.DrawItem += (_, e) => e.DrawDefault = list.View != View.Details;
        list.DrawSubItem += (_, e) =>
        {
            if (e.ColumnIndex != column || e.Item is null || e.Graphics is null)
            {
                e.DrawDefault = true;
                return;
            }
            var progress = getProgress(e.Item);
            if (progress is null)
            {
                e.DrawDefault = true;
                return;
            }
            DrawProgressCell(list, e, progress.Value.Fraction, progress.Value.Bar);
        };
    }

    private static void DrawProgressCell(ListView list, DrawListViewSubItemEventArgs e, double fraction, Color barColor)
    {
        Graphics g = e.Graphics!;
        Rectangle bounds = e.Bounds;
        bool selected = e.Item!.Selected;
        Color back = selected ? (list.Focused ? SystemColors.Highlight : SystemColors.Control) : list.BackColor;
        using (var brush = new SolidBrush(back)) g.FillRectangle(brush, bounds);

        int pad = list.LogicalToDeviceUnits(2);
        Rectangle bar = Rectangle.Inflate(bounds, -pad, -pad);
        string text = e.SubItem?.Text ?? "";
        const TextFormatFlags flags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter
            | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis;
        if (bar.Width < 6 || bar.Height < 6)
        {
            TextRenderer.DrawText(g, text, list.Font, bounds, selected && list.Focused ? SystemColors.HighlightText : list.ForeColor, flags);
            return;
        }

        fraction = double.IsFinite(fraction) ? Math.Clamp(fraction, 0, 1) : 0;
        int fill = (int)Math.Round((bar.Width - 2) * fraction);
        if (SystemInformation.HighContrast)
        {
            g.FillRectangle(SystemBrushes.Window, bar);
            if (fill > 0) g.FillRectangle(SystemBrushes.Highlight, bar.X + 1, bar.Bottom - pad - 1, fill, pad);
            g.DrawRectangle(SystemPens.WindowText, bar.X, bar.Y, bar.Width - 1, bar.Height - 1);
            TextRenderer.DrawText(g, text, list.Font, bar, SystemColors.WindowText, flags);
            return;
        }

        g.FillRectangle(SystemBrushes.Window, bar);
        var done = new Rectangle(bar.X + 1, bar.Y + 1, fill, bar.Height - 2);
        if (fill > 0)
        {
            using var brush = new SolidBrush(barColor);
            g.FillRectangle(brush, done);
        }
        g.DrawRectangle(SystemPens.ControlDark, bar.X, bar.Y, bar.Width - 1, bar.Height - 1);
        // The text crosses the end of the bar: readable colors on both sides.
        DrawTextClipped(g, text, list.Font, bar, Rectangle.FromLTRB(done.Right, bar.Top, bar.Right, bar.Bottom), SystemColors.WindowText, flags);
        if (fill > 0) DrawTextClipped(g, text, list.Font, bar, done, ContrastingText(barColor), flags);
    }

    private static void DrawTextClipped(Graphics g, string text, Font font, Rectangle bounds, Rectangle clip, Color color,
        TextFormatFlags flags)
    {
        if (clip.Width <= 0 || clip.Height <= 0) return;
        GraphicsState state = g.Save();
        try
        {
            g.SetClip(clip, CombineMode.Intersect);
            TextRenderer.DrawText(g, text, font, bounds, color, flags | TextFormatFlags.PreserveGraphicsClipping);
        }
        finally
        {
            g.Restore(state);
        }
    }

    private static Color ContrastingText(Color back) =>
        (0.299 * back.R) + (0.587 * back.G) + (0.114 * back.B) < 150 ? Color.White : Color.Black;

    private static class Win32
    {
        public const int GWL_STYLE = -16;
        public const int WS_VSCROLL = 0x00200000;

        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        public static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    }
}
