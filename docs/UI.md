# Gleaner — user interface specification

WinForms, English text, built in code (no designer files). Classic three-pane newsreader layout:
keyboard-first, dense, fast. All long operations are async with a visible status and are cancellable (Esc).
Fonts come from `AppSettings.ListFont` / `BodyFont` (`UiUtil.ParseFont`). High-DPI: PerMonitorV2, use
`AutoScaleMode.Dpi` and layout panels (TableLayoutPanel/FlowLayoutPanel/SplitContainer) instead of absolute
coordinates.

## Main window (`MainForm`)

```
┌ Menu ───────────────────────────────────────────────────────────────────────────────┐
│ Toolbar: [Get New][Get All][Download][Import NZB][Pause] | Filter: [____________]   │
│          [Show Read][Show Incomplete][Binaries Only]                                │
├──────────────┬──────────────────────────────────────────────────────────────────────┤
│ Group tree   │ Article list (virtual ListView)                                     │
│  Server A    │  Subject                     | Parts | Size  | From   | Date  | Age  │
│   alt.bin.x  │                                                                      │
│   (unread)   ├──────────────────────────────────────────────────────────────────────┤
│  Server B    │ Tabs: [Article] [Downloads] [Log]                                    │
│              │                                                                      │
├──────────────┴──────────────────────────────────────────────────────────────────────┤
│ Status: text | progress | posts/unread | ↓ speed | queue left | connections          │
└─────────────────────────────────────────────────────────────────────────────────────┘
```

- Window geometry, splitter positions, column widths, sort column/direction and the bottom tab are persisted in
  `AppSettings.Window`.
- Title: `Gleaner - <group>`; while downloading `Gleaner - 3.2 MB/s - <group>` (visible on the taskbar).
- Drag & drop of `.nzb` files onto the window imports them. Command-line `.nzb` arguments are imported. A second
  instance forwards its `.nzb` arguments to the running one (named pipe) and exits.
- Closing while downloads are active asks for confirmation (when `ConfirmOnExitWhileDownloading`).
- Optional tray icon (`MinimizeToTray`), balloon notification when a job finishes (`NotifyOnComplete`).

### Group tree
Server nodes (bold, display name) with their subscribed groups as children: `alt.binaries.foo (1,234)` where the
number is the unread count (`AppSession.GetGroupCounts` until the group is loaded, then live). Selecting a group
loads it (`OpenGroupAsync`) and shows its cached posts at once, then probes the server (`ProbeGroupAsync`): when
`NewSinceCached` is at most `AppSettings.HeaderPromptThreshold` new headers are fetched automatically, otherwise
`GetHeadersDialog` asks first (the first visit of a huge group never starts a multi-million header download unasked).
Get All Headers (toolbar Get All, group context menu) probes first and asks for confirmation when more than
`HeaderPromptThreshold` headers are not cached yet (with the threshold 0, more than a default fetch). The "+N new"
counts of the last probe are shown again after a restart (from the stored group state). Context menus — server: Group List…, Refresh Group List, Edit
Server…, Test Connection, Refresh All Counts; group: Get New Headers, Get All Headers, Get Last N Headers…, Mark All
Read, Purge Headers…, Unsubscribe….

### Article list
Virtual `ListView` (details, full-row select, multi-select, double-buffered). Columns (key → header):
`subject` Subject, `parts` Parts (binaries "present/total", text posts line count), `size` Size, `from` From,
`date` Date (local), `age` Age. Click a header to sort (toggle direction), multi-key stable sort with date as
tiebreaker. Default: date descending.

