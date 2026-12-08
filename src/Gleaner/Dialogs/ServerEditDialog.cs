using System.ComponentModel;
using Gleaner.Core.Model;
using Gleaner.Core.Services;
using Gleaner.Util;

namespace Gleaner.Dialogs;

/// <summary>
/// Edits one news server. The values are written into <see cref="Server"/> only when the user confirms with OK
/// (callers pass a clone when they need to compare or discard). Test connects with the current field values.
/// </summary>
public sealed class ServerEditDialog : Form
{
    private const int PlainPort = 119;
    private const int SslPort = 563;

    private readonly AppSession _session;
    private readonly TextBox _name;
    private readonly TextBox _host;
    private readonly NumericUpDown _port;
    private readonly CheckBox _ssl;
    private readonly CheckBox _allowInvalid;
    private readonly TextBox _username;
    private readonly TextBox _password;
    private readonly CheckBox _clearPassword;
    private readonly NumericUpDown _connections;
    private readonly NumericUpDown _priority;
    private readonly NumericUpDown _timeout;
    private readonly CheckBox _compression;
    private readonly CheckBox _enabled;
    private readonly TextBox _testOutput;
    private readonly Button _test;
    private readonly ErrorProvider _errors;
    private readonly ToolTip _toolTip;
    private CancellationTokenSource? _testCts;

    public ServerEditDialog(AppSession session, ServerConfig server)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(server);
        _session = session;
        Server = server;
        bool isNew = session.Settings.FindServer(server.Id) is null;
        bool hasPassword = !string.IsNullOrEmpty(server.ProtectedPassword);

        SuspendLayout();
        DialogLayout.Init(this, isNew ? "Add Server" : $"Edit Server - {server.DisplayName}", sizable: false);
        _errors = DialogLayout.Errors(this);
        _toolTip = new ToolTip();

        var table = DialogLayout.Table(3);
        table.Dock = DockStyle.Fill;
        DialogLayout.AddColumns(table, DialogLayout.AutoColumn(), DialogLayout.FillColumn(),
            DialogLayout.FixedColumn(DialogLayout.ErrorColumnWidth));

        _name = DialogLayout.TextBox(280);
        _name.Text = server.Name;
        AddField(table, "&Name:", _name);

        _host = DialogLayout.TextBox(280);
        _host.Text = server.Host;
        _host.TextChanged += (_, _) => _errors.SetError(_host, "");
        AddField(table, "&Host:", _host);

        _port = DialogLayout.Number(1, 65535, server.Port, width: 80, thousands: false);
        _ssl = DialogLayout.Check("Use &SSL/TLS", server.UseSsl);
        _ssl.Margin = new Padding(12, 3, 3, 3);
        AddField(table, "&Port:", DialogLayout.Flow(_port, _ssl));

        _allowInvalid = DialogLayout.Check("Allow &invalid certificate", server.AllowInvalidCertificate);
        _toolTip.SetToolTip(_allowInvalid,
            "Accepts any certificate, including a forged one, so the connection can be intercepted.\r\n"
            + "Only use it for a server you trust that has a self-signed certificate.");
        AddField(table, "", _allowInvalid);

        _username = DialogLayout.TextBox(280);
        _username.Text = server.Username ?? "";
        AddField(table, "&Username:", _username);

        _password = DialogLayout.TextBox(280);
        _password.UseSystemPasswordChar = true;
        _password.PlaceholderText = hasPassword ? "(stored - leave empty to keep it)" : "";
        AddField(table, "Pass&word:", _password);

        _clearPassword = DialogLayout.Check("&Clear the stored password", false);
        _clearPassword.Visible = hasPassword;
        AddField(table, "", _clearPassword);

        _connections = DialogLayout.Number(1, 100, server.Connections, width: 70, thousands: false);
        AddField(table, "C&onnections:", DialogLayout.Flow(_connections, DialogLayout.Hint("shared by downloads and browsing")));

        _priority = DialogLayout.Number(0, 9, server.Priority, width: 70, thousands: false);
        AddField(table, "P&riority:", DialogLayout.Flow(_priority, DialogLayout.Hint("0 = primary, higher = fill server")));

        _timeout = DialogLayout.Number(5, 600, server.TimeoutSeconds, width: 70, thousands: false);
        AddField(table, "Ti&meout:", DialogLayout.Flow(_timeout, DialogLayout.Hint("seconds")));

