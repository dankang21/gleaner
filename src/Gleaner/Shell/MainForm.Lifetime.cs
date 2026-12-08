using Gleaner.Controls;
using Gleaner.Core.Common;
using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Util;

namespace Gleaner.Shell;

internal sealed partial class MainForm
{
    private const int DefaultLogicalWidth = 1280;
    private const int DefaultLogicalHeight = 820;

    /// <summary>An error in the status bar stays at least this long before a command clears it.</summary>
    private const int ErrorShownMs = 10_000;

    private FormWindowState _restoreState = FormWindowState.Normal;
    private DownloadStats? _lastStats;
    private Task? _pipeTask;
    private bool _closing;
    private bool _closeReady;
    private bool _layoutApplied;
    private bool _eventsAttached;
    private bool _hideTrayAfterBalloon;
    private bool _timerErrorLogged;
    private int _treeRebuildPending;

    /// <summary>NZB imports running (UI thread): the shutdown lets their current file finish before closing the session.</summary>
    private readonly List<Task> _imports = new();

    /// <summary>The window is closing (or its operations were cancelled for it): start nothing new, show nothing.</summary>
    private bool IsExiting => _closing || _lifetimeCts.IsCancellationRequested;

    // ---- Startup ----------------------------------------------------------------------------------------------------

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        var settings = _session.Settings;
        var layout = settings.Window;

        RestoreWindowBounds(layout);
        ApplyFonts();
        _filterBox.Width = LogicalToDeviceUnits(260);
        _list.ApplyColumnWidths(layout.ColumnWidths);
        string sortColumn = layout.SortColumn is { } column && PostColumns.IsKnown(column) ? column : PostColumns.Date;
        _list.SetSort(sortColumn, sortColumn == layout.SortColumn ? layout.SortDescending : true);
        SelectBottomTab(Math.Clamp(layout.BottomTabIndex, 0, _tabs.TabCount - 1));
        ApplyViewSettings();
        RebuildTree(); // also puts the start hint into the Article tab
        RestoreNewCounts();
        _trayIcon.Visible = settings.MinimizeToTray;

        AttachSessionEvents();
        UpdateStatusBar();
        UpdateTitle();
        UpdateToolbar();
        _uiTimer.Start();
        if (_options.Instance is { IsFirst: true } instance) _pipeTask = RunPipeServerAsync(instance);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        // Splitters after the window has its final (possibly maximized) size.
        ApplySplitterLayout();
        _tree.Focus();

