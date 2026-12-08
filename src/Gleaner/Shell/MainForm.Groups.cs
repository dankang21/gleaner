using System.Net.Sockets;
using System.Security.Authentication;
using Gleaner.Controls;
using Gleaner.Core.Common;
using Gleaner.Core.Model;
using Gleaner.Core.Nntp;
using Gleaner.Core.Services;
using Gleaner.Core.Storage;
using Gleaner.Dialogs;
using Gleaner.Util;

namespace Gleaner.Shell;

internal sealed partial class MainForm
{
    private const int MaxLoadedGroups = 3;

    /// <summary>The status bar message while the operations Esc cancelled wind down.</summary>
    private const string CancellingStatus = "Cancelling...";

    private enum FetchRequest
    {
        /// <summary>Probe; fetch new headers directly up to HeaderPromptThreshold, else ask (GetHeadersDialog).</summary>
        Auto,
        All,
        /// <summary>Always ask with GetHeadersDialog.</summary>
        Ask,
    }

    /// <summary>Loaded groups, least recently used first (at most <see cref="MaxLoadedGroups"/> stay loaded).</summary>
    private readonly List<GroupData> _loadedGroups = new();

    /// <summary>
    /// Header downloads running per group (a cancelled one may still be winding down while the next starts): such a
    /// group is never closed, by the LRU or otherwise, until the last one ends.
    /// </summary>
    private readonly Dictionary<GroupData, int> _busyGroups = new();

    /// <summary>
    /// Busy groups that left the tree (unsubscribed, server removed): no longer in <see cref="_loadedGroups"/>, so they are
    /// never shown or reused again, and closed when their download ends (unless they were loaded again meanwhile).
    /// </summary>
    private readonly HashSet<GroupData> _orphanedGroups = new();

    private GroupData? _currentGroup;
    private GroupNodeInfo? _currentNode;
    private CancellationTokenSource? _groupCts;
    private CancellationTokenSource? _countsCts;
    private CancellationTokenSource? _serverCts;
    private CancellationTokenSource? _loadCts;
    private int _groupOperations;

    /// <summary>
    /// The group the Group commands act on: the node whose tree context menu is open (a right-click never moves the
    /// selection), else the selected tree node, else the shown group.
    /// </summary>
    private GroupNodeInfo? GroupTarget => _tree.ContextGroup ?? _tree.SelectedGroup ?? _currentNode;

    private ServerConfig? ServerTarget =>
        _tree.ContextServer ?? _tree.SelectedServer ?? _currentNode?.Server ?? _session.Settings.Servers.FirstOrDefault();

    // ---- Operation bookkeeping ------------------------------------------------------------------------------------

    private CancellationTokenSource BeginOperation(ref CancellationTokenSource? field)
    {
        field?.Cancel();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        field = cts;
        return cts;
    }

    private static void EndOperation(ref CancellationTokenSource? field, CancellationTokenSource cts)
    {
        if (ReferenceEquals(field, cts)) field = null;
        cts.Dispose();
    }

    /// <summary>
    /// Esc: cancels header/group operations, count refresh, server operations and the article load. Each of them replaces
    /// the interim <see cref="CancellingStatus"/> with its own result when it has ended, which can happen inside Cancel:
    /// so the interim message comes first.
    /// </summary>
    private void CancelOperations()
    {
        SetStatus(CancellingStatus);
        _articleCancelledByEsc = _articleCts;
        _groupCts?.Cancel();
        _countsCts?.Cancel();
        _serverCts?.Cancel();
        _loadCts?.Cancel();
        _articleCts?.Cancel();
    }

    private static bool IsSameGroup(GroupNodeInfo? a, GroupNodeInfo b) => a is not null && a.Matches(b.Server.Id, b.Name);

    // ---- Opening groups and fetching headers ------------------------------------------------------------------------

    private async void OnTreeGroupActivated(object? sender, GroupActivatedEventArgs e)
    {
        try
        {
            await RunGroupFlowAsync(e.Group, FetchRequest.Auto);
        }
        catch (Exception ex)
        {
            ReportOperationError(e.Group.Name, ex);
        }
    }

