using System.Globalization;
using System.Text.RegularExpressions;
using Gleaner.Core.Filtering;
using Gleaner.Core.Model;
using Gleaner.Core.Services;
using Gleaner.Util;
using Gleaner.Views;

namespace Gleaner.Dialogs;

/// <summary>
/// The persistent hide/highlight rules. The list works on clones; the editor below it changes the selected rule
/// directly. OK validates every rule (regular expressions, numeric comparisons), stores the list in
/// <see cref="AppSettings.FilterRules"/> and saves the settings. The dialog result is OK only when something changed,
/// so the caller knows when to re-apply the rules.
/// </summary>
public sealed class FilterRulesDialog : Form
{
    private const int ColEnabled = 0;
    private const int ColGroup = 1;
    private const int ColField = 2;
    private const int ColPattern = 3;
    private const int ColAction = 4;
    private const int ColColor = 5;
    private const int MaxPatternLength = 4096;

    private static readonly FilterField[] Fields =
        [FilterField.Subject, FilterField.From, FilterField.FileName, FilterField.SizeMB, FilterField.CompletePercent, FilterField.AgeDays];
    private static readonly string[] FieldNames = ["Subject", "From (poster)", "File name", "Size (MB)", "Complete (%)", "Age (days)"];
    private static readonly string[] FieldShortNames = ["Subject", "From", "File name", "Size", "Complete", "Age"];
    private static readonly Color InitialPickColor = Color.FromArgb(0xC0, 0x00, 0x00);

    private readonly AppSession _session;
    private readonly string? _currentGroup;
    private readonly List<FilterRule> _original;
    private readonly List<FilterRule> _rules;
    private readonly ListView _list;
    private readonly Button _edit;
    private readonly Button _remove;
    private readonly Button _up;
    private readonly Button _down;
    private readonly GroupBox _editor;
    private readonly CheckBox _enabled;
    private readonly TextBox _group;
    private readonly Button _thisGroup;
    private readonly Label _groupHint;
    private readonly ComboBox _field;
    private readonly ComboBox _action;
    private readonly TextBox _pattern;
    private readonly Label _patternHint;
    private readonly Label _colorLabel;
    private readonly Panel _swatch;
    private readonly Label _colorText;
    private readonly Button _chooseColor;
    private readonly Button _defaultColor;
    private readonly ErrorProvider _errors;
    private FilterRule? _editing;
    private bool _loading;
    private bool _selectionUpdateQueued;

    public FilterRulesDialog(AppSession session, string? currentGroup)
    {
        ArgumentNullException.ThrowIfNull(session);
        _session = session;
        _currentGroup = string.IsNullOrWhiteSpace(currentGroup) ? null : currentGroup.Trim();
        _original = session.Settings.FilterRules.Where(rule => rule is not null).Select(rule => rule.Clone()).ToList();
        _rules = _original.Select(rule => rule.Clone()).ToList();

        SuspendLayout();
        DialogLayout.Init(this, "Filter Rules", sizable: true);
        ClientSize = new Size(720, 560);
        MinimumSize = new Size(620, 500);
        _errors = DialogLayout.Errors(this);

        var root = DialogLayout.Table(2, autoSize: false);
        root.Dock = DockStyle.Fill;
        DialogLayout.AddColumns(root, DialogLayout.FillColumn(), DialogLayout.AutoColumn());

        _list = ListViewHelpers.CreateDetailsList(multiSelect: false);
        _list.Margin = new Padding(3);
        ListViewHelpers.AddColumn(_list, "On", 40);
        ListViewHelpers.AddColumn(_list, "Group", 130);
        ListViewHelpers.AddColumn(_list, "Field", 80);
        ListViewHelpers.AddColumn(_list, "Pattern", 220);
        ListViewHelpers.AddColumn(_list, "Action", 75);
        ListViewHelpers.AddColumn(_list, "Color", 75);
        ListViewHelpers.FillColumn(_list, ColPattern, 120);
        _list.SelectedIndexChanged += (_, _) => QueueSelectionUpdate();
        _list.DoubleClick += (_, _) => EditSelected();
        _list.KeyDown += OnListKeyDown;

        var add = DialogLayout.Button("&Add", (_, _) => AddRule(), minWidth: 96);
        _edit = DialogLayout.Button("&Edit", (_, _) => EditSelected(), minWidth: 96);
        _remove = DialogLayout.Button("&Remove", (_, _) => RemoveSelected(), minWidth: 96);
        _up = DialogLayout.Button("Move &Up", (_, _) => MoveSelected(-1), minWidth: 96);
        _down = DialogLayout.Button("Move &Down", (_, _) => MoveSelected(1), minWidth: 96);
        _up.Margin = new Padding(3, 15, 3, 3);
        var buttons = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = Padding.Empty,
            Dock = DockStyle.Fill,
        };
        foreach (var button in new[] { add, _edit, _remove, _up, _down })
        {
            button.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            buttons.Controls.Add(button);
        }