        if (_options.NzbFiles.Count > 0) ImportNzbFilesFireAndForget(_options.NzbFiles, interactive: !_suppressPrompts);
        if (_session.Settings.Servers.Count == 0)
        {
            SetStatus("No news server configured: Server > Servers... adds one.");
        }
    }

    private void RestoreWindowBounds(WindowLayout layout)
    {
        var saved = new Rectangle(layout.X, layout.Y, layout.Width, layout.Height);
        bool usable = !(layout.X == -1 && layout.Y == -1) && layout.Width >= 200 && layout.Height >= 150 && IsOnScreen(saved);
        if (usable)
        {
            Bounds = saved;
            // Moving onto a monitor with another DPI rescales the window; keep the saved size.
            if (Size != saved.Size) Size = saved.Size;
        }
        else
        {
            var area = (Screen.PrimaryScreen ?? Screen.FromControl(this)).WorkingArea;
            int width = Math.Min(LogicalToDeviceUnits(DefaultLogicalWidth), area.Width);
            int height = Math.Min(LogicalToDeviceUnits(DefaultLogicalHeight), area.Height);
            Bounds = new Rectangle(area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2, width, height);
        }
        if (layout.Maximized) WindowState = FormWindowState.Maximized;
    }

    private static bool IsOnScreen(Rectangle bounds)
    {
        foreach (var screen in Screen.AllScreens)
        {
            var visible = Rectangle.Intersect(screen.WorkingArea, bounds);
            if (visible.Width >= 100 && visible.Height >= 50) return true;
        }
        return false;
    }

    private void ApplySplitterLayout()
    {
        var layout = _session.Settings.Window;
        SetSplitterDistance(_mainSplit, LogicalToDeviceUnits(Math.Max(80, layout.GroupPaneWidth)));
        SetSplitterDistance(_rightSplit, LogicalToDeviceUnits(Math.Max(60, layout.ArticlePaneHeight)));
        _layoutApplied = true;
    }

    private static void SetSplitterDistance(SplitContainer split, int distance)
    {
        int total = split.Orientation == Orientation.Vertical ? split.Width : split.Height;
        int max = total - split.Panel2MinSize - split.SplitterWidth;
        if (max < split.Panel1MinSize) return;
        try
        {
            split.SplitterDistance = Math.Clamp(distance, split.Panel1MinSize, max);
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or InvalidOperationException)
        {
            // The container is smaller than its panels' minimum sizes; keep the current split.
        }
    }

    private void SaveLayout()
    {
        var layout = _session.Settings.Window;
        var bounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        if (bounds.Width > 0 && bounds.Height > 0)
        {
            layout.X = bounds.X;
            layout.Y = bounds.Y;
            layout.Width = bounds.Width;
            layout.Height = bounds.Height;
        }
        layout.Maximized = WindowState == FormWindowState.Maximized
                           || (WindowState == FormWindowState.Minimized && _restoreState == FormWindowState.Maximized);
        if (_layoutApplied)
        {
            layout.GroupPaneWidth = ToLogical(_mainSplit.SplitterDistance);
            layout.ArticlePaneHeight = ToLogical(_rightSplit.SplitterDistance);
        }
        layout.ColumnWidths = _list.GetColumnWidths();
        layout.SortColumn = _list.SortColumn;
        layout.SortDescending = _list.SortDescending;
        layout.BottomTabIndex = _tabs.SelectedIndex;
    }

    private int ToLogical(int value) => (int)Math.Round(value * 96.0 / Math.Max(1, DeviceDpi));

    private void ApplyFonts()
    {
        var settings = _session.Settings;
        var listFont = LoadFont(settings.ListFont, "Segoe UI", 9f);
        var bodyFont = LoadFont(settings.BodyFont, "Consolas", 10f);

        // Only a different font replaces (and then disposes) the current one. An equal font changes nothing, and the
        // controls would keep the instance they have (Control.Font ignores an equal font): it must stay alive.
        if (_listFont is not null && _listFont.Equals(listFont))
        {
            listFont.Dispose();
        }
        else
        {
            var oldList = _listFont;
            _listFont = listFont;
            _list.Font = listFont;
            _tree.SetBaseFont(listFont);
            oldList?.Dispose();
        }

        if (_bodyFont is not null && _bodyFont.Equals(bodyFont))
        {
            bodyFont.Dispose();
        }
        else
        {
            var oldBody = _bodyFont;
            _bodyFont = bodyFont;
            _viewer.SetBodyFont(bodyFont);
            oldBody?.Dispose();
        }
    }

    private static Font LoadFont(string? spec, string family, float size)
    {
        var fallback = new Font(family, size);
        var font = UiUtil.ParseFont(spec, fallback);
        if (!ReferenceEquals(font, fallback)) fallback.Dispose();
        return font;
    }

    /// <summary>After the Options dialog: fonts, toggles, colors, tray.</summary>
    private void ApplySettingsToUi()
    {
        ApplyFonts();
        ApplyViewSettings();
        if (_currentGroup is { } group)
        {
            _list.SetHighlightColors(HighlightColors.Create(_session.Settings.FilterRules, group.Name));
        }
        _trayIcon.Visible = _session.Settings.MinimizeToTray || !Visible;
        RebuildTree();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        _filterBox.Width = LogicalToDeviceUnits(260);
    }

    // ---- Session events ---------------------------------------------------------------------------------------------

    private void AttachSessionEvents()
    {
        if (_eventsAttached) return;
        _session.SettingsChanged += OnSessionSettingsChanged;
        _session.Downloads.JobFinished += OnJobFinished;
        _session.Downloads.QueueChanged += OnQueueChanged;
        _eventsAttached = true;
    }

    private void DetachSessionEvents()
    {
        if (!_eventsAttached) return;
        _eventsAttached = false;
        try
        {
            _session.SettingsChanged -= OnSessionSettingsChanged;
            _session.Downloads.JobFinished -= OnJobFinished;
            _session.Downloads.QueueChanged -= OnQueueChanged;
        }
        catch (ObjectDisposedException)
        {
            // Already gone.
        }
    }

    /// <summary>
    /// Raised on any thread, once per change: subscribing to 200 groups in the group list raises it 200 times in a row.
    /// The tree is rebuilt once for a burst (after it, from the message loop), not once per event: every rebuild
    /// recreates all nodes and reads the stored counts of every group that is not loaded.
    /// </summary>
    private void OnSessionSettingsChanged(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _treeRebuildPending, 1) != 0) return;
        if (IsDisposed || Disposing || !IsHandleCreated)
        {
            Volatile.Write(ref _treeRebuildPending, 0);
            return;
        }
        try
        {
            BeginInvoke(new Action(RunPendingTreeRebuild));
        }
        catch (InvalidOperationException)
        {
            // The window handle is gone (closing).
            Volatile.Write(ref _treeRebuildPending, 0);
        }
    }

    private void RunPendingTreeRebuild()
    {
        if (Volatile.Read(ref _treeRebuildPending) == 0 || _closing || IsDisposed) return;
        RebuildTree(); // clears the flag
        _trayIcon.Visible = _session.Settings.MinimizeToTray || !Visible;
    }

    private void OnJobFinished(object? sender, DownloadJobSnapshot job) => this.InvokeIfNeeded(() => HandleJobFinished(job));

    private void HandleJobFinished(DownloadJobSnapshot job)
    {
        if (_closing) return;
        bool ok = job.Status == JobStatus.Completed;
        string outcome = job.Status switch
        {
            JobStatus.Completed => "completed",
            JobStatus.CompletedWithWarnings => "completed with warnings",
            _ => "failed",
        };
        string text = $"{job.Name}: {outcome}" + (string.IsNullOrWhiteSpace(job.Message) ? "." : $" ({job.Message}).");
        SetStatus($"Download {text}", error: job.Status == JobStatus.Failed);
        _statusJob = job.Id;
        Volatile.Write(ref _queueChanged, 1); // the job may have left the queue already
        if (_session.Settings.NotifyOnComplete && !IsWindowActive)
        {
            ShowBalloon(ok ? "Download complete" : "Download finished", text, ok ? ToolTipIcon.Info : ToolTipIcon.Warning);
        }
        _list.RefreshStyles();
    }

    private bool IsWindowActive => Visible && WindowState != FormWindowState.Minimized && ReferenceEquals(ActiveForm, this);

    private void OnQueueChanged(object? sender, EventArgs e) => Volatile.Write(ref _queueChanged, 1);

    // ---- Status bar, title, timer -----------------------------------------------------------------------------------

    private void OnUiTimerTick(object? sender, EventArgs e)
    {
        if (_closing) return;
        try
        {
            _list.CheckForChanges();
            ClearStaleJobStatus();
            UpdateStatusBar();
            UpdateTitle();
            _tree.UpdateNodeTexts(LiveUnread);
            UpdateToolbar();
            if (_currentGroup is not null) ShowFilterError(_list.FilterError);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_timerErrorLogged) return;
            _timerErrorLogged = true;
            LogError("Updating the status", ex);
        }
    }

    private void SetStatus(string text, bool error = false)
    {
        _statusMessage = text ?? "";
        _statusIsError = error;
        _statusSince = Environment.TickCount64;
        _statusJob = null;
        if (_activities.Current is null && !IsDisposed)
        {
            SetItemText(_statusText, _statusMessage);
            _statusText.ForeColor = error ? StateColors.Failed : SystemColors.ControlText;
        }
    }

    /// <summary>
    /// A command starts: the last message gives way, so it is not read as this command's result. An error stays until it
    /// has been shown for <see cref="ErrorShownMs"/> (a job can fail just before a key is pressed).
    /// </summary>
    private void ClearStatusForCommand()
    {
        if (_statusMessage.Length == 0 || (_statusIsError && Environment.TickCount64 - _statusSince < ErrorShownMs)) return;
        SetStatus("");
    }

    /// <summary>
    /// A finished job's message goes once the job left the queue (Remove, Clear Finished) or runs again (Retry,
    /// Post-process Again).
    /// </summary>
    private void ClearStaleJobStatus()
    {
        if (_statusJob is not { } id || Interlocked.Exchange(ref _queueChanged, 0) == 0) return;
        try
        {
            if (!_session.Downloads.GetSnapshot().Any(job => job.Id == id && job.IsFinished)) SetStatus("");
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            // Closing.
        }
    }

    private static void SetItemText(ToolStripItem item, string text)
    {
        if (!string.Equals(item.Text, text, StringComparison.Ordinal)) item.Text = text;
    }

    private void UpdateStatusBar()
    {
        if (IsDisposed) return;
        UpdateActivityStatus();

        var group = _currentGroup;
        if (group is not null)
        {
            int total = group.Count;
            int shown = _list.VisibleCount;
            string posts = $"Posts {UiUtil.N(total)} ({UiUtil.N(group.UnreadCount)} unread)";
            if (shown != total) posts += $", {UiUtil.N(shown)} shown";
            SetItemText(_postsLabel, posts);
        }
        _postsLabel.Visible = group is not null;

        var stats = TryGetStats();
        _lastStats = stats;
        if (stats is null) return;
        SetItemText(_speedLabel, "↓ " + Fmt.Speed(stats.BytesPerSecond));
        SetItemText(_queueLabel, stats.RemainingBytes > 0
            ? $"Queue {Fmt.Bytes(stats.RemainingBytes)}" + (stats.Eta is { } eta && !stats.Paused ? $", ETA {Fmt.Duration(eta)}" : "")
            : "Queue empty");
        SetItemText(_connectionsLabel, $"Conn {ActiveConnections()}");
        string paused = stats.AutoPauseReason ?? (stats.Paused ? "Paused" : "");
        SetItemText(_pausedLabel, paused);
        _pausedLabel.Visible = paused.Length > 0;
    }

    /// <summary>The left of the status bar: the running activity (text + progress), else the last status message.</summary>
    private void UpdateActivityStatus()
    {
        if (_closing || IsDisposed) return;
        var activity = _activities.Current;
        if (activity is not null)
        {
            var state = activity.State;
            SetItemText(_statusText, state.Text);
            _statusText.ForeColor = SystemColors.ControlText;
            if (state.Total > 0)
            {
                if (_statusProgress.Style != ProgressBarStyle.Blocks) _statusProgress.Style = ProgressBarStyle.Blocks;
                _statusProgress.Value = (int)Math.Clamp(state.Done * 1000 / state.Total, 0, 1000);
            }
            else if (_statusProgress.Style != ProgressBarStyle.Marquee)
            {
                _statusProgress.Style = ProgressBarStyle.Marquee;
            }
            if (!_statusProgress.Visible) _statusProgress.Visible = true;
        }
        else
        {
            if (_statusProgress.Visible) _statusProgress.Visible = false;
            SetItemText(_statusText, _statusMessage);
            _statusText.ForeColor = _statusIsError ? StateColors.Failed : SystemColors.ControlText;
        }
    }

    private DownloadStats? TryGetStats()
    {
        try
        {
            return _session.Downloads.GetStats();
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            return null;
        }
    }

    private int ActiveConnections()
    {
        try
        {
            return _session.Pools.ActiveConnections;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            return 0;
        }
    }

    /// <summary>"Gleaner - &lt;group&gt;"; while downloading "Gleaner - 3.2 MB/s - &lt;group&gt;".</summary>
    private void UpdateTitle()
    {
        if (IsDisposed) return;
        var parts = new List<string>(3) { UiUtil.AppName };
        if (_lastStats is { BytesPerSecond: > 0, Paused: false, RemainingBytes: > 0 } stats) parts.Add(Fmt.Speed(stats.BytesPerSecond));
        if (_currentNode is { } node) parts.Add(node.Name);
        string title = string.Join(" - ", parts);
        if (!string.Equals(Text, title, StringComparison.Ordinal)) Text = title;
        string tip = title.Length > 63 ? title[..63] : title;
        if (!string.Equals(_trayIcon.Text, tip, StringComparison.Ordinal)) _trayIcon.Text = tip;
    }

    // ---- Tray -------------------------------------------------------------------------------------------------------

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (WindowState == FormWindowState.Minimized)
        {
            if (!_closing && Visible && _session.Settings.MinimizeToTray)
            {
                _trayIcon.Visible = true;
                Hide();
            }
        }
        else
        {
            _restoreState = WindowState;
        }
    }

    private void RestoreFromTray()
    {
        if (_closing || IsDisposed) return;
        if (!Visible) Show();
        if (WindowState == FormWindowState.Minimized) WindowState = _restoreState;
        Activate();
        BringToFront();
        if (!_session.Settings.MinimizeToTray && !_hideTrayAfterBalloon) _trayIcon.Visible = false;
    }

    private void ShowBalloon(string title, string text, ToolTipIcon icon)
    {
        if (!_trayIcon.Visible)
        {
            _trayIcon.Visible = true;
            _hideTrayAfterBalloon = true;
        }
        _balloonTimer.Stop();
        _balloonTimer.Start();
        _trayIcon.ShowBalloonTip(5000, title, string.IsNullOrEmpty(text) ? title : text, icon);
    }

    private void OnBalloonTimerTick(object? sender, EventArgs e)
    {
        _balloonTimer.Stop();
        if (_hideTrayAfterBalloon && !_session.Settings.MinimizeToTray && Visible) _trayIcon.Visible = false;
        _hideTrayAfterBalloon = false;
    }

    // ---- Drag & drop, second instance -------------------------------------------------------------------------------

    protected override void OnDragEnter(DragEventArgs drgevent)
    {
        base.OnDragEnter(drgevent);
        drgevent.Effect = GetDroppedNzbFiles(drgevent.Data).Count > 0 ? DragDropEffects.Copy : DragDropEffects.None;
    }

    protected override void OnDragDrop(DragEventArgs drgevent)
    {
        base.OnDragDrop(drgevent);
        var files = GetDroppedNzbFiles(drgevent.Data);
        if (files.Count == 0) return;
        Activate();
        ImportNzbFilesFireAndForget(files, interactive: true);
    }

    private static List<string> GetDroppedNzbFiles(IDataObject? data)
    {
        if (data?.GetData(DataFormats.FileDrop) is not string[] paths) return [];
        return paths.Where(IsNzbPath).ToList();
    }

    private async Task RunPipeServerAsync(SingleInstance instance)
    {
        try
        {
            await instance.RunServerAsync(lines => this.InvokeIfNeeded(() => OnInstanceMessage(lines)), _session.Log,
                _lifetimeCts.Token);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogError("Instance pipe", ex);
        }
    }

    /// <summary>A second instance was started: show the window and import its NZB arguments.</summary>
    private void OnInstanceMessage(IReadOnlyList<string> lines)
    {
        if (_closing || IsDisposed) return;
        RestoreFromTray();
        var files = lines
            .Where(line => !string.Equals(line, SingleInstance.ActivateCommand, StringComparison.OrdinalIgnoreCase) && IsNzbPath(line))
            .ToList();
        if (files.Count > 0) ImportNzbFilesFireAndForget(files, interactive: true);
    }

    // ---- Closing ----------------------------------------------------------------------------------------------------

    /// <summary>
    /// First pass: confirm (downloads running), cancel the close and run the asynchronous shutdown (save layout and
    /// settings, hide, dispose the session bounded to 10 s, stop the demo server and the pipe). The shutdown closes the
    /// form again; that second pass goes through. Windows shutdown / Task Manager: save synchronously and close at once
    /// (Program then disposes the session, bounded).
    /// </summary>
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_closeReady)
        {
            base.OnFormClosing(e);
            return;
        }
        if (_closing)
        {
            e.Cancel = true;
            return;
        }
        base.OnFormClosing(e);
        if (e.Cancel) return;

        if (e.CloseReason is CloseReason.WindowsShutDown or CloseReason.TaskManagerClosing)
        {
            _closing = true;
            _closeReady = true;
            PrepareShutdown();
            return;
        }

        if (!_suppressPrompts)
        {
            if (IsHandleCreated && !NativeMethods.IsWindowEnabled(Handle))
            {
                // A modal dialog is open (Exit from the tray menu): that one is closed first.
                e.Cancel = true;
                RestoreFromTray();
                return;
            }
            if (ShouldConfirmExit())
            {
                if (!Visible || WindowState == FormWindowState.Minimized) RestoreFromTray();
                if (!UiUtil.Confirm(this,
                        "Downloads are still running. Exit anyway?\n\nThe queue is saved and continues next time.", "Exit"))
                {
                    e.Cancel = true;
                    return;
                }
            }
        }

        e.Cancel = true;
        _closing = true;
        _ = ShutdownAsync();
    }

    private bool ShouldConfirmExit()
    {
        if (!_session.Settings.ConfirmOnExitWhileDownloading) return false;
        return TryGetStats() is { RemainingBytes: > 0, Paused: false };
    }

    /// <summary>Stops timers and operations, saves the layout and the settings, detaches from the session.</summary>
    private void PrepareShutdown()
    {
        _uiTimer.Stop();
        _filterTimer.Stop();
        _balloonTimer.Stop();
        // Every operation token is linked to the lifetime token.
        _lifetimeCts.Cancel();
        try
        {
            SaveLayout();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogError("Saving the window layout", ex);
        }
        SaveSettingsSafe();
        DetachSessionEvents();
        _trayIcon.Visible = false;
    }

    private async Task ShutdownAsync()
    {
        try
        {
            PrepareShutdown();
            Hide();
            // The views poll the download manager and listen to the log: stop them before the session goes away.
            _queueView.Dispose();
            _logView.Dispose();
            // A running NZB import stops after its current file: let that one finish before the session goes away.
            if (_imports.Count > 0) await Task.WhenAny(Task.WhenAll(_imports.ToArray()), Task.Delay(TimeSpan.FromSeconds(5)));
            _session.Log.Info("App", "Exiting.");
            CrashLog.SessionLog = null;
            await DisposeBoundedAsync(() => _session.DisposeAsync(), TimeSpan.FromSeconds(10), "Closing the session");
            if (_options.DemoServer is { } server)
            {
                await DisposeBoundedAsync(() => server.DisposeAsync(), TimeSpan.FromSeconds(5), "Stopping the demo server");
            }
            if (_pipeTask is { } pipe) await Task.WhenAny(pipe, Task.Delay(TimeSpan.FromSeconds(2)));
            ShutdownCompleted = true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            CrashLog.Write("App", $"Shutdown failed: {ex}");
        }
        finally
        {
            _closeReady = true;
            if (!IsDisposed) Close();
        }
    }

    /// <summary>Runs an asynchronous dispose, waiting at most <paramref name="timeout"/>; failures go to the crash file.</summary>
    private static async Task DisposeBoundedAsync(Func<ValueTask> dispose, TimeSpan timeout, string what)
    {
        try
        {
            var task = dispose().AsTask();
            using var delayCts = new CancellationTokenSource();
            var finished = await Task.WhenAny(task, Task.Delay(timeout, delayCts.Token));
            delayCts.Cancel();
            if (!ReferenceEquals(finished, task))
            {
                CrashLog.Write("App", $"{what} did not finish within {timeout.TotalSeconds:0} seconds.");
                return;
            }
            await task;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            CrashLog.Write("App", $"{what} failed: {ex}");
        }
    }

    // ---- Messages and logging ---------------------------------------------------------------------------------------

    private void SaveSettingsSafe()
    {
        try
        {
            _session.SaveSettings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            LogError("Saving the settings", ex);
            SetStatus($"The settings could not be saved: {ex.Message}", error: true);
        }
    }

    private void LogError(string context, Exception ex)
    {
        try
        {
            _session.Log.Error("UI", $"{context}: {ex}");
        }
        catch (Exception logEx) when (logEx is ObjectDisposedException or IOException or InvalidOperationException)
        {
            CrashLog.Write("UI", $"{context}: {ex}");
        }
    }

    private void LogWarning(string text)
    {
        try
        {
            _session.Log.Warn("UI", text);
        }
        catch (Exception logEx) when (logEx is ObjectDisposedException or IOException or InvalidOperationException)
        {
            CrashLog.Write("UI", text);
        }
    }

    // While the window closes (it is hidden first) no box is shown: a modal box owned by the hidden window would block
    // nothing but confuse; the message goes to the log, and questions get "no".

    private bool ConfirmBox(string message, string title) => !_closing && (_suppressPrompts || UiUtil.Confirm(this, message, title));

    private void ShowErrorBox(string title, Exception ex)
    {
        if (_closing && !IsDisposed)
        {
            LogError(title, ex);
            return;
        }
        if (_suppressPrompts || IsDisposed) return;
        UiUtil.ShowError(this, title, ex);
    }

    private void ShowErrorBox(string title, string message)
    {
        if (_suppressPrompts || _closing || IsDisposed)
        {
            LogWarning($"{title}: {message}");
            return;
        }
        UiUtil.ShowError(this, title, message);
    }

    private void ShowInfoBox(string message, string title)
    {
        if (_suppressPrompts || _closing || IsDisposed)
        {
            try
            {
                _session.Log.Info("UI", $"{title}: {message}");
            }
            catch (Exception logEx) when (logEx is ObjectDisposedException or IOException or InvalidOperationException)
            {
                CrashLog.Write("UI", $"{title}: {message}");
            }
            return;
        }
        UiUtil.ShowInfo(this, message, title);
    }
}