        _compression = DialogLayout.Check("Use COMPRESS &DEFLATE (RFC 8054) when the server offers it", server.UseHeaderCompression);
        _toolTip.SetToolTip(_compression,
            "Compresses the whole connection, downloads included, when the server lists COMPRESS DEFLATE in its capabilities.\r\n"
            + "XFEATURE COMPRESS GZIP (header-only compression of some servers) is not supported. Test shows whether it is used.");
        AddField(table, "", _compression);

        _enabled = DialogLayout.Check("Ena&bled", server.Enabled);
        AddField(table, "", _enabled);

        int row = DialogLayout.AddRow(table);
        _testOutput = DialogLayout.ReportBox(76);
        _testOutput.Margin = new Padding(3, 8, 3, 3);
        _testOutput.Text = "Test connects with the values above (nothing is saved).";
        DialogLayout.Place(table, _testOutput, 0, row, 2);

        _test = DialogLayout.Button("&Test", OnTestClick);
        var ok = DialogLayout.Button("OK", OnOkClick);
        var cancel = DialogLayout.Button("Cancel");
        cancel.DialogResult = DialogResult.Cancel;
        row = DialogLayout.AddRow(table);
        DialogLayout.Place(table, DialogLayout.ButtonBar([_test], ok, cancel), 0, row, 2);

        Controls.Add(table);
        AcceptButton = ok;
        CancelButton = cancel;

