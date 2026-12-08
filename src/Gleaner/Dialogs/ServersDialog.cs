using System.Globalization;
using Gleaner.Core.Model;
using Gleaner.Core.Services;
using Gleaner.Util;
using Gleaner.Views;

namespace Gleaner.Dialogs;

/// <summary>
/// The server list: add, edit, remove, reorder and test servers. Works on clones; OK applies them to
/// <see cref="AppSettings.Servers"/> and calls <see cref="AppSession.ApplySettings"/>, Cancel discards everything.
/// </summary>
public sealed class ServersDialog : Form
{
    private readonly AppSession _session;
    private readonly List<ServerConfig> _servers;
    private readonly ListView _list;
    private readonly Button _edit;
    private readonly Button _remove;
    private readonly Button _up;
    private readonly Button _down;
    private readonly Button _test;
    private readonly TextBox _testOutput;
    private CancellationTokenSource? _testCts;

    public ServersDialog(AppSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        _session = session;
        _servers = session.Settings.Servers.Select(s => s.Clone()).ToList();

        SuspendLayout();
        DialogLayout.Init(this, "Servers", sizable: true);
        ClientSize = new Size(820, 430);
        MinimumSize = new Size(600, 360);

        var table = DialogLayout.Table(2, autoSize: false);
        table.Dock = DockStyle.Fill;
        DialogLayout.AddColumns(table, DialogLayout.FillColumn(), DialogLayout.AutoColumn());

        _list = ListViewHelpers.CreateDetailsList(multiSelect: false);
        _list.Margin = new Padding(3);
        ListViewHelpers.AddColumn(_list, "Name", 160);
        ListViewHelpers.AddColumn(_list, "Host:Port", 170);
        ListViewHelpers.AddColumn(_list, "SSL", 40);
        ListViewHelpers.AddColumn(_list, "User", 90);
        ListViewHelpers.AddColumn(_list, "Connections", 80, HorizontalAlignment.Right);
        ListViewHelpers.AddColumn(_list, "Priority", 60, HorizontalAlignment.Right);
        ListViewHelpers.AddColumn(_list, "Enabled", 60);
        ListViewHelpers.FillColumn(_list, 0, 100);
        _list.SelectedIndexChanged += (_, _) => UpdateButtons();
        _list.DoubleClick += (_, _) => EditSelected();
        _list.KeyDown += OnListKeyDown;

        var add = DialogLayout.Button("&Add...", (_, _) => AddServer(), minWidth: 96);
        _edit = DialogLayout.Button("&Edit...", (_, _) => EditSelected(), minWidth: 96);
        _remove = DialogLayout.Button("&Remove", (_, _) => RemoveSelected(), minWidth: 96);
        _up = DialogLayout.Button("Move &Up", (_, _) => MoveSelected(-1), minWidth: 96);
        _down = DialogLayout.Button("Move &Down", (_, _) => MoveSelected(1), minWidth: 96);
        _test = DialogLayout.Button("&Test", OnTestClick, minWidth: 96);
        _up.Margin = new Padding(3, 15, 3, 3);
        _test.Margin = new Padding(3, 15, 3, 3);
        var buttons = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = Padding.Empty,
            Dock = DockStyle.Fill,
        };
        foreach (var button in new[] { add, _edit, _remove, _up, _down, _test })
        {
            button.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            buttons.Controls.Add(button);
        }

        int row = DialogLayout.AddRow(table, SizeType.Percent, 100);
        DialogLayout.Place(table, _list, 0, row);
        DialogLayout.Place(table, buttons, 1, row);

        row = DialogLayout.AddRow(table);
        var outputLabel = DialogLayout.FieldLabel("Connection test:");
        outputLabel.Margin = new Padding(3, 8, 3, 0);
        DialogLayout.Place(table, outputLabel, 0, row, 2);

        row = DialogLayout.AddRow(table, SizeType.Absolute, 80);
        _testOutput = DialogLayout.ReportBox(80);
        _testOutput.Text = "Select a server and click Test to check its connection with the current values.";
        DialogLayout.Place(table, _testOutput, 0, row, 2);

        var ok = DialogLayout.Button("OK", OnOkClick);
        var cancel = DialogLayout.Button("Cancel");
        cancel.DialogResult = DialogResult.Cancel;
        row = DialogLayout.AddRow(table);
        DialogLayout.Place(table, DialogLayout.ButtonBar([], ok, cancel), 0, row, 2);

        Controls.Add(table);
        AcceptButton = ok;
        CancelButton = cancel;
        ResumeLayout(false);
        PerformLayout();

        RefreshList(_servers.FirstOrDefault());
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _list.Focus();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _testCts?.Cancel();
        base.OnFormClosed(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _testCts?.Cancel();
        base.Dispose(disposing);
    }

    private ServerConfig? Selected => _list.SelectedItems.Count > 0 ? _list.SelectedItems[0].Tag as ServerConfig : null;

