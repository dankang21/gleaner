using System.ComponentModel;
using Gleaner.Core.Model;
using Gleaner.Util;

namespace Gleaner.Controls;

/// <summary>Tag of a group node: the server, the group and the counts shown in the node text.</summary>
internal sealed class GroupNodeInfo
{
    public GroupNodeInfo(ServerConfig server, string name)
    {
        Server = server;
        Name = name;
    }

    public ServerConfig Server { get; }
    public string Name { get; }

    /// <summary>Unread posts (stored counts until the group is loaded, then live); null = unknown.</summary>
    public int? Unread { get; set; }

    /// <summary>New articles on the server since the last probe (0 = none or unknown).</summary>
    public long NewOnServer { get; set; }

    public bool Matches(Guid serverId, string group) =>
        Server.Id == serverId && string.Equals(Name, group, StringComparison.OrdinalIgnoreCase);
}

internal sealed class GroupActivatedEventArgs : EventArgs
{
    public GroupActivatedEventArgs(GroupNodeInfo group) => Group = group;

    public GroupNodeInfo Group { get; }
}

/// <summary>
/// Servers (bold) with their subscribed groups "name (unread)" / "name (unread, +new)". Selecting a group raises
/// <see cref="GroupActivated"/> after the selection rested for 150 ms (arrowing through the tree does not open every
/// group); Enter (through <see cref="KeyCommandHandler"/>) activates at once. Right-click / the menu key shows
/// <see cref="ServerMenu"/> or <see cref="GroupMenu"/> for the node WITHOUT changing the selection (like Explorer, the
/// node is drop-highlighted while the menu is open): its commands act on <see cref="ContextGroup"/> /
/// <see cref="ContextServer"/>, everything else keeps acting on the selected (shown) group.
/// </summary>
internal sealed class GroupTree : TreeView
{
    private readonly System.Windows.Forms.Timer _activateTimer;
    private readonly HashSet<Guid> _collapsed = new();
    private Font? _boldFont;
    private Font? _regularFont;
    private bool _suppressEvents;
    private ContextMenuStrip? _serverMenu;
    private ContextMenuStrip? _groupMenu;
    private TreeNode? _contextNode;
    private int _contextGeneration;
    private TreeNode? _selectedAtMouseDown;

    public GroupTree()
    {
        UiUtil.EnableDoubleBuffering(this);
        ImeMode = ImeMode.Disable;
        HideSelection = false;
        FullRowSelect = true;
        ShowLines = false;
        ShowRootLines = true;
        ShowPlusMinus = true;
        HotTracking = false;
        _activateTimer = new System.Windows.Forms.Timer { Interval = 150 };
        _activateTimer.Tick += OnActivateTimerTick;
    }

    /// <summary>Raised when a group should be opened (debounced selection or explicit activation).</summary>
    public event EventHandler<GroupActivatedEventArgs>? GroupActivated;

    /// <summary>
    /// The group node that was already selected was clicked again (the selection did not change, so no
    /// <see cref="GroupActivated"/> follows); the owner decides whether to open it again.
    /// </summary>
    public event EventHandler<GroupActivatedEventArgs>? SelectedGroupClicked;

    /// <summary>Receives the (IME-resolved) key data of KeyDown; returns true when the key was handled.</summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Func<Keys, bool>? KeyCommandHandler { get; set; }

    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public ContextMenuStrip? ServerMenu
    {
        get => _serverMenu;
        set => ReplaceMenu(ref _serverMenu, value);
    }

    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public ContextMenuStrip? GroupMenu
    {
        get => _groupMenu;
        set => ReplaceMenu(ref _groupMenu, value);
    }

    /// <summary>The server of the selected node (a server node or the parent of a group node).</summary>
    public ServerConfig? SelectedServer => ServerOf(SelectedNode);

    public GroupNodeInfo? SelectedGroup => SelectedNode?.Tag as GroupNodeInfo;

    /// <summary>
    /// The group whose context menu is open, or null. Stays set until the clicked menu item's handler has run (it is
    /// cleared with a posted message after the menu closed).
    /// </summary>
    public GroupNodeInfo? ContextGroup => _contextNode?.Tag as GroupNodeInfo;

    /// <summary>The server of the node whose context menu is open (server node or the group's server), or null.</summary>
    public ServerConfig? ContextServer => ServerOf(_contextNode);

