using Gleaner.Core.Common;
using Gleaner.Core.Model;
using Gleaner.Core.Nntp;
using Gleaner.Core.Services;
using Gleaner.Util;
using Gleaner.Views;

namespace Gleaner.Dialogs;

/// <summary>
/// The server's group list (LIST ACTIVE): a virtual list with a filter, subscribed-only view, sorting, and
/// Subscribe / Unsubscribe that take effect immediately. Download List refreshes the list from the server.
/// Lists of 100,000+ groups are loaded, filtered and sorted on background tasks.
/// </summary>
public sealed class GroupListDialog : Form
{
    private const int NameColumn = 0;
    private const int ArticlesColumn = 1;
    private const int DescriptionColumn = 2;
    private const int SubscribedColumn = 3;
    private const int FilterDelayMs = 200;
    private const int ConfirmAbove = 50;
    private const int MaxRestoredSelection = 1000;
    private const int MaxScannedSelection = 2000;

    private static readonly string[] ColumnTitles = ["Name", "Articles", "Description", "Subscribed"];

    private readonly AppSession _session;
    private readonly ServerConfig _server;
    private readonly Label _header;
    private readonly TextBox _filter;
    private readonly CheckBox _subscribedOnly;
    private readonly ListView _list;
    private readonly Button _subscribe;
    private readonly Button _unsubscribe;
    private readonly Button _download;
    private readonly Label _status;
    private readonly ProgressBar _progress;
    private readonly System.Windows.Forms.Timer _filterTimer;
    private readonly System.Windows.Forms.Timer _progressTimer;
    private readonly ToolTip _toolTip;
    private readonly LatestProgress<int> _downloadProgress = new();
    private Font? _boldFont;

    private NewsGroupInfo[] _all = [];
    private NewsGroupInfo[] _view = [];
    private int _listCount;
    private HashSet<string> _notInList = new(StringComparer.Ordinal);
    private HashSet<string> _subscribed;
    private DateTime? _timestamp;
    private bool _loading = true;
    private bool _closed;
    private bool _downloading;
    private bool _selectionUpdateQueued;
    private bool _selectFirstAfterFilter;
    private string? _downloadText;
    private int _sortColumn = NameColumn;
    private bool _sortDescending;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _filterCts;
    private CancellationTokenSource? _downloadCts;

    public GroupListDialog(AppSession session, ServerConfig server)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(server);
        _session = session;
        _server = server;
        _subscribed = ReadSubscriptions();

        SuspendLayout();
        DialogLayout.Init(this, $"Group List - {server.DisplayName}", sizable: true);
        ClientSize = new Size(860, 560);
        MinimumSize = new Size(620, 400);

        var table = DialogLayout.Table(2, autoSize: false);
        table.Dock = DockStyle.Fill;
        DialogLayout.AddColumns(table, DialogLayout.FillColumn(), DialogLayout.AutoColumn());

        int row = DialogLayout.AddRow(table);
        _header = DialogLayout.Paragraph("");
        _header.AutoSize = false;
        _header.AutoEllipsis = true;
        _header.Dock = DockStyle.Fill;
        _header.TextAlign = ContentAlignment.MiddleLeft;
        _header.Margin = new Padding(3, 0, 3, 4);
        DialogLayout.Place(table, _header, 0, row, 2);

        row = DialogLayout.AddRow(table);
        var filterRow = DialogLayout.Table(3);
        filterRow.Dock = DockStyle.Fill;
        DialogLayout.AddColumns(filterRow, DialogLayout.AutoColumn(), DialogLayout.FillColumn(), DialogLayout.AutoColumn());
        int filterLine = DialogLayout.AddRow(filterRow);
        _filter = DialogLayout.TextBox(200);
        _filter.PlaceholderText = "part of the name (* and ? are wildcards)";
        _toolTip = new ToolTip();
        _toolTip.SetToolTip(_filter,
            "Shows the groups whose name contains the text; * matches any text and ? one character.\r\n"
            + "A list such as alt.binaries.*,!*.d (! excludes) is matched against whole names.");
        _subscribedOnly = DialogLayout.Check("Subscribed &only", false);
        _subscribedOnly.Margin = new Padding(12, 3, 3, 3);
        DialogLayout.Place(filterRow, DialogLayout.FieldLabel("Fi&lter:"), 0, filterLine);
        DialogLayout.Place(filterRow, _filter, 1, filterLine);
        DialogLayout.Place(filterRow, _subscribedOnly, 2, filterLine);
        DialogLayout.Place(table, filterRow, 0, row, 2);

