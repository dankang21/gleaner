using System.Globalization;
using Gleaner.Core.Common;
using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Core.Services;
using Gleaner.Dialogs;
using Gleaner.Util;

namespace Gleaner.Views;

/// <summary>
/// The download queue: a toolbar (Start, Pause, Clear Finished, Import NZB, Open Folder and the transfer statistics),
/// the job list with owner-drawn progress bars and the files of the selected job. Both lists are virtual and repaint
/// from <see cref="DownloadManager.GetSnapshot"/> every 500 ms while the view is visible (and on QueueChanged), so rows
/// update in place without flicker; selections follow their jobs/files when the order changes. Queue operations run on
/// worker threads, one after another.
/// </summary>
public sealed class DownloadQueueView : UserControl
{
    private const int RefreshIntervalMs = 500;
    private const int JobColumnCount = 9;
    private const int JobProgressColumn = 2;
    private const int JobMessageColumn = 7;
    private const int FileColumnCount = 7;
    private const int FileNameColumn = 0;
    private const int FileProgressColumn = 2;
    private const string LogSource = "Queue";

    private static readonly Color WarningColor = Color.FromArgb(176, 96, 0);
    private static readonly Color ActiveBarColor = Color.FromArgb(76, 145, 220);
    private static readonly Color InactiveBarColor = Color.FromArgb(165, 165, 165);

    private readonly AppSession _session;
    private readonly DownloadManager _downloads;
    private readonly ToolStrip _toolStrip;
    private readonly ToolStripButton _start;
    private readonly ToolStripButton _pause;
    private readonly ToolStripButton _clearFinished;
    private readonly ToolStripLabel _stats;
    private readonly ToolStripLabel _pausedLabel;
    private readonly SplitContainer _split;
    private readonly ListView _jobs;
    private readonly ListView _files;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _menuPause;
    private readonly ToolStripMenuItem _menuTop;
    private readonly ToolStripMenuItem _menuUp;
    private readonly ToolStripMenuItem _menuDown;
    private readonly ToolStripMenuItem _menuBottom;
    private readonly ToolStripMenuItem _menuRetry;
    private readonly ToolStripMenuItem _menuReprocess;
    private readonly ToolStripMenuItem _menuOpenFolder;
    private readonly ToolStripMenuItem _menuRemove;
    private readonly ToolStripMenuItem _menuRemoveDelete;
    private readonly System.Windows.Forms.Timer _timer;

    private IReadOnlyList<DownloadJobSnapshot> _jobSnapshot = [];
    private Dictionary<Guid, int> _jobIndex = new();
    private ListViewItem?[] _jobItems = [];
    private IReadOnlyList<DownloadFileSnapshot> _fileSnapshot = [];
    private ListViewItem?[] _fileItems = [];
    private Guid? _filesJobId;
    private Task _lastAction = Task.CompletedTask;
    private string? _lastRefreshError;
    private bool _refreshRunning;
    private bool _refreshAgain;
    private bool _restoringSelection;
    private bool _selectionUpdateQueued;
    private bool _ensureFocusedVisible;
    private bool _splitInitialized;
    private int _queueChangedPending;
    private volatile bool _active;

    private enum MoveKind
    {
        Top,
        Up,
        Down,
        Bottom,
    }

    public DownloadQueueView(AppSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        _session = session;
        _downloads = session.Downloads;

        SuspendLayout();
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);
        Dock = DockStyle.Fill;

        // ---- Toolbar ----
        _start = TextButton("Start", "Start or resume downloading (F4)", (_, _) => RunAction("Start", _downloads.Resume));
        _pause = TextButton("Pause", "Pause all downloads (Shift+F4)", (_, _) => RunAction("Pause", _downloads.Pause));
        _clearFinished = TextButton("Clear Finished", "Remove finished jobs from the list (their files are kept)",
            (_, _) => RunAction("Clear Finished", _downloads.ClearFinished));
        var import = TextButton("Import NZB...", "Add the downloads of one or more NZB files", (_, _) => ImportNzb());
        var openFolder = TextButton("Open Folder", "Open the folder of the selected job (or the download folder)", (_, _) => OpenFolder());
        _stats = new ToolStripLabel { Alignment = ToolStripItemAlignment.Right };
        _pausedLabel = new ToolStripLabel("Paused")
        {
            Alignment = ToolStripItemAlignment.Right,
            ForeColor = StateColors.Failed,
            Visible = false,
        };
        _toolStrip = new ToolStrip
        {
            GripStyle = ToolStripGripStyle.Hidden,
            Dock = DockStyle.Top,
            TabStop = false,
        };
        _toolStrip.Items.AddRange(new ToolStripItem[]
        {
            _start, _pause, new ToolStripSeparator(), _clearFinished, import, openFolder, _stats, _pausedLabel,
        });