    public IEnumerable<GroupNodeInfo> AllGroups
    {
        get
        {
            foreach (TreeNode serverNode in Nodes)
            {
                foreach (TreeNode groupNode in serverNode.Nodes)
                {
                    if (groupNode.Tag is GroupNodeInfo info) yield return info;
                }
            }
        }
    }

    /// <summary>Sets the font: server nodes bold (the control font), group nodes regular.</summary>
    public void SetBaseFont(Font font)
    {
        ArgumentNullException.ThrowIfNull(font);
        var bold = new Font(font, FontStyle.Bold);
        var old = _boldFont;
        Font = bold;
        if (!ReferenceEquals(Font, bold))
        {
            // Control.Font keeps the instance it has when the new font is equal (same family, size and style): nothing
            // changed, and the current instance (possibly _boldFont) is still in use, so only the copy goes.
            bold.Dispose();
            return;
        }
        _boldFont = bold;
        old?.Dispose();
    }

    /// <summary>
    /// Recreates all nodes (keeps the selection, the collapsed servers and the "+new" counts).
    /// <paramref name="unread"/> gives the count shown for a group (null = unknown).
    /// </summary>
    public void Rebuild(IReadOnlyList<ServerConfig> servers, Func<ServerConfig, string, int?> unread)
    {
        ArgumentNullException.ThrowIfNull(servers);
        ArgumentNullException.ThrowIfNull(unread);
        var selectedServer = SelectedServer?.Id;
        var selectedGroup = SelectedGroup?.Name;
        var contextServer = ContextServer?.Id;
        var contextGroup = ContextGroup?.Name;
        var newCounts = new Dictionary<(Guid, string), long>();
        foreach (var info in AllGroups)
        {
            if (info.NewOnServer > 0) newCounts[(info.Server.Id, info.Name.ToLowerInvariant())] = info.NewOnServer;
        }

        _suppressEvents = true;
        BeginUpdate();
        try
        {
            Nodes.Clear();
            TreeNode? toSelect = null;
            TreeNode? context = null;
            foreach (var server in servers)
            {
                var serverNode = new TreeNode(server.DisplayName)
                {
                    Tag = server,
                    ForeColor = server.Enabled ? Color.Empty : SystemColors.GrayText,
                    ToolTipText = server.ToString(),
                };
                Nodes.Add(serverNode);
                foreach (var group in server.SubscribedGroups)
                {
                    var info = new GroupNodeInfo(server, group)
                    {
                        Unread = unread(server, group),
                        NewOnServer = newCounts.GetValueOrDefault((server.Id, group.ToLowerInvariant())),
                    };
                    var groupNode = new TreeNode(FormatText(info))
                    {
                        Tag = info,
                        NodeFont = _regularFont,
                        ForeColor = server.Enabled ? Color.Empty : SystemColors.GrayText,
                    };
                    serverNode.Nodes.Add(groupNode);
                    if (selectedServer == server.Id && selectedGroup is not null
                        && string.Equals(selectedGroup, group, StringComparison.OrdinalIgnoreCase))
                    {
                        toSelect = groupNode;
                    }
                    if (contextServer == server.Id && contextGroup is not null
                        && string.Equals(contextGroup, group, StringComparison.OrdinalIgnoreCase))
                    {
                        context = groupNode;
                    }
                }
                if (selectedServer == server.Id && selectedGroup is null) toSelect = serverNode;
                if (contextServer == server.Id && contextGroup is null) context = serverNode;
                if (!_collapsed.Contains(server.Id)) serverNode.Expand();
            }
            if (toSelect is not null) SelectedNode = toSelect;
            // A menu that is still open keeps acting on the same (re-created) node; one that is gone acts on nothing.
            if (_contextNode is not null)
            {
                _contextNode = context;
                if (context is not null && IsNodeMenuVisible && !ReferenceEquals(context, SelectedNode)) SetDropHighlight(context);
            }
        }
        finally
        {
            EndUpdate();
            _suppressEvents = false;
        }
    }