        row = DialogLayout.AddRow(table, SizeType.Percent, 100);
        _list = ListViewHelpers.CreateDetailsList(multiSelect: true, virtualMode: true);
        _list.Margin = new Padding(3);
        ListViewHelpers.AddColumn(_list, ColumnTitles[NameColumn], 320);
        ListViewHelpers.AddColumn(_list, ColumnTitles[ArticlesColumn], 95, HorizontalAlignment.Right);
        ListViewHelpers.AddColumn(_list, ColumnTitles[DescriptionColumn], 260);
        ListViewHelpers.AddColumn(_list, ColumnTitles[SubscribedColumn], 75, HorizontalAlignment.Center);
        ListViewHelpers.FillColumn(_list, DescriptionColumn, 120);
        _list.RetrieveVirtualItem += OnRetrieveVirtualItem;
        _list.ColumnClick += OnColumnClick;
        _list.SelectedIndexChanged += (_, _) => QueueSelectionUpdate();
        _list.VirtualItemsSelectionRangeChanged += (_, _) => QueueSelectionUpdate();
        _list.MouseDoubleClick += OnListMouseDoubleClick;
        _list.FontChanged += (_, _) => CreateBoldFont();
        DialogLayout.Place(table, _list, 0, row);

        _subscribe = DialogLayout.Button("&Subscribe", (_, _) => SubscribeSelected(), minWidth: 110);
        _unsubscribe = DialogLayout.Button("&Unsubscribe", (_, _) => UnsubscribeSelected(), minWidth: 110);
        _download = DialogLayout.Button("&Download List", OnDownloadClick, minWidth: 110);
        _download.Margin = new Padding(3, 24, 3, 3);
        var buttons = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = Padding.Empty,
            Dock = DockStyle.Fill,
        };
        foreach (var button in new[] { _subscribe, _unsubscribe, _download })
        {
            button.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            buttons.Controls.Add(button);
        }
        DialogLayout.Place(table, buttons, 1, row);

        row = DialogLayout.AddRow(table);
        var statusRow = DialogLayout.Table(2);
        statusRow.Dock = DockStyle.Fill;
        DialogLayout.AddColumns(statusRow, DialogLayout.FillColumn(), DialogLayout.AutoColumn());
        int statusLine = DialogLayout.AddRow(statusRow);
        _status = DialogLayout.Paragraph("");
        _status.AutoEllipsis = true;
        _status.AutoSize = false;
        _status.Dock = DockStyle.Fill;
        _status.TextAlign = ContentAlignment.MiddleLeft;
        _progress = new ProgressBar
        {
            Style = ProgressBarStyle.Marquee,
            MarqueeAnimationSpeed = 30,
            Size = new Size(150, 16),
            Anchor = AnchorStyles.Right,
            Visible = false,
        };
        DialogLayout.Place(statusRow, _status, 0, statusLine);
        DialogLayout.Place(statusRow, _progress, 1, statusLine);
        DialogLayout.Place(table, statusRow, 0, row);

        var close = DialogLayout.Button("Close", minWidth: 110);
        close.DialogResult = DialogResult.Cancel;
        close.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        close.Margin = new Padding(3, 6, 3, 3);
        DialogLayout.Place(table, close, 1, row);

        Controls.Add(table);
        CancelButton = close;

        _filterTimer = new System.Windows.Forms.Timer { Interval = FilterDelayMs };
        _filterTimer.Tick += (_, _) => ApplyFilter();
        _progressTimer = new System.Windows.Forms.Timer { Interval = 200 };
        _progressTimer.Tick += (_, _) => OnProgressTimer();
        _filter.TextChanged += (_, _) => RestartFilterTimer();
        _subscribedOnly.CheckedChanged += (_, _) => ApplyFilter();

        CreateBoldFont();
        UpdateHeader();
        UpdateSortGlyphs();
        UpdateSelectionState();
        ResumeLayout(false);
        PerformLayout();
    }

    private bool Alive => !_closed && !IsDisposed;

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _filter.Focus();
        StartLoad();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _closed = true;
        CancelAll();
        base.OnFormClosed(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _closed = true;
            CancelAll();
            _filterTimer.Dispose();
            _progressTimer.Dispose();
            _toolTip.Dispose();
            _boldFont?.Dispose();
            _boldFont = null;
        }
        base.Dispose(disposing);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (_filter.Focused)
        {
            if (keyData == Keys.Escape && _filter.TextLength > 0)
            {
                _filter.Clear();
                return true;
            }
            if (keyData is Keys.Enter or Keys.Down)
            {
                bool pending = _filterTimer.Enabled || _filterCts is not null;
                if (pending)
                {
                    // The list still shows the previous filter: select the first match once the new one is shown.
                    if (_filterTimer.Enabled) ApplyFilter();
                    _selectFirstAfterFilter = true;
                    _list.Focus();
                    return true;
                }
                if (_view.Length > 0)
                {
                    _list.Focus();
                    if (_list.SelectedIndices.Count == 0) SelectIndex(0);
                    return true;
                }
            }
        }
        else if (_list.Focused)
        {
            switch (keyData)
            {
                case Keys.Enter:
                    ToggleSelected();
                    return true;
                case Keys.Insert:
                    SubscribeSelected();
                    return true;
                case Keys.Delete:
                    UnsubscribeSelected();
                    return true;
            }
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private void CancelAll()
    {
        _filterTimer.Stop();
        _progressTimer.Stop();
        _loadCts?.Cancel();
        _filterCts?.Cancel();
        _downloadCts?.Cancel();
    }

    // ---- Loading -----------------------------------------------------------------------------

    private sealed record GroupListData(NewsGroupInfo[] All, int ListCount, HashSet<string> NotInList);

    private async void StartLoad()
    {
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        try
        {
            var token = cts.Token;
            var subscribed = new HashSet<string>(_subscribed, StringComparer.Ordinal);
            var (data, timestamp) = await Task.Run(() =>
            {
                var groups = _session.GetGroupList(_server);
                var stamp = _session.GetGroupListTimestamp(_server);
                token.ThrowIfCancellationRequested();
                return (BuildList(groups, subscribed), stamp);
            }, token);
            if (!Alive) return;
            _loading = false;
            SetList(data, timestamp);

            if (data.ListCount == 0 && timestamp is null && _downloadCts is null)
            {
                var answer = MessageBox.Show(this,
                    $"There is no group list for {_server.DisplayName} yet.\r\n\r\n"
                    + "Download it now? Large servers carry more than 100,000 groups; this can take a minute.",
                    $"{UiUtil.AppName} - Group List", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button1);
                if (answer == DialogResult.Yes && Alive && _downloadCts is null) await DownloadListAsync();
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (Alive)
            {
                _loading = false;
                UpdateHeader();
                UiUtil.ShowError(this, "Group List", ex);
            }
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts)) _loadCts = null;
            cts.Dispose();
        }
    }

    /// <summary>Sorts the list by name and adds subscribed groups the list does not contain (so they can be managed).</summary>
    private static GroupListData BuildList(IReadOnlyList<NewsGroupInfo> groups, HashSet<string> subscribed)
    {
        var all = new List<NewsGroupInfo>(groups.Count + subscribed.Count);
        var names = new HashSet<string>(groups.Count, StringComparer.Ordinal);
        foreach (var group in groups)
        {
            if (group is null || string.IsNullOrEmpty(group.Name) || !names.Add(group.Name)) continue;
            all.Add(group);
        }
        int listCount = all.Count;
        var notInList = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in subscribed)
        {
            if (names.Contains(name)) continue;
            all.Add(new NewsGroupInfo(name, 0, 0));
            notInList.Add(name);
        }
        var array = all.ToArray();
        Array.Sort(array, CompareNames);
        return new GroupListData(array, listCount, notInList);
    }

    private void SetList(GroupListData data, DateTime? timestamp)
    {
        _all = data.All;
        _listCount = data.ListCount;
        _notInList = data.NotInList;
        _timestamp = timestamp;
        UpdateHeader();
        ApplyFilter();
    }

    private void UpdateHeader()
    {
        if (_loading)
        {
            _header.Text = $"Loading the group list of {_server.DisplayName}...";
        }
        else if (_listCount == 0 && _timestamp is null)
        {
            _header.Text = "No group list yet - click Download List.";
        }
        else
        {
            string when = _timestamp is { } t
                ? $", downloaded {Fmt.Date(DateTime.SpecifyKind(t, DateTimeKind.Utc))}"
                : "";
            _header.Text = $"{UiUtil.Count(_listCount, "group")} on {_server.DisplayName}{when}.";
        }
    }

    // ---- Filtering and sorting ---------------------------------------------------------------

    private void RestartFilterTimer()
    {
        _selectFirstAfterFilter = false;
        _filterTimer.Stop();
        _filterTimer.Start();
    }

    private async void ApplyFilter()
    {
        _filterTimer.Stop();
        _filterCts?.Cancel();
        var cts = new CancellationTokenSource();
        _filterCts = cts;
        try
        {
            var source = _all;
            string text = _filter.Text.Trim();
            HashSet<string>? only = _subscribedOnly.Checked ? new HashSet<string>(_subscribed, StringComparer.Ordinal) : null;
            int column = _sortColumn;
            bool descending = _sortDescending;
            string[] keep = SelectedNames(MaxRestoredSelection);
            var token = cts.Token;
            var (view, selected) = await Task.Run(() => Filter(source, text, only, column, descending, keep, token), token);
            if (token.IsCancellationRequested || !Alive) return;
            ShowView(view, selected);
            if (_selectFirstAfterFilter)
            {
                _selectFirstAfterFilter = false;
                if (_list.ContainsFocus)
                {
                    // Nothing matched: back to the filter text, as if the key had been pressed after the filter.
                    if (view.Length == 0) _filter.Focus();
                    else if (_list.SelectedIndices.Count == 0) SelectIndex(0);
                }
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // A newer filter replaced this one; it shows the list (and selects the first match when asked to).
        }
        catch (Exception ex)
        {
            _selectFirstAfterFilter = false;
            if (Alive) _status.Text = "Filtering failed: " + UiUtil.Unwrap(ex);
        }
        finally
        {
            if (ReferenceEquals(_filterCts, cts)) _filterCts = null;
            cts.Dispose();
        }
    }

    private static (NewsGroupInfo[] View, int[] Selected) Filter(NewsGroupInfo[] source, string text, HashSet<string>? only,
        int column, bool descending, string[] keepSelected, CancellationToken ct)
    {
        // A single pattern finds the names that contain it, like plain text does; a list (or "!") is an RFC 3977
        // wildmat matched against whole names.
        bool isList = text.Contains(',') || text.StartsWith('!');
        string? wildmat = isList ? text
            : text.AsSpan().IndexOfAny('*', '?') >= 0 ? "*" + text.Trim('*') + "*"
            : null;
        var result = text.Length == 0 && only is null ? new List<NewsGroupInfo>(source) : new List<NewsGroupInfo>();
        if (text.Length > 0 || only is not null)
        {
            for (int i = 0; i < source.Length; i++)
            {
                if ((i & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
                var group = source[i];
                if (only is not null && !only.Contains(group.Name)) continue;
                if (text.Length > 0 && !(wildmat is not null
                        ? Wildmat.IsMatch(wildmat, group.Name, ignoreCase: true)
                        : group.Name.Contains(text, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }
                result.Add(group);
            }
        }
        ct.ThrowIfCancellationRequested();

        var view = result.ToArray();
        if (column == ArticlesColumn) Array.Sort(view, descending ? (a, b) => CompareArticles(b, a) : CompareArticles);
        else if (descending) Array.Reverse(view);

        int[] selected = [];
        if (keepSelected.Length > 0)
        {
            var wanted = new HashSet<string>(keepSelected, StringComparer.Ordinal);
            var found = new List<int>(keepSelected.Length);
            for (int i = 0; i < view.Length && found.Count < wanted.Count; i++)
            {
                if (wanted.Contains(view[i].Name)) found.Add(i);
            }
            selected = found.ToArray();
        }
        return (view, selected);
    }

    private static int CompareNames(NewsGroupInfo a, NewsGroupInfo b)
    {
        int c = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        return c != 0 ? c : string.CompareOrdinal(a.Name, b.Name);
    }

    private static int CompareArticles(NewsGroupInfo a, NewsGroupInfo b)
    {
        int c = a.EstimatedCount.CompareTo(b.EstimatedCount);
        return c != 0 ? c : CompareNames(a, b);
    }

    private void ShowView(NewsGroupInfo[] view, int[] selected)
    {
        _list.BeginUpdate();
        try
        {
            _list.SelectedIndices.Clear();
            _view = view;
            _list.VirtualListSize = view.Length;
            foreach (int index in selected) _list.SelectedIndices.Add(index);
            if (selected.Length > 0)
            {
                _list.FocusedItem = _list.Items[selected[0]];
                _list.EnsureVisible(selected[0]);
            }
        }
        finally
        {
            _list.EndUpdate();
        }
        _list.Invalidate();
        UpdateSelectionState();
    }

    private void OnColumnClick(object? sender, ColumnClickEventArgs e)
    {
        if (e.Column is not (NameColumn or ArticlesColumn)) return;
        if (_sortColumn == e.Column)
        {
            _sortDescending = !_sortDescending;
        }
        else
        {
            _sortColumn = e.Column;
            _sortDescending = e.Column == ArticlesColumn;
        }
        UpdateSortGlyphs();
        ApplyFilter();
    }

    private void UpdateSortGlyphs()
    {
        foreach (int column in new[] { NameColumn, ArticlesColumn })
        {
            string glyph = column != _sortColumn ? "" : _sortDescending ? " ▼" : " ▲";
            _list.Columns[column].Text = ColumnTitles[column] + glyph;
        }
    }

    // ---- List rendering ----------------------------------------------------------------------

    private void OnRetrieveVirtualItem(object? sender, RetrieveVirtualItemEventArgs e)
    {
        var view = _view;
        if ((uint)e.ItemIndex >= (uint)view.Length)
        {
            e.Item = new ListViewItem(["", "", "", ""]);
            return;
        }
        var group = view[e.ItemIndex];
        bool subscribed = _subscribed.Contains(group.Name);
        bool missing = _notInList.Contains(group.Name);
        var item = new ListViewItem(
        [
            group.Name,
            missing ? "" : UiUtil.N(group.EstimatedCount),
            missing ? "(not in the server's group list)" : OneLine(group.Description),
            subscribed ? "✓" : "",
        ]);
        if (subscribed && _boldFont is not null) item.Font = _boldFont;
        if (missing) item.ForeColor = SystemColors.GrayText;
        e.Item = item;
    }

    private static string OneLine(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return text.AsSpan().IndexOfAny('\r', '\n', '\t') < 0 ? text : text.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
    }

    private void CreateBoldFont()
    {
        _boldFont?.Dispose();
        _boldFont = new Font(_list.Font, FontStyle.Bold);
        _list.Invalidate();
    }

    // ---- Selection and subscriptions ---------------------------------------------------------

    private void SelectIndex(int index)
    {
        if ((uint)index >= (uint)_view.Length) return;
        _list.SelectedIndices.Clear();
        _list.SelectedIndices.Add(index);
        _list.FocusedItem = _list.Items[index];
        _list.EnsureVisible(index);
    }

    private List<NewsGroupInfo> SelectedGroups()
    {
        var view = _view;
        var result = new List<NewsGroupInfo>();
        foreach (int index in ListViewHelpers.SelectedIndices(_list))
        {
            if ((uint)index < (uint)view.Length) result.Add(view[index]);
        }
        return result;
    }

    private string[] SelectedNames(int limit)
    {
        var view = _view;
        int count = _list.SelectedIndices.Count;
        if (count == 0 || count > limit) return [];
        var names = new List<string>(count);
        foreach (int index in ListViewHelpers.SelectedIndices(_list))
        {
            if ((uint)index < (uint)view.Length) names.Add(view[index].Name);
        }
        return names.ToArray();
    }

    /// <summary>Selection events arrive once per item; update the buttons once per message-loop turn.</summary>
    private void QueueSelectionUpdate()
    {
        if (_selectionUpdateQueued || !IsHandleCreated) return;
        _selectionUpdateQueued = true;
        BeginInvoke(() =>
        {
            _selectionUpdateQueued = false;
            if (Alive) UpdateSelectionState();
        });
    }

    private void UpdateSelectionState()
    {
        int selected = _list.SelectedIndices.Count;
        bool canSubscribe = false, canUnsubscribe = false;
        if (selected > MaxScannedSelection)
        {
            canSubscribe = canUnsubscribe = true;
        }
        else if (selected > 0)
        {
            var view = _view;
            foreach (int index in ListViewHelpers.SelectedIndices(_list))
            {
                if ((uint)index >= (uint)view.Length) continue;
                if (_subscribed.Contains(view[index].Name)) canUnsubscribe = true;
                else canSubscribe = true;
                if (canSubscribe && canUnsubscribe) break;
            }
        }
        _subscribe.Enabled = canSubscribe;
        _unsubscribe.Enabled = canUnsubscribe;
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        if (_downloadText is not null)
        {
            _status.Text = _downloadText;
            return;
        }
        string text = $"Showing {UiUtil.N(_view.Length)} of {UiUtil.Count(_all.Length, "group")}, {UiUtil.N(_subscribed.Count)} subscribed";
        int selected = _list.SelectedIndices.Count;
        if (selected > 0) text += $", {UiUtil.N(selected)} selected";
        _status.Text = text + ".";
    }

    private HashSet<string> ReadSubscriptions()
    {
        var server = _session.Settings.FindServer(_server.Id) ?? _server;
        return new HashSet<string>(server.SubscribedGroups, StringComparer.Ordinal);
    }

    private void AfterSubscriptionChange()
    {
        _subscribed = ReadSubscriptions();
        if (_subscribedOnly.Checked) ApplyFilter();
        else _list.Invalidate();
        UpdateSelectionState();
    }

    private void ToggleSelected()
    {
        var groups = SelectedGroups();
        if (groups.Count == 0) return;
        if (groups.All(g => _subscribed.Contains(g.Name))) Unsubscribe(groups.Select(g => g.Name).ToList());
        else Subscribe(groups.Where(g => !_subscribed.Contains(g.Name)).Select(g => g.Name).ToList());
    }

    private void SubscribeSelected() =>
        Subscribe(SelectedGroups().Where(g => !_subscribed.Contains(g.Name)).Select(g => g.Name).ToList());

    private void UnsubscribeSelected() =>
        Unsubscribe(SelectedGroups().Where(g => _subscribed.Contains(g.Name)).Select(g => g.Name).ToList());

    private void OnListMouseDoubleClick(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        var item = _list.HitTest(e.Location).Item;
        if (item is null || (uint)item.Index >= (uint)_view.Length) return;
        string name = _view[item.Index].Name;
        if (_subscribed.Contains(name)) Unsubscribe([name]);
        else Subscribe([name]);
    }

    private void Subscribe(List<string> names)
    {
        if (names.Count == 0) return;
        if (names.Count > ConfirmAbove
            && !UiUtil.Confirm(this, $"Subscribe to {UiUtil.N(names.Count)} groups?", "Subscribe"))
        {
            return;
        }
        int done = 0;
        try
        {
            foreach (var name in names)
            {
                _session.Subscribe(_server, name);
                done++;
            }
        }
        catch (Exception ex)
        {
            UiUtil.ShowError(this, "Subscribe", ex);
        }
        finally
        {
            AfterSubscriptionChange();
        }
        if (done > 0 && _downloadText is null)
        {
            _status.Text = done == 1 ? $"Subscribed to {names[0]}." : $"Subscribed to {UiUtil.N(done)} groups.";
        }
    }

    private void Unsubscribe(List<string> names)
    {
        if (names.Count == 0) return;
        string heading = names.Count == 1 ? $"Unsubscribe from {names[0]}?" : $"Unsubscribe from {UiUtil.N(names.Count)} groups?";
        bool? deleteCache = Prompts.ConfirmWithOption(this, heading,
            "The downloaded headers and read marks stay on disk unless you delete them.",
            "Unsubscribe", "Also delete the cached headers", optionChecked: false, TaskDialogIcon.Information);
        if (deleteCache is not bool delete) return;
        int done = 0;
        try
        {
            foreach (var name in names)
            {
                _session.Unsubscribe(_server, name, delete);
                done++;
            }
        }
        catch (Exception ex)
        {
            UiUtil.ShowError(this, "Unsubscribe", ex);
        }
        finally
        {
            AfterSubscriptionChange();
        }
        if (done > 0 && _downloadText is null)
        {
            _status.Text = done == 1 ? $"Unsubscribed from {names[0]}." : $"Unsubscribed from {UiUtil.N(done)} groups.";
        }
    }

    // ---- Download ----------------------------------------------------------------------------

    private async void OnDownloadClick(object? sender, EventArgs e)
    {
        try
        {
            if (_downloadCts is not null)
            {
                _downloadCts.Cancel();
                return;
            }
            await DownloadListAsync();
        }
        catch (Exception ex)
        {
            if (Alive) UiUtil.ShowError(this, "Download List", ex);
        }
    }

    private async Task DownloadListAsync()
    {
        var cts = new CancellationTokenSource();
        _downloadCts = cts;
        try
        {
            _downloadProgress.Reset();
            SetDownloading(true);
            var token = cts.Token;
            var progress = _downloadProgress;
            var groups = await Task.Run(() => _session.DownloadGroupListAsync(_server, progress, token), token);
            var subscribed = new HashSet<string>(_subscribed, StringComparer.Ordinal);
            var data = await Task.Run(() => BuildList(groups, subscribed), token);
            if (!Alive) return;
            _loading = false;
            SetDownloading(false);
            SetList(data, DateTime.UtcNow);
            _status.Text = $"Downloaded {UiUtil.Count(data.ListCount, "group")}.";
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            if (Alive)
            {
                SetDownloading(false);
                _status.Text = "Download cancelled.";
            }
        }
        catch (Exception ex)
        {
            if (Alive)
            {
                SetDownloading(false);
                _status.Text = "Download failed.";
                UiUtil.ShowError(this, "Download List", ex);
            }
        }
        finally
        {
            if (ReferenceEquals(_downloadCts, cts)) _downloadCts = null;
            cts.Dispose();
            if (Alive) SetDownloading(false);
        }
    }

    private void SetDownloading(bool on)
    {
        if (on == _downloading) return;
        _downloading = on;
        _download.Text = on ? "S&top" : "&Download List";
        _progress.Visible = on;
        _progressTimer.Enabled = on;
        _downloadText = on ? "Downloading the group list..." : null;
        UpdateStatus();
    }

    private void OnProgressTimer()
    {
        if (!_downloadProgress.TryTake(out int received) || _downloadText is null) return;
        _downloadText = $"Downloading the group list... {UiUtil.Count(received, "group")} received";
        UpdateStatus();
    }
}
