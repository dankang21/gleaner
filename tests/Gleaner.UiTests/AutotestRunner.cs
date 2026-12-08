using System.Diagnostics;
using System.Globalization;
using System.Text;
using Gleaner.Controls;
using Gleaner.Core.Common;
using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Core.Services;
using Gleaner.Demo;
using Gleaner.DemoServer;
using Gleaner.Shell;
using Gleaner.Util;

namespace Gleaner.UiTests;

/// <summary>
/// "Gleaner.UiTests.exe &lt;dir&gt;": a scripted tour through the main window. Every step drives the UI the way a user
/// would (tree Enter, list selection, the command table), waits with await-based polling and saves a PNG of the main
/// window; the dialog steps capture the dialog itself and close it with Cancel. The journeys after them
/// (AutotestRunner.Journeys.cs) work through whole workflows and answer the dialogs on the way. One line per step goes
/// to &lt;dir&gt;\autotest.log ("name, OK/FAIL, elapsed ms, error", tab separated; lines starting with '#' are comments).
/// Afterwards the application closes through the normal closing path, and <see cref="ExitCode"/> is the program's exit
/// code: 0 = every step passed, 1 = a step failed (the 6-minute watchdog ends the process with exit code 2). Runs on
/// the UI thread and never blocks it.
/// </summary>
internal sealed partial class AutotestRunner
{
    private const string ZipName = "gleaner-demo.zip";
    private const int SettleMs = 400;
    private const int DialogCaptureDelayMs = 800;
    private const int DialogCloseGraceMs = 3000;

    private static readonly TimeSpan WatchdogTime = TimeSpan.FromMinutes(6);
    private static readonly TimeSpan ShortTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ArticleTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan GroupTimeout = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan DialogTimeout = TimeSpan.FromSeconds(60);
    private static readonly Encoding Utf8 = new UTF8Encoding(false);

    // Rooted here: an unreferenced System.Threading.Timer can be collected before it fires.
    private static System.Threading.Timer? s_watchdog;

    private readonly MainForm _form;
    private readonly DemoNntpServer _server;
    private readonly string _folder;
    private readonly string _logPath;
    private readonly object _logLock = new();
    private readonly Stopwatch _total = Stopwatch.StartNew();
    private readonly List<string> _unexpectedDialogs = new();
    private readonly List<System.Windows.Forms.Timer> _dialogTimers = new();
    private int _steps;
    private int _failed;
    private Guid[] _queuedJobIds = [];
    private string? _dialogTarget;
    private bool _dialogCaptured;
    private string? _dialogProblem;

    private AutotestRunner(MainForm form, DemoNntpServer server, string folder)
    {
        _form = form;
        _server = server;
        _folder = folder;
        _logPath = Path.Combine(folder, "autotest.log");
    }

    /// <summary>
    /// The program's exit code: 0 once every step passed, else 1 (also while the tour has not finished).
    /// </summary>
    public int ExitCode { get; private set; } = 1;

    /// <summary>
    /// Starts the tour (call on the UI thread once the main window is shown) and the watchdog. The journeys add
    /// articles and groups to <paramref name="server"/>, the demo server the application started.
    /// </summary>
    public static AutotestRunner Start(MainForm form, DemoNntpServer server, string folder)
    {
        ArgumentNullException.ThrowIfNull(form);
        ArgumentNullException.ThrowIfNull(server);
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        var runner = new AutotestRunner(form, server, Path.GetFullPath(folder));
        runner.StartWatchdog();
        runner.Run();
        return runner;
    }

    private async void Run()
    {
        try
        {
            Directory.CreateDirectory(_folder);
            ResetLog();
            _form.SuppressPrompts = true;
            _form.BeforeShowDialog = OnBeforeShowDialog;
            if (_form.WindowState != FormWindowState.Normal) _form.WindowState = FormWindowState.Normal;
            _form.Bounds = new Rectangle(40, 40, 1400, 900);
            _form.Activate();
            await Task.Delay(800);
            await RunStepsAsync();
        }
        catch (Exception ex)
        {
            _failed++;
            AppendLine("# runner error: " + OneLine(ex.ToString()));
        }
        finally
        {
            Finish();
        }
    }