        _ssl.CheckedChanged += (_, _) => OnSslChanged();
        _password.TextChanged += (_, _) => UpdatePasswordState();
        UpdateCertificateState();
        UpdatePasswordState();
        ResumeLayout(false);
        PerformLayout();
    }

    /// <summary>The server being edited; updated only when the dialog is closed with OK.</summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public ServerConfig Server { get; }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        (string.IsNullOrWhiteSpace(_host.Text) ? _host : _name).Focus();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _testCts?.Cancel();
        base.OnFormClosed(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _testCts?.Cancel();
            _errors.Dispose();
            _toolTip.Dispose();
        }
        base.Dispose(disposing);
    }

    private static void AddField(TableLayoutPanel table, string label, Control field)
    {
        int row = DialogLayout.AddRow(table);
        if (label.Length > 0) DialogLayout.Place(table, DialogLayout.FieldLabel(label), 0, row);
        DialogLayout.Place(table, field, 1, row);
    }

    private void OnSslChanged()
    {
        int port = (int)_port.Value;
        if (_ssl.Checked && port == PlainPort) _port.Value = SslPort;
        else if (!_ssl.Checked && port == SslPort) _port.Value = PlainPort;
        UpdateCertificateState();
    }

    private void UpdateCertificateState() => _allowInvalid.Enabled = _ssl.Checked;

    private void UpdatePasswordState()
    {
        bool typed = _password.TextLength > 0;
        _clearPassword.Enabled = !typed;
        if (typed) _clearPassword.Checked = false;
    }

    private bool ValidateFields()
    {
        _errors.Clear();
        string host = _host.Text.Trim();
        string? error = null;
        if (host.Length == 0)
        {
            error = "Enter the host name of the news server, e.g. news.example.com.";
        }
        else if (Uri.CheckHostName(host.Replace('_', '-')) == UriHostNameType.Unknown)
        {
            error = "Enter only a host name or IP address (no \"news://\" prefix, no port, no spaces).";
        }
        if (error is null) return true;
        _errors.SetError(_host, error);
        _host.Focus();
        _host.SelectAll();
        return false;
    }

    /// <summary>Writes the field values into <paramref name="target"/>.</summary>
    private void ApplyTo(ServerConfig target)
    {
        target.Name = _name.Text.Trim();
        target.Host = _host.Text.Trim();
        target.Port = (int)_port.Value;
        target.UseSsl = _ssl.Checked;
        target.AllowInvalidCertificate = _ssl.Checked && _allowInvalid.Checked;
        target.Username = string.IsNullOrWhiteSpace(_username.Text) ? null : _username.Text.Trim();
        if (_password.TextLength > 0) target.SetPassword(_password.Text);
        else if (_clearPassword.Checked) target.SetPassword(null);
        target.Connections = (int)_connections.Value;
        target.Priority = (int)_priority.Value;
        target.TimeoutSeconds = (int)_timeout.Value;
        target.UseHeaderCompression = _compression.Checked;
        target.Enabled = _enabled.Checked;
    }

    /// <summary>
    /// Copies the settings this dialog edits from <paramref name="from"/> into <paramref name="to"/>: everything except
    /// the identity (Id) and the subscriptions, which only the session changes. Callers that edited a clone use it to
    /// update the live instance in place: open groups, connection pools, downloads and the main window keep references
    /// to it, so replacing it in the settings would leave them with the old values.
    /// </summary>
    internal static void CopySettings(ServerConfig from, ServerConfig to)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        to.Name = from.Name;
        to.Host = from.Host;
        to.Port = from.Port;
        to.UseSsl = from.UseSsl;
        to.AllowInvalidCertificate = from.AllowInvalidCertificate;
        to.Username = from.Username;
        to.ProtectedPassword = from.ProtectedPassword;
        to.Connections = from.Connections;
        to.Priority = from.Priority;
        to.Enabled = from.Enabled;
        to.TimeoutSeconds = from.TimeoutSeconds;
        to.UseHeaderCompression = from.UseHeaderCompression;
    }

    private void OnOkClick(object? sender, EventArgs e)
    {
        if (!ValidateFields()) return;
        try
        {
            ApplyTo(Server);
        }
        catch (Exception ex)
        {
            UiUtil.ShowError(this, Text, ex);
            return;
        }
        _testCts?.Cancel();
        DialogResult = DialogResult.OK;
    }

    private async void OnTestClick(object? sender, EventArgs e)
    {
        if (_testCts is not null)
        {
            _testCts.Cancel();
            return;
        }
        if (!ValidateFields()) return;

        CancellationTokenSource? cts = null;
        try
        {
            var probe = Server.Clone();
            ApplyTo(probe);
            cts = new CancellationTokenSource();
            _testCts = cts;
            _test.Text = "S&top";
            _testOutput.Text = $"Connecting to {probe.Host}:{probe.Port}{(probe.UseSsl ? " (SSL)" : "")}...";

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
            _testOutput.Text = AddCompressionNote(report, probe.UseHeaderCompression).ReplaceLineEndings("\r\n");
        }
        catch (Exception ex)
        {
            if (!IsDisposed) UiUtil.ShowError(this, "Test Connection", ex);
        }
        finally
        {
            if (cts is not null)
            {
                if (ReferenceEquals(_testCts, cts)) _testCts = null;
                cts.Dispose();
            }
            if (!IsDisposed) _test.Text = "&Test";
        }
    }

    /// <summary>
    /// Completes a successful test report (it starts with "Greeting:") when the compression option is on but the session
    /// was not compressed: the report only has a "Compression: yes" line when it was. The note says whether the server
    /// does not offer COMPRESS DEFLATE or offered it and enabling it failed (the log has the reason).
    /// </summary>
    internal static string AddCompressionNote(string report, bool compressionWanted)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (!compressionWanted || !report.StartsWith("Greeting:", StringComparison.Ordinal)) return report;
        var lines = report.ReplaceLineEndings("\n").Split('\n').ToList();
        if (lines.Any(line => line.StartsWith("Compression:", StringComparison.Ordinal))) return report;

        const string CapabilitiesPrefix = "Capabilities: ";
        int at = lines.FindIndex(line => line.StartsWith(CapabilitiesPrefix, StringComparison.Ordinal));
        bool offered = at >= 0 && lines[at][CapabilitiesPrefix.Length..].Split(", ").Any(IsCompressDeflate);
        string note = offered
            ? "Compression: no (the server offers COMPRESS DEFLATE, but enabling it failed: see the log)"
            : "Compression: no (the server does not offer COMPRESS DEFLATE)";
        lines.Insert(at >= 0 ? at + 1 : lines.Count, note);
        return string.Join("\n", lines);
    }

    private static bool IsCompressDeflate(string capability)
    {
        var words = capability.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length > 1 && words[0].Equals("COMPRESS", StringComparison.OrdinalIgnoreCase)
               && words.Skip(1).Any(word => word.Equals("DEFLATE", StringComparison.OrdinalIgnoreCase));
    }
}