        // ---- Jobs ----
        _jobs = ListViewHelpers.CreateDetailsList(multiSelect: true, virtualMode: true);
        _jobs.ImeMode = ImeMode.Disable;
        ListViewHelpers.AddColumn(_jobs, "Name", 260);
        ListViewHelpers.AddColumn(_jobs, "Status", 140);
        ListViewHelpers.AddColumn(_jobs, "Progress", 130);
        ListViewHelpers.AddColumn(_jobs, "Size", 80, HorizontalAlignment.Right);
        ListViewHelpers.AddColumn(_jobs, "Done", 80, HorizontalAlignment.Right);
        ListViewHelpers.AddColumn(_jobs, "Files", 70, HorizontalAlignment.Right);
        ListViewHelpers.AddColumn(_jobs, "Missing", 70, HorizontalAlignment.Right);
        ListViewHelpers.AddColumn(_jobs, "Message", 240);
        ListViewHelpers.AddColumn(_jobs, "Added", 115);
        ListViewHelpers.FillColumn(_jobs, JobMessageColumn, 120);
        ListViewHelpers.UseProgressColumn(_jobs, JobProgressColumn,
            item => item.Tag is DownloadJobSnapshot job ? (job.Progress, JobBarColor(job)) : null);
        _jobs.RetrieveVirtualItem += OnRetrieveJob;
        _jobs.SelectedIndexChanged += (_, _) => QueueSelectionUpdate();
        _jobs.VirtualItemsSelectionRangeChanged += (_, _) => QueueSelectionUpdate();
        _jobs.DoubleClick += (_, _) => OpenFolder();

        // ---- Files of the selected job ----
        _files = ListViewHelpers.CreateDetailsList(multiSelect: true, virtualMode: true);
        _files.ImeMode = ImeMode.Disable;
        ListViewHelpers.AddColumn(_files, "Name", 320);
        ListViewHelpers.AddColumn(_files, "Status", 110);
        ListViewHelpers.AddColumn(_files, "Progress", 130);
        ListViewHelpers.AddColumn(_files, "Size", 80, HorizontalAlignment.Right);
        ListViewHelpers.AddColumn(_files, "Segments", 100, HorizontalAlignment.Right);
        ListViewHelpers.AddColumn(_files, "Missing", 70, HorizontalAlignment.Right);
        ListViewHelpers.AddColumn(_files, "Error", 220);
        ListViewHelpers.FillColumn(_files, FileNameColumn, 160);
        ListViewHelpers.UseProgressColumn(_files, FileProgressColumn,
            item => item.Tag is DownloadFileSnapshot file ? (FileProgress(file), FileBarColor(file)) : null);
        _files.RetrieveVirtualItem += OnRetrieveFile;
        _files.DoubleClick += (_, _) => ShowSelectedFile();

