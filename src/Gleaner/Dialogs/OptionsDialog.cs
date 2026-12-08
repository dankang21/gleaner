using System.Globalization;
using System.Text;
using Gleaner.Core.Common;
using Gleaner.Core.Decoding;
using Gleaner.Core.Model;
using Gleaner.Core.PostProcess;
using Gleaner.Core.Services;
using Gleaner.Util;

namespace Gleaner.Dialogs;

/// <summary>
/// Program options in five tabs (Downloads, Headers, Post-processing, Display, NZB). The controls hold copies of the
/// values; OK validates them, writes them into <see cref="AppSession.Settings"/> and calls
/// <see cref="AppSession.ApplySettings"/>. Cancel changes nothing.
/// </summary>
public sealed class OptionsDialog : Form
{
    private const string SystemDefaultCharset = "(System default)";

    /// <summary>The watch folder's error when it is the download folder: it depends on both fields.</summary>
    private const string WatchIsDownloadFolder = "Use a folder other than the download folder.";

    private static readonly string[] Charsets =
    [
        SystemDefaultCharset, "utf-8", "iso-8859-1", "windows-1252", "iso-8859-2", "windows-1251", "koi8-r",
        "shift_jis", "gb2312", "big5", "euc-kr",
    ];

    // Unique instance: HeaderDecoder.GetEncoding returns the given fallback object for unknown charsets.
    private static readonly Encoding UnknownCharset = new UTF8Encoding(false);
    private static readonly Lazy<bool> CodePagesRegistered = new(() =>
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return true;
    });

    private readonly AppSession _session;
    private readonly TabControl _tabs;
    private readonly ErrorProvider _errors;

    // Downloads
    private readonly TextBox _downloadFolder;
    private readonly Button _browseDownloadFolder;
    private readonly CheckBox _subfolderPerJob;
    private readonly CheckBox _singleFilesFlat;
    private readonly NumericUpDown _speedLimit;
    private readonly NumericUpDown _segmentRetries;
    private readonly NumericUpDown _minFreeDisk;
    private readonly CheckBox _par2OnDemand;
    private readonly CheckBox _autoAddPar2;
    private readonly TextBox _watchFolder;
    private readonly Button _browseWatchFolder;

    // Headers
    private readonly NumericUpDown _chunkSize;
    private readonly NumericUpDown _headerConnections;
    private readonly NumericUpDown _defaultHeaderCount;
    private readonly NumericUpDown _promptThreshold;
    private readonly NumericUpDown _expireDays;
    private readonly ComboBox _charset;

    // Post-processing
    private readonly CheckBox _verify;
    private readonly CheckBox _repair;
    private readonly CheckBox _extract;
    private readonly CheckBox _deleteArchives;
    private readonly CheckBox _deletePar2;
    private readonly ToolRow _sevenZip;
    private readonly ToolRow _unrar;

    // Display
    private readonly Button _listFontButton;
    private readonly Button _bodyFontButton;
    private readonly CheckBox _showRead;
    private readonly CheckBox _showIncomplete;
    private readonly CheckBox _binariesOnly;
    private readonly CheckBox _groupBySet;
    private readonly CheckBox _minimizeToTray;
    private readonly CheckBox _notifyOnComplete;
    private readonly CheckBox _confirmExit;
    private string _listFont;
    private string _bodyFont;

    public OptionsDialog(AppSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        _session = session;
        var s = session.Settings;
        _listFont = s.ListFont;
        _bodyFont = s.BodyFont;

        SuspendLayout();
        DialogLayout.Init(this, "Options", sizable: false);
        AutoSize = false;
        ClientSize = new Size(560, 420);
        _errors = DialogLayout.Errors(this);

        _tabs = new TabControl { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 3) };

        // ---- Downloads ----
        var t = NewPage("Downloads");
        _downloadFolder = DialogLayout.TextBox(300);
        _downloadFolder.Text = s.DownloadFolder;
        _browseDownloadFolder = DialogLayout.Button("Bro&wse...", (_, _) => BrowseFolder(_downloadFolder, "Folder for finished downloads"));
        FieldRow(t, "&Download folder:", _downloadFolder, _browseDownloadFolder);
        _subfolderPerJob = CheckRow(t, "Create a &subfolder for every download job", s.SubfolderPerJob);
        _singleFilesFlat = CheckRow(t, "Save single &files directly in the download folder", s.SaveSingleFilesFlat);
        _speedLimit = DialogLayout.Number(0, 10_000_000, s.SpeedLimitKBps, width: 100);
        FieldRow(t, "Speed &limit:", DialogLayout.Flow(_speedLimit, DialogLayout.Hint("KB/s (0 = unlimited)")));
        _segmentRetries = DialogLayout.Number(0, 20, s.SegmentRetries, width: 100, thousands: false);
        FieldRow(t, "Segment &retries:", DialogLayout.Flow(_segmentRetries, DialogLayout.Hint("before the next server is tried")));
        _minFreeDisk = DialogLayout.Number(0, 100_000_000, s.MinFreeDiskMB, width: 100);
        FieldRow(t, "Minimum free dis&k:", DialogLayout.Flow(_minFreeDisk, DialogLayout.Hint("MB (downloads pause below this)")));
        _par2OnDemand = CheckRow(t, "Download PAR2 recovery &volumes only when a repair needs them", s.DownloadPar2VolumesOnDemand);
        _autoAddPar2 = CheckRow(t, "Queue the PAR2 files of a post set &automatically", s.AutoAddPar2ForSets);
        _downloadFolder.TextChanged += (_, _) => _errors.SetError(_browseDownloadFolder, "");

        // ---- Headers ----
        t = NewPage("Headers");
        _chunkSize = DialogLayout.Number(1_000, 200_000, s.HeaderChunkSize, width: 110);
        FieldRow(t, "&Chunk size:", DialogLayout.Flow(_chunkSize, DialogLayout.Hint("headers per XOVER request")));
        _headerConnections = DialogLayout.Number(1, 16, s.HeaderConnections, width: 110, thousands: false);
        FieldRow(t, "Header c&onnections:", DialogLayout.Flow(_headerConnections, DialogLayout.Hint("per group (limited by the server's connections)")));
        _defaultHeaderCount = DialogLayout.Number(1_000, 100_000_000, s.DefaultHeaderCount, width: 110);
        FieldRow(t, "&Default count:", DialogLayout.Flow(_defaultHeaderCount, DialogLayout.Hint("headers for a first visit and for \"Last N\"")));
        _promptThreshold = DialogLayout.Number(0, 100_000_000, s.HeaderPromptThreshold, width: 110);
        FieldRow(t, "&Ask first above:", DialogLayout.Flow(_promptThreshold, DialogLayout.Hint("new headers (0 = always ask)")));
        _expireDays = DialogLayout.Number(0, 36_500, s.HeaderExpireDays, width: 110);
        FieldRow(t, "&Expire after:", DialogLayout.Flow(_expireDays, DialogLayout.Hint("days (0 = keep cached headers)")));
        _charset = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDown,
            Width = 180,
            Anchor = AnchorStyles.Left,
            AutoCompleteMode = AutoCompleteMode.SuggestAppend,
            AutoCompleteSource = AutoCompleteSource.ListItems,
        };
        _charset.Items.AddRange(Charsets);
        _charset.Text = string.IsNullOrWhiteSpace(s.FallbackCharset) ? SystemDefaultCharset : s.FallbackCharset.Trim();
        _charset.TextChanged += (_, _) => _errors.SetError(_charset, "");
        FieldRow(t, "Fallback c&harset:", _charset);
        HintRow(t, "Used for headers and names that are not valid UTF-8. " + SystemDefaultCharset
            + $" is the Windows code page for non-Unicode programs ({DescribeSystemCodePage()} on this computer).");

        // ---- Post-processing ----
        t = NewPage("Post-processing");
        _verify = CheckRow(t, "&Verify finished downloads with PAR2", s.AutoVerifyPar2);
        _repair = CheckRow(t, "&Repair damaged files with PAR2", s.AutoRepair);
        _extract = CheckRow(t, "E&xtract archives", s.AutoExtract);
        _deleteArchives = CheckRow(t, "Delete &archives after a successful extraction", s.DeleteArchivesAfterExtract);
        _deletePar2 = CheckRow(t, "Delete PAR2 files after &success", s.DeletePar2AfterSuccess);
        _sevenZip = AddToolRow(t, "&7-Zip:", s.SevenZipPath, "7z.exe", ExternalTools.FindSevenZip);
        _unrar = AddToolRow(t, "&UnRAR:", s.UnrarPath, "UnRAR.exe", ExternalTools.FindUnrar);
        HintRow(t, "Leave a program empty to find it automatically. RAR and 7z archives need 7-Zip or UnRAR; "
            + "ZIP archives and PAR2 repair work without them.");

        // ---- Display ----
        t = NewPage("Display");
        _listFontButton = DialogLayout.Button(_listFont, (_, _) => ChooseFont(body: false), minWidth: 220);
        _listFontButton.AutoEllipsis = true;
        FieldRow(t, "&List font:", _listFontButton);
        _bodyFontButton = DialogLayout.Button(_bodyFont, (_, _) => ChooseFont(body: true), minWidth: 220);
        _bodyFontButton.AutoEllipsis = true;
        FieldRow(t, "&Body font:", _bodyFontButton);
        _showRead = CheckRow(t, "Show &read posts", s.ShowRead);
        _showIncomplete = CheckRow(t, "Show &incomplete posts", s.ShowIncomplete);
        _binariesOnly = CheckRow(t, "Binaries &only", s.BinariesOnly);
        _groupBySet = CheckRow(t, "&Group files by post set", s.GroupBySet);
        _minimizeToTray = CheckRow(t, "&Minimize to the notification area", s.MinimizeToTray);
        _notifyOnComplete = CheckRow(t, "&Notify when a download finishes", s.NotifyOnComplete);
        _confirmExit = CheckRow(t, "&Confirm exit while downloading", s.ConfirmOnExitWhileDownloading);

        // ---- NZB ----
        t = NewPage("NZB");
        _watchFolder = DialogLayout.TextBox(300);
        _watchFolder.Text = s.NzbWatchFolder ?? "";
        _watchFolder.PlaceholderText = "(off)";
        _browseWatchFolder = DialogLayout.Button("&Browse...", (_, _) => BrowseFolder(_watchFolder, "Folder watched for NZB files"));
        FieldRow(t, "&Watch folder:", _watchFolder, _browseWatchFolder);
        HintRow(t, "NZB files saved in this folder are added to the download queue automatically. "
            + "Leave it empty to turn this off. Single NZB files can be imported with File > Import NZB... (Ctrl+O).");
        _watchFolder.TextChanged += (_, _) => _errors.SetError(_browseWatchFolder, "");
        // Like an edit of the watch folder, an edit of the download folder takes back the error that names both.
        _downloadFolder.TextChanged += (_, _) =>
        {
            if (_errors.GetError(_browseWatchFolder) == WatchIsDownloadFolder) _errors.SetError(_browseWatchFolder, "");
        };

        var ok = DialogLayout.Button("OK", OnOkClick);
        var cancel = DialogLayout.Button("Cancel");
        cancel.DialogResult = DialogResult.Cancel;

        var root = DialogLayout.Table(1, autoSize: false);
        root.Dock = DockStyle.Fill;
        DialogLayout.AddColumns(root, DialogLayout.FillColumn());
        DialogLayout.Place(root, _tabs, 0, DialogLayout.AddRow(root, SizeType.Percent, 100));
        DialogLayout.Place(root, DialogLayout.ButtonBar([], ok, cancel), 0, DialogLayout.AddRow(root));
        Controls.Add(root);
        AcceptButton = ok;
        CancelButton = cancel;
        ResumeLayout(false);
        PerformLayout();
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        FitToContent();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _errors.Dispose();
        base.Dispose(disposing);
    }

    // ---- Layout -------------------------------------------------------------------------------

    private TableLayoutPanel NewPage(string title)
    {
        var page = new TabPage(title) { Padding = new Padding(8), UseVisualStyleBackColor = true, AutoScroll = true };
        var table = DialogLayout.Table(5);
        table.Dock = DockStyle.Top;
        DialogLayout.AddColumns(table, DialogLayout.AutoColumn(), DialogLayout.FillColumn(), DialogLayout.AutoColumn(),
            DialogLayout.AutoColumn(), DialogLayout.FixedColumn(DialogLayout.ErrorColumnWidth));
        page.Controls.Add(table);
        _tabs.TabPages.Add(page);
        return table;
    }

    private static void FieldRow(TableLayoutPanel table, string label, Control field, Control? button1 = null, Control? button2 = null)
    {
        int row = DialogLayout.AddRow(table);
        DialogLayout.Place(table, DialogLayout.FieldLabel(label), 0, row);
        DialogLayout.Place(table, field, 1, row, button1 is null ? 3 : 1);
        if (button1 is not null) DialogLayout.Place(table, button1, 2, row, button2 is null ? 2 : 1);
        if (button2 is not null) DialogLayout.Place(table, button2, 3, row);
    }

    private static CheckBox CheckRow(TableLayoutPanel table, string text, bool value)
    {
        var check = DialogLayout.Check(text, value);
        DialogLayout.Place(table, check, 0, DialogLayout.AddRow(table), 4);
        return check;
    }

    private static void HintRow(TableLayoutPanel table, string text)
    {
        var hint = DialogLayout.Hint(text, maxWidth: 480);
        hint.Margin = new Padding(3, 2, 3, 6);
        DialogLayout.Place(table, hint, 0, DialogLayout.AddRow(table), 4);
    }

    /// <summary>Grows (or shrinks) the dialog so the largest tab page fits without scrolling.</summary>
    private void FitToContent()
    {
        var needed = Size.Empty;
        foreach (TabPage page in _tabs.TabPages)
        {
            if (page.Controls.Count == 0) continue;
            Size preferred = page.Controls[0].GetPreferredSize(Size.Empty) + page.Padding.Size;
            needed = new Size(Math.Max(needed.Width, preferred.Width), Math.Max(needed.Height, preferred.Height));
        }
        if (needed.IsEmpty) return;

        Size chrome = _tabs.Size - _tabs.DisplayRectangle.Size;
        Size tabs = needed + chrome;
        tabs.Width = Math.Max(tabs.Width, LogicalToDeviceUnits(520));
        Size client = ClientSize + (tabs - _tabs.Size);
        Rectangle area = Screen.FromControl(this).WorkingArea;
        Size frame = Size - ClientSize;
        client.Width = Math.Min(client.Width, area.Width - frame.Width);
        client.Height = Math.Min(client.Height, area.Height - frame.Height);
        ClientSize = client;
    }

    // ---- Folders, tools and fonts -------------------------------------------------------------

    private void BrowseFolder(TextBox box, string description)
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = description,
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true,
        };
        string current = ExpandPath(box.Text);
        if (current.Length > 0 && Path.IsPathFullyQualified(current)) dialog.InitialDirectory = current;
        if (dialog.ShowKeepingCurrentFolder(this) == DialogResult.OK) box.Text = dialog.SelectedPath;
    }

    private sealed class ToolRow(TextBox path, Button detect, Label status)
    {
        public TextBox Path { get; } = path;
        public Button Detect { get; } = detect;
        public Label Status { get; } = status;
    }

    private ToolRow AddToolRow(TableLayoutPanel table, string label, string? value, string exeName, Func<AppSettings, string?> find)
    {
        var box = DialogLayout.TextBox(260);
        box.Text = value ?? "";
        box.PlaceholderText = "(automatic)";
        var status = DialogLayout.Hint("");
        status.Visible = false;
        var browse = DialogLayout.Button("Browse...", minWidth: 80);
        var detect = DialogLayout.Button("Detect", minWidth: 70);
        var row = new ToolRow(box, detect, status);
        browse.Click += (_, _) => BrowseTool(box, exeName);
        detect.Click += (_, _) => DetectTool(row, find);
        box.TextChanged += (_, _) =>
        {
            _errors.SetError(detect, "");
            status.Visible = false;
        };
        FieldRow(table, label, box, browse, detect);
        DialogLayout.Place(table, status, 1, DialogLayout.AddRow(table), 3);
        return row;
    }

    private void BrowseTool(TextBox box, string exeName)
    {
        using var dialog = new OpenFileDialog
        {
            Title = $"Locate {exeName}",
            Filter = "Programs (*.exe)|*.exe|All files (*.*)|*.*",
            FileName = exeName,
            CheckFileExists = true,
            RestoreDirectory = true,
        };
        string current = ExpandPath(box.Text);
        try
        {
            string? dir = current.Length > 0 && Path.IsPathFullyQualified(current) ? Path.GetDirectoryName(current) : null;
            if (!string.IsNullOrEmpty(dir)) dialog.InitialDirectory = dir;
        }
        catch (ArgumentException)
        {
            // Malformed path in the box: start in the default folder.
        }
        if (dialog.ShowDialog(this) == DialogResult.OK) box.Text = dialog.FileName;
    }

    private async void DetectTool(ToolRow row, Func<AppSettings, string?> find)
    {
        row.Detect.Enabled = false;
        row.Status.Text = "Searching...";
        row.Status.Visible = true;
        try
        {
            // A temporary settings object without configured paths makes the lookup search the usual places.
            var probe = new AppSettings { SevenZipPath = null, UnrarPath = null };
            string? found = await Task.Run(() => find(probe));
            if (IsDisposed) return;
            if (found is null)
            {
                row.Status.Text = "not found";
            }
            else
            {
                row.Path.Text = found;
                row.Status.Text = "found";
                row.Status.Visible = true;
            }
        }
        catch (Exception ex)
        {
            if (!IsDisposed) row.Status.Text = "Detection failed: " + UiUtil.Unwrap(ex);
        }
        finally
        {
            if (!IsDisposed) row.Detect.Enabled = true;
        }
    }

    private void ChooseFont(bool body)
    {
        string spec = body ? _bodyFont : _listFont;
        using var fallback = new Font(body ? FontFamily.GenericMonospace : FontFamily.GenericSansSerif, 9F);
        Font current = UiUtil.ParseFont(spec, fallback);
        try
        {
            using var dialog = new FontDialog
            {
                Font = current,
                ShowEffects = false,
                AllowVerticalFonts = false,
                FontMustExist = true,
            };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            Font chosen = dialog.Font;
            string formatted = UiUtil.FormatFont(chosen);
            if (!ReferenceEquals(chosen, current) && !ReferenceEquals(chosen, fallback) && !ReferenceEquals(chosen, Control.DefaultFont))
            {
                chosen.Dispose();
            }
            if (body)
            {
                _bodyFont = formatted;
                _bodyFontButton.Text = formatted;
            }
            else
            {
                _listFont = formatted;
                _listFontButton.Text = formatted;
            }
        }
        catch (Exception ex)
        {
            UiUtil.ShowError(this, "Font", ex);
        }
        finally
        {
            if (!ReferenceEquals(current, fallback)) current.Dispose();
        }
    }

    // ---- Validation and saving ----------------------------------------------------------------

    private static string ExpandPath(string? text)
    {
        string value = (text ?? "").Trim().Trim('"').Trim();
        return value.Length == 0 ? "" : Environment.ExpandEnvironmentVariables(value);
    }

    /// <summary>Full path of a folder typed by the user, or null when it is not an absolute, valid path.</summary>
    private static string? TryGetFolder(string text)
    {
        string value = ExpandPath(text);
        if (value.Length == 0 || !Path.IsPathFullyQualified(value)) return null;
        try
        {
            return Path.GetFullPath(value);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether two full folder paths (from <see cref="TryGetFolder"/>) name the same folder, whatever the case and a
    /// trailing separator.
    /// </summary>
    private static bool IsSameFolder(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b), StringComparison.OrdinalIgnoreCase);

    private static string DescribeSystemCodePage()
    {
        _ = CodePagesRegistered.Value;
        try
        {
            // With the code pages provider registered, code page 0 is the system's active ANSI code page.
            var encoding = Encoding.GetEncoding(0);
            return $"{encoding.WebName}, code page {encoding.CodePage.ToString(CultureInfo.InvariantCulture)}";
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return "unknown";
        }
    }

    private static bool TryNormalizeCharset(string text, out string charset)
    {
        charset = text.Trim();
        if (charset.Length == 0 || charset.Equals(SystemDefaultCharset, StringComparison.OrdinalIgnoreCase))
        {
            charset = "";
            return true;
        }
        _ = CodePagesRegistered.Value;
        try
        {
            Encoding.GetEncoding(charset);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            // Not a .NET name; the header decoder knows more aliases (cp949, uhc, x-sjis, ...).
        }
        return !ReferenceEquals(HeaderDecoder.GetEncoding(charset, UnknownCharset), UnknownCharset);
    }

    private bool ValidateAll()
    {
        _errors.Clear();
        Control? first = null;
        void Fail(Control field, Control anchor, string message)
        {
            _errors.SetError(anchor, message);
            first ??= field;
        }

        string? download = TryGetFolder(_downloadFolder.Text);
        if (download is null)
        {
            Fail(_downloadFolder, _browseDownloadFolder, $"Enter the full path of a folder, e.g. {AppSettings.DefaultDownloadFolder()}.");
        }
        else if (ProgramFolder.IsOrContains(download))
        {
            // A file saved next to Gleaner.exe (a DLL) would be loaded the next time Gleaner starts.
            Fail(_downloadFolder, _browseDownloadFolder, UiUtil.ProgramFolderRefusal());
        }

        if (_watchFolder.Text.Trim().Length > 0)
        {
            string? watch = TryGetFolder(_watchFolder.Text);
            if (watch is null)
            {
                Fail(_watchFolder, _browseWatchFolder, "Enter the full path of a folder, or leave it empty.");
            }
            else if (download is not null && IsSameFolder(watch, download))
            {
                // Downloads save single files straight into the download folder: an .nzb among them is no NZB to import.
                Fail(_watchFolder, _browseWatchFolder, WatchIsDownloadFolder);
            }
            // The saved folder left as it is may be on a drive that is not connected now: that does not block the other options.
            else if (!Directory.Exists(watch) && _watchFolder.Text != (_session.Settings.NzbWatchFolder ?? ""))
            {
                Fail(_watchFolder, _browseWatchFolder, "The folder does not exist.");
            }
        }

        if (!TryNormalizeCharset(_charset.Text, out _))
        {
            Fail(_charset, _charset, "Unknown character set. Pick one from the list or check the name.");
        }

        foreach (var tool in new[] { _sevenZip, _unrar })
        {
            string path = ExpandPath(tool.Path.Text);
            if (path.Length == 0) continue;
            if (!Path.IsPathFullyQualified(path))
            {
                // A relative path would be looked for in the current folder of the moment the program is needed.
                Fail(tool.Path, tool.Detect, "Enter the full path of the program, or leave the box empty to find it automatically.");
            }
            else if (!File.Exists(path) && !Directory.Exists(path))
            {
                Fail(tool.Path, tool.Detect, "The program was not found. Leave the box empty to find it automatically.");
            }
        }

        if (first is null) return true;
        for (Control? c = first; c is not null; c = c.Parent)
        {
            if (c is TabPage page)
            {
                _tabs.SelectedTab = page;
                break;
            }
        }
        first.Focus();
        return false;
    }

    private void OnOkClick(object? sender, EventArgs e)
    {
        if (!ValidateAll()) return;
        try
        {
            var s = _session.Settings;
            s.DownloadFolder = TryGetFolder(_downloadFolder.Text)!;
            s.SubfolderPerJob = _subfolderPerJob.Checked;
            s.SaveSingleFilesFlat = _singleFilesFlat.Checked;
            s.SpeedLimitKBps = (long)_speedLimit.Value;
            s.SegmentRetries = (int)_segmentRetries.Value;
            s.MinFreeDiskMB = (long)_minFreeDisk.Value;
            s.DownloadPar2VolumesOnDemand = _par2OnDemand.Checked;
            s.AutoAddPar2ForSets = _autoAddPar2.Checked;
            s.NzbWatchFolder = _watchFolder.Text.Trim().Length == 0 ? null : TryGetFolder(_watchFolder.Text);

            s.HeaderChunkSize = (int)_chunkSize.Value;
            s.HeaderConnections = (int)_headerConnections.Value;
            s.DefaultHeaderCount = (int)_defaultHeaderCount.Value;
            s.HeaderPromptThreshold = (int)_promptThreshold.Value;
            s.HeaderExpireDays = (int)_expireDays.Value;
            TryNormalizeCharset(_charset.Text, out string charset);
            s.FallbackCharset = charset;

            s.AutoVerifyPar2 = _verify.Checked;
            s.AutoRepair = _repair.Checked;
            s.AutoExtract = _extract.Checked;
            s.DeleteArchivesAfterExtract = _deleteArchives.Checked;
            s.DeletePar2AfterSuccess = _deletePar2.Checked;
            s.SevenZipPath = ToolPath(_sevenZip);
            s.UnrarPath = ToolPath(_unrar);

            s.ListFont = _listFont;
            s.BodyFont = _bodyFont;
            s.ShowRead = _showRead.Checked;
            s.ShowIncomplete = _showIncomplete.Checked;
            s.BinariesOnly = _binariesOnly.Checked;
            s.GroupBySet = _groupBySet.Checked;
            s.MinimizeToTray = _minimizeToTray.Checked;
            s.NotifyOnComplete = _notifyOnComplete.Checked;
            s.ConfirmOnExitWhileDownloading = _confirmExit.Checked;

            _session.ApplySettings();
        }
        catch (Exception ex)
        {
            UiUtil.ShowError(this, "Options", ex);
        }
        DialogResult = DialogResult.OK;
    }

    private static string? ToolPath(ToolRow row)
    {
        string text = row.Path.Text.Trim().Trim('"').Trim();
        return text.Length == 0 ? null : text;
    }
}