        int row = DialogLayout.AddRow(root, SizeType.Percent, 100);
        DialogLayout.Place(root, _list, 0, row);
        DialogLayout.Place(root, buttons, 1, row);

        var order = DialogLayout.Hint("Rules are checked from top to bottom: a post is hidden when an enabled hide rule "
            + "matches it, and the first matching highlight rule sets its color.", maxWidth: 680);
        order.Margin = new Padding(3, 2, 3, 2);
        DialogLayout.Place(root, order, 0, DialogLayout.AddRow(root), 2);

        // ---- Editor of the selected rule ----
        _editor = new GroupBox
        {
            Text = "Selected rule",
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(8, 4, 8, 6),
            Margin = new Padding(3, 6, 3, 3),
        };
        var editor = DialogLayout.Table(4);
        editor.Dock = DockStyle.Fill;
        DialogLayout.AddColumns(editor, DialogLayout.AutoColumn(), DialogLayout.FillColumn(), DialogLayout.AutoColumn(),
            DialogLayout.FixedColumn(DialogLayout.ErrorColumnWidth));

        _enabled = DialogLayout.Check("E&nabled", false);
        DialogLayout.Place(editor, _enabled, 0, DialogLayout.AddRow(editor), 3);

        row = DialogLayout.AddRow(editor);
        DialogLayout.Place(editor, DialogLayout.FieldLabel("&Group:"), 0, row);
        _group = DialogLayout.TextBox(200);
        DialogLayout.Place(editor, _group, 1, row);
        _thisGroup = DialogLayout.Button("&This group", (_, _) => _group.Text = _currentGroup ?? "*", minWidth: 90);
        DialogLayout.Place(editor, _thisGroup, 2, row);
        _groupHint = DialogLayout.Hint("", maxWidth: 560);
        _groupHint.Margin = new Padding(3, 0, 3, 4);
        DialogLayout.Place(editor, _groupHint, 1, DialogLayout.AddRow(editor), 2);

