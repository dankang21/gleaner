using System.ComponentModel;
using Gleaner.Controls;
using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Core.Services;
using Gleaner.Util;
using Gleaner.Views;

namespace Gleaner.Shell;

/// <summary>
/// The main window (docs/UI.md): group tree | article list over the bottom tabs (Article / Downloads / Log), menu,
/// toolbar with the quick filter, status bar. Partial files: Commands (command table, menus, keys), Groups (group and
/// server operations), Articles (list and viewer actions, NZB, downloads), Lifetime (layout, status, tray, closing).
/// </summary>
internal sealed partial class MainForm : Form
{
    private const string FilterCue = "Filter: words -exclude \"phrase\" /regex/";
    private static readonly Color FilterErrorBack = Color.FromArgb(255, 221, 221);

    private readonly AppSession _session;
    private readonly StartupOptions _options;
    private readonly CommandTable _commands = new();
    private readonly ActivityTracker _activities = new();
    private readonly CancellationTokenSource _lifetimeCts = new();
    private bool _disposeStarted;
    private readonly System.Windows.Forms.Timer _uiTimer;
    private readonly System.Windows.Forms.Timer _filterTimer;
    private readonly System.Windows.Forms.Timer _balloonTimer;

    private readonly MenuStrip _menu;
    private readonly ToolStrip _toolStrip;
    private readonly ToolStripTextBox _filterBox;
    private readonly ToolStripButton _pauseButton;
    private readonly StatusStrip _statusStrip;
    private readonly ToolStripStatusLabel _statusText;
    private readonly ToolStripProgressBar _statusProgress;
    private readonly ToolStripStatusLabel _postsLabel;
    private readonly ToolStripStatusLabel _speedLabel;
    private readonly ToolStripStatusLabel _queueLabel;
    private readonly ToolStripStatusLabel _connectionsLabel;
    private readonly ToolStripStatusLabel _pausedLabel;
    private readonly SplitContainer _mainSplit;
    private readonly SplitContainer _rightSplit;
    private readonly GroupTree _tree;
    private readonly ArticleList _list;
    private readonly ArticleViewer _viewer;
    private readonly TabControl _tabs;
    private readonly DownloadQueueView _queueView;
    private readonly LogView _logView;
    private readonly ContextMenuStrip _listMenu;
    private readonly ContextMenuStrip _serverMenu;
    private readonly ContextMenuStrip _groupMenu;
    private readonly ContextMenuStrip _trayMenu;
    private readonly ToolStripMenuItem _trayPauseItem;
    private readonly NotifyIcon _trayIcon;
    private readonly Icon _formIcon;
    private readonly Icon _trayIconImage;

    private Font? _listFont;
    private Font? _bodyFont;
    private bool _suppressPrompts;
    private bool _listMaximized;
    private string _statusMessage = "";
    private bool _statusIsError;
    private long _statusSince;

    /// <summary>The download job whose end the status message reports, or null.</summary>
    private Guid? _statusJob;

    /// <summary>Set when the download queue changed (DownloadManager.QueueChanged, any thread).</summary>
    private int _queueChanged;
    private string _appliedFilterText = "";
    private IReadOnlyList<DownloadJob> _lastQueuedJobs = [];

    public MainForm(AppSession session, StartupOptions options)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(options);
        _session = session;
        _options = options;

        _uiTimer = new System.Windows.Forms.Timer { Interval = 500 };
        _uiTimer.Tick += OnUiTimerTick;
        _filterTimer = new System.Windows.Forms.Timer { Interval = 250 };
        _filterTimer.Tick += (_, _) => ApplyFilterNow();
        _balloonTimer = new System.Windows.Forms.Timer { Interval = 10_000 };
        _balloonTimer.Tick += OnBalloonTimerTick;

        SuspendLayout();
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = UiUtil.AppName;
        StartPosition = FormStartPosition.Manual;
        Size = new Size(1280, 820);
        MinimumSize = new Size(720, 480);
        AllowDrop = true;
        _formIcon = AppIcon.Create(32);
        Icon = _formIcon;

