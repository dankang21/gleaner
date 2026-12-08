using System.ComponentModel;
using System.Runtime.InteropServices;
using Gleaner.Core.Common;
using Gleaner.Core.Filtering;
using Gleaner.Core.Model;
using Gleaner.Core.Services;
using Gleaner.Util;

namespace Gleaner.Controls;

/// <summary>
/// The article list: a virtual ListView over the filtered/sorted view of a group's posts. The view is rebuilt when
/// <see cref="GroupData.Version"/> or the filter/sort inputs change (<see cref="CheckForChanges"/>, called by the main
/// window's 500 ms timer); big groups are rebuilt on a worker. Selection, focus, the selection mark and the top row
/// survive rebuilds by <see cref="PostItem"/> reference, whatever the size of the selection (a big one is put back in
/// the background, see <see cref="SelectionRestore"/>). Selection changes are reported through
/// <see cref="SelectionSettled"/> once the selection has rested for 300 ms. Posts the user deleted
/// (<see cref="PostFlags.Deleted"/>) are left out unless <see cref="ShowDeleted"/> is on; then they are listed grayed.
/// </summary>
internal sealed class ArticleList : ListView
{
    private const int BackgroundBuildThreshold = 50_000;

    /// <summary>
    /// The most rows a rebuild selects or deselects one by one at once to keep the selection (see
    /// ReplaceViewKeepingSelection); more are put right in the background (<see cref="SelectionRestore"/>).
    /// </summary>
    private const int MaxSelectionChanges = 2_000;

    /// <summary>The longest slice of a background selection restore (it also stops early for keyboard or mouse input).</summary>
    private const int RestoreSliceMs = 25;

    // NMHDR: three pointer-sized fields (hwndFrom, idFrom, code; padded on x64), followed by the rest of the notification.
    private static readonly int NotifyHeaderSize = 3 * IntPtr.Size;

    // NMLVDISPINFOW: NMHDR (three pointer-sized fields) followed by an LVITEMW.
    private static readonly int DispInfoMaskOffset = 3 * IntPtr.Size;
    private static readonly int DispInfoStateMaskOffset =
        3 * IntPtr.Size + (int)Marshal.OffsetOf<NativeMethods.LVITEM>(nameof(NativeMethods.LVITEM.stateMask));
    private static readonly int DispInfoIndentOffset =
        3 * IntPtr.Size + (int)Marshal.OffsetOf<NativeMethods.LVITEM>(nameof(NativeMethods.LVITEM.iIndent));

    /// <summary>Text color of deleted posts (listed with <see cref="ShowDeleted"/>): lighter than text posts, like disabled text.</summary>
    private static readonly Color DeletedFore = Color.FromArgb(160, 160, 160);

    private static readonly ColumnDef[] ColumnDefs =
    [
        new(PostColumns.Subject, "Subject", 520, HorizontalAlignment.Left),
        new(PostColumns.Parts, "Parts", 70, HorizontalAlignment.Right),
        new(PostColumns.Size, "Size", 80, HorizontalAlignment.Right),
        new(PostColumns.From, "From", 190, HorizontalAlignment.Left),
        new(PostColumns.Date, "Date", 125, HorizontalAlignment.Left),
        new(PostColumns.Age, "Age", 55, HorizontalAlignment.Right),
    ];

    private readonly System.Windows.Forms.Timer _selectionTimer;
    private readonly System.Windows.Forms.Timer _restoreTimer;

    /// <summary>The selection being put back in the background (null when the control holds the whole selection).</summary>
    private SelectionRestore? _restore;

    /// <summary>The list control began a drag (LVN_BEGINDRAG) since the last click <see cref="PrepareRestoreForClick"/> let through.</summary>
    private bool _dragStarted;

    /// <summary>
    /// The control is handling a mouse button press. On a selected row it stays inside the press until the button comes up
    /// (to tell a click from a drag), still running timers and posted work, and then applies the click to the row index
    /// it hit-tested at the press. A view built meanwhile waits in <see cref="_heldView"/> until the press returns, so
    /// the click lands on the post that was clicked.
    /// </summary>
    private bool _buttonDown;
    private PostItem[]? _heldView;

    private GroupData? _group;
    private PostItem[] _view = [];
    private QuickFilter _filter = new();
    private QuickFilter? _stickyFilter;
    private string _sortColumn = PostColumns.Date;
    private bool _sortDescending = true;
    private bool _groupBySet;
    private bool _showDeleted;
    private bool _colorTextPosts = true;
    private HighlightColors? _highlight;
    private Font? _boldFont;

    // Inputs of the last requested build (CheckForChanges compares against these, so a running build is not restarted).
    private int _specVersion;
    private int _requestedSpec = -1;
    private int _requestedVersion;
    private GroupData? _requestedGroup;
    private bool _forceRebuild;
    private int _buildSeq;
    private CancellationTokenSource? _buildCts;
    private bool _building;
    private PostItem? _pendingSelect;
    private bool _restoring;
    private bool _quietSelection;

    // The sort order of the last applied build of this group: the next build only sorts the posts that are new or changed.
    private PostOrder? _lastOrder;

    // ListViewItem cache for the range the control asked for (CacheVirtualItems) plus the last row, which WinForms
    // retrieves on every selection change.
    private ListViewItem?[] _cache = [];
    private int[] _cacheSignatures = [];
    private int _cacheStart;
    private ListViewItem? _lastRowItem;
    private int _lastRowIndex = -1;
    private int _lastRowSignature;
    private long _cacheMinute;

    public ArticleList()
    {
        View = View.Details;
        FullRowSelect = true;
        HideSelection = false;
        MultiSelect = true;
        GridLines = false;
        HeaderStyle = ColumnHeaderStyle.Clickable;
        ImeMode = ImeMode.Disable;
        UseCompatibleStateImageBehavior = false;
        VirtualMode = true;
        VirtualListSize = 0;
        UiUtil.EnableDoubleBuffering(this);

        foreach (var def in ColumnDefs)
        {
            Columns.Add(new ColumnHeader { Name = def.Key, Text = def.Header, Width = def.Width, TextAlign = def.Align });
        }

        _selectionTimer = new System.Windows.Forms.Timer { Interval = 300 };
        _selectionTimer.Tick += OnSelectionTimerTick;
        // WM_TIMER comes after input and painting: the slices never hold up the user.
        _restoreTimer = new System.Windows.Forms.Timer { Interval = 1 };
        _restoreTimer.Tick += OnRestoreTimerTick;
        _cacheMinute = CurrentMinute();
    }

    /// <summary>Raised when the selection has rested for 300 ms (or at once after <see cref="NotifySelectionNow"/>).</summary>
    public event EventHandler? SelectionSettled;

    /// <summary>Raised after a rebuilt view was applied.</summary>
    public event EventHandler? ViewApplied;

    /// <summary>Double-click / native item activation: preview the post.</summary>
    public event EventHandler? PreviewRequested;

    /// <summary>The user clicked a column header (sort column/direction changed).</summary>
    public event EventHandler? SortChanged;

    /// <summary>A background view build failed (should not happen; reported for the log).</summary>
    public event EventHandler<Exception>? BuildFailed;

    /// <summary>Receives the (IME-resolved) key data of KeyDown; returns true when the key was handled.</summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Func<Keys, bool>? KeyCommandHandler { get; set; }

    public GroupData? Group => _group;

    /// <summary>The posts currently shown, in display order (do not modify).</summary>
    public IReadOnlyList<PostItem> VisiblePosts => _view;

    public int VisibleCount => _view.Length;

    public string SortColumn => _sortColumn;

    public bool SortDescending => _sortDescending;

    /// <summary>Deleted posts are listed (grayed) instead of left out (View > Show Deleted Posts; off at start).</summary>
    public bool ShowDeleted => _showDeleted;