    /// <summary>
    /// A click on the group that is already selected raises no selection change: open it again when it is not shown
    /// and not being opened (its opening failed or was cancelled).
    /// </summary>
    private void OnTreeSelectedGroupClicked(object? sender, GroupActivatedEventArgs e)
    {
        if (_closing) return;
        bool shownOrOpening = IsSameGroup(_currentNode, e.Group) && (_currentGroup is not null || _groupCts is not null);
        if (!shownOrOpening) _tree.ActivateSelected();
    }

    private Task RunGroupFlowAsync(FetchRequest request) =>
        GroupTarget is { } node ? RunGroupFlowAsync(node, request) : Task.CompletedTask;

    /// <summary>
    /// Opens the group (cached posts shown at once), then probes / fetches per <paramref name="request"/>.
    /// One group operation at a time: a new one cancels the previous; Esc cancels. Network errors only reach the
    /// status bar and the log (the cached posts stay visible).
    /// </summary>
    private async Task RunGroupFlowAsync(GroupNodeInfo node, FetchRequest request)
    {
        // F5 right after arrowing to the group: its debounced activation would open it a second time.
        if (IsSameGroup(_tree.SelectedGroup, node)) _tree.CancelPendingActivation();
        var cts = BeginOperation(ref _groupCts);
        var ct = cts.Token;
        _groupOperations++;
        try
        {
            var group = await EnsureGroupShownAsync(node, ct);
            switch (request)
            {
                case FetchRequest.Auto:
                    await ProbeAndFetchAsync(node, group, ct);
                    break;
                case FetchRequest.All:
                    if (await ConfirmFetchAllAsync(node, group, ct)) await FetchAsync(node, group, HeaderFetchMode.All, 0, ct);
                    break;
                default:
                    var probe = await TryProbeAsync(node, ct);
                    await AskAndFetchAsync(node, group, probe, ct);
                    break;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Superseded by a newer group operation: that one reports its own status.
            if (ReferenceEquals(_groupCts, cts) && !_lifetimeCts.IsCancellationRequested) SetStatus($"{node.Name}: cancelled.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ReportOperationError(node.Name, ex);
        }
        finally
        {
            _groupOperations--;
            EndOperation(ref _groupCts, cts);
        }
    }

    private async Task<GroupData> EnsureGroupShownAsync(GroupNodeInfo node, CancellationToken ct)
    {
        if (_currentGroup is { } shown && IsSameGroup(_currentNode, node)) return shown;
        ClearShownGroup(node);
        var group = FindLoaded(node.Server.Id, node.Name) ?? await LoadGroupAsync(node, ct);
        ct.ThrowIfCancellationRequested();
        ShowGroup(node, group);
        return group;
    }

    private async Task<GroupData> LoadGroupAsync(GroupNodeInfo node, CancellationToken ct)
    {
        using var activity = _activities.Begin($"Loading {node.Name}...");
        var progress = new InlineProgress<HeaderProgress>(p => activity.Report(
            p.Total > 0
                ? $"Loading {node.Name}: {UiUtil.N(p.Done)} / {UiUtil.N(p.Total)}"
                : string.IsNullOrWhiteSpace(p.Message) ? $"Loading {node.Name}..." : $"Loading {node.Name}: {p.Message}",
            p.Done, p.Total));
        var group = await _session.OpenGroupAsync(node.Server, node.Name, progress, ct);
        TouchLoaded(group);
        return group;
    }

    private void ShowGroup(GroupNodeInfo node, GroupData group)
    {
        _currentNode = node;
        _currentGroup = group;
        TouchLoaded(group);
        _list.SetHighlightColors(HighlightColors.Create(_session.Settings.FilterRules, group.Name));
        _list.SetGroup(group);
        _viewer.ShowEmpty();
        UpdateTitle();
        UpdateStatusBar();
    }

    /// <summary>
    /// Empties the list and viewer (another group is being opened, or the shown one went away). The quick filter text
    /// belongs to the shown group and is cleared with it; the view toggles stay.
    /// </summary>
    private void ClearShownGroup(GroupNodeInfo? next)
    {
        CancelArticleLoad();
        _currentNode = next;
        _currentGroup = null;
        _list.SetGroup(null);
        if (_filterBox.Text.Length > 0 || _appliedFilterText.Length > 0)
        {
            _filterBox.Text = "";
            ApplyFilterNow();
        }
        _viewer.ShowEmpty();
        UpdateTitle();
        UpdateStatusBar();
    }

    private async Task ProbeAndFetchAsync(GroupNodeInfo node, GroupData group, CancellationToken ct)
    {
        GroupProbe probe;
        using (_activities.Begin($"Checking {node.Name} for new articles..."))
        {
            probe = await _session.ProbeGroupAsync(node.Server, node.Name, ct);
        }
        _tree.SetNewCount(node.Server.Id, node.Name, probe.NewSinceCached);
        // Esc right after the probe's last reply: its result is not this operation's to report.
        ct.ThrowIfCancellationRequested();
        if (probe.NewSinceCached <= 0)
        {
            SetStatus($"{node.Name}: no new articles.");
            return;
        }

        int threshold = _session.Settings.HeaderPromptThreshold;
        if (threshold > 0 && probe.NewSinceCached <= threshold)
        {
            await FetchAsync(node, group, HeaderFetchMode.New, 0, ct);
            return;
        }
        await AskAndFetchAsync(node, group, probe, ct);
    }

    /// <summary>Probe for the Get Headers dialog; failures are logged and the dialog opens without server numbers.</summary>
    private async Task<GroupProbe?> TryProbeAsync(GroupNodeInfo node, CancellationToken ct)
    {
        try
        {
            using (_activities.Begin($"Checking {node.Name}..."))
            {
                var probe = await _session.ProbeGroupAsync(node.Server, node.Name, ct);
                _tree.SetNewCount(node.Server.Id, node.Name, probe.NewSinceCached);
                return probe;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _session.Log.Warn("UI", $"{node.Name}: {DescribeError(ex)}");
            return null;
        }
    }

    /// <summary>
    /// Get All (toolbar, group context menu) asks first when it would fetch more headers than the prompt threshold, with the same
    /// question as "All headers" in the Get Headers dialog. The probe supplies the server's numbers; without it the last
    /// stored check is used.
    /// </summary>
    private async Task<bool> ConfirmFetchAllAsync(GroupNodeInfo node, GroupData group, CancellationToken ct)
    {
        var probe = await TryProbeAsync(node, ct);
        ct.ThrowIfCancellationRequested();
        long uncached = GetHeadersDialog.EstimateUncached(group, probe);
        if (uncached <= GetHeadersDialog.LargeFetchThreshold(_session.Settings)) return true;
        if (ConfirmBox(GetHeadersDialog.FetchAllQuestion(uncached), GetHeadersDialog.FetchAllTitle)) return true;
        SetStatus($"{node.Name}: header download skipped.");
        return false;
    }

    private async Task AskAndFetchAsync(GroupNodeInfo node, GroupData group, GroupProbe? probe, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested(); // Esc during the probe: no dialog
        HeaderFetchMode mode;
        long count;
        using (var dialog = new GetHeadersDialog(group, _session.Settings, probe))
        {
            if (ShowModal(dialog) != DialogResult.OK)
            {
                SetStatus($"{node.Name}: header download skipped.");
                return;
            }
            mode = dialog.Mode;
            count = dialog.Count;
        }
        ct.ThrowIfCancellationRequested();
        await FetchAsync(node, group, mode, count, ct);
    }

    private async Task FetchAsync(GroupNodeInfo node, GroupData group, HeaderFetchMode mode, long count, CancellationToken ct)
    {
        using var activity = _activities.Begin($"Fetching headers for {node.Name}...");
        var progress = new InlineProgress<HeaderProgress>(p => activity.Report(FormatFetchProgress(p), p.Done, p.Total));
        BeginBusy(group);
        try
        {
            var result = await _session.FetchHeadersAsync(group, mode, count, progress, ct);
            if (!result.Cancelled) _tree.SetNewCount(node.Server.Id, node.Name, 0);
            _list.CheckForChanges();
            // The node shows the fetched posts' unread count (and no "+N") at once, like the list, not at the next timer tick.
            _tree.UpdateNodeTexts(LiveUnread);
            string headers = UiUtil.Count(result.NewHeaders, "new header");
            SetStatus(result.Cancelled
                ? $"{node.Name}: header download cancelled ({headers} kept)."
                : $"{node.Name}: {headers}.");
        }
        finally
        {
            EndBusy(group);
        }
    }

    private static string FormatFetchProgress(HeaderProgress p) =>
        p.Total > 0
            ? $"Fetching headers {UiUtil.N(p.Done)} / {UiUtil.N(p.Total)}"
            : string.IsNullOrWhiteSpace(p.Message) ? "Fetching headers..." : p.Message;

    // ---- Loaded groups (LRU) ----------------------------------------------------------------------------------------

    private GroupData? FindLoaded(Guid serverId, string name)
    {
        foreach (var group in _loadedGroups)
        {
            if (group.Server.Id == serverId && string.Equals(group.Name, name, StringComparison.OrdinalIgnoreCase)) return group;
        }
        return null;
    }

    private int? LiveUnread(GroupNodeInfo info) => FindLoaded(info.Server.Id, info.Name)?.UnreadCount;

    /// <summary>Marks the group as used and closes the least recently used others beyond the limit.</summary>
    private void TouchLoaded(GroupData group)
    {
        _orphanedGroups.Remove(group); // loaded again (subscribed again while its download wound down): keep it
        _loadedGroups.Remove(group);
        _loadedGroups.Add(group);
        TrimLoaded();
    }

    private void TrimLoaded()
    {
        while (_loadedGroups.Count > MaxLoadedGroups)
        {
            var victim = _loadedGroups.FirstOrDefault(g => !ReferenceEquals(g, _currentGroup) && !IsBusy(g));
            if (victim is null) break;
            ReleaseLoaded(victim);
        }
    }

    private bool IsBusy(GroupData group) => _busyGroups.ContainsKey(group);

    private void BeginBusy(GroupData group) => _busyGroups[group] = _busyGroups.GetValueOrDefault(group) + 1;

    /// <summary>Ends one header download of the group; the last one closes a group that left the tree meanwhile.</summary>
    private void EndBusy(GroupData group)
    {
        int left = _busyGroups.GetValueOrDefault(group) - 1;
        if (left > 0)
        {
            _busyGroups[group] = left;
            return;
        }
        _busyGroups.Remove(group);
        if (_orphanedGroups.Remove(group) && !ReferenceEquals(group, _currentGroup) && !_loadedGroups.Contains(group))
        {
            ReleaseLoaded(group); // CloseGroup does nothing when the session closed it already (cache deleted)
        }
        else
        {
            TrimLoaded(); // the LRU limit skipped it while it was busy
        }
    }

    /// <summary>
    /// Closes a loaded group that left the tree. One with a header download running leaves the loaded list at once (it
    /// must never be shown or reused: unsubscribing with "delete the cache" closes it in the session) and is closed when
    /// the download ends.
    /// </summary>
    private void ReleaseOrDefer(GroupData group)
    {
        if (!IsBusy(group))
        {
            ReleaseLoaded(group);
            return;
        }
        _loadedGroups.Remove(group);
        _orphanedGroups.Add(group);
    }

    private void ReleaseLoaded(GroupData group)
    {
        _loadedGroups.Remove(group);
        try
        {
            _session.CloseGroup(group);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ObjectDisposedException)
        {
            LogError($"Closing {group.Name}", ex);
        }
    }

    /// <summary>The loaded data of a group (loads it without showing it when needed); null when cancelled.</summary>
    private async Task<GroupData?> GetGroupDataAsync(GroupNodeInfo node)
    {
        if (_currentGroup is { } shown && IsSameGroup(_currentNode, node)) return shown;
        if (FindLoaded(node.Server.Id, node.Name) is { } loaded) return loaded;
        var cts = BeginOperation(ref _loadCts);
        try
        {
            return await LoadGroupAsync(node, cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            SetStatus($"{node.Name}: cancelled.");
            return null;
        }
        finally
        {
            EndOperation(ref _loadCts, cts);
        }
    }

    // ---- Group commands ---------------------------------------------------------------------------------------------

    private async Task RefreshAllCountsAsync()
    {
        var targets = _tree.AllGroups.Where(g => g.Server.Enabled).Select(g => (g.Server, g.Name)).ToList();
        if (targets.Count == 0)
        {
            SetStatus("No subscribed groups on enabled servers.");
            return;
        }

        var cts = BeginOperation(ref _countsCts);
        var ct = cts.Token;
        int done = 0, failed = 0;
        long totalNew = 0;
        var unreachable = new HashSet<Guid>();
        try
        {
            using var activity = _activities.Begin("Refreshing group counts...");
            foreach (var (server, name) in targets)
            {
                ct.ThrowIfCancellationRequested();
                if (unreachable.Contains(server.Id))
                {
                    failed++;
                    continue;
                }
                activity.Report($"Checking {name} ({done + failed + 1} / {targets.Count})", done + failed, targets.Count);
                try
                {
                    var probe = await _session.ProbeGroupAsync(server, name, ct);
                    _tree.SetNewCount(server.Id, name, probe.NewSinceCached);
                    totalNew += probe.NewSinceCached;
                    done++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    failed++;
                    _session.Log.Warn("UI", $"{name}: {DescribeError(ex)}");
                    if (IsConnectionError(ex)) unreachable.Add(server.Id);
                }
                _tree.UpdateNodeTexts(LiveUnread);
            }
            SetStatus($"Checked {UiUtil.Count(done, "group")}: {UiUtil.Count(totalNew, "new article")}"
                      + (failed > 0 ? $", {UiUtil.N(failed)} failed (see the log)." : "."), failed > 0);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (ReferenceEquals(_countsCts, cts)) SetStatus("Refreshing the counts was cancelled.");
        }
        finally
        {
            EndOperation(ref _countsCts, cts);
        }
    }

    private async Task MarkAllReadAsync()
    {
        var node = GroupTarget;
        if (node is null) return;
        var group = await GetGroupDataAsync(node);
        if (group is null) return;
        _session.MarkAllRead(group);
        _list.RefreshStyles();
        _tree.UpdateNodeTexts(LiveUnread);
        SetStatus($"{node.Name}: all posts marked read.");
    }

    private async Task PurgeAsync()
    {
        var node = GroupTarget;
        if (node is null) return;
        if (!ConfirmBox($"Delete all cached headers and read marks of {node.Name}?\n\nThe headers can be downloaded again.",
                "Purge Headers"))
        {
            return;
        }
        if (IsSameGroup(_currentNode, node)) _groupCts?.Cancel();
        var group = await GetGroupDataAsync(node);
        if (group is null) return;
        _session.PurgeGroup(group);
        _tree.SetNewCount(node.Server.Id, node.Name, 0);
        if (ReferenceEquals(group, _currentGroup))
        {
            CancelArticleLoad();
            _viewer.ShowEmpty();
            _list.ForceRebuild();
        }
        _tree.UpdateNodeTexts(LiveUnread);
        SetStatus($"{node.Name}: cached headers purged.");
    }

    private void UnsubscribeTarget()
    {
        var node = GroupTarget;
        if (node is null) return;
        bool deleteCache = false;
        if (!_suppressPrompts)
        {
            var yes = TaskDialogButton.Yes;
            var no = TaskDialogButton.No;
            var verification = new TaskDialogVerificationCheckBox("Also delete the cached headers and read marks");
            var page = new TaskDialogPage
            {
                Caption = UiUtil.AppName,
                Heading = $"Unsubscribe from {node.Name}?",
                Text = $"Server: {node.Server.DisplayName}",
                Icon = TaskDialogIcon.Warning,
                Buttons = { yes, no },
                DefaultButton = no,
                Verification = verification,
            };
            var result = TaskDialog.ShowDialog(this, page);
            if (!ReferenceEquals(result, yes)) return;
            deleteCache = verification.Checked;
        }

        if (IsSameGroup(_currentNode, node))
        {
            _groupCts?.Cancel();
            ClearShownGroup(null);
        }
        if (FindLoaded(node.Server.Id, node.Name) is { } loaded) ReleaseOrDefer(loaded);
        _session.Unsubscribe(node.Server, node.Name, deleteCache);
        RebuildTree();
        SetStatus($"Unsubscribed from {node.Name}.");
    }

    // ---- Servers ----------------------------------------------------------------------------------------------------

    private void ShowServersDialog()
    {
        using (var dialog = new ServersDialog(_session))
        {
            ShowModal(dialog);
        }
        RebuildTree();
    }

    private void ShowGroupListDialog()
    {
        if (_session.Settings.Servers.Count == 0)
        {
            ShowServersDialog();
            if (_session.Settings.Servers.Count == 0) return;
        }
        var server = ServerTarget;
        if (server is null) return;
        using (var dialog = new GroupListDialog(_session, server))
        {
            ShowModal(dialog);
        }
        RebuildTree();
    }

    private void EditServer()
    {
        var server = ServerTarget;
        if (server is null || _session.Settings.FindServer(server.Id) is null) return;
        using var dialog = new ServerEditDialog(_session, server.Clone());
        if (ShowModal(dialog) != DialogResult.OK) return;
        // Looked up again: the server list may have changed (or been replaced) while the dialog was open. The live
        // instance is updated in place, as the Servers dialog does: open groups, connection pools, downloads and the
        // tree keep references to it, and a replacement would leave them with the old settings (a pool reconfigured
        // through a stale instance would even revert the edit).
        var live = _session.Settings.FindServer(server.Id);
        if (live is null)
        {
            SetStatus($"Server {server.DisplayName} no longer exists; the changes were not saved.", error: true);
            return;
        }
        ServerEditDialog.CopySettings(dialog.Server, live);
        _session.ApplySettings();
        RebuildTree();
        SetStatus($"Server {live.DisplayName} saved.");
    }

    private async Task RefreshGroupListAsync()
    {
        var server = ServerTarget;
        if (server is null) return;
        var cts = BeginOperation(ref _serverCts);
        try
        {
            using var activity = _activities.Begin($"Downloading the group list of {server.DisplayName}...");
            var progress = new InlineProgress<int>(n =>
                activity.Report($"Downloading the group list of {server.DisplayName}: {UiUtil.Count(n, "group")}"));
            var groups = await _session.DownloadGroupListAsync(server, progress, cts.Token);
            SetStatus($"{server.DisplayName}: {UiUtil.Count(groups.Count, "group")} in the list.");
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            SetStatus("Group list download cancelled.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ReportOperationError(server.DisplayName, ex);
        }
        finally
        {
            EndOperation(ref _serverCts, cts);
        }
    }

    private async Task TestConnectionAsync()
    {
        var server = ServerTarget;
        if (server is null) return;
        var cts = BeginOperation(ref _serverCts);
        try
        {
            string report;
            var probe = server.Clone();
            using (_activities.Begin($"Testing {server.DisplayName}..."))
            {
                report = await _session.TestServerAsync(probe, cts.Token);
            }
            // The session reports a failed test as text ("Failed: ...") instead of throwing.
            bool failed = report.StartsWith("Failed:", StringComparison.Ordinal);
            SetStatus(failed ? $"{server.DisplayName}: the connection test failed." : $"{server.DisplayName}: connection OK.", failed);
            ShowInfoBox(ServerEditDialog.AddCompressionNote(report, probe.UseHeaderCompression), $"Test Connection - {server.DisplayName}");
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            SetStatus("Connection test cancelled.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ReportOperationError(server.DisplayName, ex);
            ShowErrorBox("Test Connection", $"{server.DisplayName}: {DescribeError(ex)}");
        }
        finally
        {
            EndOperation(ref _serverCts, cts);
        }
    }

    // ---- Tree -------------------------------------------------------------------------------------------------------

    /// <summary>Recreates the tree from the settings (keeps the selection) and drops groups that are gone.</summary>
    private void RebuildTree()
    {
        Volatile.Write(ref _treeRebuildPending, 0); // a coalesced rebuild still queued has nothing left to do
        _tree.Rebuild(_session.Settings.Servers, UnreadFor);

        if (_currentNode is { } node)
        {
            var fresh = _tree.Find(node.Server.Id, node.Name);
            if (fresh is null)
            {
                _groupCts?.Cancel();
                ClearShownGroup(null);
            }
            else
            {
                _currentNode = fresh;
            }
        }

        foreach (var group in _loadedGroups.ToArray())
        {
            if (_tree.Find(group.Server.Id, group.Name) is null && !ReferenceEquals(group, _currentGroup)) ReleaseOrDefer(group);
        }
        ShowStartHint();
    }

    /// <summary>
    /// The Article tab while no group is shown or being opened says what to do next. Every change of the servers or the
    /// subscriptions rebuilds the tree, which calls this: the first server added replaces "no server" at once, and a
    /// server without a group (just added, or its last group unsubscribed) points to the group list.
    /// </summary>
    private void ShowStartHint()
    {
        if (_currentNode is not null || _viewer.State != ViewerState.Empty) return;
        string hint = _session.Settings.Servers.Count == 0
            ? "No news server is configured yet: Server > Servers... adds one."
            : !_tree.AllGroups.Any()
                ? "No group is subscribed yet: subscribe to one in Server > Group List... (Ctrl+G)."
                : "Select a group on the left, then a post.";
        if (_viewer.MessageText != hint) _viewer.ShowEmpty(hint);
    }

    /// <summary>
    /// Shows the "+N new" counts of the last check again after a restart. A GROUP probe (Shift+F5, Get New) and a header
    /// fetch store the server's watermarks in the group state next to the cached article numbers, so the count the probe
    /// reported (including what an interrupted fetch left missing) follows from the stored state alone
    /// (<see cref="GroupProbe.FromState"/>, the probe's own rule). Loaded groups are skipped: their counts are live.
    /// </summary>
    private void RestoreNewCounts()
    {
        var store = new GroupStateStore(_session.Paths);
        foreach (var info in _tree.AllGroups)
        {
            if (FindLoaded(info.Server.Id, info.Name) is not null) continue;
            try
            {
                info.NewOnServer = GroupProbe.FromState(store.Load(info.Server.Id, info.Name.Trim())).NewSinceCached;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                           or NotSupportedException or System.Text.Json.JsonException)
            {
                _session.Log.Warn("UI", $"{info.Name}: stored state not available ({ex.Message})");
            }
        }
        _tree.UpdateNodeTexts(LiveUnread);
    }

    private int? UnreadFor(ServerConfig server, string group)
    {
        if (FindLoaded(server.Id, group) is { } loaded) return loaded.UnreadCount;
        try
        {
            var (total, unread) = _session.GetGroupCounts(server, group);
            return total > 0 ? unread : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                       or System.Text.Json.JsonException)
        {
            _session.Log.Warn("UI", $"{group}: counts not available ({ex.Message})");
            return null;
        }
    }

    // ---- Errors -----------------------------------------------------------------------------------------------------

    private static Exception Unwrap(Exception ex)
    {
        while (ex is AggregateException { InnerExceptions.Count: 1 } aggregate) ex = aggregate.InnerExceptions[0];
        return ex;
    }

    /// <summary>A server or network problem (the next groups of the same server would fail the same way).</summary>
    private static bool IsConnectionError(Exception ex)
    {
        ex = Unwrap(ex);
        return ex is NntpConnectionException or NntpAuthenticationException or NntpServiceUnavailableException
                   or SocketException or AuthenticationException or TimeoutException
               || (ex is IOException && DescribeLocalError(ex) is null);
    }

    private static string DescribeError(Exception ex)
    {
        ex = Unwrap(ex);
        return ex switch
        {
            NntpNoSuchGroupException => "the server does not carry this group.",
            NntpAuthenticationException => $"authentication failed ({ex.Message}).",
            NntpServiceUnavailableException => $"the server refused the connection ({ex.Message}).",
            NntpConnectionException or SocketException => $"connection failed ({ex.Message}).",
            IOException or UnauthorizedAccessException when DescribeLocalError(ex) is { } local => local,
            IOException => $"connection failed ({ex.Message}).",
            AuthenticationException => $"TLS/SSL error ({ex.Message}).",
            TimeoutException => "the server did not answer in time.",
            _ => ex.Message,
        };
    }

    /// <summary>
    /// A local file problem: the disk is full, a cache or state file is locked, missing or not accessible, a stored file
    /// cannot be read (StoreUnreadableException: its HResult is the generic COR_E_IO, the Win32 code is on its inner
    /// exception). Network errors reach the UI wrapped in NntpConnectionException; a bare IOException comes from the
    /// header cache or a state file. Null when the exception does not say (it is then treated as a connection problem,
    /// as before).
    /// </summary>
    private static string? DescribeLocalError(Exception ex)
    {
        const int Win32Facility = unchecked((int)0x80070000);
        switch (ex)
        {
            case StoreUnreadableException:
                // A stored file (a group's saved state, the settings, the download queue) exists but cannot be read: held by
                // another program, access denied, a read error. Always local, whatever the original error (InnerException)
                // was; the message names the file and the reason, and says that the file was left unchanged.
                return Sentence(ex.Message);
            case UnauthorizedAccessException:
                return $"the local cache could not be read or written: access denied ({ex.Message}).";
            case FileNotFoundException or DirectoryNotFoundException or DriveNotFoundException or PathTooLongException:
                return $"the local cache could not be read or written ({ex.Message}).";
            case IOException when (ex.HResult & unchecked((int)0xFFFF0000)) == Win32Facility:
                return (ex.HResult & 0xFFFF) switch
                {
                    39 or 112 => $"the disk is full ({ex.Message}).", // ERROR_HANDLE_DISK_FULL, ERROR_DISK_FULL
                    32 or 33 => $"the local cache could not be read or written: a file is in use ({ex.Message}).", // sharing / lock violation
                    5 => $"the local cache could not be read or written: access denied ({ex.Message}).",
                    _ => null,
                };
            default:
                return null;
        }
    }

    /// <summary>
    /// A StoreUnreadableException message to follow "context: ": "The saved state..." as "the saved state..." (an acronym
    /// or a quoted path is left as it is), ending with a period.
    /// </summary>
    private static string Sentence(string message)
    {
        string text = message.Trim();
        if (text.Length == 0) return "a stored file cannot be read.";
        if (!text.EndsWith('.')) text += ".";
        bool word = char.IsUpper(text[0]) && !char.IsUpper(text[1]);
        return word ? char.ToLowerInvariant(text[0]) + text[1..] : text;
    }

    /// <summary>Network / server / local file problems of background operations: status bar + log, never a dialog.</summary>
    private void ReportOperationError(string context, Exception ex)
    {
        string text = $"{context}: {DescribeError(ex)}";
        SetStatus(text, error: true);
        if (Unwrap(ex) is NntpException or IOException or UnauthorizedAccessException or SocketException or AuthenticationException
            or TimeoutException)
        {
            _session.Log.Error("UI", text);
        }
        else
        {
            LogError(context, ex);
        }
    }
}
