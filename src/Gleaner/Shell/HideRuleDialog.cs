using Gleaner.Core.Model;
using Gleaner.Core.Services;
using Gleaner.Util;

namespace Gleaner.Shell;

/// <summary>
/// "Hide Posts Like This…": creates a Hide filter rule pre-filled from the selected post (<see cref="HidePatterns"/>)
/// and shows how many posts of the group the pattern matches, counted on a worker while the pattern is edited.
/// </summary>
internal sealed class HideRuleDialog : Form
{
    private const int PatternWidth = 380;

    private readonly GroupData _group;
    private readonly string _subjectPattern;
    private readonly string _fromPattern;
    private readonly ComboBox _field;
    private readonly TextBox _pattern;
    private readonly CheckBox _thisGroupOnly;
    private readonly Label _matches;
    private readonly System.Windows.Forms.Timer _countTimer = new() { Interval = 300 };
    private Task<PostItem[]>? _posts;
    private CancellationTokenSource? _countCts;
    private bool _patternEdited;
    private bool _settingPattern;

    public HideRuleDialog(GroupData group, PostItem post)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(post);
        _group = group;
        _subjectPattern = HidePatterns.ForSubject(post);
        _fromPattern = HidePatterns.ForFrom(post);

        SuspendLayout();
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "Hide Posts Like This";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = false;
        MaximizeBox = false;
        ShowInTaskbar = false;
        ShowIcon = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(10);

        var table = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Fill };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, PatternWidth));

        _field = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
        _field.Items.AddRange(["Subject", "From"]);
        _field.SelectedIndex = 0;
        _field.SelectedIndexChanged += (_, _) => OnFieldChanged();

        // Created before the pattern text is set: TextChanged restarts the count.
        _matches = new Label { AutoSize = true, MaximumSize = new Size(PatternWidth, 0), Margin = new Padding(3, 3, 3, 6) };
        _countTimer.Tick += (_, _) => CountMatches();

        _pattern = new TextBox { Dock = DockStyle.Fill };
        _pattern.TextChanged += (_, _) =>
        {
            if (!_settingPattern) _patternEdited = true;
            RestartCount();
        };
        SetPattern(_subjectPattern);

        _thisGroupOnly = new CheckBox { Text = $"Only in {group.Name}", AutoSize = true, Checked = true };

        var hint = new Label
        {
            Text = "Wildcards: * and ?. Write /regex/ for a regular expression.",
            AutoSize = true,
            ForeColor = SystemColors.GrayText,
        };

        table.Controls.Add(new Label { Text = "Field:", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 0);
        table.Controls.Add(_field, 1, 0);
        table.Controls.Add(new Label { Text = "Pattern:", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 1);
        table.Controls.Add(_pattern, 1, 1);
        table.Controls.Add(hint, 1, 2);
        table.Controls.Add(_matches, 1, 3);
        table.Controls.Add(_thisGroupOnly, 1, 4);

        var ok = new Button { Text = "OK", AutoSize = true, MinimumSize = new Size(80, 0) };
        ok.Click += (_, _) => Accept();
        var cancel = new Button { Text = "Cancel", AutoSize = true, MinimumSize = new Size(80, 0), DialogResult = DialogResult.Cancel };
        var buttons = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            Dock = DockStyle.Fill,
            Padding = new Padding(0, 8, 0, 0),
        };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(ok);
        table.Controls.Add(buttons, 0, 5);
        table.SetColumnSpan(buttons, 2);

        Controls.Add(table);
        AcceptButton = ok;
        CancelButton = cancel;
        ResumeLayout(false);
        PerformLayout();
    }

    /// <summary>The new rule after OK, else null.</summary>
    public FilterRule? Rule { get; private set; }

    private FilterField SelectedField => _field.SelectedIndex == 1 ? FilterField.From : FilterField.Subject;

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        CountMatches();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _countTimer.Stop();
        _countCts?.Cancel();
        base.OnFormClosed(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _countTimer.Dispose();
            _countCts?.Cancel();
        }
        base.Dispose(disposing);
    }

    private void SetPattern(string text)
    {
        _settingPattern = true;
        try
        {
            _pattern.Text = text;
        }
        finally
        {
            _settingPattern = false;
        }
    }

    private void OnFieldChanged()
    {
        if (!_patternEdited) SetPattern(SelectedField == FilterField.From ? _fromPattern : _subjectPattern);
        RestartCount();
    }

    private void RestartCount()
    {
        _countCts?.Cancel();
        _countTimer.Stop();
        _countTimer.Start();
    }

    /// <summary>Counts the posts of the group the pattern matches (the post list is copied once, on a worker).</summary>
    private async void CountMatches()
    {
        _countTimer.Stop();
        _countCts?.Cancel();
        var cts = new CancellationTokenSource();
        _countCts = cts;
        try
        {
            string pattern = _pattern.Text.Trim();
            var field = SelectedField;
            if (HidePatterns.Validate(pattern, field) is { } error)
            {
                _matches.Text = pattern.Length == 0 ? "" : error;
                return;
            }
            _matches.Text = "Counting matching posts...";
            _posts ??= Task.Run(() => _group.GetPostsSnapshot());
            var posts = await _posts;
            if (cts.IsCancellationRequested) return;
            int count = await Task.Run(() => HidePatterns.CountMatches(pattern, field, posts, cts.Token), cts.Token);
            if (cts.IsCancellationRequested || IsDisposed) return;
            _matches.Text = count == posts.Length && count > 1
                ? $"Matches all {UiUtil.N(count)} posts in this group."
                : $"Matches {UiUtil.N(count)} of {UiUtil.Count(posts.Length, "post")} in this group.";
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Superseded by an edit, or the dialog closed.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!IsDisposed && !cts.IsCancellationRequested)
            {
                _matches.Text = $"The matching posts could not be counted: {UiUtil.Unwrap(ex)}";
            }
        }
        finally
        {
            if (ReferenceEquals(_countCts, cts)) _countCts = null;
            cts.Dispose();
        }
    }

    private void Accept()
    {
        var pattern = _pattern.Text.Trim();
        var field = SelectedField;
        if (HidePatterns.Validate(pattern, field) is { } error)
        {
            UiUtil.ShowError(this, "Hide Posts Like This", error);
            _pattern.Focus();
            return;
        }
        Rule = new FilterRule
        {
            Enabled = true,
            GroupPattern = _thisGroupOnly.Checked ? _group.Name : "*",
            Field = field,
            Pattern = pattern,
            Action = FilterAction.Hide,
        };
        DialogResult = DialogResult.OK;
    }
}
