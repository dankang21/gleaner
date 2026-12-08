using Gleaner.Util;

namespace Gleaner.Shell;

internal sealed partial class MainForm
{
    private static Func<Task> Sync(Action action) => () =>
    {
        action();
        return Task.CompletedTask;
    };

    /// <summary>
    /// The single command table: key bindings (ProcessCmdKey for Global, the panes' KeyDown for Tree/List/Viewer),
    /// menu items with their shortcut text, toolbar buttons and the F1 sheet all come from here.
    /// </summary>
    private void DefineCommands()
    {
        const CommandContext G = CommandContext.Global;
        const CommandContext L = CommandContext.List;
        var c = _commands;

        // File
        c.Add("file.importNzb", G, "&Import NZB...", "Import .nzb files into the download queue", [Keys.Control | Keys.O],
            ImportNzbInteractiveAsync);
        c.Add("file.saveNzb", G, "&Save Selection as NZB...", "Save the selected posts as an .nzb file", [Keys.Control | Keys.S],
            SaveSelectionAsNzbAsync, HasSelection);
        c.Add("file.openDownloadFolder", G, "Open &Download Folder", "Open the download folder in Explorer", [],
            Sync(() => UiUtil.OpenFolder(_session.Settings.DownloadFolder, "Open Download Folder")));
        c.Add("file.exit", G, "E&xit", "Exit Gleaner", [], Sync(Close));

        // Server
        c.Add("server.servers", G, "&Servers...", "Add, edit and remove news servers", [], Sync(ShowServersDialog));
        c.Add("server.groupList", G, "&Group List...", "Browse the server's group list and subscribe", [Keys.Control | Keys.G],
            Sync(ShowGroupListDialog));
        c.Add("server.refreshGroupList", G, "&Refresh Group List", "Download the full group list from the server", [],
            RefreshGroupListAsync, HasServerTarget);
        c.Add("server.edit", G, "&Edit Server...", "Edit the selected server", [], Sync(EditServer), HasServerTarget);
        c.Add("server.testConnection", G, "&Test Connection", "Connect to the server and show a report", [],
            TestConnectionAsync, HasServerTarget);

        // Group
        c.Add("group.getNew", G, "Get &New Headers", "Get new headers for the current group", [Keys.F5],
            () => RunGroupFlowAsync(FetchRequest.Auto), HasGroupTarget);
        c.Add("group.getAll", G, "Get &All Headers", "Get every header of the group the server still has", [],
            () => RunGroupFlowAsync(FetchRequest.All), HasGroupTarget);
        c.Add("group.getHeaders", G, "Get &Headers...", "Get headers: new / all / last N", [Keys.Control | Keys.F5],
            () => RunGroupFlowAsync(FetchRequest.Ask), HasGroupTarget);
        c.Add("group.refreshCounts", G, "Refresh All &Counts",
            "Check every subscribed group for new articles (no header download)", [Keys.Shift | Keys.F5],
            RefreshAllCountsAsync, () => _tree.AllGroups.Any());
        c.Add("group.stop", G, "&Stop", "Cancel the running header, group, count, article or server operation (filter box: clear it)",
            [Keys.Escape], Sync(CancelOperations), IsOperationRunning);
        c.Add("group.markAllRead", G, "&Mark All Read", "Mark all posts of the group read (catch up)", [Keys.Control | Keys.R],
            MarkAllReadAsync, HasGroupTarget);
        c.Add("group.purge", G, "&Purge Headers...", "Delete the cached headers and read marks of the group", [], PurgeAsync,
            HasGroupTarget);
        c.Add("group.unsubscribe", G, "&Unsubscribe...", "Unsubscribe from the group (confirm)", [], Sync(UnsubscribeTarget),
            HasGroupTarget);

        // Article list
        c.Add("article.preview", L, "&Preview", "Preview / view the selected post in the Article tab",
            [Keys.Enter, Keys.Control | Keys.Enter], PreviewSelectedAsync, HasSelection);
        c.Add("article.download", L, "&Download",
            "Queue the selected posts (set-aware, PAR2 added); says so when everything is already queued", [Keys.Space],
            Sync(() => QueueSelection(top: false)), HasSelection);
        c.Add("article.downloadFirst", L, "Download &First", "Queue the selection at the top of the queue",
            [Keys.Shift | Keys.Space], Sync(() => QueueSelection(top: true)), HasSelection);
        c.Add("article.downloadAll", L, "Download All &Visible", "Queue every visible (filtered) post; confirm above 200 posts",
            [Keys.Control | Keys.Space], Sync(QueueAllVisible), HasVisiblePosts);
        c.Add("article.downloadTo", L, "Download &To...", "Download the selection to a folder...",
            [Keys.Control | Keys.Shift | Keys.D], Sync(DownloadSelectionTo), HasSelection);
        c.Add("article.markRead", L, "Mark &Read", "Mark the selection read", [Keys.R], Sync(() => MarkSelection(true)),
            HasSelection);
        c.Add("article.markUnread", L, "Mark &Unread", "Mark the selection unread", [Keys.U], Sync(() => MarkSelection(false)),
            HasSelection);
        c.Add("article.hide", L, "&Hide", "Hide the selection (mark read + deleted; stays hidden until undeleted)", [Keys.Delete],
            Sync(HideSelection), HasSelection);
        c.Add("article.undelete", L, "Und&elete", "Restore the deleted posts of the selection (View > Show Deleted Posts lists them)",
            [], Sync(UndeleteSelection), HasDeletedSelection);
        c.Add("article.selectAll", L, "Select &All", "Select all visible posts", [Keys.Control | Keys.A],
            Sync(_list.SelectAllVisible), HasVisiblePosts);
        c.Add("article.selectSet", L, "Select Whole &Set", "Extend the selection to the whole set(s)",
            [Keys.Control | Keys.Shift | Keys.A], Sync(SelectWholeSets), HasSelection);
        c.Add("article.copySubject", L, "&Copy Subject", "Copy the subjects of the selection", [Keys.Control | Keys.C],
            Sync(CopySubjects), HasSelection);
        c.Add("article.copyMessageId", L, "Copy &Message-ID", "Copy the message-ids of the selection",
            [Keys.Control | Keys.Shift | Keys.C], Sync(CopyMessageIds), HasSelection);
        c.Add("article.nextUnread", L, "&Next Unread", "Select the next unread post", [Keys.N], Sync(SelectNextUnread),
            HasVisiblePosts);
        c.Add("article.filterPoster", L, "Filter by This &Poster", "Show only the posts of this poster", [],
            Sync(FilterByPoster), HasSelection);
        c.Add("article.hideLike", L, "Hide Posts &Like This...", "Create a filter rule that hides similar posts", [],
            HidePostsLikeThisAsync, HasSelection);

        // View
        c.Add("view.showRead", G, "Show &Read", "Show posts already read", [], Sync(() => ToggleView(ViewToggle.ShowRead)),
            null, () => _session.Settings.ShowRead);
        c.Add("view.showIncomplete", G, "Show &Incomplete", "Show incomplete binaries", [],
            Sync(() => ToggleView(ViewToggle.ShowIncomplete)), null, () => _session.Settings.ShowIncomplete);
        c.Add("view.binariesOnly", G, "&Binaries Only", "Hide text posts", [], Sync(() => ToggleView(ViewToggle.BinariesOnly)),
            null, () => _session.Settings.BinariesOnly);
        c.Add("view.showDeleted", G, "Show Deleted &Posts", "List deleted posts (grayed) so they can be undeleted; off at start", [],
            Sync(ToggleShowDeleted), null, () => _list.ShowDeleted);
        c.Add("view.groupBySet", G, "&Group Files by Set", "Keep the files of a post set together", [],
            Sync(() => ToggleView(ViewToggle.GroupBySet)), null, () => _session.Settings.GroupBySet);
        c.Add("view.focusFilter", G, "&Filter Box", "Focus the filter box", [Keys.Control | Keys.F], Sync(FocusFilterBox));
        c.Add("view.filterRules", G, "Filter &Rules...", "Edit the persistent hide / highlight rules", [Keys.F9],
            ShowFilterRulesAsync);
        c.Add("view.maximizeList", G, "&Maximize List", "Maximize the article list (hide tree and bottom pane) / restore",
            [Keys.F12], Sync(ToggleMaximizeList), null, () => _listMaximized);
        c.Add("view.nextPane", G, "Next Pane", "Next pane (tree, list, bottom pane)", [Keys.F6], Sync(() => CyclePane(true)));
        c.Add("view.previousPane", G, "Previous Pane", "Previous pane", [Keys.Shift | Keys.F6], Sync(() => CyclePane(false)));
        c.Add("view.articleTab", G, "&Article", "Article tab", [Keys.Control | Keys.D1, Keys.Control | Keys.NumPad1],
            Sync(() => SelectBottomTab(0)), null, () => _tabs.SelectedIndex == 0);
        c.Add("view.downloadsTab", G, "&Downloads", "Downloads tab", [Keys.Control | Keys.D2, Keys.Control | Keys.NumPad2],
            Sync(() => SelectBottomTab(1)), null, () => _tabs.SelectedIndex == 1);
        c.Add("view.logTab", G, "&Log", "Log tab", [Keys.Control | Keys.D3, Keys.Control | Keys.NumPad3],
            Sync(() => SelectBottomTab(2)), null, () => _tabs.SelectedIndex == 2);

        // Downloads
        c.Add("downloads.start", G, "&Start", "Start / resume downloading", [Keys.F4], Sync(ResumeDownloads),
            () => DownloadsPaused);
        c.Add("downloads.pause", G, "&Pause", "Pause downloading", [Keys.Shift | Keys.F4], Sync(PauseDownloads),
            () => !DownloadsPaused);
        c.Add("downloads.togglePause", G, "Pause / Resume", "Pause or resume downloading", [], Sync(TogglePause), null,
            () => DownloadsPaused);
        c.Add("downloads.retryFailed", G, "&Retry Failed", "Retry the failed and damaged jobs", [], Sync(RetryFailedJobs));
        c.Add("downloads.clearFinished", G, "&Clear Finished", "Remove finished jobs from the queue (files are kept)", [],
            Sync(ClearFinishedJobs));

        // Tools
        c.Add("tools.options", G, "&Options...", "Settings", [], Sync(ShowOptionsDialog));
        c.Add("tools.par2", G, "&Verify / Repair PAR2 Set...", "Verify or repair a PAR2 set", [], Sync(ShowPar2Dialog));
        c.Add("tools.openDataFolder", G, "Open &Data Folder", "Open the data folder in Explorer", [],
            Sync(() => UiUtil.OpenFolder(_session.Paths.DataDir, "Open Data Folder")));

        // Help
        c.Add("help.shortcuts", G, "&Keyboard Shortcuts", "This list of keyboard shortcuts", [Keys.F1], Sync(ShowShortcuts));
        c.Add("help.about", G, "&About Gleaner", "Version, runtime and data folder", [], Sync(ShowAbout));

        // Group tree
        c.Add("tree.open", CommandContext.Tree, "Open Group", "Open the group", [Keys.Enter], Sync(_tree.ActivateSelected),
            () => _tree.SelectedGroup is not null);
        c.Add("tree.unsubscribe", CommandContext.Tree, "Unsubscribe", "Unsubscribe (confirm)", [Keys.Delete],
            Sync(UnsubscribeTarget), () => _tree.SelectedGroup is not null);

        // Article body
        c.Add("viewer.pageDown", CommandContext.Viewer, "Page Down", "Page down; at the end, the next unread text post",
            [Keys.Space], Sync(_viewer.PageDownOrNotifyEnd));
        c.Add("viewer.pageUp", CommandContext.Viewer, "Page Up", "Page up", [Keys.Back], Sync(_viewer.PageUp));

        // Download queue: handled by the Downloads view itself, listed here for the keyboard sheet.
        const CommandContext Q = CommandContext.Queue;
        c.Add("queue.pauseResume", Q, "Pause / Resume", "Pause / resume the selected job(s)", [Keys.Space], null);
        c.Add("queue.remove", Q, "Remove", "Remove the selected job(s) (confirm; option to delete files)", [Keys.Delete], null);
        c.Add("queue.removeDelete", Q, "Remove and Delete Files", "Remove the selected job(s) and delete their downloaded files (confirm)",
            [Keys.Shift | Keys.Delete], null);
        c.Add("queue.selectAll", Q, "Select All", "Select every job (in the file list: every file)", [Keys.Control | Keys.A], null);
        c.Add("queue.moveUpDown", Q, "Move Up / Down", "Move the job up / down", [Keys.Control | Keys.Up, Keys.Control | Keys.Down],
            null);
        c.Add("queue.moveTopBottom", Q, "Move to Top / Bottom", "Move the job to the top / bottom",
            [Keys.Control | Keys.Home, Keys.Control | Keys.End], null);
        c.Add("queue.openFolder", Q, "Open Folder", "Open the job folder", [Keys.Enter], null);

        // Log: handled by the Log view itself, listed here for the keyboard sheet.
        c.Add("log.copy", CommandContext.Log, "Copy", "Copy the selected entries (all shown entries when none is selected)",
            [Keys.Control | Keys.C, Keys.Control | Keys.Insert], null);
        c.Add("log.selectAll", CommandContext.Log, "Select All", "Select every shown entry", [Keys.Control | Keys.A], null);
    }