Row style: unread = bold; read = regular; incomplete binary = `StateColors.Incomplete` text; queued =
`StateColors.Queued`; downloaded = `StateColors.Downloaded`; failed = `StateColors.Failed`; rule highlight =
`StateColors.HighlightBack` background (or the rule's color); text posts in `StateColors.TextPostFore` when the
"binaries" toggle is off; deleted posts (only listed with View > Show Deleted Posts) in light gray, whatever their
other state.

Filtering: the toolbar filter box (`QuickFilter` syntax: words AND, `-word`, `"phrase"`, `/regex/`), toggles Show Read
/ Show Incomplete / Binaries Only, plus persistent rules. Deleted posts are left out unless View > Show Deleted Posts
is on. Filtering and sorting work on `GroupData.GetPostsSnapshot()`, at once on the UI thread for groups of up to
50,000 posts and on a background task for bigger ones; selection, focus, the selection mark (the post Shift+click and
Shift+arrow ranges start from, which need not be the focused one) and scroll position are preserved by `PostItem`
reference, whatever the size of the selection (when neither the marked nor the focused post is listed any more, the
mark is cleared: the next Shift range starts at the row clicked or arrowed to and, also with Ctrl, replaces the
selection). A rebuild changes at most 2,000 rows' selection state at once (each change costs about 0.1 ms in the list
control); when a big selection needs more (it was re-sorted or re-filtered), the list clears or selects everything at
once, sets the rows on screen and the rows input starts from (the focused row, the selection mark) right away (also
after scrolling) and the others in 25 ms timer slices that give way to input. Meanwhile `ArticleList`'s selection
members (count, posts, primary post) already report the whole selection, and selection changes the user makes in the
control (Ctrl+click, Ctrl+Shift+click) are kept. Input that replaces the selection (a plain or Shift click on a row, a
plain click beside the rows, a plain right-click on a row that is not selected, the arrow, Page, Home and End keys
unless Ctrl alone is held, Ctrl+Shift+Space) ends that restore before the list control handles it, so it replaces the
whole selection, not only the part the control holds so far; a plain click on a selected row ends it once the click
turned out not to be a drag. (Space, Shift+Space and Ctrl+Space queue downloads; they never reach the list control.) A
500 ms timer checks `GroupData.Version` and refreshes while headers stream in. A view built while a mouse button is
down in the list (on a selected row the list control waits for the button to come up, to tell a click from a drag, and
then applies the click to the row it pressed) is shown when the control has handled the press: the click acts on the
post clicked, also when new headers or the filter rebuild the list meanwhile.

Deleting: Delete (Article > Hide) deletes the selection through `AppSession.DeletePosts`: the posts are marked read
and get `PostFlags.Deleted`, and every part's article number goes into `GroupState.Deleted` (like the read marks), so
a deleted post stays hidden across filter rule changes, reloads and restarts, also when some of its parts expire or
more parts arrive later. Deleted posts never count as unread (status bar, group tree). The row after the selection is
selected next. View > Show Deleted Posts (not persisted, off at every start) lists them grayed: they skip Show Read,
the filter text and the other toggles still apply, and Download All Visible leaves them out. Article > Undelete
(enabled when the selection contains deleted posts) restores them; they stay read. Posts hidden by filter rules
(`PostFlags.Hidden`) are separate and follow the rules.

Selecting a **binary** never touches the network: the Article tab shows `AppSession.GetPostDetails` (file name,
size, parts present/missing, set, queue/history state). Enter (or Ctrl+Enter) previews it (`GetArticleAsync`: small
binaries are fetched and decoded, images shown). Selecting a **text** post loads it after the selection has rested
for 300 ms.

Queueing is set-aware (`AppSession.QueueDownload`): picking any file of a multi-file set queues it into the set's
job (one folder per set, PAR2 index/volumes added automatically); later picks from the same set join that job.
Download To… refuses the folder Gleaner runs from or a folder above it with the Options dialog's message, before
anything is queued (DESIGN.md, Program folder).