    /// <summary>The error of the current quick filter (e.g. an invalid regex), or null.</summary>
    public string? FilterError => _filter.Error;

    /// <summary>True when the shown view reflects the current group version and filter/sort inputs.</summary>
    public bool IsUpToDate =>
        _group is null
        || (!_building && !_forceRebuild && _heldView is null && ReferenceEquals(_requestedGroup, _group)
            && _requestedSpec == _specVersion && _requestedVersion == _group.Version);

    public int SelectedCount =>
        _restore is { } restore ? restore.Count
        : IsHandleCreated && _view.Length > 0
            ? (int)NativeMethods.SendMessage(Handle, NativeMethods.LVM_GETSELECTEDCOUNT, IntPtr.Zero, IntPtr.Zero)
            : 0;

    /// <summary>
    /// True while a big selection is put back after a rebuild (see <see cref="SelectionRestore"/>). The selection
    /// members of this class report the whole selection meanwhile; only the control itself still catches up.
    /// </summary>
    public bool IsRestoringSelection => _restore is not null;

    public PostItem? FocusedPost
    {
        get
        {
            var view = _view;
            int focused = FocusedIndex;
            return (uint)focused < (uint)view.Length ? view[focused] : null;
        }
    }

    /// <summary>The focused post when it is selected, else the first selected post, else null.</summary>
    public PostItem? PrimaryPost
    {
        get
        {
            var view = _view;
            if (!IsHandleCreated || view.Length == 0) return null;
            int focused = FocusedIndex;
            if (_restore is { } restore)
            {
                if ((uint)focused < (uint)view.Length && restore.Want[focused]) return view[focused];
                int wanted = Array.IndexOf(restore.Want, true);
                return wanted >= 0 ? view[wanted] : null;
            }
            if ((uint)focused < (uint)view.Length && IsSelected(focused)) return view[focused];
            int first = GetNextItem(-1, NativeMethods.LVNI_SELECTED);
            return (uint)first < (uint)view.Length ? view[first] : null;
        }
    }

    private int FocusedIndex => IsHandleCreated && _view.Length > 0 ? GetNextItem(-1, NativeMethods.LVNI_FOCUSED) : -1;

    // ---- Inputs ---------------------------------------------------------------------------------------------------

    /// <summary>Shows another group (null = none): clears the view and builds the new one.</summary>
    public void SetGroup(GroupData? group)
    {
        if (ReferenceEquals(group, _group)) return;
        CancelBuild();
        _group = group;
        _requestedGroup = null;
        _lastOrder = null;
        _pendingSelect = null;
        _heldView = null;
        _forceRebuild = false;
        _selectionTimer.Stop();
        ReplaceView([]);
        if (group is not null) StartBuild();
    }

    /// <param name="filter">The quick filter (text + toggles).</param>
    /// <param name="sticky">The same filter without "hide read" (selected read posts stay visible), or null.</param>
    public void SetFilter(QuickFilter filter, QuickFilter? sticky)
    {
        ArgumentNullException.ThrowIfNull(filter);
        _filter = filter;
        _stickyFilter = sticky;
        _specVersion++;
        CheckForChanges();
    }

    public void SetSort(string column, bool descending)
    {
        if (!PostColumns.IsKnown(column)) column = PostColumns.Date;
        if (column == _sortColumn && descending == _sortDescending) return;
        _sortColumn = column;
        _sortDescending = descending;
        _specVersion++;
        UpdateSortIcons();
        CheckForChanges();
    }

    /// <summary>Keeps the files of a post set together (AppSettings.GroupBySet).</summary>
    public void SetGroupBySet(bool on)
    {
        if (on == _groupBySet) return;
        _groupBySet = on;
        _specVersion++;
        CheckForChanges();
    }

    /// <summary>
    /// Lists deleted posts (grayed) or leaves them out. Listed deleted posts skip "hide read" (deleting marks them read),
    /// like the selection does; the filter text and the other toggles still apply.
    /// </summary>
    public void SetShowDeleted(bool on)
    {
        if (on == _showDeleted) return;
        _showDeleted = on;
        _specVersion++;
        CheckForChanges();
    }

    /// <summary>Text posts in <see cref="StateColors.TextPostFore"/> (when the "binaries only" toggle is off).</summary>
    public void SetColorTextPosts(bool on)
    {
        if (on == _colorTextPosts) return;
        _colorTextPosts = on;
        RefreshStyles();
    }

    public void SetHighlightColors(HighlightColors? colors)
    {
        _highlight = colors;
        RefreshStyles();
    }

    /// <summary>Repaints the rows with the current post flags (read/queued/... changed without a new view).</summary>
    public void RefreshStyles()
    {
        ClearCache();
        if (_view.Length > 0 && IsHandleCreated) Invalidate();
    }

    /// <summary>Rebuilds even though the group version did not change (e.g. posts were hidden by the UI).</summary>
    public void ForceRebuild(PostItem? selectAfter = null)
    {
        _forceRebuild = true;
        if (selectAfter is not null) _pendingSelect = selectAfter;
        CheckForChanges();
    }

    /// <summary>Rebuilds when the group or the inputs changed since the last build; refreshes ages every minute.</summary>
    public void CheckForChanges()
    {
        if (IsDisposed) return;
        long minute = CurrentMinute();
        if (minute != _cacheMinute)
        {
            _cacheMinute = minute;
            RefreshStyles();
        }

        var group = _group;
        if (group is null) return;
        if (_heldView is { } held && !_buttonDown) ApplyView(held); // the press that held it ended with an exception
        bool inputsChanged = _forceRebuild || _requestedSpec != _specVersion || !ReferenceEquals(_requestedGroup, group);
        if (_building)
        {
            // A running build is only restarted for new inputs; new headers wait for the next tick after it applied.
            if (inputsChanged) StartBuild();
            return;
        }
        if (inputsChanged || _requestedVersion != group.Version) StartBuild();
    }

    // ---- Building -------------------------------------------------------------------------------------------------