    // ---- Availability ---------------------------------------------------------------------------------------------

    private bool HasSelection() => _currentGroup is not null && _list.SelectedCount > 0;

    private bool HasDeletedSelection() => _currentGroup is not null && _list.SelectionHasDeleted();

    private bool HasVisiblePosts() => _currentGroup is not null && _list.VisibleCount > 0;

    private bool HasGroupTarget() => GroupTarget is not null;

    private bool HasServerTarget() => ServerTarget is not null;

    private bool IsOperationRunning() =>
        _groupCts is not null || _countsCts is not null || _serverCts is not null || _loadCts is not null
        || _articleCts is not null;

    private bool DownloadsPaused
    {
        get
        {
            try
            {
                return _session.Downloads.IsPaused;
            }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
            {
                return false;
            }
        }
    }

    // ---- Menus / toolbar --------------------------------------------------------------------------------------------

    private MenuStrip BuildMainMenu()
    {
        var menu = new MenuStrip { Dock = DockStyle.Top };
        menu.Items.AddRange(
        [
            TopMenu("&File", "file.importNzb", "file.saveNzb", "-", "file.openDownloadFolder", "-", "file.exit"),
            TopMenu("&Server", "server.servers", "server.groupList", "server.refreshGroupList", "server.testConnection"),
            TopMenu("&Group", "group.getNew", "group.getHeaders", "group.refreshCounts", "group.stop", "-", "group.markAllRead",
                "group.purge", "group.unsubscribe"),
            TopMenu("&Article", "article.preview", "article.download", "article.downloadFirst", "article.downloadAll",
                "article.downloadTo", "-", "article.markRead", "article.markUnread", "article.hide", "article.undelete", "-",
                "article.selectSet", "article.copySubject", "article.copyMessageId", "-", "article.nextUnread"),
            TopMenu("&View", "view.showRead", "view.showIncomplete", "view.binariesOnly", "view.showDeleted", "view.groupBySet", "-",
                "view.focusFilter", "view.filterRules", "view.maximizeList", "-", "view.articleTab", "view.downloadsTab",
                "view.logTab"),
            TopMenu("&Downloads", "downloads.start", "downloads.pause", "-", "downloads.retryFailed", "downloads.clearFinished",
                "-", "file.openDownloadFolder"),
            TopMenu("&Tools", "tools.options", "tools.par2", "-", "tools.openDataFolder"),
            TopMenu("&Help", "help.shortcuts", "-", "help.about"),
        ]);
        return menu;
    }