    private async Task RunStepsAsync()
    {
        await StepAsync("01-startup", StartupAsync);
        await StepAsync("02-demo-group", () => OpenGroupAsync(DemoContent.BinariesGroup));
        await StepAsync("03-binary-details", BinaryDetailsAsync);
        await StepAsync("04-filter", FilterAsync);
        await StepAsync("05-image-preview", ImagePreviewAsync);
        await StepAsync("06-text-article", TextArticleAsync);
        await StepAsync("07-queued", QueueAsync);
        await StepAsync("08-download-done", DownloadDoneAsync);
        await StepAsync("09-bulk-group", BulkGroupAsync);
        await StepAsync("10-log", LogTabAsync);
        await DialogStepAsync("11-options", "tools.options");
        await DialogStepAsync("12-servers", "server.servers");
        // Without a stored list the dialog asks (in a nested message box) whether to download one, which the dialog
        // hook cannot answer; fetch the demo server's list first so the screenshot shows real content.
        await DownloadDemoGroupListAsync();
        await DialogStepAsync("13-group-list", "server.groupList");
        await DialogStepAsync("14-filter-rules", "view.filterRules");
        await DialogStepAsync("15-get-headers", "group.getHeaders");
        await DialogStepAsync("16-par2", "tools.par2");
        await DialogStepAsync("17-about", "help.about");
        await DialogStepAsync("18-shortcuts", "help.shortcuts");
        await RunJourneysAsync();
    }

    private void Finish()
    {
        StopJourneyWatchers();
        DisposeDialogTimers();
        _form.BeforeShowDialog = null;
        int code = _failed == 0 && _steps > 0 ? 0 : 1;
        AppendLine($"# {_steps} steps, {_failed} failed, {_total.ElapsedMilliseconds} ms, exit code {code}");
        ExitCode = code;
        if (!_form.IsDisposed) _form.CloseWithoutPrompts();
    }

    // ---- Steps ------------------------------------------------------------------------------------------------------

    private async Task StartupAsync()
    {
        await WaitUntilAsync(() => DemoGroupNodes().Count == DemoMode.Groups.Count, ShortTimeout,
            "the demo server and its three groups in the tree");
        ExpectStartHint();
        _form.TreeControl.Focus();
    }

    /// <summary>Selects the group in the tree and presses Enter there; waits until it is shown and the fetch ended.</summary>
    private async Task OpenGroupAsync(string name)
    {
        var node = FindNode(name);
        var tree = _form.TreeControl;
        tree.Focus();
        if (!tree.SelectGroup(node.Server.Id, node.Name, activate: false))
        {
            throw new InvalidOperationException($"{name} could not be selected in the tree.");
        }
        await _form.ExecuteCommandAsync("tree.open");
        await WaitUntilAsync(() => IsShown(name) && !_form.IsGroupBusy && _form.ListControl.IsUpToDate, GroupTimeout,
            $"{name} to open and fetch its headers");
        if (_form.CurrentGroup is not { Count: > 0 })
        {
            throw new InvalidOperationException($"{name} has no posts. Status: {_form.StatusMessage}");
        }
        if (_form.ListControl.VisibleCount == 0) throw new InvalidOperationException($"{name}: the list shows no posts.");
    }

    private async Task BinaryDetailsAsync()
    {
        RequireShown(DemoContent.BinariesGroup);
        var post = FindZip() ?? throw new InvalidOperationException($"\"{ZipName}\" is not in the list.");
        _form.SelectBottomTab(0);
        SelectPost(post);
        var viewer = _form.ViewerControl;
        await WaitUntilAsync(() => ReferenceEquals(viewer.Post, post) && viewer.State == ViewerState.Details, ShortTimeout,
            "the post details");
    }