    /// <summary>Refreshes the node texts; <paramref name="liveUnread"/> returns the live count of loaded groups (else null).</summary>
    public void UpdateNodeTexts(Func<GroupNodeInfo, int?> liveUnread)
    {
        foreach (TreeNode serverNode in Nodes)
        {
            foreach (TreeNode groupNode in serverNode.Nodes)
            {
                if (groupNode.Tag is not GroupNodeInfo info) continue;
                if (liveUnread(info) is { } live) info.Unread = live;
                var text = FormatText(info);
                if (!string.Equals(groupNode.Text, text, StringComparison.Ordinal)) groupNode.Text = text;
            }
        }
    }

    public GroupNodeInfo? Find(Guid serverId, string group)
    {
        foreach (var info in AllGroups)
        {
            if (info.Matches(serverId, group)) return info;
        }
        return null;
    }

    public void SetNewCount(Guid serverId, string group, long newCount)
    {
        if (Find(serverId, group) is { } info) info.NewOnServer = Math.Max(0, newCount);
    }

    /// <summary>Selects a group node. With <paramref name="activate"/> the group opens (debounced, like a user selection).</summary>
    public bool SelectGroup(Guid serverId, string group, bool activate)
    {
        var node = FindNode(serverId, group);
        if (node is null) return false;
        if (ReferenceEquals(SelectedNode, node))
        {
            if (activate) ActivateSelected();
            return true;
        }
        if (activate)
        {
            SelectedNode = node;
        }
        else
        {
            SelectSilently(node);
        }
        node.EnsureVisible();
        return true;
    }

    /// <summary>Opens the selected group immediately (Enter).</summary>
    public void ActivateSelected()
    {
        _activateTimer.Stop();
        if (SelectedNode?.Tag is GroupNodeInfo info) GroupActivated?.Invoke(this, new GroupActivatedEventArgs(info));
    }

    /// <summary>Drops a pending (debounced) activation of the selected group, e.g. when it is opened another way.</summary>
    public void CancelPendingActivation() => _activateTimer.Stop();

    private static ServerConfig? ServerOf(TreeNode? node) => node?.Tag switch
    {
        ServerConfig server => server,
        GroupNodeInfo info => info.Server,
        _ => null,
    };

    private TreeNode? FindNode(Guid serverId, string group)
    {
        foreach (TreeNode serverNode in Nodes)
        {
            foreach (TreeNode groupNode in serverNode.Nodes)
            {
                if (groupNode.Tag is GroupNodeInfo info && info.Matches(serverId, group)) return groupNode;
            }
        }
        return null;
    }

    private void SelectSilently(TreeNode node)
    {
        _suppressEvents = true;
        try
        {
            SelectedNode = node;
        }
        finally
        {
            _suppressEvents = false;
        }
    }

    private static string FormatText(GroupNodeInfo info)
    {
        if (info.Unread is { } unread)
        {
            return info.NewOnServer > 0
                ? $"{info.Name} ({UiUtil.N(unread)}, +{UiUtil.N(info.NewOnServer)})"
                : $"{info.Name} ({UiUtil.N(unread)})";
        }
        return info.NewOnServer > 0 ? $"{info.Name} (+{UiUtil.N(info.NewOnServer)})" : info.Name;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        NativeMethods.SendMessage(Handle, NativeMethods.TVM_SETEXTENDEDSTYLE, NativeMethods.TVS_EX_DOUBLEBUFFER,
            NativeMethods.TVS_EX_DOUBLEBUFFER);
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        var regular = new Font(Font, FontStyle.Regular);
        if (_regularFont is not null && _regularFont.Equals(regular))
        {
            // Nothing changed: the nodes keep the current instance (still alive), only the copy goes.
            regular.Dispose();
            return;
        }
        var old = _regularFont;
        _regularFont = regular;
        foreach (TreeNode serverNode in Nodes)
        {
            foreach (TreeNode groupNode in serverNode.Nodes) groupNode.NodeFont = regular;
        }
        old?.Dispose();
    }

    protected override void OnAfterSelect(TreeViewEventArgs e)
    {
        base.OnAfterSelect(e);
        if (_suppressEvents) return;
        _activateTimer.Stop();
        if (e.Node?.Tag is GroupNodeInfo) _activateTimer.Start();
    }

    protected override void OnAfterCollapse(TreeViewEventArgs e)
    {
        base.OnAfterCollapse(e);
        if (!_suppressEvents && e.Node?.Tag is ServerConfig server) _collapsed.Add(server.Id);
    }

