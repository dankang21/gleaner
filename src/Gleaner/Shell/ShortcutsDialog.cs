namespace Gleaner.Shell;

/// <summary>Read-only keyboard sheet (F1), generated from the command table that binds the keys.</summary>
internal sealed class ShortcutsDialog : Form
{
    private static readonly (string Header, int Width)[] ColumnDefs = [("Key", 150), ("Context", 110), ("Action", 360)];

    private readonly ListView _list;

    public ShortcutsDialog(IEnumerable<AppCommand> commands)
    {
        ArgumentNullException.ThrowIfNull(commands);
        SuspendLayout();
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "Keyboard Shortcuts";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.Sizable;
        MinimizeBox = false;
        MaximizeBox = false;
        ShowInTaskbar = false;
        ShowIcon = false;
        ClientSize = new Size(660, 540);
        MinimumSize = new Size(420, 300);
        Padding = new Padding(8);

        _list = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            HeaderStyle = ColumnHeaderStyle.Nonclickable,
            MultiSelect = false,
            HideSelection = false,
            ShowGroups = true,
        };
        foreach (var (header, width) in ColumnDefs) _list.Columns.Add(header, width);
        Fill(commands);

        var close = new Button { Text = "Close", DialogResult = DialogResult.OK, AutoSize = true, MinimumSize = new Size(88, 0) };
        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(0, 8, 0, 0),
        };
        buttons.Controls.Add(close);

        Controls.Add(_list);
        Controls.Add(buttons);
        AcceptButton = close;
        CancelButton = close;
        ResumeLayout(false);
        PerformLayout();
    }

    private void Fill(IEnumerable<AppCommand> commands)
    {
        var groups = new Dictionary<CommandContext, ListViewGroup>();
        _list.BeginUpdate();
        try
        {
            // OrderBy is stable: inside a context the commands keep the order of the table.
            foreach (var command in commands.Where(c => c.Keys.Length > 0).OrderBy(c => c.Context))
            {
                if (!groups.TryGetValue(command.Context, out var group))
                {
                    group = new ListViewGroup(KeyNames.ContextName(command.Context));
                    groups.Add(command.Context, group);
                    _list.Groups.Add(group);
                }
                var item = new ListViewItem(
                    [KeyNames.Format(command.Keys), KeyNames.ContextName(command.Context), command.Description], group);
                _list.Items.Add(item);
            }
        }
        finally
        {
            _list.EndUpdate();
        }
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        for (int i = 0; i < ColumnDefs.Length && i < _list.Columns.Count; i++)
        {
            _list.Columns[i].Width = LogicalToDeviceUnits(ColumnDefs[i].Width);
        }
        FitActionColumn();
    }

    private ColumnHeader ActionColumn => _list.Columns[_list.Columns.Count - 1];

    /// <summary>
    /// The Action column grows to its longest description, and the window with it (within the screen, centered again):
    /// the columns keep their width when the user resizes the window, so a cut-off description could not be read.
    /// </summary>
    private void FitActionColumn()
    {
        var action = ActionColumn;
        action.Width = Math.Max(action.Width, ActionWidthNeeded());
        int grow = ColumnsWidth() - _list.ClientSize.Width;
        if (grow <= 0) return;
        Width = Math.Min(Width + grow, Screen.FromControl(this).WorkingArea.Width);
        CenterToParent();
    }

    /// <summary>The width the Action column needs for every description, as the list control measures it.</summary>
    private int ActionWidthNeeded()
    {
        var action = ActionColumn;
        int width = action.Width;
        _list.AutoResizeColumn(action.Index, ColumnHeaderAutoResizeStyle.ColumnContent);
        int needed = action.Width;
        action.Width = width;
        return needed;
    }

    private int ColumnsWidth()
    {
        int width = 0;
        foreach (ColumnHeader column in _list.Columns) width += column.Width;
        return width;
    }

    /// <summary>True when a description is cut off: the Action column is too narrow for it, or the columns do not fit.</summary>
    internal bool CutsOffText() => ActionWidthNeeded() > ActionColumn.Width || ColumnsWidth() > _list.ClientSize.Width;
}