    private ToolStripMenuItem TopMenu(string text, params string[] ids)
    {
        var top = new ToolStripMenuItem(text);
        foreach (var id in ids) top.DropDownItems.Add(id == "-" ? new ToolStripSeparator() : CreateMenuItem(_commands[id]));
        top.DropDownOpening += (_, _) => UpdateCommandItems(top.DropDownItems);
        return top;
    }

    private ContextMenuStrip BuildContextMenu(params string[] ids)
    {
        var menu = new ContextMenuStrip();
        foreach (var id in ids) menu.Items.Add(id == "-" ? new ToolStripSeparator() : CreateMenuItem(_commands[id]));
        menu.Opening += (_, _) => UpdateCommandItems(menu.Items);
        return menu;
    }

    private ToolStripMenuItem CreateMenuItem(AppCommand command)
    {
        var item = new ToolStripMenuItem(command.Text)
        {
            Tag = command,
            ShortcutKeyDisplayString = command.Keys.Length > 0 ? KeyNames.Format(command.Keys[0]) : null,
            ToolTipText = command.Description,
        };
        item.Click += (_, _) => RunCommand(command);
        return item;
    }

    private ToolStripButton CommandButton(string text, string id)
    {
        var command = _commands[id];
        var button = new ToolStripButton(text)
        {
            Tag = command,
            DisplayStyle = ToolStripItemDisplayStyle.Text,
            ToolTipText = command.Keys.Length > 0 ? $"{command.Description} ({KeyNames.Format(command.Keys[0])})" : command.Description,
        };
        button.Click += (_, _) => RunCommand(command);
        return button;
    }