Context menu: Download (Space), Download First (Shift+Space), Download To… (Ctrl+Shift+D), Preview (Enter), Mark
Read (R), Mark Unread (U), Select Whole Set (Ctrl+Shift+A), Save Selection as NZB… (Ctrl+S), Copy Subject (Ctrl+C),
Copy Message-ID (Ctrl+Shift+C), Filter by This Poster, Hide (Delete), Undelete, Hide Posts Like This… (creates a
filter rule).

### Bottom tabs
- **Article**: header summary (From, Date, Subject, Newsgroups, Message-ID; "show all headers" toggle), body in a
  read-only monospace box (word-wrap toggle), images shown in a zoomable picture box, attachment list with Save.
  For binaries: the details text from `GetPostDetails` until a preview is requested. While no group is shown it says
  what to do next: "No news server is configured yet: Server > Servers... adds one.", "No group is subscribed yet:
  subscribe to one in Server > Group List... (Ctrl+G)." (servers, but no group in the tree) or "Select a group on the
  left, then a post."; every change of the servers or subscriptions updates it (the first server added, the first
  group subscribed, the last one unsubscribed, the shown group unsubscribed or its server removed).
- **Downloads**: `DownloadQueueView`.
- **Log**: `LogView`.

### Status bar
Left: current activity text + progress bar (header fetch / group load), else the last message: the result of a
command or of a download job that finished (errors in red). The message gives way when the next command of the main
window starts (from a menu, the main toolbar or the command's key; an error only once it has been shown for 10
seconds; the Downloads and Log views' own buttons, menus and keys leave it), a job's message also when the job leaves
the queue (Remove, Clear Finished) or runs again (Retry, Post-process Again). Esc (Group > Stop) shows "Cancelling..."
until the operations it cancelled have ended, each of which then leaves its own result there (an article load:
"Loading the article was cancelled."); an operation slow to end keeps its activity text in front until then.
Right: `Posts 12,345 (234 unread)`, `↓ 3.2 MB/s`, `Queue 1.2 GB`, `Conn 8`, `Paused` indicator.

## Keyboard (keyboard-first)

Shortcuts are shown in the menus; F1 opens a sheet listing all of them (generated from the command table; its Action
column, and the window with it, grow to the longest description, within the screen). The context is the focused pane.

**Korean IME**: the article list, group tree, queue list and article body set `ImeMode = ImeMode.Disable`, and their
KeyDown handlers resolve `Keys.ProcessKey` with `ImmGetVirtualKey` (imm32.dll), so single-letter shortcuts work while
the IME is in Hangul mode. The filter box and dialogs keep the IME enabled (Korean filter text).

| Key | Context | Action |
|---|---|---|
| Space | List | Queue the selected posts (set-aware, PAR2 added); text posts are not downloaded. The status bar counts the binary posts queued (not the PAR2 files added) and says so when they were all queued already or only text posts are selected |
| Shift+Space | List | Queue the selection at the top of the queue |
| Ctrl+Space | List | Queue every visible (filtered) post like Space — confirm above 200 visible posts; listed deleted posts are left out |
| Enter / Ctrl+Enter | List | Preview / view the selected post in the Article tab |
| R / U | List | Mark selection read / unread |
| Ctrl+R | Global | Mark all posts of the group read (catch up) |
| N | List | Next unread post |
| Delete | List | Hide the selection (mark read + Deleted; stays hidden until undeleted). Undelete has no key: Article > Undelete |
| Ctrl+A | List | Select all visible |
| Ctrl+Shift+A | List | Extend the selection to the whole set(s) |
| Ctrl+C / Ctrl+Shift+C | List | Copy subjects / message-ids |
| Ctrl+S | Global | Save the selection as NZB… |
| Ctrl+Shift+D | List | Download the selection to a folder… |
| F4 / Shift+F4 | Global | Start / resume downloading; pause downloading |
| F5 | Global | Get new headers for the current group |
| Shift+F5 | Global | Refresh the counts of all subscribed groups (`ProbeGroupAsync`, no header download) |
| Ctrl+F5 | Global | Get headers… (`GetHeadersDialog`: new / all / last N) |
| Esc | Global | Cancel what is running: header download, group load, count refresh, article load, group list download, connection test; in the filter box: clear the filter, or go to the list when it is empty |
| Ctrl+F | Global | Focus the filter box |
| F6 / Shift+F6 | Global | Next / previous pane (tree → list → bottom pane) |
| F9 | Global | Filter rules… |
| F12 | Global | Maximize the article list (hide tree and bottom pane) / restore |
| Ctrl+G | Global | Group list… |
| Ctrl+O | Global | Import NZB… |
| Ctrl+1 / Ctrl+2 / Ctrl+3 | Global | Article / Downloads / Log tab |
| F1 | Global | Keyboard shortcuts |
| Enter | Tree | Open the group |
| Delete | Tree | Unsubscribe (confirm) |
| Space | Article body | Page down; at the end, the next unread text post |
| Backspace | Article body | Page up |
| Space | Queue | Pause / resume the selected job(s) |
| Delete | Queue | Remove the selected job(s) (confirm; option to delete files) |
| Shift+Delete | Queue | Remove the selected job(s) and delete their downloaded files (confirm, the option checked) |
| Ctrl+A | Queue | Select every job (in the file list: every file) |
| Ctrl+Up / Ctrl+Down | Queue | Move the job up / down |
| Ctrl+Home / Ctrl+End | Queue | Move the job to the top / bottom |
| Enter | Queue | Open the job folder |
| Ctrl+C / Ctrl+Insert | Log | Copy the selected entries (all shown entries when none is selected) |
| Ctrl+A | Log | Select every shown entry |

## Menus

- **File**: Import NZB… (Ctrl+O), Save Selection as NZB… (Ctrl+S; the file name suggested for several posts is the
  name their download job would get, `NzbMapper.SuggestJobName`: the set's title, e.g. `Gleaner Demo Pack.nzb`; for
  one post its file name), Open Download Folder, Exit.
- **Server**: Servers…, Group List… (Ctrl+G), Refresh Group List, Test Connection. These two run one at a time:
  starting either cancels the other one still running, also on another server (the status bar then says "Group list
  download cancelled." or "Connection test cancelled.").
- **Group**: Get New Headers (F5), Get Headers… (Ctrl+F5), Refresh All Counts (Shift+F5; after a connection failure
  the server's remaining groups are skipped, after a local file problem such as a group's saved state held open by
  another program, `StoreUnreadableException`, only that group fails), Stop (Esc), Mark All Read (Ctrl+R), Purge
  Headers…, Unsubscribe….
- **Article**: Preview (Enter), Download (Space), Download First (Shift+Space), Download All Visible (Ctrl+Space),
  Download To… (Ctrl+Shift+D), Mark Read (R), Mark Unread (U), Hide (Delete), Undelete, Select Whole Set
  (Ctrl+Shift+A), Copy Subject (Ctrl+C), Copy Message-ID (Ctrl+Shift+C), Next Unread (N).
- **View**: Show Read, Show Incomplete, Binaries Only, Show Deleted Posts (toggle, not persisted, off at start), Group
  Files by Set, Filter Box (Ctrl+F), Filter Rules… (F9), Maximize List (F12), Article / Downloads / Log tabs
  (Ctrl+1/2/3).
- **Downloads**: Start (F4), Pause (Shift+F4), Retry Failed (jobs that failed or completed with warnings), Clear
  Finished, Open Download Folder.
- **Tools**: Options…, Verify / Repair PAR2 Set…, Open Data Folder.
- **Help**: Keyboard Shortcuts (F1), About Gleaner.

## Dialogs and views (namespace `Gleaner.Dialogs` / `Gleaner.Views`)

Window titles: the main window is `Gleaner` (`Gleaner - <group>`, while downloading with the speed). A dialog window
is titled with its own name, the menu command that opens it without the ellipsis (Options, Servers, Filter Rules, Hide
Posts Like This, Keyboard Shortcuts, About Gleaner, Verify / Repair PAR2 Set), plus ` - <server or group>` when it
works on one (Group List - <server>, Get Headers - <group>, Edit Server - <server>; a new server: Add Server), never
with the program name in front. File and folder pickers opened by a command are titled with it (Import NZB, Save
Selection as NZB, Download To, Save Attachment); the pickers of a dialog's Browse buttons say what to pick (Folder for
finished downloads, Choose a PAR2 file). Message boxes and task dialogs are titled `Gleaner`, or
`Gleaner - <command or dialog>` in the capitalization of the menus and buttons (Gleaner - Get All Headers, Gleaner -
Purge Headers, Gleaner - Test Connection, Gleaner - Download List, Gleaner - Open Download Folder, Gleaner - Move Up).

Public constructors:

```csharp
public sealed class ServersDialog : Form          { public ServersDialog(AppSession session); }
public sealed class ServerEditDialog : Form       { public ServerEditDialog(AppSession session, ServerConfig server); public ServerConfig Server { get; } }
public sealed class GroupListDialog : Form        { public GroupListDialog(AppSession session, ServerConfig server); }
public sealed class GetHeadersDialog : Form       { public GetHeadersDialog(GroupData group, AppSettings settings, GroupProbe? probe); public HeaderFetchMode Mode { get; } public long Count { get; } }
public sealed class OptionsDialog : Form          { public OptionsDialog(AppSession session); }
public sealed class FilterRulesDialog : Form      { public FilterRulesDialog(AppSession session, string? currentGroup); }
public sealed partial class Par2Dialog : Form     { public Par2Dialog(AppSession session, string? folder); }
public sealed class AboutDialog : Form            { public AboutDialog(); }
public sealed class DownloadQueueView : UserControl { public DownloadQueueView(AppSession session); public void RefreshNow(); }
public sealed class LogView : UserControl         { public LogView(AppLog log); }
```

- **ServersDialog**: list (Name, Host:Port, SSL, User, Connections, Priority, Enabled) with Add / Edit / Remove /
  Up / Down / Test; OK applies to `session.Settings.Servers` and calls `session.ApplySettings()`.
- **ServerEditDialog**: edits the given `ServerConfig` instance (callers pass a clone). Fields: Name, Host, Port
  (toggling SSL flips 119↔563 when the port is one of those), SSL, Allow invalid certificate, Username, Password
  (masked; left blank = unchanged), Connections (1–100), Priority (0–9, "0 = primary"), Timeout (s),
  "Use COMPRESS DEFLATE (RFC 8054) when the server offers it" (compresses the whole connection, downloads
  included; XFEATURE COMPRESS GZIP is not supported), Enabled. Test button runs `session.TestServerAsync` on a copy
  and shows the report, with a "Compression:" line saying whether compression is in use. After OK the main window
  copies the edited values into the live `ServerConfig` (open groups keep their instance).
- **GroupListDialog**: virtual list of the server's cached group list (Name, Articles, Description, ✓ subscribed),
  filter box (substring or wildcard), "Subscribed only", Download List button (progress + cancel), Subscribe /
  Unsubscribe buttons, double-click toggles. Changes go through `session.Subscribe/Unsubscribe` immediately.
- **GetHeadersDialog**: New / All / Last N (NumericUpDown, default `settings.DefaultHeaderCount`), shows server
  watermarks, cached count and — when `probe` is given — how many new / uncached articles the server has. When it is
  shown because of the prompt threshold, "Last N" is preselected.
- **OptionsDialog**: tabs Downloads, Headers, Post-processing, Display, NZB — every `AppSettings` field that is not
  layout; tool paths with Browse... and Detect; OK saves via `session.ApplySettings()`. OK refuses a field it cannot
  use, marks it and shows its tab: the NZB watch folder must be an existing folder other than the download folder,
  where Gleaner saves the .nzb files it downloads; the download folder must not be the folder Gleaner runs from or a
  folder above it ("Gleaner runs from <program folder>, which is this folder or a folder inside it: a file downloaded
  here could be loaded as part of Gleaner. Use another folder."; a folder inside it is fine); a tool path must be
  empty (found automatically) or the full path of the program or its folder. The saved watch folder left as it is may
  be missing for now (a USB drive or NAS not connected): OK keeps it and saves the other options, and the log warns
  that it does not exist. The reason for a refusal is the tooltip of the red mark next to the field: it shows with the
  mouse only.
- **FilterRulesDialog**: list of `FilterRule`s with Add / Edit / Remove / Up / Down, inline editor (Enabled, Group
  pattern, Field, Pattern, Action, Color). Validates regexes. OK saves settings.
- **Par2Dialog**: pick a folder or .par2 file, Verify, Repair, shows per-file results and progress.
- **AboutDialog**: name, version, short description, "Released under the MIT License.", runtime and Windows version,
  data folder link.
- **DownloadQueueView**: toolbar (Start, Pause, Clear Finished, Import NZB…, Open Folder; on the right the speed and
  what is left, `Idle` or `Queue empty`, and a `Paused` indicator), job list (Name, Status, Progress (owner-drawn
  bar), Size, Done, Files, Missing, Message, Added), file list of the selected job (Name, Status, Progress, Size,
  Segments, Missing, Error). Context menu: Pause/Resume, Move Top/Up/Down/Bottom, Retry, Post-process Again, Open
  Folder, Remove, Remove and Delete Files. Remove and Delete Files deletes the job's downloaded files that are still
  the files it saved (one that another job in the queue has, or that changed since, is kept and logged) and the job
  folder when it is then empty; files extracted from its archives stay. Retry (`Views/JobRetry`) applies to jobs that
  failed or completed with warnings, and to unfinished jobs with given-up segments: it fetches again what is missing,
  or post-processes again a failed job or one with warnings that has nothing to fetch (only its post-processing failed,
  or a file failed its CRC with every segment present). Never to a completed job, also when PAR2 repaired its
  missing articles (Post-process Again is there for that), nor to a job whose folder is or contains Gleaner's program
  folder. Such a job fails when it is queued or when the stored queue is loaded, and its message says to choose
  another download folder in Tools > Options, or another folder with Download To, and queue the files again (the log
  line names both folders); a stored job that had already finished keeps its status and message, and Retry is not
  offered for it either. Post-process Again only logs the reason (DESIGN.md, Program folder). Refreshes from
  `GetSnapshot()` every 500 ms without flicker (update items in place). Two jobs of one name (a repost or a second
  import) have rows that differ only in the Added time and the job folder in the row's tooltip (e.g. `<name> (2)` for
  the later one), and the same status and notification texts; every action still goes to the job selected.
- **LogView**: recent entries (time, level, source, message) colored by level, level filter, Clear, Copy (also
  Ctrl+C / Ctrl+Insert; Ctrl+A selects every shown entry), auto-scroll; subscribes to `AppLog.EntryAdded` and
  marshals to the UI thread.

## Demo mode and the UI autotest

- `--demo`: start the in-process demo NNTP server with demo content, use a throw-away data folder,
  `%TEMP%\Gleaner-Demo` (emptied at start), add a "Demo server" and subscribe to the demo groups. When another Gleaner
  uses that folder (it holds the lock or writes the log), or the folder is a link or cannot be created, locked or
  emptied, the first usable one of `Gleaner-Demo-<pid>` and `Gleaner-Demo-<pid>-1` to `-9` next to it is taken
  instead, and as a last resort a new `Gleaner-Demo-<32 hex digits>`. `--demo` cannot be combined with `--data`:
  Gleaner refuses to start, so demo mode never changes the settings in another data folder.
- The UI autotest, `tests/Gleaner.UiTests` (`Gleaner.UiTests.exe <dir>`): a developer-only program, not built into
  `Gleaner.exe`, that starts Gleaner the way `--demo` does, with the error dialogs and message boxes off (errors are
  only logged), and reaches the main window through the app's internal members (InternalsVisibleTo). Its scripted UI
  tour captures PNG screenshots of the main window and of every dialog after each step into `<dir>` and exits — used
  to verify the UI. The frame comes from PrintWindow with PW_RENDERFULLCONTENT, the client area from a fresh paint
  (PW_CLIENTONLY): the DWM composition alone is not reliable while the session is locked (`WindowCapture` in the test
  project). `<dir>\autotest.log` lists every step with its result; the exit code is 0 only when all steps passed (1
  when a step failed or the tour could not run to its end, 2 when its watchdog ended it after 6 minutes). Steps 01–18
  visit the views and dialogs (step 01 also checks the start hint in the Article tab, step 18 also fails when the
  keyboard sheet cuts off a description). Steps 19–50 (`tests/Gleaner.UiTests/AutotestRunner.Journeys.cs`) go through
  whole workflows and check the state they leave: Delete, Show Deleted Posts and Undelete (and the deletion after the
  group was closed and opened again), Mark Read / Unread, Next Unread, Select Whole Set, Options (OK refuses the
  download folder as the NZB watch folder) and Server > Servers > Edit with OK and no change (then previews and Get
  New still work), the download queue (Pause, Space on a text post queues nothing and says why, queue a set and two
  single files, Move Up / Down, Start, Retry not offered for completed jobs and retrying a failed one, Remove with and
  without the files, Clear Finished), Save Selection as NZB (named after the set) and importing it back, Hide Posts
  Like This and removing its rule, Get All below and above the prompt threshold, 2,500 selected posts kept through two
  sorts and Ctrl+clicks during the background restore (step 44), Refresh All Counts with a group's state file held
  open by another program: that group fails as a local file problem and the server's other groups are still checked
  (step 45), and input during the background restore of a big selection, before the restore has reached the rows off
  screen (step 46): a plain click, the Up key and a plain click on the only selected post on screen select only that
  post, Ctrl+Shift+click with the selection mark off screen adds the range to the whole selection; a click and a
  Ctrl+click on a selected post while the filter rebuilds the list during the press and newer posts come above it
  (step 47): the click selects only that post, the Ctrl+click deselects only it; Shift ranges after such a rebuild,
  between two Shift+Down keys and during the press of a Shift+click (step 48): the range still starts at the post
  clicked first, and once the filter hides that post (also the focused one), a Shift+click selects only the clicked
  post, also after new headers came; Esc while a text post loads from a slow server (step 49): the load ends, with
  "Cancelled." in the Article tab and "Loading the article was cancelled." in the status bar; and Group > Unsubscribe
  on the shown group (step 50): the list empties and the Article tab shows the start hint again. Clicks and keys are
  real window messages (the button-up queued before the button-down is sent, Ctrl / Shift set in the thread's keyboard
  state). The journeys answer the dialogs they open like a user: WinForms dialogs from the `BeforeShowDialog` hook,
  message boxes, task dialogs and file dialogs from a watcher of the native dialogs of the UI thread. Any other dialog
  (captured as `<step>-unexpected-<n>.png`, then closed) and any error in the session log fail the step. They post
  articles (and the groups `gleaner.test.autotest` and `aaa.gleaner.autotest.locked`) to the demo server at runtime
  and keep their NZB file in `%TEMP%\Gleaner-Autotest-<pid>`, deleted at the end.
- Every mode holds `<data folder>\gleaner.lock` (opened without sharing) until exit. Outside demo mode a second
  Gleaner on the same folder in the same Windows session hands its NZB files to the running one (named pipe) and
  exits; any other second user of the folder (another session or computer, another path to it) is refused.