        _field = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 140, Anchor = AnchorStyles.Left };
        _field.Items.AddRange(FieldNames);
        _action = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 110, Anchor = AnchorStyles.Left };
        _action.Items.AddRange(new object[] { "Hide", "Highlight" });
        var actionLabel = DialogLayout.FieldLabel("Act&ion:");
        actionLabel.Margin = new Padding(16, 0, 3, 0);
        row = DialogLayout.AddRow(editor);
        DialogLayout.Place(editor, DialogLayout.FieldLabel("&Field:"), 0, row);
        DialogLayout.Place(editor, DialogLayout.Flow(_field, actionLabel, _action), 1, row, 2);

        row = DialogLayout.AddRow(editor);
        DialogLayout.Place(editor, DialogLayout.FieldLabel("&Pattern:"), 0, row);
        _pattern = DialogLayout.TextBox(300);
        DialogLayout.Place(editor, _pattern, 1, row, 2);
        _patternHint = DialogLayout.Hint("", maxWidth: 560);
        _patternHint.Margin = new Padding(3, 0, 3, 4);
        DialogLayout.Place(editor, _patternHint, 1, DialogLayout.AddRow(editor), 2);

        row = DialogLayout.AddRow(editor);
        _colorLabel = DialogLayout.FieldLabel("&Color:");
        DialogLayout.Place(editor, _colorLabel, 0, row);
        _swatch = new Panel
        {
            Size = new Size(32, 18),
            BorderStyle = BorderStyle.FixedSingle,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(3, 3, 6, 3),
        };
        _colorText = DialogLayout.Paragraph("");
        _colorText.MinimumSize = new Size(130, 0);
        _chooseColor = DialogLayout.Button("Choose...", (_, _) => ChooseColor());
        _defaultColor = DialogLayout.Button("Defau&lt", (_, _) => SetColor(null));
        DialogLayout.Place(editor, DialogLayout.Flow(_swatch, _colorText, _chooseColor, _defaultColor), 1, row, 2);

        _editor.Controls.Add(editor);
        DialogLayout.Place(root, _editor, 0, DialogLayout.AddRow(root), 2);

        var ok = DialogLayout.Button("OK", OnOkClick);
        var cancel = DialogLayout.Button("Cancel");
        cancel.DialogResult = DialogResult.Cancel;
        DialogLayout.Place(root, DialogLayout.ButtonBar([], ok, cancel), 0, DialogLayout.AddRow(root), 2);

        Controls.Add(root);
        AcceptButton = ok;
        CancelButton = cancel;

        _enabled.CheckedChanged += (_, _) => EditRule(rule => rule.Enabled = _enabled.Checked);
        _group.TextChanged += (_, _) =>
        {
            EditRule(rule => rule.GroupPattern = _group.Text);
            _errors.SetError(_thisGroup, "");
            UpdateGroupHint();
        };
        _group.Leave += (_, _) => ShowErrors();
        _field.SelectedIndexChanged += (_, _) =>
        {
            if (_field.SelectedIndex >= 0) EditRule(rule => rule.Field = Fields[_field.SelectedIndex]);
            UpdatePatternHint();
            if (!_loading && _pattern.Text.Trim().Length > 0) ShowErrors();
        };
        _action.SelectedIndexChanged += (_, _) =>
        {
            if (_action.SelectedIndex >= 0)
            {
                EditRule(rule => rule.Action = _action.SelectedIndex == 1 ? FilterAction.Highlight : FilterAction.Hide);
            }
            _errors.SetError(_action, "");
            UpdateColorRow();
        };
        _pattern.TextChanged += (_, _) =>
        {
            EditRule(rule => rule.Pattern = _pattern.Text);
            _errors.SetError(_pattern, "");
        };
        _pattern.Leave += (_, _) => ShowErrors();

        ResumeLayout(false);
        PerformLayout();

        RefreshList(_rules.FirstOrDefault());
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _list.Focus();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _errors.Dispose();
        base.Dispose(disposing);
    }

    private FilterRule? Selected => _list.SelectedItems.Count > 0 ? _list.SelectedItems[0].Tag as FilterRule : null;

    // ---- List ---------------------------------------------------------------------------------

    private void RefreshList(FilterRule? select)
    {
        _list.BeginUpdate();
        try
        {
            _list.Items.Clear();
            foreach (var rule in _rules)
            {
                var item = new ListViewItem(["", "", "", "", "", ""]) { Tag = rule, UseItemStyleForSubItems = false };
                FillItem(item, rule);
                _list.Items.Add(item);
                if (ReferenceEquals(rule, select))
                {
                    item.Selected = true;
                    item.Focused = true;
                }
            }
        }
        finally
        {
            _list.EndUpdate();
        }
        if (_list.SelectedItems.Count > 0) _list.SelectedItems[0].EnsureVisible();
        LoadEditor();
        UpdateButtons();
    }

    private void FillItem(ListViewItem item, FilterRule rule)
    {
        Color fore = rule.Enabled ? _list.ForeColor : SystemColors.GrayText;
        int field = Array.IndexOf(Fields, rule.Field);
        item.SubItems[ColEnabled].Text = rule.Enabled ? "Yes" : "No";
        item.SubItems[ColGroup].Text = string.IsNullOrWhiteSpace(rule.GroupPattern) ? "*" : rule.GroupPattern.Trim();
        item.SubItems[ColField].Text = field >= 0 ? FieldShortNames[field] : "?";
        item.SubItems[ColPattern].Text = rule.Pattern ?? "";
        item.SubItems[ColAction].Text = rule.Action switch
        {
            FilterAction.Hide => "Hide",
            FilterAction.Highlight => "Highlight",
            _ => "?",
        };
        for (int i = 0; i < ColColor; i++) item.SubItems[i].ForeColor = fore;

        var cell = item.SubItems[ColColor];
        if (rule.Action == FilterAction.Highlight && TryParseColor(rule.Color, out Color color))
        {
            cell.Text = ToHtml(color);
            cell.BackColor = color;
            cell.ForeColor = ContrastColor(color);
        }
        else
        {
            cell.Text = rule.Action == FilterAction.Highlight ? "Default" : "";
            cell.BackColor = _list.BackColor;
            cell.ForeColor = fore;
        }
    }

    private void UpdateItem(FilterRule rule)
    {
        int index = _rules.IndexOf(rule);
        if (index >= 0 && index < _list.Items.Count) FillItem(_list.Items[index], rule);
    }

    private void QueueSelectionUpdate()
    {
        // A selection change raises two events (old item deselected, new one selected): handle them once.
        if (!IsHandleCreated)
        {
            OnSelectionChanged();
            return;
        }
        if (_selectionUpdateQueued) return;
        _selectionUpdateQueued = true;
        BeginInvoke(() =>
        {
            _selectionUpdateQueued = false;
            if (!IsDisposed) OnSelectionChanged();
        });
    }

    private void OnSelectionChanged()
    {
        if (!ReferenceEquals(Selected, _editing)) LoadEditor();
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        int index = Selected is { } rule ? _rules.IndexOf(rule) : -1;
        _edit.Enabled = index >= 0;
        _remove.Enabled = index >= 0;
        _up.Enabled = index > 0;
        _down.Enabled = index >= 0 && index < _rules.Count - 1;
    }

    private void OnListKeyDown(object? sender, KeyEventArgs e)
    {
        switch (ImeKeyHelper.Resolve(_list, e.KeyData))
        {
            case Keys.Delete:
                RemoveSelected();
                break;
            case Keys.Insert:
                AddRule();
                break;
            case Keys.F2:
                EditSelected();
                break;
            case Keys.Space:
                if (Selected is not { } rule) return;
                rule.Enabled = !rule.Enabled;
                UpdateItem(rule);
                if (ReferenceEquals(rule, _editing)) LoadEditor();
                break;
            case Keys.Control | Keys.Up:
                MoveSelected(-1);
                break;
            case Keys.Control | Keys.Down:
                MoveSelected(1);
                break;
            default:
                return;
        }
        e.Handled = true;
        e.SuppressKeyPress = true;
    }

    private void AddRule()
    {
        var rule = new FilterRule
        {
            Enabled = true,
            GroupPattern = _currentGroup ?? "*",
            Field = FilterField.Subject,
            Pattern = "",
            Action = FilterAction.Hide,
        };
        _rules.Add(rule);
        RefreshList(rule);
        _pattern.Focus();
    }

    private void EditSelected()
    {
        if (Selected is null) return;
        _pattern.Focus();
        _pattern.SelectAll();
    }

    private void RemoveSelected()
    {
        if (Selected is not { } rule) return;
        int index = _rules.IndexOf(rule);
        _rules.RemoveAt(index);
        RefreshList(_rules.Count == 0 ? null : _rules[Math.Min(index, _rules.Count - 1)]);
        _list.Focus();
    }

    private void MoveSelected(int delta)
    {
        if (Selected is not { } rule) return;
        int index = _rules.IndexOf(rule);
        int target = index + delta;
        if (index < 0 || target < 0 || target >= _rules.Count) return;
        _rules.RemoveAt(index);
        _rules.Insert(target, rule);
        RefreshList(rule);
    }

    // ---- Editor -------------------------------------------------------------------------------

    private void LoadEditor()
    {
        var rule = Selected;
        _editing = rule;
        _loading = true;
        try
        {
            _errors.Clear();
            _editor.Enabled = rule is not null;
            _enabled.Checked = rule?.Enabled ?? false;
            _group.Text = rule?.GroupPattern ?? "";
            _field.SelectedIndex = rule is null ? -1 : Array.IndexOf(Fields, rule.Field);
            _action.SelectedIndex = rule?.Action switch
            {
                FilterAction.Hide => 0,
                FilterAction.Highlight => 1,
                _ => -1,
            };
            _pattern.Text = rule?.Pattern ?? "";
        }
        finally
        {
            _loading = false;
        }
        _thisGroup.Enabled = _currentGroup is not null;
        UpdateGroupHint();
        UpdatePatternHint();
        UpdateColorRow();
    }

    /// <summary>Applies an editor change to the rule being edited and refreshes its row.</summary>
    private void EditRule(Action<FilterRule> change)
    {
        if (_loading || _editing is not { } rule) return;
        change(rule);
        UpdateItem(rule);
    }

    private void UpdateGroupHint()
    {
        string text = "Wildcards * and ?, or /regex/. * = all groups.";
        if (_editing is not null && _currentGroup is not null && GroupPatternError(_group.Text) is null)
        {
            text += AppliesToGroup(_group.Text, _currentGroup)
                ? $" Applies to {_currentGroup}."
                : $" Does not apply to {_currentGroup}.";
        }
        _groupHint.Text = text;
    }

    private void UpdatePatternHint()
    {
        _patternHint.Text = (_field.SelectedIndex >= 0 ? Fields[_field.SelectedIndex] : FilterField.Subject) switch
        {
            FilterField.SizeMB => "A comparison in MB: >100, <=5, =0, !=0, 10-20; KB, GB and TB may be added (>1.5GB).",
            FilterField.CompletePercent => "A comparison in percent: <100, >=90, 50-99.",
            FilterField.AgeDays => "A comparison in whole days: >30, <=7, 10-20.",
            _ => "Wildcards: * = any text, ? = one character; the whole text must match (*x264*). /regex/ = regular expression.",
        };
    }

    private void UpdateColorRow()
    {
        bool highlight = _editing?.Action == FilterAction.Highlight;
        bool hasColor = TryParseColor(_editing?.Color, out Color color);
        _colorLabel.Enabled = highlight;
        _chooseColor.Enabled = highlight;
        _defaultColor.Enabled = highlight && hasColor;
        _swatch.Visible = highlight && hasColor;
        _swatch.BackColor = hasColor ? color : SystemColors.Window;
        _colorText.Enabled = highlight;
        _colorText.Text = !highlight ? "(highlight rules only)" : hasColor ? ToHtml(color) : "Default highlight";
    }

    private void ChooseColor()
    {
        if (_editing is not { } rule) return;
        using var dialog = new ColorDialog
        {
            AnyColor = true,
            FullOpen = true,
            SolidColorOnly = true,
            Color = TryParseColor(rule.Color, out Color current) ? current : InitialPickColor,
            CustomColors = UsedColors(),
        };
        if (dialog.ShowDialog(this) == DialogResult.OK) SetColor(ToHtml(dialog.Color));
    }

    private void SetColor(string? html)
    {
        if (_editing is not { } rule) return;
        rule.Color = html;
        UpdateItem(rule);
        UpdateColorRow();
    }

    /// <summary>The colors of the other rules as the color dialog's custom colors (COLORREF: 0x00BBGGRR).</summary>
    private int[] UsedColors()
    {
        var colors = new List<int>();
        foreach (var rule in _rules)
        {
            if (!TryParseColor(rule.Color, out Color color)) continue;
            int bgr = color.R | (color.G << 8) | (color.B << 16);
            if (!colors.Contains(bgr)) colors.Add(bgr);
            if (colors.Count == 16) break;
        }
        return colors.ToArray();
    }

    /// <summary>Shows the problems of the rule being edited next to the editor fields.</summary>
    private void ShowErrors()
    {
        if (_editing is not { } rule) return;
        _errors.SetError(_thisGroup, GroupPatternError(rule.GroupPattern) ?? "");
        var problem = FindProblem(rule);
        _errors.SetError(_pattern, problem is { Target: RuleProblemTarget.Pattern } ? problem.Value.Message : "");
        _errors.SetError(_action, problem is { Target: RuleProblemTarget.Action } ? problem.Value.Message : "");
    }

    // ---- Validation ---------------------------------------------------------------------------

    private enum RuleProblemTarget
    {
        Group,
        Field,
        Action,
        Pattern,
    }

    private static (RuleProblemTarget Target, string Message)? FindProblem(FilterRule rule)
    {
        if (GroupPatternError(rule.GroupPattern) is { } groupError) return (RuleProblemTarget.Group, groupError);
        if (Array.IndexOf(Fields, rule.Field) < 0) return (RuleProblemTarget.Field, "Choose the field the rule tests.");
        if (!Enum.IsDefined(rule.Action)) return (RuleProblemTarget.Action, "Choose Hide or Highlight.");

        string pattern = (rule.Pattern ?? "").Trim();
        if (pattern.Length == 0) return (RuleProblemTarget.Pattern, "Enter a pattern.");
        bool textField = rule.Field is FilterField.Subject or FilterField.From or FilterField.FileName;
        if (textField && IsRegex(pattern) && RegexError(pattern[1..^1]) is { } regexError)
        {
            return (RuleProblemTarget.Pattern, regexError);
        }

        // The engine compiles exactly what will be used later; a rule it rejects would be skipped silently.
        var probe = new FilterRule { Enabled = true, GroupPattern = "*", Field = rule.Field, Pattern = pattern, Action = rule.Action };
        if (new FilterRuleEngine([probe], "probe").HasRules) return null;
        return (RuleProblemTarget.Pattern, rule.Field switch
        {
            FilterField.SizeMB => "Enter a size comparison such as >100, <=5, 10-20 or >1.5GB (MB unless a unit is given).",
            FilterField.CompletePercent => "Enter a percentage comparison such as <100, >=90 or 50-99.",
            FilterField.AgeDays => "Enter an age comparison in days such as >30, <=7 or 10-20.",
            _ => "The pattern is too long.",
        });
    }

    private static string? GroupPatternError(string? pattern)
    {
        string value = (pattern ?? "").Trim();
        if (value.Length == 0 || value == "*") return null;
        if (IsRegex(value)) return RegexError(value[1..^1]);
        // A wildcard pattern always matches this name ('*' = nothing, '?' = one character), unless the engine cannot
        // use the pattern at all (too long once converted to a regular expression).
        string sample = value.Replace("*", "", StringComparison.Ordinal).Replace('?', 'x');
        return AppliesToGroup(value, sample) ? null : "The group pattern is too long.";
    }

    private static string? RegexError(string body)
    {
        if (body.Length > MaxPatternLength)
        {
            return $"The regular expression is too long (at most {UiUtil.N(MaxPatternLength)} characters).";
        }
        try
        {
            _ = new Regex(body, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
            return null;
        }
        catch (ArgumentException ex)
        {
            return "Invalid regular expression: " + ex.Message;
        }
        catch (InsufficientExecutionStackException)
        {
            return "The regular expression is too complex.";
        }
    }

    /// <summary>Same rule as the filter engine: "/.../" (at least one character inside) is a regular expression.</summary>
    private static bool IsRegex(string pattern) => pattern.Length >= 3 && pattern[0] == '/' && pattern[^1] == '/';

    private static bool AppliesToGroup(string? groupPattern, string group)
    {
        var probe = new FilterRule
        {
            Enabled = true,
            GroupPattern = groupPattern ?? "",
            Field = FilterField.Subject,
            Pattern = "*",
            Action = FilterAction.Hide,
        };
        return new FilterRuleEngine([probe], group).HasRules;
    }

    private void OnOkClick(object? sender, EventArgs e)
    {
        foreach (var rule in _rules)
        {
            if (FindProblem(rule) is not { } problem) continue;
            RefreshList(rule);
            Control target = problem.Target switch
            {
                RuleProblemTarget.Group => _group,
                RuleProblemTarget.Field => _field,
                RuleProblemTarget.Action => _action,
                _ => _pattern,
            };
            _errors.SetError(problem.Target == RuleProblemTarget.Group ? _thisGroup : target, problem.Message);
            target.Focus();
            if (target is TextBox box) box.SelectAll();
            return;
        }

        var result = _rules.Select(Normalize).ToList();
        bool changed = result.Count != _original.Count || result.Where((rule, i) => !SameRule(rule, _original[i])).Any();
        if (!changed)
        {
            DialogResult = DialogResult.Cancel;
            return;
        }
        try
        {
            // A new list: header loads on other threads may be enumerating the old one.
            _session.Settings.FilterRules = result;
            _session.SaveSettings();
        }
        catch (Exception ex)
        {
            UiUtil.ShowError(this, "Filter Rules", ex);
        }
        DialogResult = DialogResult.OK;
    }

    private static FilterRule Normalize(FilterRule rule)
    {
        var copy = rule.Clone();
        copy.Pattern = (rule.Pattern ?? "").Trim();
        copy.GroupPattern = string.IsNullOrWhiteSpace(rule.GroupPattern) ? "*" : rule.GroupPattern.Trim();
        copy.Color = rule.Action == FilterAction.Highlight && !string.IsNullOrWhiteSpace(rule.Color) ? rule.Color.Trim() : null;
        return copy;
    }

    private static bool SameRule(FilterRule a, FilterRule b) =>
        a.Enabled == b.Enabled
        && a.Field == b.Field
        && a.Action == b.Action
        && string.Equals(a.Pattern, b.Pattern, StringComparison.Ordinal)
        && string.Equals(a.GroupPattern, b.GroupPattern, StringComparison.Ordinal)
        && string.Equals(a.Color, b.Color, StringComparison.Ordinal);

    // ---- Colors -------------------------------------------------------------------------------

    private static bool TryParseColor(string? html, out Color color)
    {
        color = Color.Empty;
        if (string.IsNullOrWhiteSpace(html)) return false;
        try
        {
            color = ColorTranslator.FromHtml(html.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or NotSupportedException)
        {
            return false;
        }
        return !color.IsEmpty;
    }

    private static string ToHtml(Color color) =>
        string.Create(CultureInfo.InvariantCulture, $"#{color.R:X2}{color.G:X2}{color.B:X2}");

    private static Color ContrastColor(Color background) =>
        background.R * 299 + background.G * 587 + background.B * 114 > 150_000 ? Color.Black : Color.White;
}