        _split = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Horizontal,
            FixedPanel = FixedPanel.None,
            TabStop = false,
        };
        _split.Panel1.Controls.Add(_jobs);
        _split.Panel2.Controls.Add(_files);
        _split.SizeChanged += (_, _) => InitializeSplitter();

        // ---- Context menu of the job list ----
        _menuPause = MenuItem("&Pause", "Space", TogglePauseSelected);
        _menuTop = MenuItem("Move to &Top", "Ctrl+Home", () => MoveSelected(MoveKind.Top));
        _menuUp = MenuItem("Move &Up", "Ctrl+Up", () => MoveSelected(MoveKind.Up));
        _menuDown = MenuItem("Move &Down", "Ctrl+Down", () => MoveSelected(MoveKind.Down));
        _menuBottom = MenuItem("Move to &Bottom", "Ctrl+End", () => MoveSelected(MoveKind.Bottom));
        _menuRetry = MenuItem("R&etry", null, RetrySelected);
        _menuReprocess = MenuItem("Post-process &Again", null, ReprocessSelected);
        _menuOpenFolder = MenuItem("&Open Folder", "Enter", OpenFolder);
        _menuRemove = MenuItem("&Remove...", "Del", () => RemoveSelected(deleteFiles: false));
        _menuRemoveDelete = MenuItem("Remove and De&lete Files...", "Shift+Del", () => RemoveSelected(deleteFiles: true));
        _menu = new ContextMenuStrip();
        _menu.Items.AddRange(new ToolStripItem[]
        {
            _menuPause, new ToolStripSeparator(),
            _menuTop, _menuUp, _menuDown, _menuBottom, new ToolStripSeparator(),
            _menuRetry, _menuReprocess, new ToolStripSeparator(),
            _menuOpenFolder, new ToolStripSeparator(),
            _menuRemove, _menuRemoveDelete,
        });
        _menu.Opening += (_, e) => e.Cancel = !UpdateMenu();
        _jobs.ContextMenuStrip = _menu;

        // Docking runs from the last control added: the toolbar takes the top, the lists the rest.
        Controls.Add(_split);
        Controls.Add(_toolStrip);

        _timer = new System.Windows.Forms.Timer { Interval = RefreshIntervalMs };
        _timer.Tick += (_, _) => RefreshIfShown();
        _downloads.QueueChanged += OnQueueChanged;

        ResumeLayout(false);
        PerformLayout();
    }

    /// <summary>Reads the queue now (e.g. right after something was queued). Callable from any thread.</summary>
    public void RefreshNow()
    {
        // Without a handle there is nothing to show yet; the view refreshes itself when it appears.
        if (IsDisposed || !IsHandleCreated) return;
        if (InvokeRequired)
        {
            try
            {
                BeginInvoke(RefreshNow);
            }
            catch (InvalidOperationException)
            {
                // The handle went away meanwhile.
            }
            return;
        }
        // A hidden view reads the queue when it is shown again.
        if (Visible) _ = RefreshAsync();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Volatile.Write(ref _queueChangedPending, 0);
        UpdateActive();
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        _active = false;
        _timer.Stop();
        base.OnHandleDestroyed(e);
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        UpdateActive();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        // Before the main window's menu shortcuts: in the job list these keys act on the queue.
        if (_jobs.Focused && HandleJobKey(ImeKeyHelper.Resolve(_jobs, keyData))) return true;
        if (_files.Focused && ImeKeyHelper.Resolve(_files, keyData) == (Keys.Control | Keys.A))
        {
            SelectAll(_files);
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _downloads.QueueChanged -= OnQueueChanged;
            _active = false;
            _timer.Dispose();
            _menu.Dispose();
        }
        base.Dispose(disposing);
    }

    // ---- Refreshing ---------------------------------------------------------------------------

    /// <summary>
    /// Starts the refresh timer while the view is visible and stops it otherwise. OnVisibleChanged calls it when this
    /// control or an ancestor becomes visible, but WinForms raises nothing here when an ancestor is hidden (another tab
    /// selected, the bottom pane collapsed, the window sent to the tray): <see cref="RefreshIfShown"/> notices that.
    /// </summary>
    private void UpdateActive()
    {
        bool active = IsHandleCreated && Visible && !IsDisposed;
        if (active == _active) return;
        _active = active;
        if (active)
        {
            _timer.Start();
            _ = RefreshAsync();
        }
        else
        {
            _timer.Stop();
        }
    }

    /// <summary>Timer tick and QueueChanged: refreshes while the view can be seen.</summary>
    private void RefreshIfShown()
    {
        if (IsDisposed) return;
        if (!Visible)
        {
            UpdateActive();
            return;
        }
        // A minimized window keeps the (cheap) timer running but skips the work until it is restored.
        if (FindForm() is { WindowState: FormWindowState.Minimized }) return;
        _ = RefreshAsync();
    }

    /// <summary>Worker thread: coalesces the (throttled) change notifications into one refresh on the UI thread.</summary>
    private void OnQueueChanged(object? sender, EventArgs e)
    {
        if (!_active || IsDisposed || !IsHandleCreated) return;
        if (Interlocked.Exchange(ref _queueChangedPending, 1) == 1) return;
        try
        {
            BeginInvoke(() =>
            {
                Volatile.Write(ref _queueChangedPending, 0);
                RefreshIfShown();
            });
        }
        catch (InvalidOperationException)
        {
            Volatile.Write(ref _queueChangedPending, 0);
        }
    }

    /// <summary>Takes the snapshot on a worker thread (the manager's lock may be busy) and shows it. Never overlaps itself.</summary>
    private async Task RefreshAsync()
    {
        if (_refreshRunning)
        {
            _refreshAgain = true;
            return;
        }
        _refreshRunning = true;
        try
        {
            do
            {
                _refreshAgain = false;
                var (jobs, stats) = await Task.Run(() => (_downloads.GetSnapshot(), _downloads.GetStats()));
                if (IsDisposed) return;
                ApplySnapshot(jobs);
                ShowStats(stats);
                _lastRefreshError = null;
            }
            while (_refreshAgain && !IsDisposed);
        }
        catch (Exception ex)
        {
            if (IsDisposed) return;
            string message = UiUtil.Unwrap(ex);
            if (message != _lastRefreshError)
            {
                _lastRefreshError = message;
                _session.Log.Error(LogSource, "Reading the download queue failed", ex);
            }
            _stats.Text = "Queue unavailable: " + message;
        }
        finally
        {
            _refreshRunning = false;
        }
    }

    private void ApplySnapshot(IReadOnlyList<DownloadJobSnapshot> jobs)
    {
        Guid[] selected = SelectedJobs().Select(j => j.Id).ToArray();
        Guid? focused = FocusedJob()?.Id;
        bool sameOrder = SameIds(_jobSnapshot, jobs, j => j.Id);

        _jobSnapshot = jobs;
        _jobItems = new ListViewItem?[jobs.Count];
        _jobIndex = new Dictionary<Guid, int>(jobs.Count);
        for (int i = 0; i < jobs.Count; i++) _jobIndex.TryAdd(jobs[i].Id, i);

        _restoringSelection = true;
        try
        {
            if (_jobs.VirtualListSize != jobs.Count) _jobs.VirtualListSize = jobs.Count;
            if (!sameOrder) RestoreSelection(_jobs, selected, focused, _jobIndex);
            if (_ensureFocusedVisible && focused is { } id && _jobIndex.TryGetValue(id, out int index)) _jobs.EnsureVisible(index);
            _ensureFocusedVisible = false;
        }
        finally
        {
            _restoringSelection = false;
        }
        _jobs.Invalidate();
        _clearFinished.Enabled = jobs.Any(j => j.IsFinished);
        UpdateFiles();
    }

    private void UpdateFiles()
    {
        DownloadJobSnapshot? job = CurrentJob();
        IReadOnlyList<DownloadFileSnapshot> files = job?.Files ?? [];
        bool sameJob = job is not null && job.Id == _filesJobId;
        Guid[] selected = [];
        Guid? focused = null;
        if (sameJob)
        {
            selected = ListViewHelpers.SelectedIndices(_files).Where(i => i < _fileSnapshot.Count).Select(i => _fileSnapshot[i].Id).ToArray();
            if (_files.IsHandleCreated && _files.FocusedItem is { Index: var f } && f >= 0 && f < _fileSnapshot.Count) focused = _fileSnapshot[f].Id;
        }
        bool sameOrder = sameJob && SameIds(_fileSnapshot, files, file => file.Id);

        _filesJobId = job?.Id;
        _fileSnapshot = files;
        _fileItems = new ListViewItem?[files.Count];

        _restoringSelection = true;
        try
        {
            if (_files.VirtualListSize != files.Count) _files.VirtualListSize = files.Count;
            if (!sameOrder)
            {
                var index = new Dictionary<Guid, int>(files.Count);
                for (int i = 0; i < files.Count; i++) index.TryAdd(files[i].Id, i);
                RestoreSelection(_files, selected, focused, index);
                if (!sameJob && files.Count > 0 && _files.IsHandleCreated) _files.EnsureVisible(0);
            }
        }
        finally
        {
            _restoringSelection = false;
        }
        _files.Invalidate();
    }

    private void ShowStats(DownloadStats stats)
    {
        _start.Enabled = stats.Paused;
        _pause.Enabled = !stats.Paused;
        // The engine may pause by itself (e.g. low disk space) without the user's pause flag.
        bool autoPaused = !string.IsNullOrWhiteSpace(stats.AutoPauseReason);
        bool halted = stats.Paused || autoPaused;
        _pausedLabel.Visible = halted;
        SetText(_pausedLabel, autoPaused ? "Paused: " + OneLine(stats.AutoPauseReason) : "Paused");

        string text;
        if (_jobSnapshot.Count == 0)
        {
            text = "Queue empty";
        }
        else
        {
            var parts = new List<string>(4);
            if (!halted && stats.BytesPerSecond > 0) parts.Add("↓ " + Fmt.Speed(stats.BytesPerSecond));
            if (stats.RemainingBytes > 0) parts.Add(Fmt.Bytes(stats.RemainingBytes) + " left");
            if (!halted && stats.RemainingBytes > 0 && stats.Eta is { } eta) parts.Add("ETA " + Fmt.Duration(eta));
            if (stats.ActiveConnections > 0) parts.Add($"{UiUtil.N(stats.ActiveConnections)} conn.");
            text = parts.Count == 0 ? "Idle" : string.Join("   ", parts);
        }
        SetText(_stats, text);
    }

    private static void SetText(ToolStripItem item, string text)
    {
        if (item.Text != text) item.Text = text;
    }

    private void InitializeSplitter()
    {
        if (_splitInitialized || _split.Height < LogicalToDeviceUnits(160)) return;
        _splitInitialized = true;
        int distance = (int)(_split.Height * 0.6);
        if (distance > _split.Panel1MinSize && distance < _split.Height - _split.Panel2MinSize - _split.SplitterWidth)
        {
            _split.SplitterDistance = distance;
        }
    }

    // ---- Virtual items ------------------------------------------------------------------------

    private void OnRetrieveJob(object? sender, RetrieveVirtualItemEventArgs e)
    {
        int i = e.ItemIndex;
        if (i < 0 || i >= _jobSnapshot.Count || i >= _jobItems.Length)
        {
            e.Item = new ListViewItem(new string[JobColumnCount]);
            return;
        }
        e.Item = _jobItems[i] ??= CreateJobItem(_jobSnapshot[i]);
    }

    private void OnRetrieveFile(object? sender, RetrieveVirtualItemEventArgs e)
    {
        int i = e.ItemIndex;
        if (i < 0 || i >= _fileSnapshot.Count || i >= _fileItems.Length)
        {
            e.Item = new ListViewItem(new string[FileColumnCount]);
            return;
        }
        e.Item = _fileItems[i] ??= CreateFileItem(_fileSnapshot[i]);
    }

    private static ListViewItem CreateJobItem(DownloadJobSnapshot job)
    {
        string tip = string.IsNullOrEmpty(job.Message) ? job.Folder : job.Folder + "\r\n" + job.Message;
        return new ListViewItem(
        [
            job.Name,
            JobStatusText(job),
            Percent(job.Progress),
            Fmt.Bytes(job.TotalBytes),
            Fmt.Bytes(job.DoneBytes),
            $"{UiUtil.N(job.FilesDone)}/{UiUtil.N(job.FileCount)}",
            job.SegmentsMissing > 0 ? UiUtil.N(job.SegmentsMissing) : "",
            OneLine(job.Message),
            LocalTime(job.AddedUtc),
        ])
        {
            Tag = job,
            ForeColor = JobColor(job),
            ToolTipText = tip,
        };
    }

    private static ListViewItem CreateFileItem(DownloadFileSnapshot file) => new(
    [
        file.FileName,
        FileStatusText(file),
        Percent(FileProgress(file)),
        Fmt.Bytes(file.TotalBytes),
        $"{UiUtil.N(file.SegmentsDone)}/{UiUtil.N(file.Segments)}",
        file.SegmentsMissing > 0 ? UiUtil.N(file.SegmentsMissing) : "",
        OneLine(file.Error),
    ])
    {
        Tag = file,
        ForeColor = FileColor(file),
        ToolTipText = file.Error ?? file.OutputPath ?? "",
    };

    private static string LocalTime(DateTime utc) =>
        utc == default ? "" : DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    private static string JobStatusText(DownloadJobSnapshot job)
    {
        if (job.Paused && !job.IsFinished) return "Paused";
        return job.Status switch
        {
            JobStatus.Queued => "Queued",
            JobStatus.Downloading => "Downloading",
            JobStatus.Paused => "Paused",
            JobStatus.Verifying => "Verifying",
            JobStatus.Repairing => "Repairing",
            JobStatus.Extracting => "Extracting",
            JobStatus.Completed => "Completed",
            JobStatus.CompletedWithWarnings => "Completed (warnings)",
            JobStatus.Failed => "Failed",
            _ => job.Status.ToString(),
        };
    }

    private static Color JobColor(DownloadJobSnapshot job)
    {
        if (job.Paused && !job.IsFinished) return SystemColors.GrayText;
        return job.Status switch
        {
            JobStatus.Completed => StateColors.Downloaded,
            JobStatus.CompletedWithWarnings => WarningColor,
            JobStatus.Failed => StateColors.Failed,
            JobStatus.Paused => SystemColors.GrayText,
            JobStatus.Verifying or JobStatus.Repairing or JobStatus.Extracting => StateColors.Queued,
            _ => SystemColors.WindowText,
        };
    }

    private static Color JobBarColor(DownloadJobSnapshot job)
    {
        if (job.Paused && !job.IsFinished) return InactiveBarColor;
        return job.Status switch
        {
            JobStatus.Completed => StateColors.Downloaded,
            JobStatus.CompletedWithWarnings => WarningColor,
            JobStatus.Failed => StateColors.Failed,
            JobStatus.Paused => InactiveBarColor,
            _ => ActiveBarColor,
        };
    }

    private static bool IsFileActive(DownloadFileSnapshot file) => file.Status is FileStatus.Queued or FileStatus.Downloading;

    private static string FileStatusText(DownloadFileSnapshot file)
    {
        if (file.Paused && IsFileActive(file)) return "Paused";
        return file.Status switch
        {
            FileStatus.Queued => "Queued",
            FileStatus.Downloading => "Downloading",
            FileStatus.Completed => "Completed",
            FileStatus.Damaged => "Damaged",
            FileStatus.Failed => "Failed",
            FileStatus.Skipped => "Skipped",
            _ => file.Status.ToString(),
        };
    }

    private static Color FileColor(DownloadFileSnapshot file)
    {
        if (file.Paused && IsFileActive(file)) return SystemColors.GrayText;
        return file.Status switch
        {
            FileStatus.Completed => StateColors.Downloaded,
            FileStatus.Damaged => WarningColor,
            FileStatus.Failed => StateColors.Failed,
            FileStatus.Skipped => SystemColors.GrayText,
            _ => SystemColors.WindowText,
        };
    }

    private static Color FileBarColor(DownloadFileSnapshot file)
    {
        if (file.Paused && IsFileActive(file)) return InactiveBarColor;
        return file.Status switch
        {
            FileStatus.Completed => StateColors.Downloaded,
            FileStatus.Damaged => WarningColor,
            FileStatus.Failed => StateColors.Failed,
            FileStatus.Skipped => InactiveBarColor,
            _ => ActiveBarColor,
        };
    }

    private static double FileProgress(DownloadFileSnapshot file)
    {
        if (file.TotalBytes > 0) return Math.Min(1.0, (double)file.DoneBytes / file.TotalBytes);
        if (file.Segments > 0) return Math.Min(1.0, (double)file.SegmentsDone / file.Segments);
        return file.Status == FileStatus.Completed ? 1.0 : 0.0;
    }

    private static string Percent(double fraction) =>
        string.Create(CultureInfo.InvariantCulture, $"{Math.Clamp(double.IsFinite(fraction) ? fraction : 0, 0, 1) * 100:0.0}%");

    private static string OneLine(string? text) =>
        string.IsNullOrEmpty(text) ? "" : text.ReplaceLineEndings(" ");

    // ---- Selection ----------------------------------------------------------------------------

    private List<DownloadJobSnapshot> SelectedJobs() =>
        ListViewHelpers.SelectedIndices(_jobs).Where(i => i < _jobSnapshot.Count).Select(i => _jobSnapshot[i]).ToList();

    private DownloadJobSnapshot? FocusedJob()
    {
        if (!_jobs.IsHandleCreated || _jobs.FocusedItem is not { } item) return null;
        int index = item.Index;
        return index >= 0 && index < _jobSnapshot.Count ? _jobSnapshot[index] : null;
    }

    /// <summary>The job whose files are shown: the focused job when it is selected, else the first selected job.</summary>
    private DownloadJobSnapshot? CurrentJob()
    {
        if (!_jobs.IsHandleCreated) return null;
        int[] selected = ListViewHelpers.SelectedIndices(_jobs);
        if (selected.Length == 0) return null;
        if (_jobs.FocusedItem is { } item && Array.IndexOf(selected, item.Index) >= 0 && item.Index < _jobSnapshot.Count)
        {
            return _jobSnapshot[item.Index];
        }
        return selected[0] < _jobSnapshot.Count ? _jobSnapshot[selected[0]] : null;
    }

    private void QueueSelectionUpdate()
    {
        if (_restoringSelection || _selectionUpdateQueued || !IsHandleCreated) return;
        _selectionUpdateQueued = true;
        BeginInvoke(() =>
        {
            _selectionUpdateQueued = false;
            if (!IsDisposed) UpdateFiles();
        });
    }

    private static bool SameIds<T>(IReadOnlyList<T> a, IReadOnlyList<T> b, Func<T, Guid> id)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (id(a[i]) != id(b[i])) return false;
        }
        return true;
    }

    private static void RestoreSelection(ListView list, Guid[] selected, Guid? focused, Dictionary<Guid, int> index)
    {
        if (!list.IsHandleCreated) return;
        list.SelectedIndices.Clear();
        foreach (Guid id in selected)
        {
            if (index.TryGetValue(id, out int i)) list.SelectedIndices.Add(i);
        }
        if (focused is { } f && index.TryGetValue(f, out int focusedIndex)) list.FocusedItem = list.Items[focusedIndex];
    }

    private static void SelectAll(ListView list)
    {
        int count = list.VirtualMode ? list.VirtualListSize : list.Items.Count;
        list.BeginUpdate();
        try
        {
            for (int i = 0; i < count; i++) list.SelectedIndices.Add(i);
        }
        finally
        {
            list.EndUpdate();
        }
    }

    // ---- Commands -----------------------------------------------------------------------------

    private bool HandleJobKey(Keys key)
    {
        switch (key)
        {
            case Keys.Space:
                TogglePauseSelected();
                return true;
            case Keys.Delete:
                RemoveSelected(deleteFiles: false);
                return true;
            case Keys.Shift | Keys.Delete:
                RemoveSelected(deleteFiles: true);
                return true;
            case Keys.Control | Keys.Up:
                MoveSelected(MoveKind.Up);
                return true;
            case Keys.Control | Keys.Down:
                MoveSelected(MoveKind.Down);
                return true;
            case Keys.Control | Keys.Home:
                MoveSelected(MoveKind.Top);
                return true;
            case Keys.Control | Keys.End:
                MoveSelected(MoveKind.Bottom);
                return true;
            case Keys.Enter:
                OpenFolder();
                return true;
            case Keys.Control | Keys.A:
                SelectAll(_jobs);
                return true;
            default:
                return false;
        }
    }

    /// <summary>Enables the context menu items for the selection; false (menu not shown) without a selection.</summary>
    private bool UpdateMenu()
    {
        var jobs = SelectedJobs();
        if (jobs.Count == 0) return false;
        var open = jobs.Where(j => !j.IsFinished).ToList();
        _menuPause.Text = open.Count > 0 && open.All(j => j.Paused) ? "Resu&me" : "&Pause";
        _menuPause.Enabled = open.Count > 0;

        int[] selected = ListViewHelpers.SelectedIndices(_jobs);
        int n = _jobSnapshot.Count;
        bool canMoveUp = selected.Where((index, rank) => index > rank).Any();
        bool canMoveDown = selected.Where((index, rank) => index < n - selected.Length + rank).Any();
        _menuTop.Enabled = canMoveUp;
        _menuUp.Enabled = canMoveUp;
        _menuDown.Enabled = canMoveDown;
        _menuBottom.Enabled = canMoveDown;
        _menuRetry.Enabled = jobs.Any(JobRetry.CanRetry);
        _menuReprocess.Enabled = jobs.Any(j => j.IsFinished);
        _menuOpenFolder.Enabled = true;
        _menuRemove.Enabled = true;
        _menuRemoveDelete.Enabled = true;
        return true;
    }

    /// <summary>Runs a queue operation on a worker thread after the previous ones, then refreshes.</summary>
    private async void RunAction(string what, Action action)
    {
        Task task = _lastAction.ContinueWith(_ => action(), CancellationToken.None, TaskContinuationOptions.DenyChildAttach,
            TaskScheduler.Default);
        _lastAction = task;
        try
        {
            await task;
        }
        catch (Exception ex)
        {
            _session.Log.Error(LogSource, $"{what} failed", ex);
            if (!IsDisposed) UiUtil.ShowError(Prompts.OwnerOf(this), what, ex);
        }
        finally
        {
            if (!IsDisposed) RefreshIfShown();
        }
    }

    private void TogglePauseSelected()
    {
        var jobs = SelectedJobs().Where(j => !j.IsFinished).ToList();
        if (jobs.Count == 0) return;
        bool resume = jobs.All(j => j.Paused);
        Guid[] ids = jobs.Select(j => j.Id).ToArray();
        RunAction(resume ? "Resume" : "Pause", () =>
        {
            foreach (Guid id in ids)
            {
                if (resume) _downloads.ResumeJob(id);
                else _downloads.PauseJob(id);
            }
        });
    }

    private void MoveSelected(MoveKind kind)
    {
        Guid[] ids = SelectedJobs().Select(j => j.Id).ToArray();
        if (ids.Length == 0) return;
        _ensureFocusedVisible = true;
        string command = kind switch
        {
            MoveKind.Top => "Move to Top",
            MoveKind.Up => "Move Up",
            MoveKind.Down => "Move Down",
            _ => "Move to Bottom",
        };
        RunAction(command, () => MoveJobs(ids, kind));
    }

    /// <summary>Worker thread: moves the jobs against the current queue order, keeping their relative order.</summary>
    private void MoveJobs(Guid[] ids, MoveKind kind)
    {
        var selected = new HashSet<Guid>(ids);
        List<Guid> order = _downloads.GetSnapshot().Select(j => j.Id).ToList();
        switch (kind)
        {
            case MoveKind.Top:
                foreach (Guid id in order.Where(selected.Contains).Reverse().ToList()) _downloads.MoveJob(id, 0);
                break;
            case MoveKind.Bottom:
                foreach (Guid id in order.Where(selected.Contains).ToList()) _downloads.MoveJob(id, order.Count - 1);
                break;
            case MoveKind.Up:
                for (int i = 1; i < order.Count; i++)
                {
                    if (!selected.Contains(order[i]) || selected.Contains(order[i - 1])) continue;
                    _downloads.MoveJob(order[i], i - 1);
                    (order[i - 1], order[i]) = (order[i], order[i - 1]);
                }
                break;
            case MoveKind.Down:
                for (int i = order.Count - 2; i >= 0; i--)
                {
                    if (!selected.Contains(order[i]) || selected.Contains(order[i + 1])) continue;
                    _downloads.MoveJob(order[i], i + 1);
                    (order[i], order[i + 1]) = (order[i + 1], order[i]);
                }
                break;
        }
    }

    /// <summary>Downloads again what is missing; a job with nothing to download again is post-processed again (see JobRetry).</summary>
    private void RetrySelected()
    {
        Guid[] ids = SelectedJobs().Where(JobRetry.CanRetry).Select(j => j.Id).ToArray();
        if (ids.Length == 0) return;
        RunAction("Retry", () => _session.Log.Info(LogSource, JobRetry.Describe(JobRetry.Retry(_downloads, ids))));
    }

    private void ReprocessSelected()
    {
        Guid[] ids = SelectedJobs().Where(j => j.IsFinished).Select(j => j.Id).ToArray();
        if (ids.Length == 0) return;
        RunAction("Post-process Again", () =>
        {
            foreach (Guid id in ids) _downloads.ReprocessJob(id);
        });
    }

    private void RemoveSelected(bool deleteFiles)
    {
        var jobs = SelectedJobs();
        if (jobs.Count == 0) return;
        string heading = jobs.Count == 1
            ? $"Remove \"{jobs[0].Name}\" from the queue?"
            : $"Remove {UiUtil.N(jobs.Count)} jobs from the queue?";
        string text = (jobs.Any(j => !j.IsFinished) ? "Unfinished downloads are stopped. " : "")
            + "Without the option below, the downloaded files stay where they are.";
        bool? delete = Prompts.ConfirmWithOption(Prompts.OwnerOf(this), heading, text, "Remove",
            "Also delete the downloaded files", deleteFiles, deleteFiles ? TaskDialogIcon.Warning : TaskDialogIcon.Information);
        if (delete is not { } alsoDelete) return;
        Guid[] ids = jobs.Select(j => j.Id).ToArray();
        RunAction(alsoDelete ? "Remove and Delete Files" : "Remove", () =>
        {
            foreach (Guid id in ids) _downloads.RemoveJob(id, alsoDelete);
        });
    }

    private void OpenFolder()
    {
        string? folder = CurrentJob()?.Folder;
        UiUtil.OpenFolder(string.IsNullOrWhiteSpace(folder) ? _session.Settings.DownloadFolder : folder, "Open Folder");
    }

    private void ShowSelectedFile()
    {
        int[] selected = ListViewHelpers.SelectedIndices(_files);
        if (selected.Length == 0 || selected[0] >= _fileSnapshot.Count) return;
        if (_fileSnapshot[selected[0]].OutputPath is { Length: > 0 } path && File.Exists(path)) UiUtil.ShowInExplorer(path);
    }

    private async void ImportNzb()
    {
        try
        {
            string[] paths;
            using (var dialog = new OpenFileDialog
            {
                Title = "Import NZB",
                Filter = "NZB files (*.nzb)|*.nzb|All files (*.*)|*.*",
                Multiselect = true,
                CheckFileExists = true,
                RestoreDirectory = true,
            })
            {
                if (dialog.ShowDialog(Prompts.OwnerOf(this)) != DialogResult.OK) return;
                paths = dialog.FileNames;
            }

            List<string> errors = await Task.Run(() =>
            {
                var failed = new List<string>();
                foreach (string path in paths)
                {
                    try
                    {
                        _session.ImportNzb(path);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        failed.Add($"{Path.GetFileName(path)}: {UiUtil.Unwrap(ex)}");
                        _session.Log.Error(LogSource, $"Importing {path} failed", ex);
                    }
                }
                return failed;
            });
            if (IsDisposed) return;
            RefreshIfShown();
            if (errors.Count > 0) UiUtil.ShowError(Prompts.OwnerOf(this), "Import NZB", string.Join("\r\n", errors));
        }
        catch (Exception ex)
        {
            if (!IsDisposed) UiUtil.ShowError(Prompts.OwnerOf(this), "Import NZB", ex);
        }
    }

    // ---- Helpers ------------------------------------------------------------------------------

    private static ToolStripButton TextButton(string text, string toolTip, EventHandler click)
    {
        var button = new ToolStripButton(text)
        {
            DisplayStyle = ToolStripItemDisplayStyle.Text,
            ToolTipText = toolTip,
        };
        button.Click += click;
        return button;
    }

    private static ToolStripMenuItem MenuItem(string text, string? keys, Action action)
    {
        var item = new ToolStripMenuItem(text) { ShortcutKeyDisplayString = keys };
        item.Click += (_, _) => action();
        return item;
    }
}
