using System.Text;
using System.Text.RegularExpressions;
using Gleaner.Core.Common;
using Gleaner.Core.Decoding;
using Gleaner.Core.PostProcess;
using Gleaner.Core.Services;
using Gleaner.Util;
using Gleaner.Views;

namespace Gleaner.Dialogs;

/// <summary>
/// Verifies the PAR2 recovery set(s) of a download folder (or of one chosen .par2 file) and repairs damaged, missing and
/// renamed files. Verification and repair run on worker threads with progress and can be stopped; closing the dialog
/// stops them (a running repair first removes its temporary files).
/// </summary>
public sealed partial class Par2Dialog : Form
{
    private const string LogSource = "PAR2";
    private const int ProgressMaximum = 1000;

    // Unique instance: HeaderDecoder.GetEncoding returns the given fallback object for unknown charsets.
    private static readonly Encoding UnknownCharset = new UTF8Encoding(false);

    private readonly AppSession _session;
    private readonly TextBox _path;
    private readonly Button _browseFolder;
    private readonly Button _browseFile;
    private readonly ListView _list;
    private readonly TextBox _summary;
    private readonly ProgressBar _progress;
    private readonly Label _status;
    private readonly Button _verify;
    private readonly Button _repair;
    private readonly ErrorProvider _errors;
    private readonly System.Windows.Forms.Timer _progressTimer;
    private readonly LatestProgress<double> _latest = new();
    private CancellationTokenSource? _cts;
    private Verification? _verified;
    private string _phase = "";
    private bool _closeWhenStopped;

    private sealed record SetResult(Par2Set Set, Par2VerifyResult Result);

    /// <summary>The last verification: what the user chose, the folder holding the data files and the results.</summary>
    private sealed record Verification(string Source, string Folder, IReadOnlyList<SetResult> Sets);

