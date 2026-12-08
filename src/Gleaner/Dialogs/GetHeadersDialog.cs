using System.ComponentModel;
using Gleaner.Core.Common;
using Gleaner.Core.Model;
using Gleaner.Core.Services;
using Gleaner.Util;

namespace Gleaner.Dialogs;

/// <summary>
/// Asks which headers to fetch for a group: new ones, all, or the newest N. Shows the server's article range, the cached
/// posts and (with a probe) how many articles are new or not cached. When a huge number of new articles is waiting,
/// "Last N" is preselected so the first visit of a big binary group never starts a multi-million header download.
/// </summary>
public sealed class GetHeadersDialog : Form
{
    private const int MaxCount = 100_000_000;

    private readonly RadioButton _new;
    private readonly RadioButton _all;
    private readonly RadioButton _last;
    private readonly NumericUpDown _count;
    private readonly long _uncached;
    private readonly long _largeThreshold;

    public GetHeadersDialog(GroupData group, AppSettings settings, GroupProbe? probe)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(settings);

        long low, high, serverCount;
        bool nothingCached;
        long cachedArticles;
        DateTime? lastChecked;
        lock (group.SyncRoot)
        {
            var state = group.State;
            low = state.ServerLow;
            high = state.ServerHigh;
            serverCount = state.ServerCount;
            lastChecked = state.LastCheckedUtc;
            nothingCached = state.Fetched.IsEmpty;
            cachedArticles = high >= low && high > 0 ? state.Fetched.CountInRange(low, high) : state.Fetched.Count;
        }
        if (probe is not null)
        {
            low = probe.ServerLow;
            high = probe.ServerHigh;
            serverCount = probe.ServerCount;
        }
        int posts = group.Count;
        long range = high >= low && high > 0 ? high - low + 1 : 0;
        _uncached = probe?.Uncached ?? Math.Max(0, range - cachedArticles);
        _largeThreshold = LargeFetchThreshold(settings);
        bool large = probe is not null && probe.NewSinceCached > _largeThreshold;

        SuspendLayout();
        DialogLayout.Init(this, $"Get Headers - {group.Name}", sizable: false);

        var table = DialogLayout.Table(1);
        table.Dock = DockStyle.Fill;
        DialogLayout.AddColumns(table, DialogLayout.FillColumn());

        var info = DialogLayout.Table(2);
        info.Margin = new Padding(0, 0, 0, 8);
        DialogLayout.AddColumns(info, DialogLayout.AutoColumn(), DialogLayout.AutoColumn());
        AddInfo(info, "Group:", $"{group.Name} on {group.Server.DisplayName}");
        AddInfo(info, "Server:", range > 0
            ? $"articles {UiUtil.N(low)} - {UiUtil.N(high)} ({UiUtil.N(serverCount > 0 ? serverCount : range)} available)"
            : "not checked yet");
        AddInfo(info, "Cached:", $"{UiUtil.Count(posts, "post")} ({UiUtil.Count(cachedArticles, "article")})");
        if (probe is not null)
        {
            AddInfo(info, "New:", $"{UiUtil.Count(probe.NewSinceCached, "article")} newer than the cached ones");
            AddInfo(info, "Not cached:", UiUtil.Count(probe.Uncached, "article"));
        }
        else if (lastChecked is { } checkedUtc)
        {
            AddInfo(info, "Checked:", Fmt.Date(DateTime.SpecifyKind(checkedUtc, DateTimeKind.Utc)));
        }
        DialogLayout.Place(table, info, 0, DialogLayout.AddRow(table));

        // The three radio buttons must share one parent to form a group.
        var choices = DialogLayout.Table(2);
        DialogLayout.AddColumns(choices, DialogLayout.AutoColumn(), DialogLayout.AutoColumn());
        _new = Radio("&New headers");
        _all = Radio("&All headers");
        _last = Radio("&Last");
        // The number belongs to "Last" only: while another choice is checked the box is disabled, so tabbing through the
        // dialog never passes through it (and never changes the choice).
        _count = DialogLayout.Number(1, MaxCount, settings.DefaultHeaderCount, width: 110);
        _count.Enabled = false;
        _last.CheckedChanged += (_, _) => _count.Enabled = _last.Checked;

        int row = DialogLayout.AddRow(choices);
        DialogLayout.Place(choices, _new, 0, row);
        DialogLayout.Place(choices, DialogLayout.Hint(nothingCached
            ? $"first time: the newest {UiUtil.N(Math.Max(1000, settings.DefaultHeaderCount))}"
            : "articles newer than the newest cached one"), 1, row);
        row = DialogLayout.AddRow(choices);
        DialogLayout.Place(choices, _all, 0, row);
        DialogLayout.Place(choices, DialogLayout.Hint(_uncached > 0
            ? $"every article not cached yet (about {UiUtil.N(_uncached)})"
            : "every article not cached yet"), 1, row);
        row = DialogLayout.AddRow(choices);
        DialogLayout.Place(choices, _last, 0, row);
        DialogLayout.Place(choices, DialogLayout.Flow(_count, DialogLayout.Hint("newest headers (fills gaps among them)")), 1, row);
        DialogLayout.Place(table, choices, 0, DialogLayout.AddRow(table));

