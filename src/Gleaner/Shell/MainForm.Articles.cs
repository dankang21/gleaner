using System.Runtime.InteropServices;
using Gleaner.Controls;
using Gleaner.Core.Common;
using Gleaner.Core.Filtering;
using Gleaner.Core.Model;
using Gleaner.Core.Nzb;
using Gleaner.Core.Services;
using Gleaner.Dialogs;
using Gleaner.Util;
using Gleaner.Views;

namespace Gleaner.Shell;

internal sealed partial class MainForm
{
    private const int ConfirmQueueAllThreshold = 200;

    private enum ViewToggle
    {
        ShowRead,
        ShowIncomplete,
        BinariesOnly,
        GroupBySet,
    }

    private CancellationTokenSource? _articleCts;
    /// <summary>The article load Esc cancelled: only that one reports it in the status bar.</summary>
    private CancellationTokenSource? _articleCancelledByEsc;
    private bool _refocusViewer;
    private bool _reapplyingRules;
    private bool _reapplyRulesAgain;

    /// <summary>Save Selection as NZB is choosing its file (name suggestion on a worker, then the file dialog).</summary>
    private bool _choosingNzbFile;

    // ---- Selection → Article tab ------------------------------------------------------------------------------------

    /// <summary>
    /// One binary: details from memory (no network). One text post: load it. Several: a summary line.
    /// </summary>
    private void OnListSelectionSettled(object? sender, EventArgs e)
    {
        try
        {
            var group = _currentGroup;
            if (group is null) return;
            int count = _list.SelectedCount;
            if (count == 0) return;
            if (count > 1)
            {
                CancelArticleLoad();
                var posts = _list.GetSelectedPosts();
                long bytes = 0;
                foreach (var post in posts) bytes += post.TotalBytes;
                _viewer.ShowEmpty($"{UiUtil.N(posts.Length)} posts selected, {Fmt.Bytes(bytes)}");
                return;
            }

            var selected = _list.PrimaryPost;
            if (selected is null) return;
            if (ReferenceEquals(_viewer.Post, selected) && _viewer.State is ViewerState.Article or ViewerState.Image or ViewerState.Loading)
            {
                return;
            }
            if (selected.IsBinary)
            {
                CancelArticleLoad();
                ShowPostDetails(group, selected);
            }
            else
            {
                _ = LoadArticleAsync(group, selected);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogError("Showing the selection", ex);
        }
    }

    private void ShowPostDetails(GroupData group, PostItem post)
    {
        string details;
        try
        {
            details = _session.GetPostDetails(group, post);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogError("Post details", ex);
            details = $"{post.Subject}\r\n\r\nDetails are not available: {ex.Message}";
        }
        _viewer.ShowDetails(post, details);
    }

    private async void OnListPreviewRequested(object? sender, EventArgs e)
    {
        try
        {
            await PreviewSelectedAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogError("Preview", ex);
        }
    }

    /// <summary>Enter: fetches the post for the Article tab (small binaries are decoded, images shown).</summary>
    private async Task PreviewSelectedAsync()
    {
        var group = _currentGroup;
        var post = _list.PrimaryPost;
        if (group is null || post is null) return;
        _list.CancelPendingSelectionNotification();
        SelectBottomTab(0);
        await LoadArticleAsync(group, post);
    }

    private async Task LoadArticleAsync(GroupData group, PostItem post)
    {
        var cts = BeginOperation(ref _articleCts);
        var ct = cts.Token;
        bool refocus = _refocusViewer || _viewer.ContainsKeyboardFocus;
        _refocusViewer = false;
        _viewer.ShowLoading(post, $"Loading \"{post.Subject}\"...");
        try
        {
            ArticleContent content;
            using (_activities.Begin("Loading article..."))
            {
                content = await _session.GetArticleAsync(group, post, ct);
            }
            // The session marked the post read, also when this load was superseded meanwhile.
            _list.RefreshStyles();
            // GetArticleAsync may finish after it was cancelled (a large decode does not check the token at the end).
            // Whatever replaced this load (another post's details, a newer load, Esc, another group) cancelled it, so a
            // late result must not overwrite the Article tab.
            ct.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_articleCts, cts) || !ReferenceEquals(_currentGroup, group)) return;
            _viewer.ShowContent(post, content);
            if (refocus) _viewer.FocusContent();
        }
        catch (Exception ex) when (ct.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            // Cancelled (also a connection that failed because it was cancelled): only Esc / the Cancel link leave
            // this load's "Loading..." state behind, everything else already shows something newer.
            if (!_closing && ReferenceEquals(_articleCts, cts) && ReferenceEquals(_viewer.Post, post)
                && _viewer.State == ViewerState.Loading)
            {
                _viewer.ShowEmpty("Cancelled.");
            }
            // Esc said "Cancelling..."; an operation it also cancelled may already have put its own result there. A load that
            // something else cancelled (a newer load, another post's details) leaves the status to Esc's own operations.
            if (!_closing && ReferenceEquals(_articleCancelledByEsc, cts) && _statusMessage == CancellingStatus)
            {
                SetStatus("Loading the article was cancelled.");
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_closing && ReferenceEquals(_articleCts, cts) && ReferenceEquals(_viewer.Post, post))
            {
                _viewer.ShowError(post, $"The article could not be loaded: {DescribeError(ex)}");
            }
            _session.Log.Warn("UI", $"Article \"{post.Subject}\": {DescribeError(ex)}");
        }
        finally
        {
            if (ReferenceEquals(_articleCancelledByEsc, cts)) _articleCancelledByEsc = null;
            EndOperation(ref _articleCts, cts);
        }
    }

    private void CancelArticleLoad() => _articleCts?.Cancel();

    /// <summary>Space at the end of an article: the next unread text post.</summary>
    private void OnViewerEndReached(object? sender, EventArgs e)
    {
        if (_currentGroup is null) return;
        _refocusViewer = true;
        if (!_list.SelectNextUnread(textOnly: true, notifyNow: true))
        {
            _refocusViewer = false;
            SetStatus("No more unread text posts.");
        }
    }

    // ---- Queueing ---------------------------------------------------------------------------------------------------

    private void QueueSelection(bool top)
    {
        var group = _currentGroup;
        if (group is null) return;
        var posts = _list.GetSelectedPosts();
        if (posts.Length == 0) return;
        QueuePosts(group, posts, top, folder: null);
    }

    private void QueueAllVisible()
    {
        var group = _currentGroup;
        if (group is null) return;
        // Deleted posts listed with View > Show Deleted Posts are not queued by this (an explicit selection is).
        var posts = _list.VisiblePosts.Where(p => !p.HasFlag(PostFlags.Deleted)).ToArray();
        if (posts.Length == 0) return;
        if (posts.Length > ConfirmQueueAllThreshold)
        {
            long bytes = posts.Sum(p => p.TotalBytes);
            if (!ConfirmBox($"Queue all {UiUtil.N(posts.Length)} visible posts ({Fmt.Bytes(bytes)})?", "Download All Visible")) return;
        }
        QueuePosts(group, posts, top: false, folder: null);
    }

    private void DownloadSelectionTo()
    {
        var group = _currentGroup;
        if (group is null) return;
        var posts = _list.GetSelectedPosts();
        if (posts.Length == 0) return;
        using var dialog = new FolderBrowserDialog
        {
            Description = "Download To",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true,
            SelectedPath = _session.Settings.DownloadFolder,
        };
        if (dialog.ShowKeepingCurrentFolder(this) != DialogResult.OK || string.IsNullOrWhiteSpace(dialog.SelectedPath)) return;
        if (ProgramFolder.IsOrContains(dialog.SelectedPath))
        {
            // The job would fail at once: nothing is downloaded there (DESIGN.md, Program folder).
            UiUtil.ShowError(this, "Download To", UiUtil.ProgramFolderRefusal());
            return;
        }
        QueuePosts(group, posts, top: false, folder: dialog.SelectedPath);
    }

    /// <summary>
    /// The Space code path: set-aware queueing through the session, then a status line. The session skips text posts (only
    /// binaries are downloaded), so the status line counts binary posts only.
    /// </summary>
    private void QueuePosts(GroupData group, IReadOnlyList<PostItem> posts, bool top, string? folder)
    {
        int binaries = 0, fresh = 0;
        long freshBytes = 0;
        foreach (var post in posts)
        {
            if (!post.IsBinary) continue;
            binaries++;
            if (post.HasFlag(PostFlags.Queued)) continue;
            fresh++;
            freshBytes += post.TotalBytes;
        }

        var jobs = _session.QueueDownload(group, posts, folder: folder, top: top);
        _lastQueuedJobs = jobs;
        if (jobs.Count == 0)
        {
            SetStatus(binaries == 0 ? "Text posts are not downloaded: only binary posts are queued."
                : binaries == 1 ? "Already queued."
                : $"Already queued: all {UiUtil.N(binaries)} {(binaries == posts.Count ? "posts" : "binary posts")}.");
        }
        else
        {
            int files = Math.Max(fresh, 1);
            SetStatus($"Queued {UiUtil.Count(files, "file")} in {UiUtil.Count(jobs.Count, "job")} "
                      + $"({Fmt.Bytes(freshBytes)}){(top ? " at the top of the queue" : "")}.");
        }
        _list.RefreshStyles();
        _queueView.RefreshNow();
    }

    // ---- Read marks, hiding, selection ------------------------------------------------------------------------------

    private void MarkSelection(bool read)
    {
        var group = _currentGroup;
        if (group is null) return;
        var posts = _list.GetSelectedPosts();
        if (posts.Length == 0) return;
        _session.MarkRead(group, posts, read);
        _list.RefreshStyles();
        SetStatus($"{UiUtil.Count(posts.Length, "post")} marked {(read ? "read" : "unread")}.");
    }

    /// <summary>
    /// Delete: deletes (hides) the selection through the session: the posts are marked read and stay hidden across filter
    /// rule changes, reloads and restarts until they are undeleted. The row after the selection is selected next.
    /// </summary>
    private void HideSelection()
    {
        var group = _currentGroup;
        if (group is null) return;
        var posts = _list.GetSelectedPosts();
        if (posts.Length == 0) return;
        var next = _list.FindNextUnselectedAfterSelection();
        _session.DeletePosts(group, posts, deleted: true);
        _list.ForceRebuild(next);
        string count = UiUtil.Count(posts.Length, "post");
        string them = posts.Length == 1 ? "it" : "them";
        SetStatus(_list.ShowDeleted
            ? $"{count} deleted (Article > Undelete restores {them})."
            : $"{count} deleted (View > Show Deleted Posts lists {them} again).");
    }

    /// <summary>Article > Undelete: restores the deleted posts of the selection (they stay read).</summary>
    private void UndeleteSelection()
    {
        var group = _currentGroup;
        if (group is null) return;
        var posts = Array.FindAll(_list.GetSelectedPosts(), static p => p.HasFlag(PostFlags.Deleted));
        if (posts.Length == 0)
        {
            SetStatus("No deleted posts are selected.");
            return;
        }
        _session.DeletePosts(group, posts, deleted: false);
        _list.ForceRebuild();
        SetStatus($"{UiUtil.Count(posts.Length, "post")} undeleted.");
    }

    /// <summary>View > Show Deleted Posts (not persisted: off at every start).</summary>
    private void ToggleShowDeleted()
    {
        bool show = !_list.ShowDeleted;
        _list.SetShowDeleted(show);
        SetStatus(show ? "Deleted posts are listed (grayed); Article > Undelete restores the selected ones." : "Deleted posts are hidden.");
    }

    private void SelectWholeSets()
    {
        int added = _list.ExtendSelectionToSets();
        SetStatus(added > 0
            ? $"Added {UiUtil.Count(added, "file")} of the same set(s) to the selection."
            : "No other files of the selected set(s) are visible.");
    }

    private void SelectNextUnread()
    {
        if (!_list.SelectNextUnread(textOnly: false, notifyNow: false)) SetStatus("No unread posts.");
    }

    private void CopySubjects()
    {
        var posts = _list.GetSelectedPosts();
        SetClipboard(string.Join(Environment.NewLine, posts.Select(p => p.Subject)),
            $"{UiUtil.Count(posts.Length, "subject")} copied.");
    }

    private void CopyMessageIds()
    {
        var group = _currentGroup;
        if (group is null) return;
        var posts = _list.GetSelectedPosts();
        var ids = new List<string>(posts.Length);
        lock (group.SyncRoot)
        {
            foreach (var post in posts)
            {
                if (post.Segments.Count > 0) ids.Add("<" + post.Segments[0].MessageId + ">");
            }
        }
        SetClipboard(string.Join(Environment.NewLine, ids), $"{UiUtil.Count(ids.Count, "message-id")} copied.");
    }

    private void SetClipboard(string text, string status)
    {
        if (string.IsNullOrEmpty(text))
        {
            SetStatus("Nothing to copy.");
            return;
        }
        try
        {
            Clipboard.SetText(text);
            SetStatus(status);
        }
        catch (ExternalException ex)
        {
            SetStatus($"The clipboard is in use by another program ({ex.Message}).", error: true);
        }
    }

    private void FilterByPoster()
    {
        var post = _list.PrimaryPost;
        if (post is null) return;
        SetFilterText(PosterFilterTerm(post.From));
        _list.Focus();
    }

    /// <summary>The address part of "Name &lt;address&gt;" (else the whole From) as one quick-filter term.</summary>
    private static string PosterFilterTerm(string? from)
    {
        string term = from ?? "";
        int open = term.LastIndexOf('<');
        int close = term.LastIndexOf('>');
        if (open >= 0 && close > open + 1) term = term[(open + 1)..close];
        term = term.Replace("\"", "").Trim();
        bool quote = term.Contains(' ') || term.StartsWith('-') || term.StartsWith('/');
        return quote ? $"\"{term}\"" : term;
    }

    private async Task HidePostsLikeThisAsync()
    {
        var group = _currentGroup;
        var post = _list.PrimaryPost;
        if (group is null || post is null) return;
        FilterRule? rule;
        using (var dialog = new HideRuleDialog(group, post))
        {
            if (ShowModal(dialog) != DialogResult.OK) return;
            rule = dialog.Rule;
        }
        if (rule is null) return;
        _session.Settings.FilterRules.Add(rule);
        SaveSettingsSafe();
        await ReapplyRulesAsync();
    }

    // ---- NZB --------------------------------------------------------------------------------------------------------

    private async Task SaveSelectionAsNzbAsync()
    {
        var group = _currentGroup;
        // Ctrl+S again while the name suggestion runs (a big selection) would open a second file dialog.
        if (group is null || _choosingNzbFile) return;
        var posts = _list.GetSelectedPosts();
        if (posts.Length == 0) return;
        string path;
        _choosingNzbFile = true;
        try
        {
            string[] subjects = Array.ConvertAll(posts, post => post.Subject ?? "");
            string suggestion = posts.Length == 1 ? SuggestNzbName(posts[0]) : await Task.Run(() => SuggestNzbName(subjects));
            using var dialog = new SaveFileDialog
            {
                Title = "Save Selection as NZB",
                Filter = "NZB files (*.nzb)|*.nzb|All files (*.*)|*.*",
                DefaultExt = "nzb",
                AddExtension = true,
                OverwritePrompt = true,
                FileName = suggestion,
                RestoreDirectory = true,
            };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            path = dialog.FileName;
        }
        finally
        {
            _choosingNzbFile = false;
        }
        using (_activities.Begin("Saving NZB..."))
        {
            await Task.Run(() => _session.ExportNzb(group, posts, path));
        }
        SetStatus($"Saved {UiUtil.Count(posts.Length, "post")} to {Path.GetFileName(path)}.");
    }

    /// <summary>One post: its file name without the extension (else its subject).</summary>
    private static string SuggestNzbName(PostItem post) =>
        NzbFileName(post.FileName is { Length: > 0 } file ? Path.GetFileNameWithoutExtension(file) : post.Subject ?? "");

    /// <summary>
    /// Several posts (any thread): the name a download job of them gets (NzbMapper.SuggestJobName: the common set name of
    /// the subjects, e.g. "Gleaner Demo Pack", else the first file's name without its extensions), not the name of
    /// whichever file is listed first ("x.vol07+01"). An NZB saved under it and imported again keeps that job name.
    /// </summary>
    private static string SuggestNzbName(IReadOnlyList<string> subjects)
    {
        var document = new NzbDocument();
        foreach (string subject in subjects) document.Files.Add(new NzbFile { Subject = subject });
        return NzbFileName(NzbMapper.SuggestJobName(document));
    }

    /// <summary>The name cut like a job folder name (surrogate pairs kept whole), with ".nzb".</summary>
    private static string NzbFileName(string name) => FileNames.SanitizeFolderName(name, "posts") + ".nzb";

    private async Task ImportNzbInteractiveAsync()
    {
        string[] files;
        using (var dialog = new OpenFileDialog
               {
                   Title = "Import NZB",
                   Filter = "NZB files (*.nzb;*.nzb.gz)|*.nzb;*.nzb.gz|All files (*.*)|*.*",
                   Multiselect = true,
                   CheckFileExists = true,
                   RestoreDirectory = true,
               })
        {
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            files = dialog.FileNames;
        }
        if (files.Length > 0) await ImportNzbFilesAsync(files, interactive: true);
    }

    /// <summary>Imports NZB files (menu, drag &amp; drop, command line, second instance); errors are collected.</summary>
    /// <remarks>
    /// Exiting stops the import after the current file (the shutdown waits for that one before it closes the session) and
    /// names the files not imported in the log; nothing is shown then, the window is already hidden.
    /// </remarks>
    internal async Task ImportNzbFilesAsync(IReadOnlyList<string> files, bool interactive)
    {
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _imports.Add(running.Task);
        try
        {
            await ImportNzbFilesCoreAsync(files, interactive);
        }
        finally
        {
            _imports.Remove(running.Task);
            running.TrySetResult();
        }
    }

    private async Task ImportNzbFilesCoreAsync(IReadOnlyList<string> files, bool interactive)
    {
        int imported = 0;
        var errors = new List<string>();
        int stoppedAt = -1;
        using (var activity = _activities.Begin("Importing NZB..."))
        {
            for (int i = 0; i < files.Count; i++)
            {
                string file = files[i];
                if (IsExiting)
                {
                    stoppedAt = i;
                    break;
                }
                activity.Report($"Importing {Path.GetFileName(file)}...", i, files.Count);
                try
                {
                    var job = await Task.Run(() => _session.ImportNzb(file));
                    imported++;
                    _session.Log.Info("UI", $"Imported \"{file}\" as job \"{job.Name}\".");
                }
                catch (ObjectDisposedException) when (IsExiting)
                {
                    // The session closed first (the shutdown stopped waiting): not an error of the file.
                    stoppedAt = i;
                    break;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    errors.Add($"{Path.GetFileName(file)}: {UiUtil.Unwrap(ex)}");
                    _session.Log.Error("UI", $"Importing \"{file}\" failed: {UiUtil.Unwrap(ex)}");
                }
            }
        }

        if (stoppedAt >= 0)
        {
            var left = files.Skip(stoppedAt).Select(f => $"\"{f}\"");
            LogWarning($"NZB import stopped because Gleaner is closing; {UiUtil.Count(files.Count - stoppedAt, "file")} not imported: "
                       + string.Join(", ", left));
        }
        if (IsExiting) return;

        if (imported > 0)
        {
            _queueView.RefreshNow();
            SelectBottomTab(1);
        }
        SetStatus(errors.Count == 0
            ? $"Imported {UiUtil.Count(imported, "NZB file")}."
            : $"Imported {UiUtil.Count(imported, "NZB file")}, {UiUtil.N(errors.Count)} failed.", errors.Count > 0);
        if (errors.Count > 0 && interactive)
        {
            string message = string.Join(Environment.NewLine, errors.Take(10));
            if (errors.Count > 10) message += $"{Environment.NewLine}... and {errors.Count - 10} more (see the log).";
            ShowErrorBox("Import NZB", message);
        }
    }

    private async void ImportNzbFilesFireAndForget(IReadOnlyList<string> files, bool interactive)
    {
        try
        {
            await ImportNzbFilesAsync(files, interactive);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogError("Importing NZB files", ex);
        }
    }

    private static bool IsNzbPath(string path) =>
        path.EndsWith(".nzb", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".nzb.gz", StringComparison.OrdinalIgnoreCase);

    // ---- Downloads --------------------------------------------------------------------------------------------------

    private void ResumeDownloads()
    {
        _session.Downloads.Resume();
        SetStatus("Downloading resumed.");
    }

    private void PauseDownloads()
    {
        _session.Downloads.Pause();
        SetStatus("Downloading paused.");
    }

    private void TogglePause()
    {
        if (DownloadsPaused)
        {
            ResumeDownloads();
        }
        else
        {
            PauseDownloads();
        }
        UpdateToolbar();
    }

    /// <summary>Retries the failed and damaged jobs; one with nothing to download again is post-processed again.</summary>
    private void RetryFailedJobs()
    {
        Guid[] ids = _session.Downloads.GetSnapshot()
            .Where(job => job.Status is JobStatus.Failed or JobStatus.CompletedWithWarnings)
            .Select(job => job.Id).ToArray();
        if (ids.Length == 0)
        {
            SetStatus("No failed jobs.");
            return;
        }
        string text = JobRetry.Describe(JobRetry.Retry(_session.Downloads, ids));
        _session.Log.Info("UI", text);
        _queueView.RefreshNow();
        SetStatus(text);
    }

    private void ClearFinishedJobs()
    {
        _session.Downloads.ClearFinished();
        _queueView.RefreshNow();
        SetStatus("Finished jobs removed from the queue (files are kept).");
    }

    // ---- View -------------------------------------------------------------------------------------------------------

    private void ToggleView(ViewToggle toggle)
    {
        var settings = _session.Settings;
        switch (toggle)
        {
            case ViewToggle.ShowRead:
                settings.ShowRead = !settings.ShowRead;
                break;
            case ViewToggle.ShowIncomplete:
                settings.ShowIncomplete = !settings.ShowIncomplete;
                break;
            case ViewToggle.BinariesOnly:
                settings.BinariesOnly = !settings.BinariesOnly;
                break;
            case ViewToggle.GroupBySet:
                settings.GroupBySet = !settings.GroupBySet;
                break;
        }
        SaveSettingsSafe();
        ApplyViewSettings();
    }

    private void ApplyViewSettings()
    {
        var settings = _session.Settings;
        _list.SetColorTextPosts(!settings.BinariesOnly);
        _list.SetGroupBySet(settings.GroupBySet);
        ApplyFilterNow();
        UpdateToolbar();
    }

    private void RestartFilterTimer()
    {
        _filterTimer.Stop();
        _filterTimer.Start();
    }

    /// <summary>Builds the quick filter from the filter box and the view toggles and hands it to the list.</summary>
    private void ApplyFilterNow()
    {
        _filterTimer.Stop();
        var settings = _session.Settings;
        string text = _filterBox.Text;
        var filter = new QuickFilter(text)
        {
            HideRead = !settings.ShowRead,
            HideIncomplete = !settings.ShowIncomplete,
            BinariesOnly = settings.BinariesOnly,
        };
        // Selected posts that only fail "hide read" stay visible (a post does not vanish while it is being read).
        var sticky = filter.HideRead
            ? new QuickFilter(text) { HideIncomplete = filter.HideIncomplete, BinariesOnly = filter.BinariesOnly }
            : null;
        _appliedFilterText = text;
        _list.SetFilter(filter, sticky);
        ShowFilterError(filter.Error);
    }

    private void ShowFilterError(string? error)
    {
        var back = error is null ? SystemColors.Window : FilterErrorBack;
        if (_filterBox.BackColor != back) _filterBox.BackColor = back;
        string tip = error is null ? FilterCue : $"Filter error: {error}";
        if (_filterBox.ToolTipText != tip) _filterBox.ToolTipText = tip;
    }

    private void FocusFilterBox()
    {
        _filterBox.Focus();
        _filterBox.SelectAll();
    }

    private void ToggleMaximizeList()
    {
        _listMaximized = !_listMaximized;
        _mainSplit.Panel1Collapsed = _listMaximized;
        _rightSplit.Panel2Collapsed = _listMaximized;
        if (_listMaximized) _list.Focus();
    }

    /// <summary>F6 / Shift+F6: tree → list → bottom pane (the visible ones).</summary>
    private void CyclePane(bool forward)
    {
        var panes = new List<Control>(3);
        if (!_mainSplit.Panel1Collapsed) panes.Add(_tree);
        panes.Add(_list);
        if (!_rightSplit.Panel2Collapsed && _tabs.SelectedTab is { } page) panes.Add(page);
        int current = panes.FindIndex(p => p.ContainsFocus);
        int next = current < 0 ? 0 : (current + (forward ? 1 : panes.Count - 1)) % panes.Count;
        var target = panes[next];
        if (target is TabPage tab)
        {
            if (tab.Contains(_viewer))
            {
                _viewer.FocusContent();
            }
            else if (!tab.SelectNextControl(null, true, true, true, true))
            {
                tab.Focus();
            }
        }
        else
        {
            target.Focus();
        }
    }

    private async Task ShowFilterRulesAsync()
    {
        DialogResult result;
        // The group being opened counts as current too (its GroupData is not there yet).
        using (var dialog = new FilterRulesDialog(_session, _currentNode?.Name ?? _currentGroup?.Name))
        {
            result = ShowModal(dialog);
        }
        if (result == DialogResult.OK) await ReapplyRulesAsync();
    }

    /// <summary>
    /// Re-applies the persistent rules to every loaded group (on a worker) and refreshes the list. A request while a pass
    /// is running (the rules changed again) is folded into one more pass of the running call.
    /// </summary>
    private async Task ReapplyRulesAsync()
    {
        if (_reapplyingRules)
        {
            _reapplyRulesAgain = true;
            return;
        }
        _reapplyingRules = true;
        try
        {
            using var activity = _activities.Begin("Applying filter rules...");
            do
            {
                _reapplyRulesAgain = false;
                var groups = _loadedGroups.ToArray();
                for (int i = 0; i < groups.Length && !_closing; i++)
                {
                    var group = groups[i];
                    // Closed by the LRU meanwhile: its rules are applied when it is loaded again.
                    if (!_loadedGroups.Contains(group)) continue;
                    activity.Report($"Applying filter rules to {group.Name}...", i, groups.Length);
                    await Task.Run(() => _session.ReapplyFilterRules(group));
                }
            }
            while (_reapplyRulesAgain && !_closing);
        }
        finally
        {
            _reapplyingRules = false;
            _reapplyRulesAgain = false;
        }
        if (_closing || IsDisposed) return;
        if (_currentGroup is { } current)
        {
            _list.SetHighlightColors(HighlightColors.Create(_session.Settings.FilterRules, current.Name));
        }
        _list.ForceRebuild();
        SetStatus("Filter rules applied.");
    }

    private void ShowOptionsDialog()
    {
        DialogResult result;
        using (var dialog = new OptionsDialog(_session))
        {
            result = ShowModal(dialog);
        }
        if (result == DialogResult.OK) ApplySettingsToUi();
    }

    private void ShowPar2Dialog()
    {
        using var dialog = new Par2Dialog(_session, null);
        ShowModal(dialog);
    }

    private void ShowShortcuts()
    {
        using var dialog = new ShortcutsDialog(_commands.All);
        ShowModal(dialog);
    }

    private void ShowAbout()
    {
        using var dialog = new AboutDialog { DataFolder = _session.Paths.DataDir };
        ShowModal(dialog);
    }
}