        _tree = new GroupTree { Dock = DockStyle.Fill };
        _list = new ArticleList { Dock = DockStyle.Fill };
        _viewer = new ArticleViewer { Dock = DockStyle.Fill };
        _queueView = new DownloadQueueView(session) { Dock = DockStyle.Fill };
        _logView = new LogView(session.Log) { Dock = DockStyle.Fill };

        DefineCommands();

        _tree.KeyCommandHandler = keys => HandleContextKey(CommandContext.Tree, keys);
        _list.KeyCommandHandler = keys => HandleContextKey(CommandContext.List, keys);
        _viewer.KeyCommandHandler = keys => HandleContextKey(CommandContext.Viewer, keys);

        // ---- Menu and toolbar ----
        _menu = BuildMainMenu();
        MainMenuStrip = _menu;

        _filterBox = new ToolStripTextBox
        {
            AutoSize = false,
            Width = 260,
            BorderStyle = BorderStyle.FixedSingle,
            ToolTipText = FilterCue,
        };
        _filterBox.TextChanged += (_, _) => RestartFilterTimer();
        _filterBox.TextBox.HandleCreated += (_, _) => SetFilterCueBanner();
        _pauseButton = CommandButton("Pause", "downloads.togglePause");
        _toolStrip = new ToolStrip
        {
            Dock = DockStyle.Top,
            GripStyle = ToolStripGripStyle.Hidden,
            CanOverflow = true,
            ShowItemToolTips = true,
            Padding = new Padding(4, 1, 4, 1),
        };
        _toolStrip.Items.AddRange(
        [
            CommandButton("Get New", "group.getNew"),
            CommandButton("Get All", "group.getAll"),
            CommandButton("Download", "article.download"),
            CommandButton("Import NZB", "file.importNzb"),
            _pauseButton,
            new ToolStripSeparator(),
            new ToolStripLabel("Filter:"),
            _filterBox,
            CommandButton("Show Read", "view.showRead"),
            CommandButton("Show Incomplete", "view.showIncomplete"),
            CommandButton("Binaries Only", "view.binariesOnly"),
        ]);