    private async Task FilterAsync()
    {
        RequireShown(DemoContent.BinariesGroup);
        _form.SetFilterText("sunset");
        var list = _form.ListControl;
        await WaitUntilAsync(() => list.IsUpToDate, ShortTimeout, "the filtered list");
        if (list.FilterError is { } error) throw new InvalidOperationException($"Filter error: {error}");
        if (list.VisibleCount == 0) throw new InvalidOperationException("The filter \"sunset\" shows no posts.");
        list.Focus();
    }

    private async Task ImagePreviewAsync()
    {
        RequireShown(DemoContent.BinariesGroup);
        var photo = FirstSunsetPhoto(_form.ListControl.VisiblePosts)
                    ?? throw new InvalidOperationException("No Sunset photo is in the list.");
        SelectPost(photo);
        await AwaitAsync(_form.ExecuteCommandAsync("article.preview"), ArticleTimeout, "the preview");
        var viewer = _form.ViewerControl;
        await WaitUntilAsync(() => ShowsPost(viewer, photo, ViewerState.Image) && viewer.HasImage, ShortTimeout, "the image");
    }

    private async Task TextArticleAsync()
    {
        await OpenGroupAsync(DemoContent.TextGroup);
        var post = _form.ListControl.VisiblePosts.FirstOrDefault(p => ContainsHangul(p.Subject))
                   ?? throw new InvalidOperationException("No post with a Hangul subject is in the list.");
        _form.SelectBottomTab(0);
        SelectPost(post);
        if (post.IsBinary) await AwaitAsync(_form.ExecuteCommandAsync("article.preview"), ArticleTimeout, "the article");
        var viewer = _form.ViewerControl;
        await WaitUntilAsync(() => ShowsPost(viewer, post, ViewerState.Article) || ShowsPost(viewer, post, ViewerState.Image),
            ArticleTimeout, "the article");
    }

    private async Task QueueAsync()
    {
        await OpenGroupAsync(DemoContent.BinariesGroup);
        var list = _form.ListControl;
        if (_form.AppliedFilterText.Length > 0)
        {
            _form.SetFilterText("");
            await WaitUntilAsync(() => list.IsUpToDate, ShortTimeout, "the unfiltered list");
        }
        var post = FindZip() ?? throw new InvalidOperationException($"\"{ZipName}\" is not in the list.");
        SelectPost(post);
        // Space in the list runs this command.
        await _form.ExecuteCommandAsync("article.download");
        var jobs = _form.LastQueuedJobs;
        if (jobs.Count == 0) throw new InvalidOperationException($"Nothing was queued. Status: {_form.StatusMessage}");
        _queuedJobIds = jobs.Select(j => j.Id).ToArray();
        _form.SelectBottomTab(1);
        _form.RefreshDownloadsView();
        await Task.Delay(700);
        _form.RefreshDownloadsView();
    }

    private async Task DownloadDoneAsync()
    {
        if (_queuedJobIds.Length == 0) throw new InvalidOperationException("No job was queued by the previous step.");
        _form.SelectBottomTab(1);
        DownloadJobSnapshot[] jobs = [];
        await WaitUntilAsync(() =>
        {
            jobs = _form.Session.Downloads.GetSnapshot().Where(j => Array.IndexOf(_queuedJobIds, j.Id) >= 0).ToArray();
            if (jobs.Length < _queuedJobIds.Length) throw new InvalidOperationException("The queued job left the queue.");
            return jobs.All(j => j.IsFinished);
        }, DownloadTimeout, "the download to finish", pollMs: 250);
        _form.RefreshDownloadsView();
        await Task.Delay(700);
        _form.RefreshDownloadsView();
        var failed = jobs.Where(j => j.Status == JobStatus.Failed).ToList();
        if (failed.Count > 0)
        {
            throw new InvalidOperationException(string.Join("; ", failed.Select(j => $"{j.Name}: failed ({j.Message})")));
        }
    }