        if (large)
        {
            var note = DialogLayout.Paragraph(
                $"The server has {UiUtil.N(probe!.NewSinceCached)} new articles. Fetching all of them takes a while and "
                + "uses a lot of memory; \"Last\" fetches only the newest ones.", maxWidth: 420);
            note.ForeColor = Color.FromArgb(160, 80, 0);
            note.Margin = new Padding(3, 8, 3, 3);
            DialogLayout.Place(table, note, 0, DialogLayout.AddRow(table));
        }

        var ok = DialogLayout.Button("OK", OnOkClick);
        var cancel = DialogLayout.Button("Cancel");
        cancel.DialogResult = DialogResult.Cancel;
        DialogLayout.Place(table, DialogLayout.ButtonBar([], ok, cancel), 0, DialogLayout.AddRow(table));

        Controls.Add(table);
        AcceptButton = ok;
        CancelButton = cancel;
        ResumeLayout(false);
        PerformLayout();

        (large ? _last : _new).Checked = true;
        Mode = large ? HeaderFetchMode.Last : HeaderFetchMode.New;
        Count = (long)_count.Value;
    }

    /// <summary>The title of the question <see cref="FetchAllQuestion"/>.</summary>
    public const string FetchAllTitle = "Get All Headers";

    /// <summary>
    /// "All" asks first above this many headers: HeaderPromptThreshold, or with "always ask" (threshold 0, the dialog
    /// appears for every fetch) more than a default fetch.
    /// </summary>
    public static long LargeFetchThreshold(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return settings.HeaderPromptThreshold > 0 ? settings.HeaderPromptThreshold : Math.Max(1000, settings.DefaultHeaderCount);
    }

    /// <summary>About how many headers "All" fetches: the probe's count, else the stored server range minus the cached articles.</summary>
    public static long EstimateUncached(GroupData group, GroupProbe? probe)
    {
        ArgumentNullException.ThrowIfNull(group);
        if (probe is not null) return probe.Uncached;
        lock (group.SyncRoot)
        {
            var state = group.State;
            long low = state.ServerLow, high = state.ServerHigh;
            bool known = high >= low && high > 0;
            long range = known ? high - low + 1 : 0;
            long cached = known ? state.Fetched.CountInRange(low, high) : state.Fetched.Count;
            return Math.Max(0, range - cached);
        }
    }

    /// <summary>The confirmation asked before fetching all of a large number of headers (dialog and Get All).</summary>
    public static string FetchAllQuestion(long uncached) =>
        $"Fetch all of about {UiUtil.N(uncached)} headers?\r\n\r\nThis takes a long time and uses a lot of memory.";

    /// <summary>The chosen fetch mode (valid after OK).</summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public HeaderFetchMode Mode { get; private set; }

    /// <summary>Number of newest articles for <see cref="HeaderFetchMode.Last"/> (the number box; ignored by the other modes).</summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public long Count { get; private set; }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (_last.Checked) _count.Select(0, _count.Text.Length);
        (_last.Checked ? (Control)_count : _new.Checked ? _new : _all).Focus();
    }

    private static RadioButton Radio(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Anchor = AnchorStyles.Left,
        UseMnemonic = true,
    };

    private static void AddInfo(TableLayoutPanel table, string label, string value)
    {
        int row = DialogLayout.AddRow(table);
        var caption = DialogLayout.FieldLabel(label);
        caption.UseMnemonic = false;
        caption.Margin = new Padding(3, 1, 3, 1);
        var text = DialogLayout.Paragraph(value, maxWidth: 420);
        text.Margin = new Padding(3, 1, 3, 1);
        DialogLayout.Place(table, caption, 0, row);
        DialogLayout.Place(table, text, 1, row);
    }

    private void OnOkClick(object? sender, EventArgs e)
    {
        // Reading Value commits digits still being typed (Enter presses OK without leaving the box).
        long count = (long)_count.Value;
        var mode = _last.Checked ? HeaderFetchMode.Last : _all.Checked ? HeaderFetchMode.All : HeaderFetchMode.New;
        if (mode == HeaderFetchMode.All && _uncached > _largeThreshold
            && !UiUtil.Confirm(this, FetchAllQuestion(_uncached), FetchAllTitle))
        {
            return;
        }
        Mode = mode;
        Count = count;
        DialogResult = DialogResult.OK;
    }
}