        // ---- Status bar ----
        _statusText = new ToolStripStatusLabel { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
        _statusProgress = new ToolStripProgressBar { Visible = false, Maximum = 1000, Size = new Size(160, 16) };
        _postsLabel = StatusField();
        _speedLabel = StatusField();
        _queueLabel = StatusField();
        _connectionsLabel = StatusField();
        _pausedLabel = StatusField();
        _pausedLabel.ForeColor = StateColors.Failed;
        _pausedLabel.Visible = false;
        _statusStrip = new StatusStrip { Dock = DockStyle.Bottom, ShowItemToolTips = true };
        _statusStrip.Items.AddRange([_statusText, _statusProgress, _postsLabel, _speedLabel, _queueLabel, _connectionsLabel, _pausedLabel]);

        // ---- Panes ----
        _tabs = new TabControl { Dock = DockStyle.Fill };
        var articlePage = new TabPage("Article");
        articlePage.Controls.Add(_viewer);
        var downloadsPage = new TabPage("Downloads");
        downloadsPage.Controls.Add(_queueView);
        var logPage = new TabPage("Log");
        logPage.Controls.Add(_logView);
        _tabs.TabPages.AddRange([articlePage, downloadsPage, logPage]);

        _rightSplit = new SplitContainer
        {
            Size = new Size(1000, 700),
            Dock = DockStyle.Fill,
            Orientation = Orientation.Horizontal,
            FixedPanel = FixedPanel.None,
            TabStop = false,
        };
        _rightSplit.Panel1MinSize = 60;
        _rightSplit.Panel2MinSize = 60;
        _rightSplit.Panel1.Controls.Add(_list);
        _rightSplit.Panel2.Controls.Add(_tabs);

        _mainSplit = new SplitContainer
        {
            Size = new Size(1260, 700),
            Dock = DockStyle.Fill,
            Orientation = Orientation.Vertical,
            FixedPanel = FixedPanel.Panel1,
            TabStop = false,
        };
        _mainSplit.Panel1MinSize = 80;
        _mainSplit.Panel2MinSize = 240;
        _mainSplit.Panel1.Controls.Add(_tree);
        _mainSplit.Panel2.Controls.Add(_rightSplit);

        // ---- Context menus ----
        _listMenu = BuildContextMenu("article.download", "article.downloadFirst", "article.downloadTo", "-", "article.preview",
            "article.markRead", "article.markUnread", "-", "article.selectSet", "file.saveNzb", "article.copySubject",
            "article.copyMessageId", "-", "article.filterPoster", "article.hide", "article.undelete", "article.hideLike");
        _serverMenu = BuildContextMenu("server.groupList", "server.refreshGroupList", "server.edit", "server.testConnection", "-",
            "group.refreshCounts");
        _groupMenu = BuildContextMenu("group.getNew", "group.getAll", "group.getHeaders", "-", "group.markAllRead", "group.purge",
            "group.unsubscribe");
        // Same command as Group > Get Headers... (its dialog offers new / all / last N); named for its main use here.
        foreach (var item in _groupMenu.Items.OfType<ToolStripMenuItem>())
        {
            if (item.Tag is AppCommand { Id: "group.getHeaders" }) item.Text = "Get &Last N Headers...";
        }
        _list.ContextMenuStrip = _listMenu;
        _tree.ServerMenu = _serverMenu;
        _tree.GroupMenu = _groupMenu;

        // ---- Tray ----
        _trayIconImage = AppIcon.Create(Math.Max(16, SystemInformation.SmallIconSize.Width));
        _trayPauseItem = new ToolStripMenuItem("Pause Downloads");
        _trayPauseItem.Click += (_, _) => RunCommand(_commands["downloads.togglePause"]);
        var trayShow = new ToolStripMenuItem("Show");
        trayShow.Click += (_, _) => RestoreFromTray();
        var trayExit = new ToolStripMenuItem("Exit");
        trayExit.Click += (_, _) => Close();
        _trayMenu = new ContextMenuStrip();
        _trayMenu.Items.AddRange([trayShow, _trayPauseItem, new ToolStripSeparator(), trayExit]);
        _trayMenu.Opening += (_, _) => _trayPauseItem.Text = DownloadsPaused ? "Resume Downloads" : "Pause Downloads";
        _trayIcon = new NotifyIcon
        {
            Icon = _trayIconImage,
            Text = UiUtil.AppName,
            ContextMenuStrip = _trayMenu,
            Visible = false,
        };
        _trayIcon.DoubleClick += (_, _) => RestoreFromTray();
        _trayIcon.BalloonTipClicked += (_, _) =>
        {
            RestoreFromTray();
            SelectBottomTab(1);
        };

        // ---- Events ----
        _tree.GroupActivated += OnTreeGroupActivated;
        _tree.SelectedGroupClicked += OnTreeSelectedGroupClicked;
        _list.SelectionSettled += OnListSelectionSettled;
        _list.PreviewRequested += OnListPreviewRequested;
        _list.ViewApplied += (_, _) => UpdateStatusBar();
        _activities.Ended += (_, _) => UpdateActivityStatus();
        _list.BuildFailed += (_, ex) => LogError("Building the article list failed", ex);
        _viewer.CancelRequested += (_, _) => _articleCts?.Cancel();
        _viewer.EndReached += OnViewerEndReached;
        _viewer.StatusMessage += (_, text) => SetStatus(text);

        // Docking runs in reverse z-order: the menu is docked first (top), then the toolbar, the status bar, the panes.
        Controls.Add(_mainSplit);
        Controls.Add(_statusStrip);
        Controls.Add(_toolStrip);
        Controls.Add(_menu);
        ResumeLayout(false);
        PerformLayout();
    }

    private ToolStripStatusLabel StatusField() => new()
    {
        BorderSides = ToolStripStatusLabelBorderSides.Left,
        BorderStyle = Border3DStyle.Etched,
        Margin = new Padding(2, 3, 0, 2),
    };

    private void SetFilterCueBanner()
    {
        if (_filterBox.TextBox.IsHandleCreated)
        {
            NativeMethods.SendMessage(_filterBox.TextBox.Handle, NativeMethods.EM_SETCUEBANNER, 1, FilterCue);
        }
    }