    private async Task BulkGroupAsync()
    {
        _form.SelectBottomTab(0);
        await OpenGroupAsync(DemoContent.BulkGroup);
        _form.ListControl.Focus();
    }

    private async Task LogTabAsync()
    {
        _form.SelectBottomTab(2);
        await Task.Delay(500);
    }

    // ---- Step plumbing ----------------------------------------------------------------------------------------------

    private async Task StepAsync(string name, Func<Task> body)
    {
        var watch = Stopwatch.StartNew();
        string? error = null;
        _unexpectedDialogs.Clear();
        try
        {
            await body();
        }
        catch (Exception ex)
        {
            error = Describe(ex);
        }
        if (_unexpectedDialogs.Count > 0) error = Join(error, "unexpected dialog closed: " + string.Join(", ", _unexpectedDialogs));

        try
        {
            await Task.Delay(SettleMs);
            if (_form.IsDisposed) throw new InvalidOperationException("The main window was closed.");
            // Pending paints first. The capture paints the client area afresh itself: the DWM composition alone is not
            // reliable while the session is locked (see WindowCapture).
            _form.Refresh();
            // An activity that has ended must leave the status bar at once, not at the next status timer tick.
            if (_form.StaleActivityText is { } stale) error = Join(error, $"the status bar still shows \"{stale}\", which has ended");
            WindowCapture.SavePng(_form, Path.Combine(_folder, name + ".png"));
        }
        catch (Exception ex)
        {
            error = Join(error, "screenshot failed: " + ex.Message);
        }
        Record(name, error, watch.ElapsedMilliseconds);
    }

    /// <summary>Runs the command that opens a dialog; <see cref="OnBeforeShowDialog"/> captures and cancels it.</summary>
    private async Task DialogStepAsync(string name, string commandId)
    {
        var watch = Stopwatch.StartNew();
        string? error = null;
        _unexpectedDialogs.Clear();
        _dialogTarget = Path.Combine(_folder, name + ".png");
        _dialogCaptured = false;
        _dialogProblem = null;
        try
        {
            await AwaitAsync(_form.ExecuteCommandAsync(commandId), DialogTimeout, $"the command \"{commandId}\"");
            if (!_dialogCaptured) error = _dialogProblem ?? "no dialog was shown";
            else if (_dialogProblem is not null) error = _dialogProblem;
        }
        catch (Exception ex)
        {
            error = Join(Describe(ex), _dialogProblem);
        }
        finally
        {
            _dialogTarget = null;
            DisposeDialogTimers();
        }
        if (_unexpectedDialogs.Count > 0) error = Join(error, "unexpected dialog closed: " + string.Join(", ", _unexpectedDialogs));
        Record(name, error, watch.ElapsedMilliseconds);
        await Task.Delay(200);
    }

    /// <summary>
    /// MainForm.ShowModal hook: a WinForms timer started right before ShowDialog captures the dialog after ~800 ms and
    /// closes it with Cancel (a dialog that is still open 3 s later is disposed). Dialogs no step asked for are closed
    /// the same way without a capture and reported.
    /// </summary>
    private void OnBeforeShowDialog(Form dialog)
    {
        // A journey that expects this dialog answers it itself.
        if (TryStartDialogScript(dialog)) return;
        string? target = _dialogTarget;
        _dialogTarget = null;
        if (target is null) _unexpectedDialogs.Add(dialog.GetType().Name);

        int waits = 0;
        bool cancelled = false;
        var timer = new System.Windows.Forms.Timer { Interval = DialogCaptureDelayMs };
        timer.Tick += (_, _) =>
        {
            if (dialog.IsDisposed || (cancelled && !dialog.Visible))
            {
                timer.Stop();
                return;
            }
            if (!cancelled)
            {
                if (!dialog.IsHandleCreated || !dialog.Visible)
                {
                    // Not on screen yet: wait a few more ticks before giving up on the capture.
                    if (++waits < 10) return;
                }
                else if (target is not null)
                {
                    try
                    {
                        WindowCapture.SavePng(dialog, target);
                        _dialogCaptured = true;
                    }
                    catch (Exception ex)
                    {
                        _dialogProblem = "screenshot failed: " + ex.Message;
                    }
                    if (dialog is ShortcutsDialog sheet && sheet.CutsOffText())
                    {
                        _dialogProblem = Join(_dialogProblem, "the keyboard sheet cuts off a description");
                    }
                }
                cancelled = true;
                timer.Interval = DialogCloseGraceMs;
                dialog.DialogResult = DialogResult.Cancel;
                return;
            }
            timer.Stop();
            _dialogProblem = Join(_dialogProblem, $"{dialog.GetType().Name} did not close on Cancel");
            dialog.Dispose();
        };
        _dialogTimers.Add(timer);
        timer.Start();
    }

