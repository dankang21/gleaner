namespace Gleaner.Dialogs;

/// <summary>
/// Building blocks for the code-built dialogs. Every size passed here is in 96-DPI (logical) pixels: dialogs create
/// their controls between SuspendLayout/ResumeLayout with AutoScaleDimensions 96x96 and AutoScaleMode.Dpi, so WinForms
/// scales bounds, margins, paddings, minimum/maximum sizes and absolute table styles to the device DPI once, at
/// ResumeLayout. Sizes set after the constructor must be converted with LogicalToDeviceUnits.
/// </summary>
internal static class DialogLayout
{
    /// <summary>Width of the trailing table column that leaves room for ErrorProvider icons.</summary>
    public const int ErrorColumnWidth = 24;

    /// <summary>Common dialog settings. Small dialogs are fixed and size themselves to their content.</summary>
    public static void Init(Form form, string title, bool sizable)
    {
        form.AutoScaleMode = AutoScaleMode.Dpi;
        form.AutoScaleDimensions = new SizeF(96F, 96F);
        form.Text = title;
        form.StartPosition = FormStartPosition.CenterParent;
        form.FormBorderStyle = sizable ? FormBorderStyle.Sizable : FormBorderStyle.FixedDialog;
        form.MaximizeBox = false;
        form.MinimizeBox = false;
        form.ShowInTaskbar = false;
        form.ShowIcon = false;
        form.Padding = new Padding(10);
        if (sizable)
        {
            form.SizeGripStyle = SizeGripStyle.Show;
        }
        else
        {
            form.AutoSize = true;
            form.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        }
    }

    /// <summary>A table that sizes itself to its content (rows are added with <see cref="AddRow"/>).</summary>
    public static TableLayoutPanel Table(int columns, bool autoSize = true) => new()
    {
        ColumnCount = columns,
        RowCount = 0,
        Margin = Padding.Empty,
        Padding = Padding.Empty,
        AutoSize = autoSize,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        GrowStyle = TableLayoutPanelGrowStyle.AddRows,
    };

    /// <summary>Appends a row and returns its index.</summary>
    public static int AddRow(TableLayoutPanel table, SizeType sizeType = SizeType.AutoSize, float height = 0)
    {
        table.RowStyles.Add(new RowStyle(sizeType, height));
        int row = table.RowCount;
        table.RowCount = row + 1;
        return row;
    }

    public static void AddColumns(TableLayoutPanel table, params ColumnStyle[] styles)
    {
        foreach (var style in styles) table.ColumnStyles.Add(style);
    }

    public static ColumnStyle AutoColumn() => new(SizeType.AutoSize);

    public static ColumnStyle FillColumn(float percent = 100F) => new(SizeType.Percent, percent);

    public static ColumnStyle FixedColumn(float width) => new(SizeType.Absolute, width);

    /// <summary>Adds <paramref name="control"/> at (column, row), optionally spanning several columns.</summary>
    public static T Place<T>(TableLayoutPanel table, T control, int column, int row, int columnSpan = 1) where T : Control
    {
        table.Controls.Add(control, column, row);
        if (columnSpan > 1) table.SetColumnSpan(control, columnSpan);
        return control;
    }

    /// <summary>A field label, vertically centred in its cell; "&amp;" marks the mnemonic of the next control.</summary>
    public static Label FieldLabel(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Anchor = AnchorStyles.Left,
        UseMnemonic = true,
    };

    /// <summary>Secondary explanatory text (grey).</summary>
    public static Label Hint(string text, int maxWidth = 0) => new()
    {
        Text = text,
        AutoSize = true,
        Anchor = AnchorStyles.Left,
        UseMnemonic = false,
        ForeColor = SystemColors.GrayText,
        MaximumSize = maxWidth > 0 ? new Size(maxWidth, 0) : Size.Empty,
    };

    /// <summary>Plain (wrapping when <paramref name="maxWidth"/> is set) text.</summary>
    public static Label Paragraph(string text, int maxWidth = 0) => new()
    {
        Text = text,
        AutoSize = true,
        Anchor = AnchorStyles.Left,
        UseMnemonic = false,
        MaximumSize = maxWidth > 0 ? new Size(maxWidth, 0) : Size.Empty,
    };

    /// <summary>A text box stretched over its cell, at least <paramref name="minWidth"/> wide. The IME stays enabled.</summary>
    public static TextBox TextBox(int minWidth = 240) => new()
    {
        Anchor = AnchorStyles.Left | AnchorStyles.Right,
        MinimumSize = new Size(minWidth, 0),
    };

    public static CheckBox Check(string text, bool value) => new()
    {
        Text = text,
        Checked = value,
        AutoSize = true,
        Anchor = AnchorStyles.Left,
        UseMnemonic = true,
    };

    /// <summary>A number box; <paramref name="value"/> is clamped into [min, max] (out-of-range values would throw).</summary>
    public static NumericUpDown Number(decimal min, decimal max, decimal value, int width = 90, bool thousands = true)
    {
        var box = new NumericUpDown
        {
            Minimum = min,
            Maximum = max,
            ThousandsSeparator = thousands,
            TextAlign = HorizontalAlignment.Right,
            Width = width,
            Anchor = AnchorStyles.Left,
        };
        box.Value = Math.Clamp(value, min, max);
        return box;
    }

    public static Button Button(string text, EventHandler? click = null, int minWidth = 84)
    {
        var button = new Button
        {
            Text = text,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowOnly,
            MinimumSize = new Size(minWidth, 0),
            UseVisualStyleBackColor = true,
            UseMnemonic = true,
        };
        if (click is not null) button.Click += click;
        return button;
    }

    /// <summary>A row of controls laid out left to right (e.g. a number box followed by its unit).</summary>
    public static FlowLayoutPanel Flow(params Control[] controls)
    {
        var flow = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            FlowDirection = FlowDirection.LeftToRight,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
            Anchor = AnchorStyles.Left,
        };
        flow.Controls.AddRange(controls);
        return flow;
    }

    /// <summary>
    /// The dialog's bottom button row: <paramref name="left"/> buttons at the left edge, <paramref name="right"/> buttons
    /// (OK, Cancel, Close) at the right edge. Tab order follows the visual order.
    /// </summary>
    public static TableLayoutPanel ButtonBar(Control[] left, params Control[] right)
    {
        var bar = Table(left.Length + 1 + right.Length);
        bar.Dock = DockStyle.Fill;
        bar.Margin = new Padding(0, 6, 0, 0);
        int row = AddRow(bar);
        int column = 0;
        foreach (var control in left)
        {
            bar.ColumnStyles.Add(AutoColumn());
            Place(bar, control, column++, row);
        }
        bar.ColumnStyles.Add(FillColumn());
        column++;
        foreach (var control in right)
        {
            bar.ColumnStyles.Add(AutoColumn());
            Place(bar, control, column++, row);
        }
        return bar;
    }

    /// <summary>A read-only, multi-line text box of fixed height for reports (connection tests, results).</summary>
    public static TextBox ReportBox(int height)
    {
        return new TextBox
        {
            AutoSize = false,
            Multiline = true,
            ReadOnly = true,
            WordWrap = true,
            ScrollBars = ScrollBars.Vertical,
            Height = height,
            Dock = DockStyle.Fill,
            BackColor = SystemColors.Window,
            TabStop = false,
        };
    }

    public static ErrorProvider Errors(ContainerControl owner) => new()
    {
        ContainerControl = owner,
        BlinkStyle = ErrorBlinkStyle.NeverBlink,
    };
}