    /// <summary>Enabled / checked state of menu items and toolbar buttons bound to commands.</summary>
    private static void UpdateCommandItems(ToolStripItemCollection items)
    {
        foreach (ToolStripItem item in items)
        {
            if (item.Tag is not AppCommand command) continue;
            bool enabled = command.IsEnabled();
            if (item.Enabled != enabled) item.Enabled = enabled;
            bool isChecked = command.IsChecked?.Invoke() ?? false;
            switch (item)
            {
                case ToolStripMenuItem menuItem when menuItem.Checked != isChecked:
                    menuItem.Checked = isChecked;
                    break;
                case ToolStripButton button when button.Checked != isChecked:
                    button.Checked = isChecked;
                    break;
            }
        }
    }

    private void UpdateToolbar()
    {
        UpdateCommandItems(_toolStrip.Items);
        // The pause button is always available; its text tells what it does.
        _pauseButton.Enabled = true;
        string text = DownloadsPaused ? "Resume" : "Pause";
        if (_pauseButton.Text != text) _pauseButton.Text = text;
    }

    // ---- Keys -------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Global shortcuts only (F-keys, Esc and Ctrl combinations text boxes do not use); everything else reaches the
    /// focused pane's KeyDown. In the filter box Esc clears the filter and Enter moves to the list.
    /// </summary>
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (msg.Msg is NativeMethods.WM_KEYDOWN or NativeMethods.WM_SYSKEYDOWN)
        {
            bool imeKey = (keyData & Keys.KeyCode) == Keys.ProcessKey;
            if (_filterBox.Focused)
            {
                // Keys the IME uses for composing filter text (Korean) must reach TranslateMessage untouched.
                if (imeKey) return base.ProcessCmdKey(ref msg, keyData);
            }
            var keys = imeKey ? ImeKeys.Resolve(msg.HWnd, keyData) : keyData;
            if (_filterBox.Focused)
            {
                if (keys == Keys.Escape)
                {
                    if (_filterBox.Text.Length > 0)
                    {
                        _filterBox.Text = "";
                        ApplyFilterNow();
                    }
                    else
                    {
                        _list.Focus();
                    }
                    return true;
                }
                if (keys == Keys.Enter)
                {
                    ApplyFilterNow();
                    _list.Focus();
                    return true;
                }
            }

            var command = _commands.Find(CommandContext.Global, keys);
            if (command is not null && command.IsEnabled())
            {
                RunCommand(command);
                return true;
            }
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    /// <summary>KeyDown of the tree / list / article body: runs the bound command of that context.</summary>
    private bool HandleContextKey(CommandContext context, Keys keys)
    {
        var command = _commands.Find(context, keys);
        if (command is null || !command.IsEnabled()) return false;
        RunCommand(command);
        return true;
    }

    private async void RunCommand(AppCommand command)
    {
        if (command.Execute is null || !command.IsEnabled()) return;
        ClearStatusForCommand();
        try
        {
            await command.Execute();
        }
        catch (OperationCanceledException)
        {
            SetStatus("Cancelled.");
        }
        catch (Exception ex)
        {
            LogError(command.Name, ex);
            ShowErrorBox(command.Name, ex);
        }
    }
}