    protected override void OnAfterExpand(TreeViewEventArgs e)
    {
        base.OnAfterExpand(e);
        if (!_suppressEvents && e.Node?.Tag is ServerConfig server) _collapsed.Remove(server.Id);
    }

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
    }

    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case NativeMethods.WM_CONTEXTMENU when ShowNodeMenu(m.LParam):
                return;
            case NativeMethods.WM_LBUTTONDOWN:
                // The native tree changes the selection while it handles the button; remember what was selected before.
                _selectedAtMouseDown = SelectedNode;
                break;
        }
        base.WndProc(ref m);
    }

    protected override void OnNodeMouseClick(TreeNodeMouseClickEventArgs e)
    {
        base.OnNodeMouseClick(e);
        var before = _selectedAtMouseDown;
        _selectedAtMouseDown = null;
        if (e.Button == MouseButtons.Left && e.Node is { Tag: GroupNodeInfo info } node
            && ReferenceEquals(node, before) && ReferenceEquals(node, SelectedNode))
        {
            SelectedGroupClicked?.Invoke(this, new GroupActivatedEventArgs(info));
        }
    }

    /// <summary>
    /// Shows the server / group menu for the clicked node (menu key / Shift+F10: the selected node). The selection does
    /// not move: the node becomes the context target and is drop-highlighted until the menu closes.
    /// </summary>
    private bool ShowNodeMenu(IntPtr lParam)
    {
        long packed = lParam.ToInt64();
        TreeNode? node;
        Point location;
        if (packed == -1 || (packed & 0xFFFFFFFF) == 0xFFFFFFFF)
        {
            node = SelectedNode;
            if (node is null) return false;
            location = new Point(node.Bounds.Left, node.Bounds.Bottom);
        }
        else
        {
            var screen = new Point((short)(packed & 0xFFFF), (short)((packed >> 16) & 0xFFFF));
            location = PointToClient(screen);
            node = GetNodeAt(location);
            if (node is null) return false;
        }

        var menu = node.Tag is GroupNodeInfo ? GroupMenu : ServerMenu;
        if (menu is null) return false;
        _contextNode = node;
        _contextGeneration++;
        menu.Show(this, location);
        if (!ReferenceEquals(node, SelectedNode))
        {
            // The native right-click handling removes its own temporary drop highlight after this message returns.
            BeginInvoke(() =>
            {
                if (!IsDisposed && ReferenceEquals(_contextNode, node) && menu.Visible) SetDropHighlight(node);
            });
        }
        return true;
    }

    private bool IsNodeMenuVisible => _serverMenu?.Visible == true || _groupMenu?.Visible == true;

    private void ReplaceMenu(ref ContextMenuStrip? field, ContextMenuStrip? menu)
    {
        if (ReferenceEquals(field, menu)) return;
        if (field is not null) field.Closed -= OnNodeMenuClosed;
        field = menu;
        if (menu is not null) menu.Closed += OnNodeMenuClosed;
    }

    private void OnNodeMenuClosed(object? sender, ToolStripDropDownClosedEventArgs e)
    {
        if (IsDisposed || Disposing || !IsHandleCreated)
        {
            _contextNode = null;
            return;
        }
        SetDropHighlight(null);
        // Closed is raised before the clicked item's Click: keep the target until that handler has read it.
        int generation = _contextGeneration;
        BeginInvoke(() =>
        {
            if (generation == _contextGeneration) _contextNode = null;
        });
    }

    private void SetDropHighlight(TreeNode? node)
    {
        if (!IsHandleCreated) return;
        IntPtr item = node is not null && ReferenceEquals(node.TreeView, this) ? node.Handle : IntPtr.Zero;
        NativeMethods.SendMessage(Handle, NativeMethods.TVM_SELECTITEM, NativeMethods.TVGN_DROPHILITE, item);
    }

    private void OnActivateTimerTick(object? sender, EventArgs e)
    {
        _activateTimer.Stop();
        if (!IsDisposed) ActivateSelected();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _activateTimer.Dispose();
            ServerMenu = null;
            GroupMenu = null;
            _contextNode = null;
        }
        base.Dispose(disposing);
        if (disposing)
        {
            _boldFont?.Dispose();
            _boldFont = null;
            _regularFont?.Dispose();
            _regularFont = null;
        }
    }
}