    private void StartBuild()
    {
        var group = _group;
        if (group is null) return;
        CancelBuild();

        int seq = ++_buildSeq;
        int version = group.Version;
        // Deleted posts are left out by the builder, or, when they are shown, skip "hide read" like the selection
        // (sticky): deleting marks them read; the rest of the filter still applies.
        var spec = new PostViewSpec(_filter, _stickyFilter, _sortColumn, _sortDescending, _groupBySet, _showDeleted);
        HashSet<PostItem>? sticky = spec.StickyFilter is null ? null : CaptureSelection();
        var previous = _lastOrder;
        var now = DateTime.UtcNow;
        _requestedGroup = group;
        _requestedVersion = version;
        _requestedSpec = _specVersion;
        _forceRebuild = false;

        if (group.Count <= BackgroundBuildThreshold)
        {
            PostViewResult result;
            try
            {
                result = PostViewBuilder.Build(group.GetPostsSnapshot(), spec, sticky, previous, now, CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                BuildFailed?.Invoke(this, ex);
                return;
            }
            _lastOrder = result.Order;
            ApplyView(result.View);
            return;
        }

        var cts = new CancellationTokenSource();
        _buildCts = cts;
        _building = true;
        _ = RunBuildAsync(group, spec, sticky, previous, now, seq, cts);
    }

    private async Task RunBuildAsync(GroupData group, PostViewSpec spec, HashSet<PostItem>? sticky, PostOrder? previous, DateTime now,
        int seq, CancellationTokenSource cts)
    {
        try
        {
            var token = cts.Token;
            var result = await Task.Run(() => PostViewBuilder.Build(group.GetPostsSnapshot(), spec, sticky, previous, now, token), token);
            if (seq != _buildSeq || IsDisposed || !ReferenceEquals(group, _group)) return;
            _building = false;
            _lastOrder = result.Order;
            ApplyView(result.View);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer build or the group was switched.
        }
        catch (Exception ex)
        {
            if (!IsDisposed) BuildFailed?.Invoke(this, ex);
        }
        finally
        {
            if (ReferenceEquals(_buildCts, cts))
            {
                _buildCts = null;
                _building = false;
            }
            cts.Dispose();
        }
    }

    private void CancelBuild()
    {
        // The running build disposes its own source when it ends.
        _buildCts?.Cancel();
        _buildCts = null;
        _building = false;
    }

    /// <summary>
    /// The selected rows of the view (<paramref name="length"/> rows), ascending: read from the control, or the wanted
    /// rows of a restore still running.
    /// </summary>
    private int[] GetSelectedIndices(int length)
    {
        if (_restore is { } restore) return restore.WantedRows();
        if (!IsHandleCreated || length == 0) return [];
        int count = (int)NativeMethods.SendMessage(Handle, NativeMethods.LVM_GETSELECTEDCOUNT, IntPtr.Zero, IntPtr.Zero);
        if (count <= 0) return [];
        if (count >= length)
        {
            var all = new int[length];
            for (int k = 0; k < all.Length; k++) all[k] = k;
            return all;
        }
        var result = new List<int>(count);
        int i = -1;
        while (true)
        {
            int next = GetNextItem(i, NativeMethods.LVNI_SELECTED);
            if (next <= i || next >= length) break;
            result.Add(next);
            i = next;
        }
        return result.ToArray();
    }

    private HashSet<PostItem> CaptureSelection()
    {
        var set = new HashSet<PostItem>(ReferenceEqualityComparer.Instance);
        foreach (var post in GetSelectedPosts()) set.Add(post);
        return set;
    }

    /// <summary>
    /// Swaps in a new view and restores selection, focus, the selection mark and the top row by post reference. A view
    /// with the same rows (only flags changed: read marks, queued, downloaded) keeps the control's selection as it is.
    /// </summary>
    private void ApplyView(PostItem[] view)
    {
        if (_buttonDown)
        {
            _heldView = view;
            return;
        }
        _heldView = null;
        if (!IsHandleCreated)
        {
            ReplaceView(view);
            RaiseViewApplied();
            return;
        }

        var old = _view;
        if (_restore is { } stale && !ReferenceEquals(stale.View, old)) StopRestore();
        var pending = _pendingSelect;
        _pendingSelect = null;
        int pendingIndex = -1;
        if (pending is not null)
        {
            for (int i = 0; i < view.Length; i++)
            {
                if (ReferenceEquals(view[i], pending))
                {
                    pendingIndex = i;
                    break;
                }
            }
        }

        if (pendingIndex < 0 && HasSameRows(old, view))
        {
            // Same posts in the same order: selection, focus and the scroll position stay valid row by row, so nothing is
            // cleared and restored (restoring a big partial selection row by row is what made such rebuilds slow). A restore
            // still running goes on: its rows are the same.
            _view = view;
            if (_restore is { } running) running.View = view;
            ClearCache();
            if (view.Length > 0) Invalidate();
            RaiseViewApplied();
            return;
        }

        // Always by reference: the rows to select again are the posts selected in the OLD view. Posts that were not
        // visible before (filter widened, new headers) must never become selected, or Space / R / Delete would act on them.
        // While a restore runs, the selection is its wanted rows, and the control holds only part of them.
        int[] oldSelected = pendingIndex >= 0 ? [] : GetSelectedIndices(old.Length);
        bool controlHasOld = _restore is null;
        HashSet<PostItem>? selected = null;
        if (oldSelected.Length > 0)
        {
            selected = new HashSet<PostItem>(oldSelected.Length, ReferenceEqualityComparer.Instance);
            foreach (int index in oldSelected) selected.Add(old[index]);
        }
        int focusedIndex = FocusedIndex;
        PostItem? focused = (uint)focusedIndex < (uint)old.Length ? old[focusedIndex] : null;
        // The selection mark: the row Shift+click and the Shift+arrow keys select from. It need not be the focused row
        // (after a click and a Shift+click it is the post clicked first).
        int markIndex = (int)NativeMethods.SendMessage(Handle, NativeMethods.LVM_GETSELECTIONMARK, IntPtr.Zero, IntPtr.Zero);
        PostItem? mark = (uint)markIndex < (uint)old.Length ? old[markIndex] : null;
        int topIndex = old.Length > 0 ? (int)NativeMethods.SendMessage(Handle, NativeMethods.LVM_GETTOPINDEX, IntPtr.Zero, IntPtr.Zero) : -1;
        PostItem? top = (uint)topIndex < (uint)old.Length ? old[topIndex] : null;

        int newTop = -1, newFocus = -1, newMark = -1;
        var newSelected = new List<int>(selected is null ? 0 : Math.Min(selected.Count, view.Length));
        for (int i = 0; i < view.Length; i++)
        {
            var post = view[i];
            if (ReferenceEquals(post, top)) newTop = i;
            if (ReferenceEquals(post, focused)) newFocus = i;
            if (ReferenceEquals(post, mark)) newMark = i;
            if (selected is not null && selected.Contains(post)) newSelected.Add(i);
        }

        int restored;
        _restoring = true;
        _quietSelection = true;
        BeginUpdate();
        try
        {
            if (pendingIndex >= 0)
            {
                ReplaceView(view);
                SetItemState(pendingIndex, NativeMethods.LVIS_SELECTED | NativeMethods.LVIS_FOCUSED,
                    NativeMethods.LVIS_SELECTED | NativeMethods.LVIS_FOCUSED);
                SetSelectionMark(pendingIndex);
                restored = 1;
            }
            else
            {
                restored = ReplaceViewKeepingSelection(view, oldSelected, controlHasOld, newSelected);
                if (newFocus >= 0) SetItemState(newFocus, NativeMethods.LVIS_FOCUSED, NativeMethods.LVIS_FOCUSED);
                // The mark goes with its post; when that left the view, to the focused post. With neither listed (e.g. the
                // quick filter hides both) it is cleared: the control would keep the old row number, and the next
                // Shift+click or Shift+arrow would select from whatever post is there now. A cleared mark stays cleared
                // until a click or a key sets it, also when a later rebuild finds a post at the old focused row (focusing
                // a row sets an unset mark in the control, so the mark is always set after the focus).
                SetSelectionMark(newMark >= 0 ? newMark : mark is not null ? newFocus : -1);
            }
        }
        finally
        {
            EndUpdate();
            _quietSelection = false;
            _restoring = false;
        }

        if (pendingIndex >= 0)
        {
            EnsureVisible(pendingIndex);
        }
        else if (newTop >= 0)
        {
            ScrollToTop(newTop);
        }
        else if (newFocus >= 0)
        {
            EnsureVisible(newFocus);
        }

        if (_restore is { } started)
        {
            // The rows on screen and the rows input starts from at once, the others in timer slices.
            RestoreVisibleRows();
            RestoreInputRows(started, -1);
            _restoreTimer.Start();
        }
        if (pendingIndex >= 0 || restored != oldSelected.Length) RestartSelectionTimer();
        RaiseViewApplied();
    }

    /// <summary>
    /// Swaps in <paramref name="view"/> and selects exactly the rows <paramref name="newSelected"/> (ascending), changing as
    /// few rows as possible: every change of a row's state is a notification plus accessibility events (about 0.1-0.3 ms
    /// each), so a big selection must not be cleared and selected again row by row on every rebuild. The cheapest of three
    /// ways is used: change only the rows that differ from <paramref name="oldSelected"/> (rows of the old view, ascending;
    /// new headers or hidden rows only shift parts of the selection; only when <paramref name="controlHasOld"/>: the
    /// control holds exactly those rows), or clear everything and select the rows, or select everything and deselect the
    /// others. When even that is more than <see cref="MaxSelectionChanges"/> rows (a big selection re-sorted or
    /// re-filtered), everything is cleared or selected now and the rest is put right in the background
    /// (<see cref="SelectionRestore"/>, started by the caller). Returns the number of selected rows.
    /// </summary>
    private int ReplaceViewKeepingSelection(PostItem[] view, int[] oldSelected, bool controlHasOld, List<int> newSelected)
    {
        const uint Selected = NativeMethods.LVIS_SELECTED;
        int wanted = newSelected.Count;
        int viaDiff = controlHasOld ? CountDifferences(oldSelected, newSelected) : int.MaxValue;
        int viaClear = wanted;
        int viaSelectAll = view.Length - wanted;
        int cheapest = Math.Min(viaDiff, Math.Min(viaClear, viaSelectAll));

        if (cheapest > MaxSelectionChanges)
        {
            // Too many rows to change at once: the selection is kept all the same (never cut down to what fits), the
            // control catches up in the background. Every selection member of this class answers from the wanted rows.
            bool selectAll = viaSelectAll < viaClear;
            ReplaceView(view);
            if (selectAll) SetItemState(-1, Selected, Selected);
            var want = new bool[view.Length];
            foreach (int index in newSelected) want[index] = true;
            var rows = new int[selectAll ? viaSelectAll : viaClear];
            int k = 0;
            for (int i = 0; i < want.Length; i++)
            {
                if (want[i] != selectAll) rows[k++] = i;
            }
            _restore = new SelectionRestore(view, want, wanted, rows);
            return wanted;
        }

        if (cheapest == viaDiff)
        {
            // Deselect while the old rows still exist (rows past the new end included, so shrinking never touches a
            // selected row), swap, then select.
            int i = 0, j = 0;
            while (i < oldSelected.Length)
            {
                if (j < wanted && newSelected[j] < oldSelected[i])
                {
                    j++;
                }
                else if (j < wanted && newSelected[j] == oldSelected[i])
                {
                    i++;
                    j++;
                }
                else
                {
                    SetItemState(oldSelected[i++], 0, Selected);
                }
            }
            ReplaceView(view, clearSelection: false);
            i = 0;
            j = 0;
            while (j < wanted)
            {
                if (i < oldSelected.Length && oldSelected[i] < newSelected[j])
                {
                    i++;
                }
                else if (i < oldSelected.Length && oldSelected[i] == newSelected[j])
                {
                    i++;
                    j++;
                }
                else
                {
                    SetItemState(newSelected[j++], Selected, Selected);
                }
            }
            return wanted;
        }

        ReplaceView(view);
        if (wanted == 0) return 0;
        if (cheapest == viaSelectAll)
        {
            SetItemState(-1, Selected, Selected);
            for (int i = 0, k = 0; i < view.Length; i++)
            {
                if (k < wanted && newSelected[k] == i)
                {
                    k++;
                    continue;
                }
                SetItemState(i, 0, Selected);
            }
            return wanted;
        }
        foreach (int index in newSelected) SetItemState(index, Selected, Selected);
        return wanted;
    }

    /// <summary>The number of rows in exactly one of two ascending index lists.</summary>
    private static int CountDifferences(int[] a, List<int> b)
    {
        int i = 0, j = 0, same = 0;
        while (i < a.Length && j < b.Count)
        {
            if (a[i] < b[j])
            {
                i++;
            }
            else if (a[i] > b[j])
            {
                j++;
            }
            else
            {
                same++;
                i++;
                j++;
            }
        }
        return a.Length + b.Count - 2 * same;
    }

    /// <summary>True when both views hold the same posts in the same order (only flags changed).</summary>
    private static bool HasSameRows(PostItem[] a, PostItem[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (!ReferenceEquals(a[i], b[i])) return false;
        }
        return true;
    }

    private void RaiseViewApplied() => ViewApplied?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// Replaces the view array and the item count. The selection is cleared first so shrinking never fails (a caller that
    /// keeps it must have deselected the rows past the new end). A background restore of the old view's selection ends.
    /// </summary>
    private void ReplaceView(PostItem[] view, bool clearSelection = true)
    {
        StopRestore();
        bool wasRestoring = _restoring;
        _restoring = true;
        try
        {
            if (clearSelection && IsHandleCreated && _view.Length > 0) SetItemState(-1, 0, NativeMethods.LVIS_SELECTED);
            _view = view;
            ClearCache();
            if (VirtualListSize != view.Length)
            {
                VirtualListSize = view.Length;
            }
            else if (IsHandleCreated)
            {
                Invalidate();
            }
        }
        finally
        {
            _restoring = wasRestoring;
        }
    }

    private void ScrollToTop(int index)
    {
        if (!IsHandleCreated || (uint)index >= (uint)_view.Length) return;
        int current = (int)NativeMethods.SendMessage(Handle, NativeMethods.LVM_GETTOPINDEX, IntPtr.Zero, IntPtr.Zero);
        if (current == index) return;
        int rowHeight = GetItemRect(0).Height;
        if (rowHeight <= 0) return;
        NativeMethods.SendMessage(Handle, NativeMethods.LVM_SCROLL, IntPtr.Zero, (IntPtr)((index - current) * rowHeight));
    }

    // ---- Selection ------------------------------------------------------------------------------------------------

    /// <summary>The selected posts in display order.</summary>
    public PostItem[] GetSelectedPosts()
    {
        var view = _view;
        if (!IsHandleCreated || view.Length == 0) return [];
        if (_restore is { } restore)
        {
            var wanted = restore.WantedRows();
            var posts = new PostItem[wanted.Length];
            for (int k = 0; k < wanted.Length; k++) posts[k] = view[wanted[k]];
            return posts;
        }
        int count = SelectedCount;
        if (count <= 0) return [];
        if (count >= view.Length) return (PostItem[])view.Clone();
        var result = new List<PostItem>(count);
        int i = -1;
        while (true)
        {
            int next = GetNextItem(i, NativeMethods.LVNI_SELECTED);
            if (next <= i || next >= view.Length) break;
            result.Add(view[next]);
            i = next;
        }
        return result.ToArray();
    }

    /// <summary>Selects and focuses only <paramref name="post"/>; false when it is not visible.</summary>
    public bool SelectPost(PostItem post, bool notifyNow = false)
    {
        ArgumentNullException.ThrowIfNull(post);
        int index = Array.IndexOf(_view, post);
        if (index < 0) return false;
        SelectOnly(index, notifyNow);
        return true;
    }

    public void SelectAllVisible()
    {
        if (!IsHandleCreated || _view.Length == 0) return;
        StopRestore(); // every row is selected now
        SetItemState(-1, NativeMethods.LVIS_SELECTED, NativeMethods.LVIS_SELECTED);
        RestartSelectionTimer();
    }

    /// <summary>Selects the next unread post after the focused one (wrapping; deleted posts are skipped); text posts only when asked.</summary>
    public bool SelectNextUnread(bool textOnly, bool notifyNow)
    {
        var view = _view;
        int n = view.Length;
        if (n == 0) return false;
        int start = Math.Max(-1, FocusedIndex);
        for (int k = 1; k <= n; k++)
        {
            int i = (start + k) % n;
            var post = view[i];
            if (post.IsRead || post.HasFlag(PostFlags.Deleted) || (textOnly && post.Kind != PostKind.Text)) continue;
            SelectOnly(i, notifyNow);
            return true;
        }
        return false;
    }

    /// <summary>Adds every visible file of the selected posts' sets (same poster and SetKey). Returns the files added.</summary>
    public int ExtendSelectionToSets()
    {
        var view = _view;
        if (!IsHandleCreated || view.Length == 0) return 0;
        var keys = new HashSet<(string, string)>();
        foreach (var post in GetSelectedPosts())
        {
            if (post.Kind == PostKind.Binary && post.SetKey is not null) keys.Add((post.From ?? "", post.SetKey));
        }
        if (keys.Count == 0) return 0;

        int added = 0;
        var restore = _restore; // still running: the selection is its wanted rows, which the added rows join
        _restoring = true;
        _quietSelection = true;
        BeginUpdate();
        try
        {
            for (int i = 0; i < view.Length; i++)
            {
                var post = view[i];
                if (post.Kind != PostKind.Binary || post.SetKey is null || !keys.Contains((post.From ?? "", post.SetKey))) continue;
                if (restore is not null ? restore.Want[i] : IsSelected(i)) continue;
                SetItemState(i, NativeMethods.LVIS_SELECTED, NativeMethods.LVIS_SELECTED);
                restore?.SetWanted(i, true);
                added++;
            }
        }
        finally
        {
            EndUpdate();
            _quietSelection = false;
            _restoring = false;
        }
        if (added > 0) RestartSelectionTimer();
        return added;
    }

    /// <summary>
    /// True when a selected post is deleted (Undelete applies). Scans the view first, so it stays cheap while no deleted
    /// post is listed, whatever the size of the selection.
    /// </summary>
    public bool SelectionHasDeleted()
    {
        var view = _view;
        if (!IsHandleCreated || view.Length == 0) return false;
        if (Array.FindIndex(view, static p => p.HasFlag(PostFlags.Deleted)) < 0) return false;
        if (_restore is { } restore)
        {
            for (int k = 0; k < view.Length; k++)
            {
                if (restore.Want[k] && view[k].HasFlag(PostFlags.Deleted)) return true;
            }
            return false;
        }
        int count = SelectedCount;
        if (count <= 0) return false;
        if (count >= view.Length) return true;
        int i = -1;
        while (true)
        {
            int next = GetNextItem(i, NativeMethods.LVNI_SELECTED);
            if (next <= i || next >= view.Length) return false;
            if (view[next].HasFlag(PostFlags.Deleted)) return true;
            i = next;
        }
    }

    /// <summary>The row to select once the selection disappears (hidden): the one after the last selected, else before the first.</summary>
    public PostItem? FindNextUnselectedAfterSelection()
    {
        var view = _view;
        if (!IsHandleCreated || view.Length == 0) return null;
        int first, last;
        if (_restore is { } restore)
        {
            first = Array.IndexOf(restore.Want, true);
            if (first < 0) return null;
            last = Array.LastIndexOf(restore.Want, true);
        }
        else
        {
            first = GetNextItem(-1, NativeMethods.LVNI_SELECTED);
            if (first < 0 || first >= view.Length) return null;
            last = first;
            while (true)
            {
                int next = GetNextItem(last, NativeMethods.LVNI_SELECTED);
                if (next <= last || next >= view.Length) break;
                last = next;
            }
        }
        if (last + 1 < view.Length) return view[last + 1];
        return first > 0 ? view[first - 1] : null;
    }

    public void CancelPendingSelectionNotification() => _selectionTimer.Stop();

    public void NotifySelectionNow()
    {
        _selectionTimer.Stop();
        SelectionSettled?.Invoke(this, EventArgs.Empty);
    }

    private void SelectOnly(int index, bool notifyNow)
    {
        if (!IsHandleCreated || (uint)index >= (uint)_view.Length) return;
        StopRestore(); // the selection is replaced
        _restoring = true;
        try
        {
            SetItemState(-1, 0, NativeMethods.LVIS_SELECTED);
            SetItemState(index, NativeMethods.LVIS_SELECTED | NativeMethods.LVIS_FOCUSED,
                NativeMethods.LVIS_SELECTED | NativeMethods.LVIS_FOCUSED);
            SetSelectionMark(index);
        }
        finally
        {
            _restoring = false;
        }
        EnsureVisible(index);
        if (notifyNow)
        {
            NotifySelectionNow();
        }
        else
        {
            RestartSelectionTimer();
        }
    }

    private void RestartSelectionTimer()
    {
        _selectionTimer.Stop();
        _selectionTimer.Start();
    }

    private void OnSelectionTimerTick(object? sender, EventArgs e)
    {
        _selectionTimer.Stop();
        if (!IsDisposed) SelectionSettled?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnSelectedIndexChanged(EventArgs e)
    {
        base.OnSelectedIndexChanged(e);
        if (!_restoring) RestartSelectionTimer();
    }

    protected override void OnVirtualItemsSelectionRangeChanged(ListViewVirtualItemsSelectionRangeChangedEventArgs e)
    {
        base.OnVirtualItemsSelectionRangeChanged(e);
        if (!_restoring) RestartSelectionTimer();
    }

    // ---- Background selection restore -----------------------------------------------------------------------------

    /// <summary>
    /// A selection put back after a rebuild that changes more than <see cref="MaxSelectionChanges"/> rows (a big
    /// selection re-sorted or re-filtered: each row's state change costs about 0.1 ms, so 20,000 rows at once would freeze
    /// the window for seconds). Everything was cleared or selected at once; <see cref="Rows"/> are the rows the control
    /// still has to be told, in timer slices of at most <see cref="RestoreSliceMs"/> that also stop for keyboard and
    /// mouse input, and the rows on screen first (also after scrolling). <see cref="Want"/> is the selection meanwhile:
    /// the selection members of ArticleList answer from it, and a change the user makes in the control (Ctrl+click,
    /// Ctrl+Shift+click) is taken into it, so the restore never undoes it. Input that replaces the selection
    /// (a plain or Shift click, an arrow key) ends the restore before the control handles it
    /// (<see cref="PrepareRestoreForClick"/>, <see cref="PrepareRestoreForKey"/>): the control holds the selection again
    /// from then on.
    /// </summary>
    private sealed class SelectionRestore(PostItem[] view, bool[] want, int count, int[] rows)
    {
        /// <summary>The view the rows belong to (it is replaced by one with the same rows when only flags changed).</summary>
        public PostItem[] View { get; set; } = view;

        /// <summary>The wanted state of every row: the selection.</summary>
        public bool[] Want { get; } = want;

        /// <summary>The number of rows with <see cref="Want"/> set.</summary>
        public int Count { get; private set; } = count;

        /// <summary>The rows (ascending) whose state the control still has to be told; Rows[..Next] are done.</summary>
        public int[] Rows { get; } = rows;

        public int Next { get; set; }

        /// <summary>The rows on screen last brought up to date (top row, count).</summary>
        public (int Top, int Count) Visible { get; set; } = (-1, 0);

        public void SetWanted(int row, bool selected)
        {
            if ((uint)row >= (uint)Want.Length || Want[row] == selected) return;
            Want[row] = selected;
            Count += selected ? 1 : -1;
        }

        /// <summary>The wanted rows, ascending.</summary>
        public int[] WantedRows()
        {
            var result = new int[Count];
            for (int i = 0, k = 0; i < Want.Length && k < result.Length; i++)
            {
                if (Want[i]) result[k++] = i;
            }
            return result;
        }
    }

    private void StopRestore()
    {
        if (_restore is null) return;
        _restore = null;
        _restoreTimer.Stop();
    }

    private void ApplyWanted(SelectionRestore restore, int row) =>
        SetItemState(row, restore.Want[row] ? NativeMethods.LVIS_SELECTED : 0, NativeMethods.LVIS_SELECTED);

    /// <summary>Tells the control the wanted state of the rows on screen (after a rebuild, scrolling, a resize).</summary>
    private void RestoreVisibleRows()
    {
        var restore = _restore;
        if (restore is null || !IsHandleCreated || _view.Length == 0) return;
        int top = (int)NativeMethods.SendMessage(Handle, NativeMethods.LVM_GETTOPINDEX, IntPtr.Zero, IntPtr.Zero);
        int count = (int)NativeMethods.SendMessage(Handle, NativeMethods.LVM_GETCOUNTPERPAGE, IntPtr.Zero, IntPtr.Zero) + 2;
        if (restore.Visible == (top, count)) return;
        restore.Visible = (top, count);
        var rows = restore.Rows;
        int k = Array.BinarySearch(rows, restore.Next, rows.Length - restore.Next, Math.Max(0, top));
        if (k < 0) k = ~k;
        bool wasRestoring = _restoring, wasQuiet = _quietSelection;
        _restoring = true;
        _quietSelection = true;
        try
        {
            for (; k < rows.Length && rows[k] < top + count; k++) ApplyWanted(restore, rows[k]);
        }
        finally
        {
            _quietSelection = wasQuiet;
            _restoring = wasRestoring;
        }
    }

    /// <summary>
    /// Tells the control the wanted state of the rows it reads when it handles input: <paramref name="row"/> (the row
    /// clicked, or -1), the focused row (Ctrl+Space toggles it where the key is not a command; in Gleaner it is) and the
    /// selection mark (Ctrl+Shift+click selects the range from the mark when the mark is selected, and deselects it when it
    /// is not).
    /// </summary>
    private void RestoreInputRows(SelectionRestore restore, int row)
    {
        int mark = (int)NativeMethods.SendMessage(Handle, NativeMethods.LVM_GETSELECTIONMARK, IntPtr.Zero, IntPtr.Zero);
        ReadOnlySpan<int> rows = [row, FocusedIndex, mark];
        bool wasRestoring = _restoring, wasQuiet = _quietSelection;
        _restoring = true;
        _quietSelection = true;
        try
        {
            foreach (int index in rows)
            {
                if ((uint)index < (uint)restore.Want.Length) ApplyWanted(restore, index);
            }
        }
        finally
        {
            _quietSelection = wasQuiet;
            _restoring = wasRestoring;
        }
    }

    private void OnRestoreTimerTick(object? sender, EventArgs e)
    {
        var restore = _restore;
        if (restore is null || IsDisposed || !IsHandleCreated || !ReferenceEquals(restore.View, _view))
        {
            StopRestore();
            return;
        }
        RestoreVisibleRows();
        long deadline = System.Diagnostics.Stopwatch.GetTimestamp() + System.Diagnostics.Stopwatch.Frequency * RestoreSliceMs / 1000;
        var rows = restore.Rows;
        int k = restore.Next;
        _restoring = true;
        _quietSelection = true;
        try
        {
            while (k < rows.Length)
            {
                ApplyWanted(restore, rows[k++]);
                if ((k & 31) == 0 && (System.Diagnostics.Stopwatch.GetTimestamp() >= deadline || InputWaiting())) break;
            }
        }
        finally
        {
            restore.Next = k;
            _quietSelection = false;
            _restoring = false;
        }
        if (k >= rows.Length && ReferenceEquals(_restore, restore)) StopRestore();
    }

    /// <summary>Keyboard or mouse-button input is waiting in the thread's queue.</summary>
    private static bool InputWaiting() =>
        (NativeMethods.GetQueueStatus(NativeMethods.QS_KEY | NativeMethods.QS_MOUSEBUTTON) >> 16) != 0;

    /// <summary>
    /// Input replaces the selection while a restore runs: the restore ends and the control holds nothing, so the control
    /// selects exactly what the input selects. Left to itself, the control would start from its partial selection, and it
    /// says nothing about deselecting a selection that is still empty in it.
    /// </summary>
    private void EndRestoreForNewSelection()
    {
        StopRestore();
        bool wasRestoring = _restoring, wasQuiet = _quietSelection;
        _restoring = true;
        _quietSelection = true;
        try
        {
            SetItemState(-1, 0, NativeMethods.LVIS_SELECTED);
        }
        finally
        {
            _quietSelection = wasQuiet;
            _restoring = wasRestoring;
        }
        RestartSelectionTimer(); // also when the input selects nothing (a click below or beside the rows)
    }

    /// <summary>
    /// A mouse button goes down in the list while a restore runs; the list control handles the click next, from its own
    /// partial selection. What the control does (details view, several rows selectable): a plain click off the rows
    /// (below or beside them) selects nothing, a click there with Ctrl or Shift does nothing. On a row, a plain left click
    /// selects only that row; on a selected row it first waits to tell a click (only that row stays selected) from a drag
    /// (the selection stays). Shift+click selects only the range from the selection mark; Ctrl+click toggles the row;
    /// Ctrl+Shift+click adds the range from the selection mark, or removes it when the mark is not selected. A plain
    /// right-click on a row that is not selected selects only that row; any other right-click on a row keeps the
    /// selection. A click that replaces the selection ends the restore first; for the others the rows the control reads
    /// are brought up to date. Returns the restore when the click is a plain left click on a selected row: the caller ends
    /// it unless the click started a drag.
    /// </summary>
    private SelectionRestore? PrepareRestoreForClick(SelectionRestore restore, bool left, IntPtr wParam, IntPtr lParam)
    {
        int keys = (int)wParam.ToInt64();
        bool ctrl = (keys & NativeMethods.MK_CONTROL) != 0, shift = (keys & NativeMethods.MK_SHIFT) != 0;
        bool plain = !ctrl && !shift;
        int row = HitTestRow(lParam);
        bool onRow = (uint)row < (uint)restore.Want.Length;
        bool onWanted = onRow && restore.Want[row];
        bool replaces = !onRow ? plain : left ? !ctrl && (shift || !onWanted) : plain && !onWanted;
        if (replaces)
        {
            EndRestoreForNewSelection();
            return null;
        }
        RestoreInputRows(restore, row);
        _dragStarted = false;
        return left && plain && onWanted ? restore : null;
    }

    /// <summary>The row at a mouse message's position, or -1 (below or beside the rows).</summary>
    private int HitTestRow(IntPtr lParam)
    {
        long packed = lParam.ToInt64();
        var info = new NativeMethods.LVHITTESTINFO { x = (short)(packed & 0xFFFF), y = (short)((packed >> 16) & 0xFFFF) };
        return (int)NativeMethods.SendMessage(Handle, NativeMethods.LVM_HITTEST, IntPtr.Zero, ref info);
    }

    /// <summary>
    /// A key the list control handles next while a restore runs (the app's own keys never reach it: in Gleaner Space,
    /// Shift+Space and Ctrl+Space queue downloads). The arrow, Page and Home/End keys select only the row they move to, with
    /// Shift (also with Ctrl+Shift) the range from the selection mark to it, and Ctrl+Shift+Space (also Shift+Space where
    /// it is not a command) the range to the focused row: the restore ends first. With Ctrl alone they only move the focus
    /// (and Ctrl+Space, where it is not a command, toggles the focused row), so the rows the control reads are brought up
    /// to date.
    /// </summary>
    private void PrepareRestoreForKey(SelectionRestore restore, Keys keys)
    {
        bool shift = (keys & Keys.Shift) != 0, ctrl = (keys & Keys.Control) != 0;
        bool replaces = (keys & Keys.Alt) == 0 && (keys & Keys.KeyCode) switch
        {
            Keys.Up or Keys.Down or Keys.PageUp or Keys.PageDown or Keys.Home or Keys.End => shift || !ctrl,
            Keys.Space => shift,
            _ => false,
        };
        if (replaces)
        {
            EndRestoreForNewSelection();
        }
        else
        {
            RestoreInputRows(restore, -1);
        }
    }

    /// <summary>
    /// A selection change the user made in the control while a restore runs (reflected LVN_ITEMCHANGED or
    /// LVN_ODSTATECHANGED, raised after the control changed): taken into the wanted selection, so the restore does not
    /// undo it. A change of every row ends the restore when it left nothing or everything selected (before it selects
    /// only the row clicked, the control deselects the others; the control holds the selection from then on).
    /// </summary>
    private void TrackUserSelectionChange(SelectionRestore restore, int code, IntPtr notification)
    {
        int at = NotifyHeaderSize;
        uint newState = (uint)Marshal.ReadInt32(notification, at + 8);
        uint oldState = (uint)Marshal.ReadInt32(notification, at + 12);
        bool selectionChanged = ((newState ^ oldState) & NativeMethods.LVIS_SELECTED) != 0;
        bool selected = (newState & NativeMethods.LVIS_SELECTED) != 0;
        if (code == NativeMethods.LVN_ITEMCHANGED)
        {
            // NMLISTVIEW: iItem, iSubItem, uNewState, uOldState, uChanged.
            int item = Marshal.ReadInt32(notification, at);
            uint changed = (uint)Marshal.ReadInt32(notification, at + 16);
            if ((changed & NativeMethods.LVIF_STATE) == 0) return;
            if (item < 0)
            {
                int inControl = (int)NativeMethods.SendMessage(Handle, NativeMethods.LVM_GETSELECTEDCOUNT, IntPtr.Zero, IntPtr.Zero);
                if (inControl == 0 || inControl >= _view.Length) StopRestore();
                return;
            }
            if (selectionChanged) restore.SetWanted(item, selected);
            return;
        }

        // NMLVODSTATECHANGE: iFrom, iTo, uNewState, uOldState (a range: Shift+click, Shift+arrow keys).
        if (!selectionChanged) return;
        int from = Math.Max(0, Marshal.ReadInt32(notification, at));
        int to = Math.Min(restore.Want.Length - 1, Marshal.ReadInt32(notification, at + 4));
        for (int i = from; i <= to; i++) restore.SetWanted(i, selected);
    }

    protected override void OnItemActivate(EventArgs e)
    {
        base.OnItemActivate(e);
        PreviewRequested?.Invoke(this, EventArgs.Empty);
    }

    // ---- Columns --------------------------------------------------------------------------------------------------

    /// <summary>Applies persisted widths (logical pixels at 96 DPI, by column key); unknown/invalid values use the defaults.</summary>
    public void ApplyColumnWidths(IReadOnlyDictionary<string, int>? logicalWidths)
    {
        foreach (ColumnHeader column in Columns)
        {
            var def = Array.Find(ColumnDefs, d => d.Key == column.Name);
            int width = def?.Width ?? 100;
            if (logicalWidths is not null && logicalWidths.TryGetValue(column.Name ?? "", out var stored) && stored is >= 16 and <= 4000)
            {
                width = stored;
            }
            column.Width = LogicalToDeviceUnits(width);
        }
    }

    /// <summary>Current widths in logical pixels (96 DPI) by column key.</summary>
    public Dictionary<string, int> GetColumnWidths()
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (ColumnHeader column in Columns)
        {
            if (string.IsNullOrEmpty(column.Name)) continue;
            result[column.Name] = (int)Math.Round(column.Width * 96.0 / Math.Max(1, DeviceDpi));
        }
        return result;
    }

    protected override void RescaleConstantsForDpi(int deviceDpiOld, int deviceDpiNew)
    {
        var before = new int[Columns.Count];
        for (int i = 0; i < before.Length; i++) before[i] = Columns[i].Width;
        base.RescaleConstantsForDpi(deviceDpiOld, deviceDpiNew);
        if (deviceDpiOld <= 0 || deviceDpiOld == deviceDpiNew) return;
        for (int i = 0; i < before.Length; i++)
        {
            if (Columns[i].Width != before[i]) return; // already scaled by the framework
        }
        for (int i = 0; i < before.Length; i++)
        {
            Columns[i].Width = (int)Math.Round(before[i] * (double)deviceDpiNew / deviceDpiOld);
        }
    }

    protected override void OnColumnClick(ColumnClickEventArgs e)
    {
        base.OnColumnClick(e);
        if (e.Column < 0 || e.Column >= Columns.Count) return;
        string key = Columns[e.Column].Name ?? "";
        if (!PostColumns.IsKnown(key)) return;
        bool descending = key == _sortColumn ? !_sortDescending : PostColumns.DefaultDescending(key);
        SetSort(key, descending);
        SortChanged?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateSortIcons()
    {
        if (!IsHandleCreated) return;
        IntPtr header = NativeMethods.SendMessage(Handle, NativeMethods.LVM_GETHEADER, IntPtr.Zero, IntPtr.Zero);
        if (header == IntPtr.Zero) return;
        for (int i = 0; i < Columns.Count; i++)
        {
            var item = new NativeMethods.HDITEM { mask = NativeMethods.HDI_FORMAT };
            if (NativeMethods.SendMessage(header, NativeMethods.HDM_GETITEMW, i, ref item) == IntPtr.Zero) continue;
            int format = item.fmt & ~(NativeMethods.HDF_SORTUP | NativeMethods.HDF_SORTDOWN);
            if (string.Equals(Columns[i].Name, _sortColumn, StringComparison.Ordinal))
            {
                format |= _sortDescending ? NativeMethods.HDF_SORTDOWN : NativeMethods.HDF_SORTUP;
            }
            if (format == item.fmt) continue;
            item.fmt = format;
            NativeMethods.SendMessage(header, NativeMethods.HDM_SETITEMW, i, ref item);
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        UpdateSortIcons();
    }

    // ---- Items ----------------------------------------------------------------------------------------------------

    /// <summary>
    /// The font of unread posts, created on first use: OnFontChanged is not raised when the list never gets a font that
    /// differs from the one it inherits (the default list font), and unread posts must be bold anyway.
    /// </summary>
    private Font BoldFont => _boldFont ??= new Font(Font, FontStyle.Bold);

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        var old = _boldFont;
        _boldFont = null; // recreated from the new font by the next row
        RefreshStyles();
        old?.Dispose();
    }

    protected override void OnCacheVirtualItems(CacheVirtualItemsEventArgs e)
    {
        base.OnCacheVirtualItems(e);
        int start = Math.Max(0, e.StartIndex);
        int end = Math.Min(_view.Length - 1, e.EndIndex);
        if (end < start) return;
        if (start >= _cacheStart && end < _cacheStart + _cache.Length) return;
        int length = end - start + 1;
        _cache = new ListViewItem?[length];
        _cacheSignatures = new int[length];
        _cacheStart = start;
    }

    protected override void OnRetrieveVirtualItem(RetrieveVirtualItemEventArgs e)
    {
        var view = _view;
        int index = e.ItemIndex;
        if ((uint)index >= (uint)view.Length)
        {
            // Asked for a row of the previous count while the view changes.
            e.Item = new ListViewItem("");
            return;
        }

        var post = view[index];
        int signature = Signature(post);
        int slot = index - _cacheStart;
        if ((uint)slot < (uint)_cache.Length)
        {
            var cached = _cache[slot];
            if (cached is null || _cacheSignatures[slot] != signature)
            {
                cached = CreateItem(post);
                _cache[slot] = cached;
                _cacheSignatures[slot] = signature;
            }
            e.Item = cached;
            return;
        }

        if (index == _lastRowIndex && _lastRowItem is not null && _lastRowSignature == signature)
        {
            e.Item = _lastRowItem;
            return;
        }
        var item = CreateItem(post);
        if (index == view.Length - 1)
        {
            _lastRowIndex = index;
            _lastRowItem = item;
            _lastRowSignature = signature;
        }
        e.Item = item;
    }

    private void ClearCache()
    {
        if (_cache.Length > 0)
        {
            _cache = [];
            _cacheSignatures = [];
        }
        _cacheStart = 0;
        _lastRowItem = null;
        _lastRowIndex = -1;
    }

    private static int Signature(PostItem post) => HashCode.Combine((int)post.Flags, post.PresentParts, post.TotalBytes);

    private ListViewItem CreateItem(PostItem post)
    {
        var now = DateTime.UtcNow;
        string parts = post.IsBinary
            ? (post.TotalParts > 0 ? $"{post.PresentParts}/{post.TotalParts}" : post.PresentParts.ToString(System.Globalization.CultureInfo.InvariantCulture))
            : (post.Lines > 0 ? post.Lines.ToString(System.Globalization.CultureInfo.InvariantCulture) : "");
        var item = new ListViewItem(
        [
            post.Subject ?? "",
            parts,
            Fmt.Bytes(post.TotalBytes),
            post.From ?? "",
            Fmt.Date(post.DateUtc),
            Fmt.Age(post.DateUtc, now),
        ]);
        if (!post.IsRead) item.Font = BoldFont;
        var fore = GetForeColor(post);
        if (!fore.IsEmpty) item.ForeColor = fore;
        if (post.HasFlag(PostFlags.Highlighted))
        {
            item.BackColor = _highlight?.GetBackColor(post, now) ?? StateColors.HighlightBack;
        }
        return item;
    }

    private Color GetForeColor(PostItem post)
    {
        var flags = post.Flags;
        if ((flags & PostFlags.Deleted) != 0) return DeletedFore;
        if ((flags & PostFlags.Failed) != 0) return StateColors.Failed;
        if ((flags & PostFlags.Downloaded) != 0) return StateColors.Downloaded;
        if ((flags & PostFlags.Queued) != 0) return StateColors.Queued;
        if (post.IsBinary && !post.IsComplete) return StateColors.Incomplete;
        if (!post.IsBinary && _colorTextPosts) return StateColors.TextPostFore;
        return Color.Empty;
    }

    private static long CurrentMinute() => DateTime.UtcNow.Ticks / TimeSpan.TicksPerMinute;

    // ---- Keyboard / menu ------------------------------------------------------------------------------------------

    protected override void OnKeyDown(KeyEventArgs e)
    {
        var keys = ImeKeys.Resolve(this, e);
        if (KeyCommandHandler?.Invoke(keys) == true)
        {
            e.Handled = true;
            e.SuppressKeyPress = true;
            return;
        }
        base.OnKeyDown(e);
        if (!e.Handled && _restore is { } restore) PrepareRestoreForKey(restore, keys);
    }

    protected override void WndProc(ref Message m)
    {
        // While the control changes the selection row by row itself (rebuild, select sets), WinForms would build a
        // ListViewItem (RetrieveVirtualItem) for every changed row: for the reflected LVN_ITEMCHANGED (plus the last row),
        // only to raise selection events this control ignores meanwhile, and for the native control's indent query that
        // comes with each change. Both are answered here instead; the native control keeps the selection either way.
        if (_quietSelection && m.Msg == NativeMethods.WM_REFLECT_NOTIFY && m.LParam != IntPtr.Zero)
        {
            int code = Marshal.ReadInt32(m.LParam, 2 * IntPtr.Size);
            if (code == NativeMethods.LVN_ITEMCHANGED)
            {
                m.Result = IntPtr.Zero;
                return;
            }
            if (code == NativeMethods.LVN_GETDISPINFOW
                && Marshal.ReadInt32(m.LParam, DispInfoMaskOffset) == NativeMethods.LVIF_INDENT
                && (Marshal.ReadInt32(m.LParam, DispInfoStateMaskOffset) & NativeMethods.LVIS_STATEIMAGEMASK) == 0)
            {
                Marshal.WriteInt32(m.LParam, DispInfoIndentOffset, 0); // rows are never indented
                m.Result = IntPtr.Zero;
                return;
            }
        }

        // The user changed the selection while a big one is still being put back: keep the change (see SelectionRestore).
        if (_restore is { } restore && !_restoring && m.Msg == NativeMethods.WM_REFLECT_NOTIFY && m.LParam != IntPtr.Zero)
        {
            int code = Marshal.ReadInt32(m.LParam, 2 * IntPtr.Size);
            if (code is NativeMethods.LVN_ITEMCHANGED or NativeMethods.LVN_ODSTATECHANGED)
            {
                TrackUserSelectionChange(restore, code, m.LParam);
            }
            else if (code == NativeMethods.LVN_BEGINDRAG)
            {
                _dragStarted = true;
            }
        }

        // The menu key / Shift+F10 opens the context menu at the focused row instead of the window corner.
        if (m.Msg == NativeMethods.WM_CONTEXTMENU && IsKeyboardInvoked(m.LParam) && ContextMenuStrip is { } menu)
        {
            var location = new Point(LogicalToDeviceUnits(8), LogicalToDeviceUnits(8));
            int focused = FocusedIndex;
            if ((uint)focused < (uint)_view.Length)
            {
                EnsureVisible(focused);
                var rect = GetItemRect(focused);
                location = new Point(rect.Left + LogicalToDeviceUnits(16), rect.Bottom);
            }
            menu.Show(this, location);
            return;
        }

        bool press = m.Msg is NativeMethods.WM_LBUTTONDOWN or NativeMethods.WM_LBUTTONDBLCLK
            or NativeMethods.WM_RBUTTONDOWN or NativeMethods.WM_RBUTTONDBLCLK;
        SelectionRestore? clickedSelected = null;
        if (press && _restore is { } running)
        {
            bool left = m.Msg is NativeMethods.WM_LBUTTONDOWN or NativeMethods.WM_LBUTTONDBLCLK;
            clickedSelected = PrepareRestoreForClick(running, left, m.WParam, m.LParam);
        }
        bool wasDown = _buttonDown;
        _buttonDown = wasDown || press;
        try
        {
            base.WndProc(ref m);
        }
        finally
        {
            _buttonDown = wasDown;
        }
        // The control waited for the button (or a drag) inside the call. A click left only the row clicked selected; the
        // control says nothing when that was already the only row it held selected.
        if (clickedSelected is not null && !_dragStarted && ReferenceEquals(_restore, clickedSelected))
        {
            StopRestore();
            RestartSelectionTimer();
        }
        if (press && !_buttonDown && _heldView is { } held) ApplyView(held);

        // Rows that came on screen show their wanted state at once, not when the background restore gets to them.
        if (_restore is not null && m.Msg is NativeMethods.WM_VSCROLL or NativeMethods.WM_MOUSEWHEEL or NativeMethods.WM_KEYDOWN
                or NativeMethods.WM_SIZE)
        {
            RestoreVisibleRows();
        }
    }

    // ---- Native helpers -------------------------------------------------------------------------------------------

    private static bool IsKeyboardInvoked(IntPtr lParam)
    {
        long packed = lParam.ToInt64();
        return packed == -1 || (packed & 0xFFFFFFFF) == 0xFFFFFFFF;
    }

    private int GetNextItem(int start, int flags) =>
        (int)NativeMethods.SendMessage(Handle, NativeMethods.LVM_GETNEXTITEM, start, flags);

    private bool IsSelected(int index) =>
        ((long)NativeMethods.SendMessage(Handle, NativeMethods.LVM_GETITEMSTATE, index, (IntPtr)NativeMethods.LVIS_SELECTED)
         & NativeMethods.LVIS_SELECTED) != 0;

    private void SetItemState(int index, uint state, uint mask)
    {
        var item = new NativeMethods.LVITEM { mask = NativeMethods.LVIF_STATE, state = state, stateMask = mask };
        NativeMethods.SendMessage(Handle, NativeMethods.LVM_SETITEMSTATE, index, ref item);
    }

    private void SetSelectionMark(int index) =>
        NativeMethods.SendMessage(Handle, NativeMethods.LVM_SETSELECTIONMARK, IntPtr.Zero, index);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _restore = null;
            _restoreTimer.Dispose();
            _selectionTimer.Dispose();
            CancelBuild();
        }
        base.Dispose(disposing);
        if (disposing)
        {
            _boldFont?.Dispose();
            _boldFont = null;
        }
    }

    private sealed record ColumnDef(string Key, string Header, int Width, HorizontalAlignment Align);
}