    private void RefreshList(ServerConfig? select)
    {
        _list.BeginUpdate();
        try
        {
            _list.Items.Clear();
            foreach (var server in _servers)
            {
                var item = new ListViewItem(
                [
                    server.DisplayName,
                    $"{server.Host}:{server.Port.ToString(CultureInfo.InvariantCulture)}",
                    server.UseSsl ? "Yes" : "No",
                    server.Username ?? "",
                    server.Connections.ToString(CultureInfo.InvariantCulture),
                    server.Priority.ToString(CultureInfo.InvariantCulture),
                    server.Enabled ? "Yes" : "No",
                ])
                {
                    Tag = server,
                };
                if (!server.Enabled) item.ForeColor = SystemColors.GrayText;
                _list.Items.Add(item);
                if (ReferenceEquals(server, select))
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
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        var server = Selected;
        int index = server is null ? -1 : _servers.IndexOf(server);
        _edit.Enabled = server is not null;
        _remove.Enabled = server is not null;
        _test.Enabled = server is not null || _testCts is not null;
        _up.Enabled = index > 0;
        _down.Enabled = index >= 0 && index < _servers.Count - 1;
    }

    private void OnListKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.KeyData)
        {
            case Keys.Delete:
                RemoveSelected();
                break;
            case Keys.Insert:
                AddServer();
                break;
            case Keys.F2:
                EditSelected();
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

    private void AddServer()
    {
        var server = new ServerConfig();
        using var dialog = new ServerEditDialog(_session, server);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        _servers.Add(server);
        RefreshList(server);
    }

    private void EditSelected()
    {
        if (Selected is not { } server) return;
        using var dialog = new ServerEditDialog(_session, server);
        if (dialog.ShowDialog(this) == DialogResult.OK) RefreshList(server);
    }

    private void RemoveSelected()
    {
        if (Selected is not { } server) return;
        string message = $"Remove the server \"{server.DisplayName}\"?";
        int groups = server.SubscribedGroups.Count;
        if (groups > 0)
        {
            message += groups == 1
                ? "\r\n\r\nIts subscribed group is removed as well."
                : $"\r\n\r\nIts {UiUtil.N(groups)} subscribed groups are removed as well.";
        }
        if (!UiUtil.Confirm(this, message, "Remove Server")) return;
        _testCts?.Cancel();
        int index = _servers.IndexOf(server);
        _servers.RemoveAt(index);
        RefreshList(_servers.Count == 0 ? null : _servers[Math.Min(index, _servers.Count - 1)]);
    }

    private void MoveSelected(int delta)
    {
        if (Selected is not { } server) return;
        int index = _servers.IndexOf(server);
        int target = index + delta;
        if (index < 0 || target < 0 || target >= _servers.Count) return;
        _servers.RemoveAt(index);
        _servers.Insert(target, server);
        RefreshList(server);
    }

    private async void OnTestClick(object? sender, EventArgs e)
    {
        if (_testCts is not null)
        {
            _testCts.Cancel();
            return;
        }
        if (Selected is not { } server) return;

        // Test a copy: the user may edit the server while the test is running.
        var probe = server.Clone();
        var cts = new CancellationTokenSource();
        _testCts = cts;
        try
        {
            _test.Text = "S&top";
            _testOutput.Text = $"Connecting to {probe.DisplayName} ({probe.Host}:{probe.Port})...";
            string report;
            try
            {
                var token = cts.Token;
                report = await Task.Run(() => _session.TestServerAsync(probe, token), token);
                if (string.IsNullOrWhiteSpace(report)) report = "Connected.";
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                report = "Test cancelled.";
            }
            catch (Exception ex)
            {
                report = "Connection failed: " + UiUtil.Unwrap(ex);
            }
            if (IsDisposed) return;
            _testOutput.Text = $"{probe.DisplayName}:\r\n{report.ReplaceLineEndings("\r\n")}";
        }
        catch (Exception ex)
        {
            if (!IsDisposed) UiUtil.ShowError(this, "Test Connection", ex);
        }
        finally
        {
            if (ReferenceEquals(_testCts, cts)) _testCts = null;
            cts.Dispose();
            if (!IsDisposed)
            {
                _test.Text = "&Test";
                UpdateButtons();
            }
        }
    }

    private void OnOkClick(object? sender, EventArgs e)
    {
        _testCts?.Cancel();
        var settings = _session.Settings;
        var live = new Dictionary<Guid, ServerConfig>();
        foreach (var server in settings.Servers) live.TryAdd(server.Id, server);
        var result = new List<ServerConfig>(_servers.Count);
        foreach (var edited in _servers)
        {
            if (live.TryGetValue(edited.Id, out var current))
            {
                // Update the existing instance: open groups, pools and the main window keep references to it.
                ServerEditDialog.CopySettings(edited, current);
                result.Add(current);
            }
            else
            {
                result.Add(edited);
            }
        }

        try
        {
            settings.Servers = result;
            _session.ApplySettings();
        }
        catch (Exception ex)
        {
            UiUtil.ShowError(this, "Servers", ex);
        }
        DialogResult = DialogResult.OK;
    }
}