    public Par2Dialog(AppSession session, string? folder)
    {
        ArgumentNullException.ThrowIfNull(session);
        _session = session;

        SuspendLayout();
        DialogLayout.Init(this, "Verify / Repair PAR2 Set", sizable: true);
        ClientSize = new Size(780, 520);
        MinimumSize = new Size(640, 420);
        _errors = DialogLayout.Errors(this);
        _progressTimer = new System.Windows.Forms.Timer { Interval = 150 };
        _progressTimer.Tick += (_, _) => ShowProgress();

        var root = DialogLayout.Table(1, autoSize: false);
        root.Dock = DockStyle.Fill;
        DialogLayout.AddColumns(root, DialogLayout.FillColumn());

        var source = DialogLayout.Table(5);
        source.Dock = DockStyle.Fill;
        DialogLayout.AddColumns(source, DialogLayout.AutoColumn(), DialogLayout.FillColumn(), DialogLayout.AutoColumn(),
            DialogLayout.AutoColumn(), DialogLayout.FixedColumn(DialogLayout.ErrorColumnWidth));
        int row = DialogLayout.AddRow(source);
        DialogLayout.Place(source, DialogLayout.FieldLabel("&Folder or PAR2 file:"), 0, row);
        _path = DialogLayout.TextBox(260);
        _path.Text = folder?.Trim() ?? "";
        DialogLayout.Place(source, _path, 1, row);
        _browseFolder = DialogLayout.Button("Fol&der...", (_, _) => BrowseFolder());
        DialogLayout.Place(source, _browseFolder, 2, row);
        _browseFile = DialogLayout.Button("&PAR2 File...", (_, _) => BrowseFile());
        DialogLayout.Place(source, _browseFile, 3, row);
        DialogLayout.Place(root, source, 0, DialogLayout.AddRow(root));

        _list = ListViewHelpers.CreateDetailsList();
        _list.Margin = new Padding(3, 6, 3, 3);
        ListViewHelpers.AddColumn(_list, "File", 260);
        ListViewHelpers.AddColumn(_list, "State", 80);
        ListViewHelpers.AddColumn(_list, "Size", 80, HorizontalAlignment.Right);
        ListViewHelpers.AddColumn(_list, "Bad blocks", 100, HorizontalAlignment.Right);
        ListViewHelpers.AddColumn(_list, "Found as", 200);
        ListViewHelpers.FillColumn(_list, 4, 120);
        _list.DoubleClick += (_, _) => ShowSelectedInExplorer();
        DialogLayout.Place(root, _list, 0, DialogLayout.AddRow(root, SizeType.Percent, 100));

        _summary = DialogLayout.ReportBox(70);
        _summary.Margin = new Padding(3, 3, 3, 3);
        DialogLayout.Place(root, _summary, 0, DialogLayout.AddRow(root, SizeType.Absolute, 76));

        var progressRow = DialogLayout.Table(2);
        progressRow.Dock = DockStyle.Fill;
        DialogLayout.AddColumns(progressRow, DialogLayout.AutoColumn(), DialogLayout.FillColumn());
        row = DialogLayout.AddRow(progressRow);
        _progress = new ProgressBar
        {
            Minimum = 0,
            Maximum = ProgressMaximum,
            Size = new Size(200, 16),
            Anchor = AnchorStyles.Left,
            Visible = false,
            Margin = new Padding(3, 5, 6, 3),
        };
        DialogLayout.Place(progressRow, _progress, 0, row);
        _status = new Label
        {
            AutoSize = false,
            AutoEllipsis = true,
            UseMnemonic = false,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            MinimumSize = new Size(0, 24),
        };
        DialogLayout.Place(progressRow, _status, 1, row);
        DialogLayout.Place(root, progressRow, 0, DialogLayout.AddRow(root));

        _verify = DialogLayout.Button("&Verify", OnVerifyClick);
        _repair = DialogLayout.Button("&Repair", OnRepairClick);
        _repair.Enabled = false;
        var close = DialogLayout.Button("Close");
        close.DialogResult = DialogResult.Cancel;
        DialogLayout.Place(root, DialogLayout.ButtonBar([_verify, _repair], close), 0, DialogLayout.AddRow(root));

        Controls.Add(root);
        AcceptButton = _verify;
        CancelButton = close;
        ResumeLayout(false);
        PerformLayout();

        _path.TextChanged += (_, _) => OnSourceChanged();
        ResetResults();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (_path.Text.Length > 0) _verify.Focus();
        else _path.Focus();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_cts is not null && !_closeWhenStopped && e.CloseReason is CloseReason.UserClosing or CloseReason.None)
        {
            // Stop first and close when the worker has finished: a repair removes its temporary files on the way out.
            _closeWhenStopped = true;
            _cts.Cancel();
            _status.Text = "Stopping...";
            e.Cancel = true;
        }
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _cts?.Cancel();
        _progressTimer.Stop();
        base.OnFormClosed(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _cts?.Cancel();
            _progressTimer.Dispose();
            _errors.Dispose();
        }
        base.Dispose(disposing);
    }

    // ---- Source ---------------------------------------------------------------------------------

    private string SourceText => _path.Text.Trim().Trim('"').Trim();

    private void OnSourceChanged()
    {
        _errors.SetError(_browseFile, "");
        if (_cts is null && _verified is not null && !string.Equals(SourceText, _verified.Source, StringComparison.OrdinalIgnoreCase))
        {
            ResetResults();
        }
    }

    private void BrowseFolder()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Folder with the downloaded files and their PAR2 files",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = false,
        };
        string? initial = InitialFolder();
        if (initial is not null) dialog.InitialDirectory = initial;
        if (dialog.ShowKeepingCurrentFolder(this) == DialogResult.OK) _path.Text = dialog.SelectedPath;
    }

    private void BrowseFile()
    {
        using var dialog = new OpenFileDialog
        {
            Title = "Choose a PAR2 file",
            Filter = "PAR2 files (*.par2)|*.par2|All files (*.*)|*.*",
            CheckFileExists = true,
            RestoreDirectory = true,
        };
        string? initial = InitialFolder();
        if (initial is not null) dialog.InitialDirectory = initial;
        if (dialog.ShowDialog(this) == DialogResult.OK) _path.Text = dialog.FileName;
    }

    /// <summary>The folder part of the current source, without touching the disk (it may be a slow network path).</summary>
    private string? InitialFolder()
    {
        string text = SourceText;
        try
        {
            if (text.Length == 0 || !Path.IsPathFullyQualified(text)) return null;
            return text.EndsWith(".par2", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(text) : text;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private void ShowSelectedInExplorer()
    {
        if (_list.SelectedItems.Count > 0 && _list.SelectedItems[0].Tag is Par2FileResult { FoundPath: { } path })
        {
            UiUtil.ShowInExplorer(path);
        }
    }

    // ---- Verify and repair ----------------------------------------------------------------------

    private async void OnVerifyClick(object? sender, EventArgs e)
    {
        try
        {
            if (_cts is not null)
            {
                _cts.Cancel();
                return;
            }
            string source = SourceText;
            if (source.Length == 0)
            {
                _errors.SetError(_browseFile, "Choose a download folder or a .par2 file.");
                _path.Focus();
                return;
            }
            await RunAsync(_verify, token => VerifyAsync(source, token));
        }
        catch (Exception ex)
        {
            if (!IsDisposed) UiUtil.ShowError(this, "Verify", ex);
        }
    }

    private async void OnRepairClick(object? sender, EventArgs e)
    {
        try
        {
            if (_cts is not null)
            {
                _cts.Cancel();
                return;
            }
            if (_verified is not { } verified || !CanRepair(verified)) return;
            await RunAsync(_repair, token => RepairAsync(verified, token));
        }
        catch (Exception ex)
        {
            if (!IsDisposed) UiUtil.ShowError(this, "Repair", ex);
        }
    }

    /// <summary>Runs one operation: <paramref name="button"/> becomes its Stop button, the rest of the dialog is locked.</summary>
    private async Task RunAsync(Button button, Func<CancellationToken, Task> operation)
    {
        var cts = new CancellationTokenSource();
        _cts = cts;
        string caption = button.Text;
        button.Text = "S&top";
        SetBusy(true, button);
        try
        {
            await operation(cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            if (!IsDisposed) _status.Text = "Stopped.";
        }
        catch (Exception ex)
        {
            _session.Log.Error(LogSource, $"{_phase} failed", ex);
            if (!IsDisposed)
            {
                _status.Text = "Failed: " + UiUtil.Unwrap(ex);
                if (!_closeWhenStopped) UiUtil.ShowError(this, "Verify / Repair PAR2 Set", ex);
            }
        }
        finally
        {
            if (ReferenceEquals(_cts, cts)) _cts = null;
            cts.Dispose();
            if (!IsDisposed)
            {
                button.Text = caption;
                SetBusy(false, button);
                if (_closeWhenStopped) Close();
            }
        }
    }

    private void SetBusy(bool busy, Button active)
    {
        _path.ReadOnly = busy;
        _browseFolder.Enabled = !busy;
        _browseFile.Enabled = !busy;
        _verify.Enabled = !busy || ReferenceEquals(active, _verify);
        _repair.Enabled = busy ? ReferenceEquals(active, _repair) : _verified is { } v && CanRepair(v);
        _latest.Reset();
        _progress.Style = ProgressBarStyle.Continuous;
        _progress.Value = 0;
        _progress.Visible = busy;
        if (busy) _progressTimer.Start();
        else _progressTimer.Stop();
    }

    private void SetPhase(string phase, bool indeterminate = false)
    {
        _phase = phase;
        _status.Text = phase + "...";
        _progress.Style = indeterminate ? ProgressBarStyle.Marquee : ProgressBarStyle.Continuous;
    }

    private void ShowProgress()
    {
        // Only while an operation runs: a late tick must not overwrite its final status.
        if (_cts is null || !_latest.TryTake(out double value)) return;
        if (_progress.Style == ProgressBarStyle.Marquee) _progress.Style = ProgressBarStyle.Continuous;
        int position = (int)Math.Round(Math.Clamp(double.IsFinite(value) ? value : 0, 0, 1) * ProgressMaximum);
        _progress.Value = position;
        _status.Text = $"{_phase}... {position / 10}%";
    }

    private async Task VerifyAsync(string source, CancellationToken token)
    {
        ResetResults();
        SetPhase("Reading the PAR2 files", indeterminate: true);
        Encoding? names = NameFallback(_session.Settings.FallbackCharset);
        var (error, folder, sets) = await Task.Run(() => LoadSets(source, names), token);
        if (IsDisposed) return;
        if (error is not null)
        {
            _errors.SetError(_browseFile, error);
            _status.Text = error;
            return;
        }
        if (sets.Count == 0)
        {
            _summary.Text = $"No usable PAR2 recovery set was found in {source}.";
            _status.Text = "No PAR2 data found.";
            return;
        }

        var results = new List<SetResult>(sets.Count);
        for (int i = 0; i < sets.Count; i++)
        {
            Par2Set set = sets[i];
            SetPhase(sets.Count == 1 ? $"Verifying {SetName(set)}" : $"Verifying {SetName(set)} (set {i + 1} of {sets.Count})");
            var progress = new ScaledProgress(_latest, (double)i / sets.Count, 1.0 / sets.Count);
            Par2VerifyResult result = await Task.Run(() => Par2Verifier.Verify(set, folder, progress, token), token);
            results.Add(new SetResult(set, result));
        }
        if (IsDisposed) return;

        _verified = new Verification(source, folder, results);
        ShowResults(_verified, null);
        _status.Text = "Verification finished.";
        foreach (var entry in results) _session.Log.Info(LogSource, $"Verified {folder}: {Describe(entry, named: true)}");
    }

    private async Task RepairAsync(Verification verified, CancellationToken token)
    {
        // The results change while repairing: until it has finished they no longer describe the files.
        _verified = null;
        var failed = new List<string>();
        var repaired = new List<int>();
        var repairable = Enumerable.Range(0, verified.Sets.Count).Where(i => NeedsAndAllowsRepair(verified.Sets[i])).ToList();
        try
        {
            for (int n = 0; n < repairable.Count; n++)
            {
                SetResult entry = verified.Sets[repairable[n]];
                string name = SetName(entry.Set);
                SetPhase(repairable.Count == 1 ? $"Repairing {name}" : $"Repairing {name} (set {n + 1} of {repairable.Count})");
                var progress = new ScaledProgress(_latest, (double)n / repairable.Count, 1.0 / repairable.Count);
                // Restores renamed files too, and checks every rebuilt file (full MD5) before moving it into place.
                bool ok = await Task.Run(
                    () => Par2Repairer.RepairAsync(entry.Set, entry.Result, verified.Folder, progress, token), token);
                if (ok)
                {
                    repaired.Add(repairable[n]);
                    _session.Log.Info(LogSource, $"Repaired {name} in {verified.Folder}.");
                }
                else
                {
                    failed.Add(name);
                    _session.Log.Warn(LogSource, $"Could not repair {name} in {verified.Folder}.");
                }
            }
        }
        catch (Exception) when (!IsDisposed)
        {
            _summary.Text = token.IsCancellationRequested
                ? "The repair was stopped. Verify again to see the current state of the files."
                : "The repair failed. Verify again to see the current state of the files.";
            throw;
        }
        if (IsDisposed) return;

        string? note = failed.Count == 0
            ? null
            : $"The data of {string.Join(", ", failed)} could not be rebuilt (the recovery data does not fit the damage); no file was changed.";

        // Verify the repaired sets again, so the list shows the files as they are on disk now.
        var sets = verified.Sets.ToList();
        _latest.Reset();
        _progress.Value = 0;
        try
        {
            for (int n = 0; n < repaired.Count; n++)
            {
                int index = repaired[n];
                Par2Set set = sets[index].Set;
                string name = SetName(set);
                SetPhase(repaired.Count == 1 ? $"Checking {name} after the repair" : $"Checking {name} after the repair (set {n + 1} of {repaired.Count})");
                var progress = new ScaledProgress(_latest, (double)n / repaired.Count, 1.0 / repaired.Count);
                Par2VerifyResult result = await Task.Run(() => Par2Verifier.Verify(set, verified.Folder, progress, token), token);
                sets[index] = new SetResult(set, result);
            }
        }
        catch (Exception) when (!IsDisposed)
        {
            // The repair itself is complete: show the state it reported (it updates its verification results).
            _verified = verified;
            ShowResults(verified, string.Join("\r\n", new[]
            {
                note,
                token.IsCancellationRequested
                    ? "The check of the repaired files was stopped; click Verify to check them."
                    : "The check of the repaired files failed; click Verify to check them.",
            }.OfType<string>()));
            throw;
        }
        if (IsDisposed) return;

        _verified = new Verification(verified.Source, verified.Folder, sets);
        ShowResults(_verified, note);
        bool allOk = repaired.All(i => sets[i].Result.AllOk);
        _status.Text = failed.Count > 0 ? "Repair failed." : allOk ? "Repair finished." : "Repair finished, but some files still need attention.";
        foreach (int index in repaired) _session.Log.Info(LogSource, $"Verified {verified.Folder} after the repair: {Describe(sets[index], named: true)}");
    }

    /// <summary>Finds the recovery sets (worker thread). For a .par2 file: the set of that file, from all its volumes.</summary>
    private static (string? Error, string Folder, IReadOnlyList<Par2Set> Sets) LoadSets(string source, Encoding? names)
    {
        try
        {
            if (Directory.Exists(source))
            {
                string folder = Path.GetFullPath(source);
                return (null, folder, Par2Set.LoadAll(Par2FilesIn(folder, null), names));
            }
            if (!File.Exists(source)) return ("The folder or file does not exist.", "", []);
            if (!source.EndsWith(".par2", StringComparison.OrdinalIgnoreCase))
            {
                return ("Choose a .par2 file or the folder that contains the PAR2 files.", "", []);
            }

            string file = Path.GetFullPath(source);
            string dir = Path.GetDirectoryName(file) ?? file;
            var paths = Par2FilesIn(dir, BaseName(file));
            if (!paths.Contains(file, StringComparer.OrdinalIgnoreCase)) paths.Add(file);
            IReadOnlyList<Par2Set> sets = Par2Set.LoadAll(paths, names);
            var own = sets.Where(s => s.Par2Files.Contains(file, StringComparer.OrdinalIgnoreCase)).ToList();
            return (null, dir, own.Count > 0 ? own : sets.Take(1).ToList());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (ex.Message, "", []);
        }
    }

    /// <summary>
    /// The charset for file names in PAR2 packets that are not UTF-8: the configured fallback charset, as downloads use
    /// it; null (the system code page) when none is set or it is unknown.
    /// </summary>
    private static Encoding? NameFallback(string? charset)
    {
        if (string.IsNullOrWhiteSpace(charset)) return null;
        Encoding encoding = HeaderDecoder.GetEncoding(charset, UnknownCharset);
        return ReferenceEquals(encoding, UnknownCharset) ? null : encoding;
    }

    private static List<string> Par2FilesIn(string folder, string? baseName) =>
        Directory.EnumerateFiles(folder, "*.par2")
            .Where(p => p.EndsWith(".par2", StringComparison.OrdinalIgnoreCase)
                && (baseName is null || Path.GetFileName(p).StartsWith(baseName, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>"movie.vol003+04.par2" → "movie".</summary>
    private static string BaseName(string par2Path) =>
        VolumeSuffix().Replace(Path.GetFileNameWithoutExtension(par2Path), "");

    [GeneratedRegex(@"\.vol\d+[+-]\d+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VolumeSuffix();

    private static bool CanRepair(Verification verified) => verified.Sets.Any(NeedsAndAllowsRepair);

    private static bool NeedsAndAllowsRepair(SetResult entry) =>
        !entry.Result.AllOk && (entry.Result.NeedsRenameOnly || (entry.Set.IsComplete && entry.Result.Repairable));

    // ---- Results ----------------------------------------------------------------------------------

    private void ResetResults()
    {
        _verified = null;
        _list.Items.Clear();
        _list.Groups.Clear();
        _summary.Text = "Choose a download folder or one of its .par2 files, then click Verify.";
        _repair.Enabled = false;
    }

    private void ShowResults(Verification verified, string? note)
    {
        _list.BeginUpdate();
        try
        {
            _list.Items.Clear();
            _list.Groups.Clear();
            bool grouped = verified.Sets.Count > 1;
            foreach (var entry in verified.Sets)
            {
                ListViewGroup? group = null;
                if (grouped)
                {
                    group = new ListViewGroup($"{SetName(entry.Set)} ({UiUtil.Count(entry.Result.Files.Count, "file")})");
                    _list.Groups.Add(group);
                }
                foreach (Par2FileResult file in entry.Result.Files)
                {
                    var item = new ListViewItem(
                    [
                        file.File.Name,
                        StateText(file.State),
                        Fmt.Bytes(file.File.Length),
                        BadBlocksText(file),
                        file.State == Par2FileState.Renamed && file.FoundPath is not null ? Path.GetFileName(file.FoundPath) : "",
                    ])
                    {
                        Tag = file,
                        Group = group,
                        ForeColor = StateColor(file.State),
                    };
                    _list.Items.Add(item);
                }
            }
        }
        finally
        {
            _list.EndUpdate();
        }

        var text = new StringBuilder();
        if (verified.Sets.Count > 1) text.Append(UiUtil.N(verified.Sets.Count)).Append(" recovery sets in ").Append(verified.Folder).Append("\r\n");
        foreach (var entry in verified.Sets) text.Append(Describe(entry, named: verified.Sets.Count > 1)).Append("\r\n");
        if (note is not null) text.Append(note).Append("\r\n");
        _summary.Text = text.ToString().TrimEnd();
        _repair.Enabled = CanRepair(verified);
    }

    private static string Describe(SetResult entry, bool named)
    {
        (Par2Set set, Par2VerifyResult result) = entry;
        string prefix = named ? SetName(set) + ": " : "";
        int files = result.Files.Count;
        if (result.AllOk)
        {
            if (files == 1) return prefix + (named ? "the file is OK." : "The file is OK.");
            return prefix + (named ? "all " : "All ") + $"{UiUtil.N(files)} files are OK.";
        }

        int missing = result.Files.Count(f => f.State == Par2FileState.Missing);
        int damaged = result.Files.Count(f => f.State == Par2FileState.Damaged);
        int renamed = result.Files.Count(f => f.State == Par2FileState.Renamed);
        var parts = new List<string>(3);
        if (missing > 0) parts.Add($"{UiUtil.N(missing)} missing");
        if (damaged > 0) parts.Add($"{UiUtil.N(damaged)} damaged");
        if (renamed > 0) parts.Add($"{UiUtil.N(renamed)} renamed");
        int bad = missing + damaged + renamed;
        string text = prefix + $"{UiUtil.N(bad)} of {UiUtil.Count(files, "file")} {(bad == 1 ? "needs" : "need")} repair ({string.Join(", ", parts)}).";

        if (result.NeedsRenameOnly) return text + $" Repair only renames {(bad == 1 ? "it" : "them")}; no recovery data is needed.";
        if (!set.IsComplete) return text + " The PAR2 files do not describe every file of the set, so it cannot be repaired.";
        int needed = result.MissingBlocks;
        int available = result.RecoveryBlocksAvailable;
        return result.Repairable
            ? text + $" {CountIs(needed, "block")} needed and {CountIs(available, "recovery block")} available: it can be repaired."
            : text + $" {CountIs(needed, "block")} needed but only {CountIs(available, "recovery block")} available: "
                + $"{UiUtil.N(needed - available)} more {(needed - available == 1 ? "is" : "are")} needed (download more .vol*.par2 files).";
    }

    /// <summary>"1 block is", "2 blocks are".</summary>
    private static string CountIs(int count, string noun) => $"{UiUtil.Count(count, noun)} {(count == 1 ? "is" : "are")}";

    /// <summary>A readable name for a set: its shortest PAR2 file name without ".volNN+MM.par2".</summary>
    private static string SetName(Par2Set set)
    {
        string? shortest = set.Par2Files.Select(Path.GetFileName).OrderBy(n => n?.Length ?? int.MaxValue).FirstOrDefault();
        return string.IsNullOrEmpty(shortest) ? "PAR2 set" : BaseName(shortest);
    }

    private static string StateText(Par2FileState state) => state switch
    {
        Par2FileState.Ok => "OK",
        Par2FileState.Missing => "Missing",
        Par2FileState.Damaged => "Damaged",
        Par2FileState.Renamed => "Renamed",
        _ => state.ToString(),
    };

    private static string BadBlocksText(Par2FileResult file) => file.State switch
    {
        Par2FileState.Missing => $"all {UiUtil.N(file.File.BlockCount)}",
        Par2FileState.Damaged => $"{UiUtil.N(file.BadBlocks.Count)} of {UiUtil.N(file.File.BlockCount)}",
        _ => "",
    };

    private static Color StateColor(Par2FileState state) => state switch
    {
        Par2FileState.Ok => StateColors.Downloaded,
        Par2FileState.Renamed => StateColors.Queued,
        _ => StateColors.Failed,
    };

    /// <summary>Maps the progress of one of several steps into the overall 0..1 range.</summary>
    private sealed class ScaledProgress(IProgress<double> target, double offset, double scale) : IProgress<double>
    {
        public void Report(double value) =>
            target.Report(offset + (scale * (double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0)));
    }
}