    private void DisposeDialogTimers()
    {
        foreach (var timer in _dialogTimers)
        {
            timer.Stop();
            timer.Dispose();
        }
        _dialogTimers.Clear();
    }

    private async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout, string what, int pollMs = 100)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            if (_form.IsDisposed) throw new InvalidOperationException("The main window was closed.");
            if (condition()) return;
            if (watch.Elapsed > timeout)
            {
                throw new TimeoutException($"Timed out after {timeout.TotalSeconds:0} s waiting for {what}. Status: {_form.StatusMessage}");
            }
            await Task.Delay(pollMs);
        }
    }

    private static async Task AwaitAsync(Task task, TimeSpan timeout, string what)
    {
        using var delayCts = new CancellationTokenSource();
        var finished = await Task.WhenAny(task, Task.Delay(timeout, delayCts.Token));
        await delayCts.CancelAsync();
        if (!ReferenceEquals(finished, task)) throw new TimeoutException($"Timed out after {timeout.TotalSeconds:0} s waiting for {what}.");
        await task;
    }

    /// <summary>Downloads the demo server's group list; a failure is logged and left to the group-list step.</summary>
    private async Task DownloadDemoGroupListAsync()
    {
        try
        {
            var server = _form.Session.Settings.Servers.First(s =>
                string.Equals(s.Name, DemoMode.ServerName, StringComparison.OrdinalIgnoreCase));
            await AwaitAsync(_form.Session.DownloadGroupListAsync(server), ShortTimeout, "the demo server's group list");
        }
        catch (Exception ex)
        {
            AppendLine("# group list download failed: " + OneLine(Describe(ex)));
        }
    }

    // ---- Lookups ----------------------------------------------------------------------------------------------------

    private List<GroupNodeInfo> DemoGroupNodes() =>
        _form.TreeControl.AllGroups
            .Where(g => string.Equals(g.Server.Name, DemoMode.ServerName, StringComparison.OrdinalIgnoreCase)
                        && DemoMode.Groups.Contains(g.Name, StringComparer.OrdinalIgnoreCase))
            .ToList();

    private GroupNodeInfo FindNode(string group) =>
        DemoGroupNodes().FirstOrDefault(g => string.Equals(g.Name, group, StringComparison.OrdinalIgnoreCase))
        ?? throw new InvalidOperationException($"{group} is not in the group tree.");

    private bool IsShown(string group) =>
        _form.CurrentGroup is { } shown && string.Equals(shown.Name, group, StringComparison.OrdinalIgnoreCase);

    private void RequireShown(string group)
    {
        if (!IsShown(group)) throw new InvalidOperationException($"{group} is not the shown group.");
    }

    private void SelectPost(PostItem post)
    {
        var list = _form.ListControl;
        list.Focus();
        if (!list.SelectPost(post, notifyNow: true)) throw new InvalidOperationException($"\"{post.Subject}\" could not be selected.");
    }

    private PostItem? FindZip()
    {
        var posts = _form.ListControl.VisiblePosts;
        return posts.FirstOrDefault(p => p.IsBinary && string.Equals(p.FileName, ZipName, StringComparison.OrdinalIgnoreCase))
               ?? posts.FirstOrDefault(p => p.IsBinary && p.Subject.Contains(ZipName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The first image of the "Sunset" set (lowest file index; list order for ties).</summary>
    private static PostItem? FirstSunsetPhoto(IReadOnlyList<PostItem> posts)
    {
        var photos = posts.Where(p => p.IsBinary && IsImageFile(p.FileName)).ToList();
        var sunset = photos.Where(p => p.Subject.Contains("sunset", StringComparison.OrdinalIgnoreCase)).ToList();
        if (sunset.Count > 0) photos = sunset;
        return photos.OrderBy(p => p.FileIndex > 0 ? p.FileIndex : int.MaxValue).FirstOrDefault();
    }

    private static bool IsImageFile(string? fileName) =>
        !string.IsNullOrEmpty(fileName) && ArticleContent.ImageExtensions.Contains(Path.GetExtension(fileName));

    private static bool ContainsHangul(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (int code in text)
        {
            // Hangul syllables, Jamo, compatibility Jamo.
            if (code is (>= 0xAC00 and <= 0xD7A3) or (>= 0x1100 and <= 0x11FF) or (>= 0x3130 and <= 0x318F)) return true;
        }
        return false;
    }

    /// <summary>True when the viewer shows <paramref name="post"/> in <paramref name="state"/>; throws when it shows an error.</summary>
    private static bool ShowsPost(ArticleViewer viewer, PostItem post, ViewerState state)
    {
        if (!ReferenceEquals(viewer.Post, post)) return false;
        if (viewer.State == ViewerState.Error) throw new InvalidOperationException("The Article tab shows an error (see the log).");
        return viewer.State == state;
    }

    // ---- autotest.log and watchdog ----------------------------------------------------------------------------------

    private void Record(string name, string? error, long elapsedMs)
    {
        _steps++;
        if (error is not null) _failed++;
        AppendLine(string.Join('\t', name, error is null ? "OK" : "FAIL",
            elapsedMs.ToString(CultureInfo.InvariantCulture), OneLine(error ?? "")));
        if (error is null) _form.Session.Log.Info("Autotest", $"{name}: OK ({elapsedMs} ms)");
        else _form.Session.Log.Warn("Autotest", $"{name}: FAIL ({elapsedMs} ms): {error}");
    }

    private void ResetLog()
    {
        lock (_logLock)
        {
            File.WriteAllText(_logPath,
                $"# {UiUtil.AppName} {UiUtil.Version} autotest, {DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}"
                + Environment.NewLine + "# step\tresult\telapsed_ms\terror" + Environment.NewLine, Utf8);
        }
    }

    private void AppendLine(string line)
    {
        lock (_logLock)
        {
            try
            {
                File.AppendAllText(_logPath, line + Environment.NewLine, Utf8);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                CrashLog.Write("Autotest", line);
            }
        }
    }

    private void StartWatchdog()
    {
        var timer = new System.Threading.Timer(OnWatchdog, null, WatchdogTime, Timeout.InfiniteTimeSpan);
        Interlocked.Exchange(ref s_watchdog, timer)?.Dispose();
    }

    // Thread-pool thread: works even when the UI thread hangs.
    private void OnWatchdog(object? state)
    {
        AppendLine($"# watchdog: not finished after {WatchdogTime.TotalMinutes:0} minutes, exit code 2");
        CrashLog.Report("Autotest", "The autotest watchdog fired; exiting with code 2.");
        Environment.Exit(2);
    }

    private static string Describe(Exception ex) =>
        ex is TimeoutException or InvalidOperationException ? ex.Message : $"{ex.GetType().Name}: {ex.Message}";

    private static string? Join(string? first, string? second) =>
        first is null ? second : second is null ? first : $"{first}; {second}";

    private static string OneLine(string text) => text.Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal)
        .Replace("\t", " ", StringComparison.Ordinal);
}