    // ---- Internal API for Program and the UI autotest (tests/Gleaner.UiTests, through InternalsVisibleTo) -----------

    internal GroupTree TreeControl => _tree;
    internal ArticleList ListControl => _list;
    internal ArticleViewer ViewerControl => _viewer;
    internal AppSession Session => _session;
    internal GroupData? CurrentGroup => _currentGroup;

    /// <summary>True while a group is opened / probed / fetched.</summary>
    internal bool IsGroupBusy => _groupOperations > 0;

    internal string AppliedFilterText => _appliedFilterText;

    /// <summary>The last status bar message (not the running activity).</summary>
    internal string StatusMessage => _statusMessage;

    /// <summary>
    /// The status bar text when it still shows an activity that has ended (no activity runs, yet the text is not the last
    /// message), else null. The autotest checks it before every main window screenshot.
    /// </summary>
    internal string? StaleActivityText =>
        _activities.Current is null && !string.Equals(_statusText.Text, _statusMessage, StringComparison.Ordinal)
            ? _statusText.Text
            : null;

    /// <summary>The jobs returned by the last QueueDownload call.</summary>
    internal IReadOnlyList<DownloadJob> LastQueuedJobs => _lastQueuedJobs;

    /// <summary>Refreshes the Downloads tab at once (it also refreshes itself every 500 ms).</summary>
    internal void RefreshDownloadsView()
    {
        try
        {
            _queueView.RefreshNow();
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            // The view is being torn down.
        }
    }

    /// <summary>Called with every dialog right before it is shown modally (autotest captures and closes it).</summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Action<Form>? BeforeShowDialog { get; set; }

    /// <summary>True once the session (and the demo server) were disposed by the closing sequence.</summary>
    internal bool ShutdownCompleted { get; private set; }

    /// <summary>No message boxes: errors go to the log and the status bar (autotest).</summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool SuppressPrompts
    {
        get => _suppressPrompts;
        set => _suppressPrompts = value;
    }

    /// <summary>Runs a command of the command table and returns its task (exceptions propagate).</summary>
    internal Task ExecuteCommandAsync(string id)
    {
        var command = _commands[id];
        if (command.Execute is null) throw new InvalidOperationException($"Command \"{id}\" has no handler here.");
        if (!command.IsEnabled()) throw new InvalidOperationException($"Command \"{id}\" is not available now.");
        ClearStatusForCommand();
        return command.Execute();
    }

    internal void SetFilterText(string text)
    {
        _filterBox.Text = text ?? "";
        ApplyFilterNow();
    }

    internal void SelectBottomTab(int index)
    {
        if (index >= 0 && index < _tabs.TabCount) _tabs.SelectedIndex = index;
    }

    /// <summary>Closes through the normal closing path without any confirmation.</summary>
    internal void CloseWithoutPrompts()
    {
        _suppressPrompts = true;
        Close();
    }

    /// <summary>Shows a dialog modally over the main window (hook for the autotest).</summary>
    internal DialogResult ShowModal(Form dialog)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        BeforeShowDialog?.Invoke(dialog);
        return dialog.ShowDialog(this);
    }

    /// <summary>
    /// Idempotent: WinForms disposes the main window when it closes and Program.Run disposes it again afterwards, so a
    /// second call must not touch the already disposed token source (that turned every exit into exit code 1).
    /// </summary>
    protected override void Dispose(bool disposing)
    {
        bool first = disposing && !_disposeStarted;
        if (first) _disposeStarted = true;
        if (first)
        {
            _uiTimer.Dispose();
            _filterTimer.Dispose();
            _balloonTimer.Dispose();
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _listMenu.Dispose();
            _serverMenu.Dispose();
            _groupMenu.Dispose();
            _trayMenu.Dispose();
            _lifetimeCts.Cancel();
            _lifetimeCts.Dispose();
        }
        base.Dispose(disposing);
        if (first)
        {
            _listFont?.Dispose();
            _listFont = null;
            _bodyFont?.Dispose();
            _bodyFont = null;
            _formIcon.Dispose();
            _trayIconImage.Dispose();
        }
    }
}
