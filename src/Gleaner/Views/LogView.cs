using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using Gleaner.Core.Common;
using Gleaner.Dialogs;
using Gleaner.Util;

namespace Gleaner.Views;

/// <summary>
/// The application log: recent entries (time, level, source, message) colored by level, a level filter, Clear, Copy
/// and auto-scroll. Entries arrive on any thread through <see cref="AppLog.EntryAdded"/>; they are queued and shown by
/// a UI timer in batches, in a virtual list that keeps the newest <see cref="MaxEntries"/> entries.
/// </summary>
public sealed class LogView : UserControl
{
    private const int MaxEntries = 5000;
    private const int MaxPending = 20_000;
    private const int FlushIntervalMs = 250;
    private const int MessageColumn = 3;

    private static readonly Color WarningColor = Color.FromArgb(176, 96, 0);
    private static readonly LogLevel[] FilterLevels = [LogLevel.Debug, LogLevel.Info, LogLevel.Warning, LogLevel.Error];
    private static readonly string[] FilterNames = ["All levels", "Info and above", "Warnings and errors", "Errors only"];

    private readonly AppLog _log;
    private readonly ConcurrentQueue<LogEntry> _incoming = new();
    private readonly List<LogEntry> _all = new();
    private readonly ListView _list;
    private readonly ToolStrip _toolStrip;
    private readonly ToolStripComboBox _level;
    private readonly ToolStripButton _autoScroll;
    private readonly ToolStripLabel _count;
    private readonly System.Windows.Forms.Timer _timer;
    private List<LogEntry> _visible;
    private HashSet<LogEntry>? _initialTail;
    private int _pending;
    private int _flushes;
    private bool _followTail = true;

    public LogView(AppLog log)
    {
        ArgumentNullException.ThrowIfNull(log);
        _log = log;
        _visible = _all;

        SuspendLayout();
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);
        Dock = DockStyle.Fill;

        _level = new ToolStripComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            AutoSize = false,
            ToolTipText = "Show entries of this level and above",
        };
        _level.Items.AddRange(FilterNames);
        _level.SelectedIndex = 0;
        _level.SelectedIndexChanged += (_, _) => ApplyFilter();
        var clear = new ToolStripButton("Clear") { DisplayStyle = ToolStripItemDisplayStyle.Text, ToolTipText = "Clear the list" };
        clear.Click += (_, _) => ClearEntries();
        var copy = new ToolStripButton("Copy") { DisplayStyle = ToolStripItemDisplayStyle.Text, ToolTipText = "Copy the selected entries (all shown entries when none is selected)" };
        copy.Click += (_, _) => CopyEntries();
        _autoScroll = new ToolStripButton("Auto-scroll")
        {
            DisplayStyle = ToolStripItemDisplayStyle.Text,
            CheckOnClick = true,
            Checked = true,
            ToolTipText = "Keep the newest entry in view",
        };
        _autoScroll.CheckedChanged += (_, _) =>
        {
            if (_autoScroll.Checked) ScrollToEnd();
        };
        _count = new ToolStripLabel { Alignment = ToolStripItemAlignment.Right };
        _toolStrip = new ToolStrip
        {
            GripStyle = ToolStripGripStyle.Hidden,
            Dock = DockStyle.Top,
            TabStop = false,
        };
        _toolStrip.Items.AddRange(new ToolStripItem[]
        {
            new ToolStripLabel("Show:"), _level, new ToolStripSeparator(), clear, copy, new ToolStripSeparator(), _autoScroll, _count,
        });

        _list = ListViewHelpers.CreateDetailsList(multiSelect: true, virtualMode: true);
        ListViewHelpers.AddColumn(_list, "Time", 95);
        ListViewHelpers.AddColumn(_list, "Level", 65);
        ListViewHelpers.AddColumn(_list, "Source", 110);
        ListViewHelpers.AddColumn(_list, "Message", 500);
        ListViewHelpers.FillColumn(_list, MessageColumn, 200);
        _list.RetrieveVirtualItem += OnRetrieveItem;
        // A list that gets smaller keeps its top row, which would push the newest entries out of view.
        _list.ClientSizeChanged += (_, _) =>
        {
            if (_autoScroll.Checked && _followTail) ScrollToEnd();
        };

        Controls.Add(_list);
        Controls.Add(_toolStrip);

        _timer = new System.Windows.Forms.Timer { Interval = FlushIntervalMs };
        _timer.Tick += (_, _) =>
        {
            NoteTailPosition();
            Flush();
        };

        // Subscribe before taking the snapshot so nothing is lost; entries in both are shown once (see Flush).
        _log.EntryAdded += OnEntryAdded;
        IReadOnlyList<LogEntry> recent = _log.GetRecent();
        int start = Math.Max(0, recent.Count - MaxEntries);
        for (int i = start; i < recent.Count; i++) _all.Add(recent[i]);
        _initialTail = new HashSet<LogEntry>(recent.Skip(Math.Max(start, recent.Count - 256)), ReferenceEqualityComparer.Instance);
        _list.VirtualListSize = _visible.Count;
        UpdateCount();

        ResumeLayout(false);
        PerformLayout();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        SizeLevelBox();
        _timer.Start();
        ScrollToEnd();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        // The tool strip font follows the new DPI during this change: measure afterwards.
        if (IsHandleCreated) BeginInvoke(SizeLevelBox);
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        _timer.Stop();
        base.OnHandleDestroyed(e);
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible && IsHandleCreated)
        {
            Flush();
            // Back at the newest entry unless the user was reading older ones when the view was hidden.
            if (_autoScroll.Checked && _followTail) ScrollToEnd();
        }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        // Before the main window's menu shortcuts (Ctrl+C there copies subjects).
        if (_list.Focused)
        {
            switch (ImeKeyHelper.Resolve(_list, keyData))
            {
                case Keys.Control | Keys.C:
                case Keys.Control | Keys.Insert:
                    CopyEntries();
                    return true;
                case Keys.Control | Keys.A:
                    SelectAll();
                    return true;
            }
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _log.EntryAdded -= OnEntryAdded;
            _timer.Dispose();
        }
        base.Dispose(disposing);
    }

    /// <summary>Any thread: queue the entry; the UI timer shows it. Bounded, so a flood cannot exhaust memory.</summary>
    private void OnEntryAdded(LogEntry entry)
    {
        _incoming.Enqueue(entry);
        if (Interlocked.Increment(ref _pending) > MaxPending && _incoming.TryDequeue(out _))
        {
            Interlocked.Decrement(ref _pending);
        }
    }

    private void Flush()
    {
        if (IsDisposed) return;
        // The snapshot taken at start-up may overlap the first queued entries; after a few seconds it cannot any more.
        if (_initialTail is not null && ++_flushes > 20) _initialTail = null;
        if (_incoming.IsEmpty) return;

        LogLevel minimum = CurrentMinimum();
        bool filtered = !ReferenceEquals(_visible, _all);
        int added = 0;
        while (_incoming.TryDequeue(out LogEntry? entry))
        {
            Interlocked.Decrement(ref _pending);
            if (_initialTail is not null && _initialTail.Contains(entry)) continue;
            _all.Add(entry);
            if (filtered && entry.Level >= minimum) _visible.Add(entry);
            added++;
        }
        if (added == 0) return;

        bool follow = _autoScroll.Checked && _followTail;
        int drop = _all.Count - MaxEntries;
        if (drop <= 0)
        {
            SyncList();
            if (follow) ScrollToEnd();
            return;
        }

        // Dropping the oldest entries shifts every row up: keep the selection, the focus and (unless the view follows
        // the newest entry) the scroll position on their entries.
        int shift = filtered ? CountShown(_all, drop, minimum) : drop;
        int[] selected = shift > 0 ? ListViewHelpers.SelectedIndices(_list) : [];
        int focused = shift > 0 ? FocusedIndex() : -1;
        int top = shift > 0 && !follow ? TopIndex() : -1;
        _all.RemoveRange(0, drop);
        if (filtered) _visible.RemoveRange(0, shift);

        _list.BeginUpdate();
        try
        {
            SyncList();
            if (shift > 0 && _list.IsHandleCreated)
            {
                if (selected.Length > 0) _list.SelectedIndices.Clear();
                foreach (int index in selected)
                {
                    if (index >= shift && index - shift < _visible.Count) _list.SelectedIndices.Add(index - shift);
                }
                if (focused >= shift && focused - shift < _visible.Count) _list.Items[focused - shift].Focused = true;
            }
            if (follow) ScrollToEnd();
            else if (top >= 0) ScrollToTop(Math.Max(0, top - shift));
        }
        finally
        {
            _list.EndUpdate();
        }
    }

    private static int CountShown(List<LogEntry> entries, int count, LogLevel minimum)
    {
        int shown = 0;
        for (int i = 0; i < count; i++)
        {
            if (entries[i].Level >= minimum) shown++;
        }
        return shown;
    }

    private int TopIndex() =>
        _list.IsHandleCreated && _list.VirtualListSize > 0 && _list.TopItem is { } top ? top.Index : -1;

    private int FocusedIndex() =>
        _list.IsHandleCreated && _list.FocusedItem is { } item ? item.Index : -1;

    /// <summary>Scrolls so that row <paramref name="index"/> is the first one shown (as far as the list can scroll).</summary>
    private void ScrollToTop(int index)
    {
        int count = _visible.Count;
        if (!_list.IsHandleCreated || count == 0) return;
        // EnsureVisible scrolls as little as possible: coming from the end, the row ends up at the top.
        _list.EnsureVisible(count - 1);
        _list.EnsureVisible(Math.Min(index, count - 1));
    }

    /// <summary>
    /// Remembers whether the newest entry is in view, i.e. whether the user follows the log or reads older entries.
    /// A hidden or squeezed list (e.g. in a minimized window) cannot tell, so the last answer is kept.
    /// </summary>
    private void NoteTailPosition()
    {
        if (_list.IsHandleCreated && _list.Visible && _list.ClientSize.Height >= _list.LogicalToDeviceUnits(48))
        {
            _followTail = ListViewHelpers.IsLastRowVisible(_list);
        }
    }

    /// <summary>Makes the level box wide enough for its longest choice at the current DPI and font.</summary>
    private void SizeLevelBox()
    {
        if (IsDisposed) return;
        Font font = _level.Font;
        int text = FilterNames.Max(name => TextRenderer.MeasureText(name, font).Width);
        _level.Width = text + SystemInformation.GetVerticalScrollBarWidthForDpi(DeviceDpi) + LogicalToDeviceUnits(12);
    }

    private LogLevel CurrentMinimum() =>
        _level.SelectedIndex >= 0 && _level.SelectedIndex < FilterLevels.Length ? FilterLevels[_level.SelectedIndex] : LogLevel.Debug;

    private void ApplyFilter()
    {
        LogLevel minimum = CurrentMinimum();
        _visible = minimum == LogLevel.Debug ? _all : _all.Where(e => e.Level >= minimum).ToList();
        if (_list.IsHandleCreated) _list.SelectedIndices.Clear();
        SyncList();
        ScrollToEnd();
    }

    private void SyncList()
    {
        if (_list.VirtualListSize != _visible.Count) _list.VirtualListSize = _visible.Count;
        _list.Invalidate();
        UpdateCount();
    }

    private void UpdateCount()
    {
        string text = ReferenceEquals(_visible, _all)
            ? UiUtil.Count(_all.Count, "entry", "entries")
            : $"{UiUtil.N(_visible.Count)} of {UiUtil.Count(_all.Count, "entry", "entries")}";
        if (_count.Text != text) _count.Text = text;
    }

    private void ScrollToEnd()
    {
        if (_list.IsHandleCreated && _visible.Count > 0) _list.EnsureVisible(_visible.Count - 1);
        _followTail = true;
    }

    private void ClearEntries()
    {
        _all.Clear();
        _visible = ReferenceEquals(_visible, _all) ? _all : new List<LogEntry>();
        _initialTail = null;
        _followTail = true;
        if (_list.IsHandleCreated) _list.SelectedIndices.Clear();
        SyncList();
    }

    private List<LogEntry> SelectedEntries()
    {
        int[] indices = ListViewHelpers.SelectedIndices(_list);
        var entries = new List<LogEntry>(indices.Length);
        foreach (int i in indices)
        {
            if (i < _visible.Count) entries.Add(_visible[i]);
        }
        return entries;
    }

    private void SelectAll()
    {
        if (!_list.IsHandleCreated) return;
        _list.BeginUpdate();
        try
        {
            for (int i = 0; i < _visible.Count; i++) _list.SelectedIndices.Add(i);
        }
        finally
        {
            _list.EndUpdate();
        }
    }

    private void CopyEntries()
    {
        List<LogEntry> entries = SelectedEntries();
        IEnumerable<LogEntry> source = entries.Count > 0 ? entries : _visible;
        string text = string.Join(Environment.NewLine, source.Select(e => e.ToString()));
        if (text.Length == 0) return;
        try
        {
            Clipboard.SetText(text);
        }
        catch (ExternalException ex)
        {
            UiUtil.ShowError(Prompts.OwnerOf(this), "Copy", ex);
        }
    }

    private void OnRetrieveItem(object? sender, RetrieveVirtualItemEventArgs e)
    {
        int i = e.ItemIndex;
        if (i < 0 || i >= _visible.Count)
        {
            e.Item = new ListViewItem(["", "", "", ""]);
            return;
        }
        LogEntry entry = _visible[i];
        e.Item = new ListViewItem(
        [
            entry.Time.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture),
            LevelText(entry.Level),
            entry.Source,
            entry.Message.ReplaceLineEndings(" "),
        ])
        {
            ForeColor = LevelColor(entry.Level),
            ToolTipText = entry.Message.Length > 120 || entry.Message.Contains('\n') ? entry.Message : "",
        };
    }

    private static string LevelText(LogLevel level) => level switch
    {
        LogLevel.Debug => "Debug",
        LogLevel.Info => "Info",
        LogLevel.Warning => "Warning",
        LogLevel.Error => "Error",
        _ => level.ToString(),
    };

    private static Color LevelColor(LogLevel level) => level switch
    {
        LogLevel.Debug => SystemColors.GrayText,
        LogLevel.Warning => WarningColor,
        LogLevel.Error => StateColors.Failed,
        _ => SystemColors.WindowText,
    };
}
