using System.Collections.Concurrent;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Gleaner.Controls;
using Gleaner.Core.Common;
using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.Core.Nzb;
using Gleaner.Core.Services;
using Gleaner.Core.Storage;
using Gleaner.Demo;
using Gleaner.DemoServer;
using Gleaner.Dialogs;
using Gleaner.Shell;
using Gleaner.Util;
using Gleaner.Views;

namespace Gleaner.UiTests;

/// <summary>
/// The journeys of the autotest (steps 19 and on): whole workflows driven through keys, the command table, menus and
/// the dialogs, each step with real checks of the resulting state and a screenshot of the main window.
/// <list type="bullet">
/// <item>Dialogs shown through MainForm.ShowModal are answered by a script (<see cref="ExpectDialog{T}"/>): the
/// dialog is captured, then the script clicks its buttons like a user; a nested dialog is found in Application.OpenForms.</item>
/// <item>Native dialogs (message boxes, task dialogs, the common file dialogs) are answered by a watcher that looks for
/// visible "#32770" windows of the UI thread every 150 ms (<see cref="ExpectNative"/>); any other native dialog is
/// captured, closed and fails the step.</item>
/// <item>Every error the session log receives during a journey step fails the step.</item>
/// </list>
/// The demo server is shared with the app (<see cref="_server"/>): steps add articles to it to have something
/// new to fetch.
/// </summary>
internal sealed partial class AutotestRunner
{
    private const string ExtraGroup = "gleaner.test.autotest";
    private const string AutotestPoster = "Autotest <autotest@gleaner.invalid>";
    private const string NzbFileName = "autotest-pack.nzb";

    /// <summary>The name Save Selection as NZB suggests for the demo pack set (its title, as its download job is named).</summary>
    private const string PackNzbName = "Gleaner Demo Pack.nzb";

    /// <summary>Step 44: more selected rows than a rebuild changes at once (ArticleList.MaxSelectionChanges, 2,000).</summary>
    private const int BigSelection = 2_500;

    /// <summary>
    /// Step 46: the selected rows, more than a rebuild changes at once and fewer than half of the bulk group. They end 100
    /// rows before the end of the list: sorted the other way round, none of them is at a row selected before.
    /// </summary>
    private const int InputSelection = 2_100;
    private const int NativeIntervalMs = 150;
    private const int NativeSettleTicks = 3;
    private const int NativeMaxAttempts = 60;
    private const int NativeCloseTicks = 20;

    /// <summary>ArticleList paints deleted posts in this gray (its DeletedFore).</summary>
    private static readonly Color DeletedGray = Color.FromArgb(160, 160, 160);

    private readonly ConcurrentQueue<LogEntry> _journeyErrors = new();
    private readonly List<LogEntry> _journeyLog = new();
    private readonly Dictionary<IntPtr, NativeWindowState> _nativeWindows = new();
    private readonly List<string> _unexpectedNative = new();
    private System.Windows.Forms.Timer? _nativeTimer;
    private NativeExpectation? _nativeExpect;
    private DialogScript? _dialogScript;
    private bool _logAttached;
    private bool _scanning;
    private int _unexpectedNativeCount;
    private int _articleCounter;
    private string _journeyStep = "";

    // State handed from one journey step to the next.
    private GroupData? _textGroupBefore;
    private string? _undeletedKey;
    private string? _deletedKey;
    private (int Count, int Unread)? _textCounts;
    private Guid _packJobId;
    private Guid _sunsetJobId;
    private Guid _randomJobId;
    private Guid _noteJobId;
    private string[] _sunsetFiles = [];
    private string? _randomFile;
    private string? _noteFile;
    private string? _nzbPath;
    private FilterRule? _hideRule;
    private string? _hiddenPoster;
    private int _visibleBeforeHide;
    private GroupData? _extraGroup;

    private async Task RunJourneysAsync()
    {
        StartJourneyWatchers();
        try
        {
            await JourneyStepAsync("19-delete-post", DeletePostAsync);
            await JourneyStepAsync("20-show-deleted", ShowDeletedAsync);
            await JourneyStepAsync("21-undelete", UndeleteAsync);
            await JourneyStepAsync("22-mark-read-unread", MarkReadUnreadAsync);
            await JourneyStepAsync("23-next-unread", NextUnreadAsync);
            await JourneyStepAsync("24-select-whole-set", SelectWholeSetAsync);
            await JourneyStepAsync("25-options-ok", OptionsOkAsync);
            await JourneyStepAsync("26-options-text-preview", TextPreviewAfterOptionsAsync);
            await JourneyStepAsync("27-options-image-preview", ImagePreviewAfterOptionsAsync);
            await JourneyStepAsync("28-downloads-queue-paused", QueueWhilePausedAsync);
            await JourneyStepAsync("29-downloads-move", MoveJobAsync);
            await JourneyStepAsync("30-downloads-start", StartDownloadsAsync);
            await JourneyStepAsync("31-downloads-retry", RetryFinishedJobAsync);
            await JourneyStepAsync("32-downloads-remove-keep", RemoveKeepingFilesAsync);
            await JourneyStepAsync("33-downloads-remove-delete", RemoveDeletingFilesAsync);
            await JourneyStepAsync("34-downloads-clear-finished", ClearFinishedAsync);
            await JourneyStepAsync("35-nzb-save", SaveNzbAsync);
            await JourneyStepAsync("36-nzb-import", ImportNzbAsync);
            await JourneyStepAsync("37-hide-like-poster", HidePostsLikeThisAsync);
            await JourneyStepAsync("38-hide-rule-removed", RemoveHideRuleAsync);
            await JourneyStepAsync("39-get-all-no-prompt", GetAllBelowThresholdAsync);
            await JourneyStepAsync("40-get-all-prompt", GetAllAboveThresholdAsync);
            await JourneyStepAsync("41-server-edit-ok", EditServerWithoutChangesAsync);
            await JourneyStepAsync("42-server-edit-get-new", GetNewAfterServerEditAsync);
            await JourneyStepAsync("43-deleted-after-reopen", DeletedAfterReopenAsync);
            await JourneyStepAsync("44-big-selection-sort", BigSelectionSortAsync);
            await JourneyStepAsync("45-counts-state-locked", RefreshCountsWithLockedStateAsync);
            await JourneyStepAsync("46-big-selection-input", BigSelectionInputAsync);
            await JourneyStepAsync("47-click-during-rebuild", ClickDuringRebuildAsync);
            await JourneyStepAsync("48-shift-range-after-rebuild", ShiftRangeAfterRebuildAsync);
            await JourneyStepAsync("49-esc-article-load", CancelArticleLoadAsync);
            await JourneyStepAsync("50-unsubscribe-shown-group", UnsubscribeShownGroupAsync);
        }
        finally
        {
            StopJourneyWatchers();
            DeleteJourneyFolder();
        }
    }

    // ---- 19-21: Delete, Show Deleted Posts, Undelete -----------------------------------------------------------------

    /// <summary>Deletes two unread posts of the text group with the Delete key, one after the other.</summary>
    private async Task DeletePostAsync()
    {
        _form.SelectBottomTab(0);
        await OpenGroupAsync(DemoContent.TextGroup);
        var group = _form.CurrentGroup!;
        _textGroupBefore = group;
        var first = await DeleteOneUnreadPostAsync(group, exclude: null);
        _undeletedKey = KeyOf(first);
        var second = await DeleteOneUnreadPostAsync(group, exclude: first);
        _deletedKey = KeyOf(second);
    }

    private async Task<PostItem> DeleteOneUnreadPostAsync(GroupData group, PostItem? exclude)
    {
        var list = _form.ListControl;
        var viewer = _form.ViewerControl;
        await WaitUntilAsync(() => list.IsUpToDate, ShortTimeout, "the article list");
        var selected = list.PrimaryPost;
        var view = list.VisiblePosts;
        int index = -1;
        for (int i = 0; i < view.Count; i++)
        {
            var candidate = view[i];
            if (candidate.IsRead || candidate.HasFlag(PostFlags.Deleted) || ReferenceEquals(candidate, exclude)
                || ReferenceEquals(candidate, selected))
            {
                continue;
            }
            index = i;
            break;
        }
        if (index < 0) throw new InvalidOperationException($"{group.Name} has no unread post left to delete.");
        var post = view[index];
        // The row the selection moves to (MainForm.HideSelection: the next row, else the previous one).
        var expectedNext = index + 1 < view.Count ? view[index + 1] : index > 0 ? view[index - 1] : null;
        int unread = group.UnreadCount;
        int visible = list.VisibleCount;

        // Select and press Delete at once, as a quick keyboard user does: the selection has not settled yet, so the
        // post is still unread when it is deleted (a settled selection loads a text post and marks it read).
        list.Focus();
        if (!list.SelectPost(post)) throw new InvalidOperationException($"\"{post.Subject}\" could not be selected.");
        PressListKey(Keys.Delete, "Delete");
        if (!post.HasFlag(PostFlags.Deleted)) throw new InvalidOperationException($"\"{post.Subject}\" is not deleted after Delete.");
        if (!post.IsRead) throw new InvalidOperationException($"\"{post.Subject}\" is deleted but not marked read.");
        if (group.UnreadCount != unread - 1)
        {
            throw new InvalidOperationException(
                $"Deleting an unread post changed the unread count from {unread} to {group.UnreadCount} (expected {unread - 1}).");
        }
        ExpectStatus("1 post deleted (View > Show Deleted Posts lists it again).");

        await WaitUntilAsync(() => list.IsUpToDate && IndexOfVisible(post) < 0, ShortTimeout, "the deleted post to leave the list");
        if (list.VisibleCount != visible - 1)
        {
            throw new InvalidOperationException($"The list shows {list.VisibleCount} posts after the delete (expected {visible - 1}).");
        }
        if (expectedNext is not null)
        {
            await WaitUntilAsync(() => ReferenceEquals(list.PrimaryPost, expectedNext) && list.SelectedCount == 1, ShortTimeout,
                $"the selection to move to \"{expectedNext.Subject}\"");
            // The new selection settles: a text post is loaded (and read). Wait for it, so no read mark arrives later.
            await WaitUntilAsync(() => ReferenceEquals(viewer.Post, expectedNext)
                                       && viewer.State is ViewerState.Article or ViewerState.Details or ViewerState.Image or ViewerState.Error,
                ArticleTimeout, "the next post in the Article tab");
        }
        await WaitUntilAsync(() => TreeUnread(group) == group.UnreadCount, ShortTimeout,
            $"the tree to show {group.UnreadCount} unread posts for {group.Name}");
        if (TreeUnread(group) > unread - 1) throw new InvalidOperationException("The unread count in the tree did not drop.");
        return post;
    }

    private async Task ShowDeletedAsync()
    {
        var group = RequireCurrent(DemoContent.TextGroup);
        var undeleted = FindByKey(group, _undeletedKey, "first deleted");
        var deleted = FindByKey(group, _deletedKey, "second deleted");
        var list = _form.ListControl;
        if (list.ShowDeleted) throw new InvalidOperationException("View > Show Deleted Posts is on already.");
        int unread = group.UnreadCount;

        await AwaitAsync(_form.ExecuteCommandAsync("view.showDeleted"), ShortTimeout, "View > Show Deleted Posts");
        if (!list.ShowDeleted) throw new InvalidOperationException("View > Show Deleted Posts did not turn on.");
        ExpectStatus("Deleted posts are listed (grayed); Article > Undelete restores the selected ones.");
        await WaitUntilAsync(() => list.IsUpToDate, ShortTimeout, "the list with the deleted posts");
        foreach (var post in new[] { undeleted, deleted })
        {
            int index = IndexOfVisible(post);
            if (index < 0) throw new InvalidOperationException($"The deleted post \"{post.Subject}\" is not listed with Show Deleted Posts on.");
            var color = list.Items[index].ForeColor;
            if (color.ToArgb() != DeletedGray.ToArgb())
            {
                throw new InvalidOperationException($"The deleted post \"{post.Subject}\" is listed in {color}, not grayed.");
            }
        }
        if (group.UnreadCount != unread) throw new InvalidOperationException("Showing the deleted posts changed the unread count.");
        list.Focus();
    }

    private async Task UndeleteAsync()
    {
        var group = RequireCurrent(DemoContent.TextGroup);
        var undeleted = FindByKey(group, _undeletedKey, "first deleted");
        var deleted = FindByKey(group, _deletedKey, "second deleted");
        var list = _form.ListControl;
        var viewer = _form.ViewerControl;
        if (!list.ShowDeleted) throw new InvalidOperationException("View > Show Deleted Posts is off.");

        SelectPost(undeleted);
        await AwaitAsync(_form.ExecuteCommandAsync("article.undelete"), ShortTimeout, "Article > Undelete");
        if (undeleted.HasFlag(PostFlags.Deleted)) throw new InvalidOperationException($"\"{undeleted.Subject}\" is still deleted after Undelete.");
        if (!deleted.HasFlag(PostFlags.Deleted)) throw new InvalidOperationException("Undelete also restored a post that was not selected.");
        ExpectStatus("1 post undeleted.");
        await WaitUntilAsync(() => list.IsUpToDate, ShortTimeout, "the list after Undelete");
        int index = IndexOfVisible(undeleted);
        if (index < 0) throw new InvalidOperationException("The undeleted post is not listed.");
        if (list.Items[index].ForeColor.ToArgb() == DeletedGray.ToArgb())
        {
            throw new InvalidOperationException("The undeleted post is still grayed.");
        }

        // Show Deleted Posts off again: the post still deleted leaves the list, the undeleted one stays.
        await AwaitAsync(_form.ExecuteCommandAsync("view.showDeleted"), ShortTimeout, "View > Show Deleted Posts (off)");
        if (list.ShowDeleted) throw new InvalidOperationException("View > Show Deleted Posts did not turn off.");
        await WaitUntilAsync(() => list.IsUpToDate, ShortTimeout, "the list without the deleted posts");
        if (IndexOfVisible(deleted) >= 0) throw new InvalidOperationException("The deleted post is still listed with Show Deleted Posts off.");
        if (IndexOfVisible(undeleted) < 0) throw new InvalidOperationException("The undeleted post left the list with Show Deleted Posts off.");
        await WaitUntilAsync(() => ReferenceEquals(viewer.Post, undeleted) && viewer.State != ViewerState.Loading, ArticleTimeout,
            "the undeleted post in the Article tab");
        // Kept for the check after the group was closed and opened again (step 43).
        _textCounts = (group.Count, group.UnreadCount);
    }

    // ---- 22-24: read marks, Next Unread, Select Whole Set ------------------------------------------------------------

    private async Task MarkReadUnreadAsync()
    {
        _form.SelectBottomTab(0);
        await OpenGroupAsync(DemoContent.BinariesGroup);
        var group = _form.CurrentGroup!;
        var list = _form.ListControl;
        var post = FindFile("old-school.txt");
        if (post.IsRead) throw new InvalidOperationException("old-school.txt is read already (it should still be unread here).");
        SelectPost(post);
        await WaitUntilAsync(() => ReferenceEquals(_form.ViewerControl.Post, post), ShortTimeout, "the post details");
        int unread = group.UnreadCount;

        PressListKey(Keys.R, "R (Mark Read)");
        if (!post.IsRead) throw new InvalidOperationException("R did not mark the post read.");
        if (group.UnreadCount != unread - 1)
        {
            throw new InvalidOperationException($"Mark Read changed the unread count from {unread} to {group.UnreadCount} (expected {unread - 1}).");
        }
        ExpectStatus("1 post marked read.");
        if (RowFont(post).Bold) throw new InvalidOperationException("The post is still bold after Mark Read.");
        await WaitUntilAsync(() => TreeUnread(group) == unread - 1, ShortTimeout, $"the tree to show {unread - 1} unread posts");

        PressListKey(Keys.U, "U (Mark Unread)");
        if (post.IsRead) throw new InvalidOperationException("U did not mark the post unread.");
        if (group.UnreadCount != unread)
        {
            throw new InvalidOperationException($"Mark Unread changed the unread count to {group.UnreadCount} (expected {unread}).");
        }
        ExpectStatus("1 post marked unread.");
        if (!RowFont(post).Bold) throw new InvalidOperationException("The post is not bold after Mark Unread.");
        await WaitUntilAsync(() => TreeUnread(group) == unread, ShortTimeout, $"the tree to show {unread} unread posts");
    }

    /// <summary>N twice, starting on a read post that read posts follow: Next Unread has to skip them.</summary>
    private async Task NextUnreadAsync()
    {
        RequireCurrent(DemoContent.BinariesGroup);
        var list = _form.ListControl;
        var viewer = _form.ViewerControl;
        var view = list.VisiblePosts;
        int start = -1;
        for (int i = 0; i + 1 < view.Count; i++)
        {
            if (view[i].IsRead && view[i + 1].IsRead)
            {
                start = i;
                break;
            }
        }
        if (start < 0) throw new InvalidOperationException("No two read posts follow each other in the list.");
        SelectPost(view[start]);

        for (int press = 1; press <= 2; press++)
        {
            int from = IndexOfVisible(list.FocusedPost ?? throw new InvalidOperationException("No post has the focus."));
            var expected = ExpectedNextUnread(list.VisiblePosts, from)
                           ?? throw new InvalidOperationException("The list has no unread post.");
            PressListKey(Keys.N, "N (Next Unread)");
            if (!ReferenceEquals(list.PrimaryPost, expected) || list.SelectedCount != 1)
            {
                throw new InvalidOperationException(
                    $"Next Unread selected \"{list.PrimaryPost?.Subject}\" ({list.SelectedCount} selected), expected \"{expected.Subject}\".");
            }
            await WaitUntilAsync(() => ReferenceEquals(viewer.Post, expected)
                                       && viewer.State is ViewerState.Details or ViewerState.Article or ViewerState.Image,
                ArticleTimeout, $"\"{expected.Subject}\" in the Article tab (press {press} of 2)");
        }
        // The message of step 22 gave way when the command started: it is not this command's result.
        ExpectStatus("");
    }

    private static PostItem? ExpectedNextUnread(IReadOnlyList<PostItem> view, int from)
    {
        int n = view.Count;
        for (int k = 1; k <= n; k++)
        {
            var post = view[((from + k) % n + n) % n];
            if (!post.IsRead && !post.HasFlag(PostFlags.Deleted)) return post;
        }
        return null;
    }

    private Task SelectWholeSetAsync()
    {
        RequireCurrent(DemoContent.BinariesGroup);
        var list = _form.ListControl;
        var photo = FindFile("sunset-03.bmp");
        var set = SetOf(photo);
        if (set.Count < 2) throw new InvalidOperationException("The Sunset set has fewer than two visible files.");
        SelectPost(photo);
        if (list.SelectedCount != 1) throw new InvalidOperationException("More than one post is selected.");

        PressListKey(Keys.Control | Keys.Shift | Keys.A, "Ctrl+Shift+A (Select Whole Set)");
        var selected = list.GetSelectedPosts();
        if (!SameMembers(selected, set))
        {
            throw new InvalidOperationException($"Select Whole Set selected {selected.Length} posts ({string.Join(", ", selected.Select(p => p.FileName))}), "
                                                + $"expected the {set.Count} files of the set.");
        }
        ExpectStatus($"Added {UiUtil.N(set.Count - 1)} files of the same set(s) to the selection.");
        return Task.CompletedTask;
    }

    // ---- 25-27: Options > OK without changes, then previews ----------------------------------------------------------

    /// <summary>
    /// Options: OK refuses the download folder (spelled in capitals, with a trailing separator) as the NZB watch folder and
    /// shows the NZB tab; then OK without changes closes the dialog and leaves the settings as they were.
    /// </summary>
    private async Task OptionsOkAsync()
    {
        RequireCurrent(DemoContent.BinariesGroup);
        string before = SettingsJson();
        string downloads = _form.Session.Settings.DownloadFolder;
        // A missing folder is refused anyway, which would prove nothing about the download folder.
        if (!Directory.Exists(downloads)) throw new InvalidOperationException($"The download folder \"{downloads}\" does not exist.");
        var script = ExpectDialog<OptionsDialog>("25-options-ok-dialog", async (dialog, _) =>
        {
            var tabs = FindControls<TabControl>(dialog).Single();
            var nzbTab = tabs.TabPages.Cast<TabPage>().Single(p => p.Text == "NZB");
            var watchBox = FindControls<TextBox>(nzbTab).Single();
            string watchBefore = watchBox.Text;
            watchBox.Text = downloads.ToUpperInvariant() + Path.DirectorySeparatorChar;
            ClickButton(dialog, "OK");
            if (dialog.IsDisposed || !dialog.Visible || dialog.DialogResult != DialogResult.None)
            {
                throw new InvalidOperationException("OK accepted the download folder as the NZB watch folder.");
            }
            if (!ReferenceEquals(tabs.SelectedTab, nzbTab))
            {
                throw new InvalidOperationException($"OK refused the options on the {tabs.SelectedTab?.Text} tab, not the watch folder on the NZB tab.");
            }
            await Task.Delay(300); // the NZB tab and the error mark paint
            dialog.Refresh();
            WindowCapture.SavePng(dialog, Path.Combine(_folder, "25-options-watch-folder-refused.png"));
            watchBox.Text = watchBefore;
            ClickButton(dialog, "OK");
        });
        await AwaitAsync(_form.ExecuteCommandAsync("tools.options"), DialogTimeout, "Tools > Options");
        await FinishDialogAsync(script);
        string after = SettingsJson();
        if (!string.Equals(before, after, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Options > OK without changes changed the settings: " + DescribeJsonDifferences(before, after));
        }
        CheckFontsAlive("after Options > OK");
        _form.Refresh();
    }

    private async Task TextPreviewAfterOptionsAsync()
    {
        RequireCurrent(DemoContent.BinariesGroup);
        _form.SelectBottomTab(0);
        var list = _form.ListControl;
        var post = list.VisiblePosts.FirstOrDefault(p => !p.IsBinary && p.Subject.StartsWith("REQ:", StringComparison.Ordinal))
                   ?? list.VisiblePosts.FirstOrDefault(p => !p.IsBinary)
                   ?? throw new InvalidOperationException("No text post is in the list.");
        SelectPost(post);
        var viewer = _form.ViewerControl;
        await WaitUntilAsync(() => ShowsPost(viewer, post, ViewerState.Article), ArticleTimeout, "the text article");
        if (viewer.BodyText.Trim().Length == 0) throw new InvalidOperationException("The article body is empty.");
        _form.Refresh();
        CheckFontsAlive("while a text article is shown");
    }

    private async Task ImagePreviewAfterOptionsAsync()
    {
        RequireCurrent(DemoContent.BinariesGroup);
        var photo = FindFile("sunset-02.bmp");
        SelectPost(photo);
        await AwaitAsync(_form.ExecuteCommandAsync("article.preview"), ArticleTimeout, "the preview");
        var viewer = _form.ViewerControl;
        await WaitUntilAsync(() => ShowsPost(viewer, photo, ViewerState.Image) && viewer.HasImage, ShortTimeout, "the image");
        _form.Refresh();
        CheckFontsAlive("while an image is shown");
    }

    // ---- 28-34: the download queue -----------------------------------------------------------------------------------

    private async Task QueueWhilePausedAsync()
    {
        RequireCurrent(DemoContent.BinariesGroup);
        var downloads = _form.Session.Downloads;
        _packJobId = _queuedJobIds.FirstOrDefault();
        if (_packJobId == Guid.Empty || Job(_packJobId) is not { IsFinished: true })
        {
            throw new InvalidOperationException("The demo pack job of step 07 is not in the queue as a finished job.");
        }
        if (downloads.IsPaused) throw new InvalidOperationException("Downloading is paused already.");

        await AwaitAsync(_form.ExecuteCommandAsync("downloads.pause"), ShortTimeout, "Downloads > Pause");
        if (!downloads.IsPaused) throw new InvalidOperationException("Downloads > Pause did not pause downloading.");
        ExpectStatus("Downloading paused.");

        // A text post (a reply under the demo pack's subject, listed above the pack): Space queues nothing and the status bar
        // says why (not "Already queued."). Selected and queued at once, so the reply is not loaded (nor marked
        // read) before the next selection replaces it.
        var list = _form.ListControl;
        var reply = list.VisiblePosts.FirstOrDefault(p => !p.IsBinary && p.Subject.Contains(ZipName, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException("No text reply to the demo pack is in the list.");
        int queued = downloads.GetSnapshot().Count;
        list.Focus();
        if (!list.SelectPost(reply)) throw new InvalidOperationException($"\"{reply.Subject}\" could not be selected.");
        PressListKey(Keys.Space, "Space (Download) on a text post");
        if (_form.LastQueuedJobs.Count != 0 || downloads.GetSnapshot().Count != queued)
        {
            throw new InvalidOperationException($"Space on the text post \"{reply.Subject}\" queued something. Status: {_form.StatusMessage}");
        }
        ExpectStatus("Text posts are not downloaded: only binary posts are queued.");

        // A whole set: one file selected, Ctrl+Shift+A, Space.
        var photo = FindFile("sunset-02.bmp");
        var set = SetOf(photo);
        SelectPost(photo);
        PressListKey(Keys.Control | Keys.Shift | Keys.A, "Ctrl+Shift+A (Select Whole Set)");
        PressListKey(Keys.Space, "Space (Download)");
        var jobs = _form.LastQueuedJobs;
        if (jobs.Count != 1) throw new InvalidOperationException($"Queuing the Sunset set made {jobs.Count} jobs (expected 1). Status: {_form.StatusMessage}");
        _sunsetJobId = jobs[0].Id;
        ExpectStatusStart($"Queued {UiUtil.N(set.Count)} files in 1 job (");

        // A single file.
        var random = FindFile("random-data.bin");
        SelectPost(random);
        PressListKey(Keys.Space, "Space (Download)");
        jobs = _form.LastQueuedJobs;
        if (jobs.Count != 1) throw new InvalidOperationException($"Queuing random-data.bin made {jobs.Count} jobs (expected 1).");
        _randomJobId = jobs[0].Id;
        ExpectStatusStart("Queued 1 file in 1 job (");

        // Another single file (also saved straight into the download folder): removed with its file in step 33.
        var note = FindFile("old-school.txt");
        SelectPost(note);
        PressListKey(Keys.Space, "Space (Download)");
        jobs = _form.LastQueuedJobs;
        if (jobs.Count != 1) throw new InvalidOperationException($"Queuing old-school.txt made {jobs.Count} jobs (expected 1).");
        _noteJobId = jobs[0].Id;
        ExpectStatusStart("Queued 1 file in 1 job (");

        _form.SelectBottomTab(1);
        _form.RefreshDownloadsView();
        await WaitUntilAsync(() => JobRow(_sunsetJobId) >= 0 && JobRow(_randomJobId) >= 0 && JobRow(_noteJobId) >= 0, ShortTimeout,
            "the new jobs in the Downloads tab");
        // Paused: nothing may be downloaded meanwhile.
        await Task.Delay(1000);
        foreach (var id in new[] { _sunsetJobId, _randomJobId, _noteJobId })
        {
            var job = Job(id) ?? throw new InvalidOperationException("A queued job left the queue.");
            if (job.IsFinished || job.DoneBytes > 0)
            {
                throw new InvalidOperationException($"\"{job.Name}\" was downloaded while downloading was paused ({job.Status}, {job.DoneBytes} bytes).");
            }
        }
        if (Job(_sunsetJobId)!.FileCount != set.Count)
        {
            throw new InvalidOperationException($"The Sunset job has {Job(_sunsetJobId)!.FileCount} files (expected {set.Count}).");
        }
        await WaitUntilAsync(() => QueueToolbarItem("Start").Enabled && !QueueToolbarItem("Pause").Enabled, ShortTimeout,
            "Start enabled and Pause disabled in the Downloads toolbar");
    }

    /// <summary>The single-file job follows the set job; Move Up swaps them, Move Down swaps them back.</summary>
    private async Task MoveJobAsync()
    {
        _form.SelectBottomTab(1);
        var downloads = _form.Session.Downloads;
        List<Guid> Order() => downloads.GetSnapshot().Select(j => j.Id).ToList();
        var order = Order();
        int set = order.IndexOf(_sunsetJobId);
        int single = order.IndexOf(_randomJobId);
        if (set < 0 || single < 0) throw new InvalidOperationException("The jobs of step 28 are not in the queue.");
        if (single != set + 1) throw new InvalidOperationException($"The single-file job is at {single}, the set job at {set} (expected right after it).");

        SelectJobRow(_randomJobId);
        ClickQueueMenuItem("Move &Up");
        await WaitUntilAsync(() =>
        {
            var now = Order();
            return now.IndexOf(_randomJobId) == set && now.IndexOf(_sunsetJobId) == set + 1;
        }, ShortTimeout, "Move Up to put the single-file job before the set job");
        await WaitUntilAsync(() => JobRow(_randomJobId) == set && JobRow(_sunsetJobId) == set + 1
                                   && SelectedJobIds().SequenceEqual([_randomJobId]),
            ShortTimeout, "the Downloads list to show the new order with the moved job still selected");

        ClickQueueMenuItem("Move &Down");
        await WaitUntilAsync(() =>
        {
            var now = Order();
            return now.IndexOf(_sunsetJobId) == set && now.IndexOf(_randomJobId) == set + 1;
        }, ShortTimeout, "Move Down to put the single-file job back after the set job");
        await WaitUntilAsync(() => JobRow(_sunsetJobId) == set && JobRow(_randomJobId) == set + 1
                                   && SelectedJobIds().SequenceEqual([_randomJobId]),
            ShortTimeout, "the Downloads list to show the original order");
    }

    private async Task StartDownloadsAsync()
    {
        _form.SelectBottomTab(1);
        var downloads = _form.Session.Downloads;
        var start = QueueToolbarItem("Start");
        if (!start.Enabled) throw new InvalidOperationException("Start is disabled in the Downloads toolbar while paused.");
        start.PerformClick();
        await WaitUntilAsync(() => !downloads.IsPaused, ShortTimeout, "Start to resume downloading");
        await WaitUntilAsync(() => new[] { _sunsetJobId, _randomJobId, _noteJobId }.All(id => Job(id)?.IsFinished == true), DownloadTimeout,
            "the three jobs to finish", pollMs: 250);

        var sunset = Job(_sunsetJobId)!;
        var random = Job(_randomJobId)!;
        var note = Job(_noteJobId)!;
        foreach (var job in new[] { sunset, random, note })
        {
            if (job.Status != JobStatus.Completed) throw new InvalidOperationException($"\"{job.Name}\" ended {job.Status}: {job.Message}");
        }
        _sunsetFiles = ExistingOutputs(sunset);
        if (_sunsetFiles.Length != sunset.FileCount) throw new InvalidOperationException($"Only {_sunsetFiles.Length} of the {sunset.FileCount} Sunset files are on disk.");
        var randomFiles = ExistingOutputs(random);
        if (randomFiles.Length != 1) throw new InvalidOperationException("random-data.bin is not on disk.");
        _randomFile = randomFiles[0];
        // Settings.SaveSingleFilesFlat: a single data file goes straight into the download folder.
        if (!SamePath(Path.GetDirectoryName(_randomFile), _form.Session.Settings.DownloadFolder))
        {
            throw new InvalidOperationException($"random-data.bin was saved to \"{_randomFile}\", not into the download folder.");
        }
        var noteFiles = ExistingOutputs(note);
        if (noteFiles.Length != 1) throw new InvalidOperationException("old-school.txt is not on disk.");
        _noteFile = noteFiles[0];
        if (!SamePath(Path.GetDirectoryName(_noteFile), _form.Session.Settings.DownloadFolder))
        {
            throw new InvalidOperationException($"old-school.txt was saved to \"{_noteFile}\", not into the download folder.");
        }
        await WaitUntilAsync(() => QueueToolbarItem("Pause").Enabled && !QueueToolbarItem("Start").Enabled, ShortTimeout,
            "Pause enabled and Start disabled in the Downloads toolbar");
    }

    /// <summary>
    /// Retry is offered only for jobs that failed or finished with warnings: not for a completed job with nothing missing
    /// (random-data.bin), and not for the completed demo pack job whose missing article PAR2 repaired (post-processing it
    /// again could undo the cleanup after success). Views/JobRetry leaves that job alone also when
    /// called directly (Downloads > Retry Failed). A job that failed (its only article is missing) is retried: its
    /// segment is fetched again and it finishes again.
    /// </summary>
    private async Task RetryFinishedJobAsync()
    {
        _form.SelectBottomTab(1);
        _form.RefreshDownloadsView();
        var downloads = _form.Session.Downloads;
        await WaitUntilAsync(() => JobRow(_packJobId) >= 0 && JobRow(_randomJobId) >= 0, ShortTimeout, "the finished jobs in the list");

        SelectJobRow(_randomJobId);
        if (QueueMenuItem("R&etry").Enabled) throw new InvalidOperationException("Retry is offered for a completed job with nothing missing.");

        var pack = Job(_packJobId) ?? throw new InvalidOperationException("The demo pack job left the queue.");
        if (pack.Status != JobStatus.Completed) throw new InvalidOperationException($"The demo pack job is {pack.Status}, not completed.");
        if (pack.SegmentsMissing == 0) throw new InvalidOperationException("The demo pack job has no missing segment: its missing article was fetched.");
        var files = ExistingOutputs(pack);
        SelectJobRow(_packJobId);
        if (QueueMenuItem("R&etry").Enabled)
        {
            throw new InvalidOperationException($"Retry is offered for the completed demo pack job ({pack.SegmentsMissing} segment missing, repaired).");
        }
        var outcome = JobRetry.Retry(downloads, [_packJobId]);
        if (outcome != default) throw new InvalidOperationException($"Retry acted on the completed demo pack job: {JobRetry.Describe(outcome)}");
        await Task.Delay(500);
        var still = Job(_packJobId)!;
        if (still.Status != pack.Status || still.CompletedUtc != pack.CompletedUtc)
        {
            throw new InvalidOperationException($"The completed demo pack job changed after Retry: {still.Status} ({still.Message}).");
        }
        foreach (var file in files)
        {
            if (!File.Exists(file)) throw new InvalidOperationException($"\"{file}\" is gone after Retry.");
        }

        // A job that failed: the server does not have its only article.
        var missing = new DownloadFile
        {
            Subject = "Autotest retry - \"autotest-missing.bin\" yEnc (1/1)",
            Poster = AutotestPoster,
            PostedUtc = DateTime.UtcNow,
            FileName = "autotest-missing.bin",
        };
        missing.Groups.Add(DemoContent.BinariesGroup);
        missing.Segments.Add(new DownloadSegment
        {
            Number = 1,
            Bytes = 4096,
            MessageId = $"autotest.missing.{Environment.ProcessId}@gleaner.invalid",
        });
        const string FailedStatus = "Download autotest-missing: failed";
        var failedId = downloads.Enqueue("autotest-missing", [missing]).Id;
        try
        {
            await WaitUntilAsync(() => Job(failedId)?.IsFinished == true, DownloadTimeout, "the job of a missing article to fail", pollMs: 250);
            var failed = Job(failedId)!;
            if (failed.Status != JobStatus.Failed) throw new InvalidOperationException($"The job of a missing article ended {failed.Status}: {failed.Message}");
            await WaitUntilAsync(() => _form.StatusMessage.StartsWith(FailedStatus, StringComparison.Ordinal), ShortTimeout,
                "the failure in the status bar");
            _form.RefreshDownloadsView();
            await WaitUntilAsync(() => RowJob(failedId)?.Status == JobStatus.Failed, ShortTimeout, "the failed job in the list");
            SelectJobRow(failedId);
            var retry = QueueMenuItem("R&etry");
            if (!retry.Enabled) throw new InvalidOperationException("Retry is not offered for a failed job.");
            int mark = LogMark();
            retry.PerformClick();
            await WaitForLogAsync(e => e.Source == "Queue" && e.Message.StartsWith("Retrying 1 job", StringComparison.Ordinal), mark,
                ShortTimeout, "\"Retrying 1 job\" in the log");
            await WaitUntilAsync(() => Job(failedId) is { IsFinished: true } job && job.CompletedUtc != failed.CompletedUtc, DownloadTimeout,
                "the retried job to finish again", pollMs: 250);
            var again = Job(failedId)!;
            if (again.Status != JobStatus.Failed) throw new InvalidOperationException($"The retried job ended {again.Status}: {again.Message}");
            await WaitUntilAsync(() => _form.StatusMessage.StartsWith(FailedStatus, StringComparison.Ordinal), ShortTimeout,
                "the second failure in the status bar");
        }
        finally
        {
            downloads.RemoveJob(failedId, deleteFiles: false);
        }
        await WaitUntilAsync(() => Job(failedId) is null, ShortTimeout, "the failed job to leave the queue");
        await WaitUntilAsync(() => !_form.StatusMessage.StartsWith(FailedStatus, StringComparison.Ordinal), ShortTimeout,
            "the failure to leave the status bar with the job");
    }

    private async Task RemoveKeepingFilesAsync()
    {
        _form.SelectBottomTab(1);
        string file = _randomFile ?? throw new InvalidOperationException("Step 30 did not download random-data.bin.");
        if (Job(_randomJobId) is null) throw new InvalidOperationException("The random-data job is not in the queue.");
        SelectJobRow(_randomJobId);
        var remove = QueueMenuItem("&Remove...");
        if (!remove.Enabled) throw new InvalidOperationException("Remove is disabled.");
        var expect = ExpectNative(UiUtil.AppName, "32-downloads-remove-keep-dialog", (hwnd, _) => AnswerTaskDialog(hwnd, check: false));
        _form.BeginInvoke(new Action(remove.PerformClick));
        await WaitForNativeAsync(expect, "the Remove confirmation");
        await WaitUntilAsync(() => Job(_randomJobId) is null, ShortTimeout, "the job to leave the queue");
        // The removal cleans up in the background: give it time to (wrongly) delete the file.
        await Task.Delay(1500);
        EndNative(expect);
        if (!File.Exists(file)) throw new InvalidOperationException($"Remove without \"delete files\" deleted \"{file}\".");
    }

    /// <summary>
    /// The set job (own folder) and a single-file job (saved into the download folder itself) are removed together with
    /// their files: the files go, the emptied job folder goes, the download folder and every other file stay.
    /// </summary>
    private async Task RemoveDeletingFilesAsync()
    {
        _form.SelectBottomTab(1);
        var job = Job(_sunsetJobId) ?? throw new InvalidOperationException("The Sunset job is not in the queue.");
        if (Job(_noteJobId) is null) throw new InvalidOperationException("The old-school job is not in the queue.");
        if (_sunsetFiles.Length == 0 || _noteFile is null) throw new InvalidOperationException("Step 30 did not download the files.");
        string downloadFolder = _form.Session.Settings.DownloadFolder;
        string folder = job.Folder;
        if (SamePath(folder, downloadFolder)) throw new InvalidOperationException("The Sunset job has no folder of its own.");
        var others = new List<string>();
        if (_randomFile is { } random) others.Add(random);
        if (Job(_packJobId) is { } pack) others.AddRange(ExistingOutputs(pack));
        SelectJobRows(_sunsetJobId, _noteJobId);
        var remove = QueueMenuItem("Remove and De&lete Files...");
        if (!remove.Enabled) throw new InvalidOperationException("Remove and Delete Files is disabled.");
        var expect = ExpectNative(UiUtil.AppName, "33-downloads-remove-delete-dialog", (hwnd, _) => AnswerTaskDialog(hwnd, check: true));
        _form.BeginInvoke(new Action(remove.PerformClick));
        await WaitForNativeAsync(expect, "the Remove and Delete Files confirmation");
        await WaitUntilAsync(() => Job(_sunsetJobId) is null && Job(_noteJobId) is null, ShortTimeout, "the two jobs to leave the queue");
        await WaitUntilAsync(() => _sunsetFiles.All(f => !File.Exists(f)), ShortTimeout, "the Sunset files to be deleted");
        await WaitUntilAsync(() => !File.Exists(_noteFile), ShortTimeout, $"\"{_noteFile}\" to be deleted");
        await WaitUntilAsync(() => !Directory.Exists(folder), ShortTimeout, $"the emptied job folder \"{folder}\" to be removed");
        EndNative(expect);
        if (!Directory.Exists(downloadFolder)) throw new InvalidOperationException($"The download folder \"{downloadFolder}\" was deleted.");
        var gone = others.Where(f => !File.Exists(f)).ToList();
        if (gone.Count > 0) throw new InvalidOperationException($"Files of other jobs were deleted: {string.Join(", ", gone.Select(Path.GetFileName))}.");
    }

    private async Task ClearFinishedAsync()
    {
        _form.SelectBottomTab(1);
        _form.RefreshDownloadsView();
        var downloads = _form.Session.Downloads;
        var finished = downloads.GetSnapshot().Where(j => j.IsFinished).ToList();
        if (finished.Count == 0) throw new InvalidOperationException("No finished job is in the queue.");
        var files = finished.SelectMany(ExistingOutputs).ToList();
        var clear = QueueToolbarItem("Clear Finished");
        await WaitUntilAsync(() => clear.Enabled, ShortTimeout, "Clear Finished to be enabled");
        clear.PerformClick();
        await WaitUntilAsync(() => !downloads.GetSnapshot().Any(j => j.IsFinished), ShortTimeout, "the finished jobs to leave the queue");
        await Task.Delay(500);
        foreach (var file in files)
        {
            if (!File.Exists(file)) throw new InvalidOperationException($"Clear Finished deleted \"{file}\".");
        }
        await WaitUntilAsync(() => !clear.Enabled, ShortTimeout, "Clear Finished to be disabled with no finished job left");
    }

    // ---- 35-36: Save Selection as NZB, Import NZB --------------------------------------------------------------------

    private async Task SaveNzbAsync()
    {
        RequireCurrent(DemoContent.BinariesGroup);
        _form.SelectBottomTab(0);
        var list = _form.ListControl;
        var zip = FindZip() ?? throw new InvalidOperationException($"\"{ZipName}\" is not in the list.");
        SelectPost(zip);
        PressListKey(Keys.Control | Keys.Shift | Keys.A, "Ctrl+Shift+A (Select Whole Set)");
        var posts = list.GetSelectedPosts();
        if (!SameMembers(posts, SetOf(zip))) throw new InvalidOperationException("The demo pack set is not selected.");

        string folder = JourneyFolder();
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, NzbFileName);
        if (File.Exists(path)) File.Delete(path);
        string? suggestion = null;
        var expect = ExpectNative("Save Selection as NZB", "35-nzb-save-dialog", FileDialogAnswer(path, name => suggestion = name));
        await AwaitAsync(_form.ExecuteCommandAsync("file.saveNzb"), DialogTimeout, "File > Save Selection as NZB");
        EndNative(expect);
        AppendLine($"# {_journeyStep}: the file dialog suggested \"{suggestion}\" for the {posts.Length} files of the set");
        // Named after the set (the name its download job gets), not after whichever of its files is listed first.
        if (!string.Equals(suggestion, PackNzbName, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"The file dialog suggested \"{suggestion}\" for the demo pack set (expected \"{PackNzbName}\").");
        }
        if (!File.Exists(path)) throw new InvalidOperationException($"No NZB file was saved to \"{path}\". Status: {_form.StatusMessage}");
        ExpectStatus($"Saved {UiUtil.N(posts.Length)} posts to {NzbFileName}.");

        var document = NzbSerializer.Load(path);
        if (document.Files.Count != posts.Length)
        {
            throw new InvalidOperationException($"The NZB file lists {document.Files.Count} files (expected {posts.Length}).");
        }
        int segments = document.Files.Sum(f => f.Segments.Count);
        int parts = posts.Sum(p => p.PresentParts);
        if (segments != parts) throw new InvalidOperationException($"The NZB file lists {segments} segments (the posts have {parts}).");
        _nzbPath = path;
    }

    private async Task ImportNzbAsync()
    {
        string path = _nzbPath ?? throw new InvalidOperationException("Step 35 saved no NZB file.");
        var downloads = _form.Session.Downloads;
        var before = downloads.GetSnapshot().Select(j => j.Id).ToHashSet();
        var expect = ExpectNative("Import NZB", "36-nzb-import-dialog", FileDialogAnswer(path));
        await AwaitAsync(_form.ExecuteCommandAsync("file.importNzb"), DialogTimeout, "File > Import NZB");
        EndNative(expect);
        ExpectStatus("Imported 1 NZB file.");
        string name = Path.GetFileNameWithoutExtension(NzbFileName);
        var job = downloads.GetSnapshot().FirstOrDefault(j => !before.Contains(j.Id))
                  ?? throw new InvalidOperationException("Import NZB added no job.");
        if (!string.Equals(job.Name, name, StringComparison.Ordinal)) throw new InvalidOperationException($"The imported job is named \"{job.Name}\" (expected \"{name}\").");
        await WaitUntilAsync(() => Job(job.Id)?.IsFinished == true, DownloadTimeout, "the imported job to finish", pollMs: 250);
        var done = Job(job.Id)!;
        if (done.Status != JobStatus.Completed) throw new InvalidOperationException($"The imported job ended {done.Status}: {done.Message}");
        string archive = Path.Combine(done.Folder, ZipName);
        if (!File.Exists(archive)) throw new InvalidOperationException($"\"{archive}\" is missing after the imported job completed.");
        _form.RefreshDownloadsView();
    }

    // ---- 37-38: Hide Posts Like This, then remove the rule ------------------------------------------------------------

    private async Task HidePostsLikeThisAsync()
    {
        var group = RequireCurrent(DemoContent.BinariesGroup);
        _form.SelectBottomTab(0);
        var list = _form.ListControl;
        var settings = _form.Session.Settings;
        var photo = FindFile("sunset-03.bmp");
        string poster = photo.From;
        var all = group.GetPostsSnapshot();
        var posterPosts = all.Where(p => p.From == poster).ToList();
        int visiblePoster = list.VisiblePosts.Count(p => p.From == poster);
        if (visiblePoster != posterPosts.Count || visiblePoster < 2)
        {
            throw new InvalidOperationException($"{visiblePoster} of the poster's {posterPosts.Count} posts are listed (expected all, at least 2).");
        }
        string pattern = HidePatterns.ForFrom(photo);
        int matches = all.Count(p => HidePatterns.Matches(pattern, FilterField.From, p));
        if (matches != posterPosts.Count)
        {
            throw new InvalidOperationException($"The suggested pattern \"{pattern}\" matches {matches} posts, the poster has {posterPosts.Count}.");
        }
        _visibleBeforeHide = list.VisibleCount;
        _hiddenPoster = poster;
        int rulesBefore = settings.FilterRules.Count;
        string expectedCount = $"Matches {UiUtil.N(matches)} of {UiUtil.N(all.Length)} posts in this group.";
        SelectPost(photo);

        var script = ExpectDialog<HideRuleDialog>("37-hide-like-poster-dialog", async (dialog, capture) =>
        {
            // The dialog opens on the Subject field and counts its pattern first.
            Label? count = null;
            await WaitUntilAsync(() => (count = FindControls<Label>(dialog).FirstOrDefault(l => l.Text.StartsWith("Matches ", StringComparison.Ordinal))) is not null,
                ShortTimeout, "the match count of the Subject pattern");
            var field = FindControls<ComboBox>(dialog).Single();
            field.SelectedIndex = 1; // From
            var box = FindControls<TextBox>(dialog).Single();
            if (!string.Equals(box.Text, pattern, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"The From field suggests \"{box.Text}\" (expected \"{pattern}\").");
            }
            // The count restarts 300 ms after the edit; until then the label still shows the Subject count.
            string seen = "";
            try
            {
                await WaitUntilAsync(() => string.Equals(seen = count!.Text, expectedCount, StringComparison.Ordinal), TimeSpan.FromSeconds(5),
                    "the match count of the From pattern");
            }
            catch (TimeoutException)
            {
                throw new InvalidOperationException($"The dialog says \"{seen}\" (expected \"{expectedCount}\").");
            }
            capture();
            ClickButton(dialog, "OK");
        });
        await AwaitAsync(_form.ExecuteCommandAsync("article.hideLike"), DialogTimeout, "Article > Hide Posts Like This");
        await FinishDialogAsync(script);

        if (settings.FilterRules.Count != rulesBefore + 1) throw new InvalidOperationException("No filter rule was added.");
        var rule = settings.FilterRules[^1];
        if (rule.Field != FilterField.From || rule.Action != FilterAction.Hide || !rule.Enabled
            || !string.Equals(rule.Pattern, pattern, StringComparison.Ordinal) || !string.Equals(rule.GroupPattern, group.Name, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"The new rule is {rule.Action} {rule.Field} \"{rule.Pattern}\" in \"{rule.GroupPattern}\" "
                                                + $"(enabled: {rule.Enabled}); expected Hide From \"{pattern}\" in {group.Name}.");
        }
        _hideRule = rule;
        ExpectStatus("Filter rules applied.");
        await WaitUntilAsync(() => list.IsUpToDate, ShortTimeout, "the list after the new rule");
        if (list.VisiblePosts.Any(p => p.From == poster)) throw new InvalidOperationException("Posts of the poster are still listed.");
        if (list.VisibleCount != _visibleBeforeHide - visiblePoster)
        {
            throw new InvalidOperationException($"The list shows {list.VisibleCount} posts (expected {_visibleBeforeHide - visiblePoster}).");
        }
        if (posterPosts.Any(p => !p.HasFlag(PostFlags.Hidden))) throw new InvalidOperationException("Not every post of the poster is marked hidden.");
    }

    private async Task RemoveHideRuleAsync()
    {
        var group = RequireCurrent(DemoContent.BinariesGroup);
        var rule = _hideRule ?? throw new InvalidOperationException("Step 37 added no rule.");
        string poster = _hiddenPoster!;
        var list = _form.ListControl;
        var settings = _form.Session.Settings;
        bool Same(FilterRule r) => r.Field == rule.Field && r.Action == rule.Action
                                   && string.Equals(r.Pattern, rule.Pattern, StringComparison.Ordinal)
                                   && string.Equals(r.GroupPattern, rule.GroupPattern, StringComparison.Ordinal);

        var script = ExpectDialog<FilterRulesDialog>("38-hide-rule-removed-dialog", async (dialog, capture) =>
        {
            var rules = FindControls<ListView>(dialog).Single();
            var item = rules.Items.Cast<ListViewItem>().FirstOrDefault(i => i.Tag is FilterRule r && Same(r))
                       ?? throw new InvalidOperationException("The new rule is not in the Filter Rules list.");
            item.Selected = true;
            item.Focused = true;
            var remove = FindButton(dialog, "&Remove");
            await WaitUntilAsync(() => remove.Enabled, ShortTimeout, "Remove to be enabled");
            capture();
            remove.PerformClick();
            if (rules.Items.Cast<ListViewItem>().Any(i => i.Tag is FilterRule r && Same(r)))
            {
                throw new InvalidOperationException("The rule is still listed after Remove.");
            }
            ClickButton(dialog, "OK");
        });
        await AwaitAsync(_form.ExecuteCommandAsync("view.filterRules"), DialogTimeout, "View > Filter Rules");
        await FinishDialogAsync(script);

        if (settings.FilterRules.Any(Same)) throw new InvalidOperationException("The rule is still in the settings after Remove and OK.");
        ExpectStatus("Filter rules applied.");
        await WaitUntilAsync(() => list.IsUpToDate, ShortTimeout, "the list after removing the rule");
        var posterPosts = group.GetPostsSnapshot().Where(p => p.From == poster).ToList();
        if (posterPosts.Any(p => p.HasFlag(PostFlags.Hidden))) throw new InvalidOperationException("Posts of the poster are still marked hidden.");
        int shown = list.VisiblePosts.Count(p => p.From == poster);
        if (shown != posterPosts.Count) throw new InvalidOperationException($"{shown} of the poster's {posterPosts.Count} posts are listed again.");
        if (list.VisibleCount != _visibleBeforeHide)
        {
            throw new InvalidOperationException($"The list shows {list.VisibleCount} posts (before the rule: {_visibleBeforeHide}).");
        }
    }

    // ---- 39-40: Get All with and without the confirmation ------------------------------------------------------------

    /// <summary>Three new articles, far below the prompt threshold: Get All fetches them without asking.</summary>
    private async Task GetAllBelowThresholdAsync()
    {
        _form.SelectBottomTab(0);
        await OpenGroupAsync(DemoContent.BulkGroup);
        var group = _form.CurrentGroup!;
        int count = group.Count;
        var added = AddArticles(DemoContent.BulkGroup, 3, "Get All below the threshold");
        var (uncached, threshold) = await ProbeUncachedAsync(group);
        if (uncached != 3) throw new InvalidOperationException($"The probe reports {uncached} uncached headers (expected 3).");
        if (uncached > threshold) throw new InvalidOperationException($"The threshold {threshold} is below 3.");

        _form.SuppressPrompts = false; // a confirmation would show (and fail the step)
        try
        {
            await AwaitAsync(_form.ExecuteCommandAsync("group.getAll"), GroupTimeout, "Get All");
        }
        finally
        {
            _form.SuppressPrompts = true;
        }
        await WaitUntilAsync(() => !_form.IsGroupBusy && _form.ListControl.IsUpToDate, GroupTimeout, "the fetched headers in the list");
        if (group.Count != count + 3) throw new InvalidOperationException($"Get All fetched {group.Count - count} headers (expected 3). Status: {_form.StatusMessage}");
        ExpectStatus($"{group.Name}: 3 new headers.");
        ExpectListed(added);
    }

    /// <summary>
    /// Twelve new articles with the prompt threshold lowered to 10: Get All asks with the question of the Get Headers
    /// dialog. No fetches nothing; Yes fetches the twelve.
    /// </summary>
    private async Task GetAllAboveThresholdAsync()
    {
        var group = RequireCurrent(DemoContent.BulkGroup);
        var settings = _form.Session.Settings;
        int count = group.Count;
        var added = AddArticles(DemoContent.BulkGroup, 12, "Get All above the threshold");
        int savedThreshold = settings.HeaderPromptThreshold;
        settings.HeaderPromptThreshold = 10;
        _form.SuppressPrompts = false;
        try
        {
            var (uncached, threshold) = await ProbeUncachedAsync(group);
            if (uncached != 12) throw new InvalidOperationException($"The probe reports {uncached} uncached headers (expected 12).");
            if (uncached <= threshold) throw new InvalidOperationException($"The threshold {threshold} is not below 12.");
            string question = GetHeadersDialog.FetchAllQuestion(uncached);
            string title = $"{UiUtil.AppName} - {GetHeadersDialog.FetchAllTitle}";

            var no = ExpectNative(title, "40-get-all-prompt-no", (hwnd, _) => AnswerMessageBox(hwnd, IDNO));
            await AwaitAsync(_form.ExecuteCommandAsync("group.getAll"), GroupTimeout, "Get All (answered No)");
            EndNative(no);
            ExpectMessage(no, question);
            if (group.Count != count) throw new InvalidOperationException($"Get All answered No still fetched {group.Count - count} headers.");
            ExpectStatus($"{group.Name}: header download skipped.");

            var yes = ExpectNative(title, "40-get-all-prompt-yes", (hwnd, _) => AnswerMessageBox(hwnd, IDYES));
            await AwaitAsync(_form.ExecuteCommandAsync("group.getAll"), GroupTimeout, "Get All (answered Yes)");
            EndNative(yes);
            ExpectMessage(yes, question);
            await WaitUntilAsync(() => !_form.IsGroupBusy && _form.ListControl.IsUpToDate, GroupTimeout, "the fetched headers in the list");
            if (group.Count != count + 12) throw new InvalidOperationException($"Get All answered Yes fetched {group.Count - count} headers (expected 12).");
            ExpectStatus($"{group.Name}: 12 new headers.");
            ExpectListed(added);
        }
        finally
        {
            settings.HeaderPromptThreshold = savedThreshold;
            _form.SuppressPrompts = true;
        }
    }

    private async Task<(long Uncached, long Threshold)> ProbeUncachedAsync(GroupData group)
    {
        var probe = await _form.Session.ProbeGroupAsync(group.Server, group.Name);
        return (GetHeadersDialog.EstimateUncached(group, probe), GetHeadersDialog.LargeFetchThreshold(_form.Session.Settings));
    }

    // ---- 41-43: Servers > Edit > OK, the open group fetches; the deletion after closing the text group ---------------

    /// <summary>
    /// Opens a fourth group (created on the demo server: the oldest loaded group, gleaner.test.text, is closed for it),
    /// then Server > Servers > Edit... > OK > OK without changes.
    /// </summary>
    private async Task EditServerWithoutChangesAsync()
    {
        _form.SelectBottomTab(0);
        var server = DemoServerConfig();
        AddArticles(ExtraGroup, 3, "a fourth group");
        _form.Session.Subscribe(server, ExtraGroup);
        await WaitUntilAsync(() => _form.TreeControl.Find(server.Id, ExtraGroup) is not null, ShortTimeout, $"{ExtraGroup} in the tree");
        await OpenNodeAsync(_form.TreeControl.Find(server.Id, ExtraGroup)!);
        var group = _form.CurrentGroup!;
        _extraGroup = group;
        if (group.Count != 3) throw new InvalidOperationException($"{ExtraGroup} shows {group.Count} posts (expected 3).");
        if (!ReferenceEquals(group.Server, server)) throw new InvalidOperationException("The open group does not use the live server settings.");

        string before = JsonSerializer.Serialize(server, JsonStore.Options);
        var script = ExpectDialog<ServersDialog>("41-server-edit-servers-dialog", async (dialog, _) =>
        {
            var edit = FindButton(dialog, "&Edit...");
            if (!edit.Enabled) throw new InvalidOperationException("Edit... is disabled (no server selected).");
            var nested = AnswerNestedDialogAsync<ServerEditDialog>("41-server-edit-dialog", editor =>
            {
                if (!string.Equals(editor.Server.Name, DemoMode.ServerName, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"Edit... opened \"{editor.Server.Name}\".");
                }
                ClickButton(editor, "OK");
            });
            edit.PerformClick(); // modal: returns once the edit dialog closed
            await nested;
            ClickButton(dialog, "OK");
        });
        await AwaitAsync(_form.ExecuteCommandAsync("server.servers"), DialogTimeout, "Server > Servers");
        await FinishDialogAsync(script);

        if (!ReferenceEquals(_form.Session.Settings.FindServer(server.Id), server))
        {
            throw new InvalidOperationException("OK in the Servers dialog replaced the live server instance.");
        }
        string after = JsonSerializer.Serialize(server, JsonStore.Options);
        if (!string.Equals(before, after, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Edit > OK > OK without changes changed the server: " + DescribeJsonDifferences(before, after));
        }
        if (!ReferenceEquals(_form.CurrentGroup, group) || !IsShown(ExtraGroup)) throw new InvalidOperationException($"{ExtraGroup} is no longer shown.");
    }

    private async Task GetNewAfterServerEditAsync()
    {
        var group = _extraGroup ?? throw new InvalidOperationException("Step 41 opened no group.");
        RequireShown(ExtraGroup);
        int count = group.Count;
        var article = AddArticles(ExtraGroup, 1, "after the server edit")[0];
        await AwaitAsync(_form.ExecuteCommandAsync("group.getNew"), GroupTimeout, "Group > Get New Headers");
        await WaitUntilAsync(() => !_form.IsGroupBusy && _form.ListControl.IsUpToDate, GroupTimeout, "the new header in the list");
        if (group.Count != count + 1)
        {
            throw new InvalidOperationException($"Get New after the server edit fetched {group.Count - count} headers (expected 1). Status: {_form.StatusMessage}");
        }
        ExpectStatus($"{ExtraGroup}: 1 new header.");
        ExpectListed([article]);
    }

    /// <summary>
    /// gleaner.test.text was closed when the fourth group opened (three groups stay loaded): its stored counts, and after
    /// opening it again its posts, still show the deletion of step 19 and the undelete of step 21.
    /// </summary>
    private async Task DeletedAfterReopenAsync()
    {
        var before = _textGroupBefore ?? throw new InvalidOperationException("Step 19 did not open gleaner.test.text.");
        var counts = _textCounts ?? throw new InvalidOperationException("Step 21 did not finish.");
        var stored = _form.Session.GetGroupCounts(before.Server, DemoContent.TextGroup);
        if (stored.Total != counts.Count || stored.Unread != counts.Unread)
        {
            throw new InvalidOperationException($"After closing, gleaner.test.text has {stored.Total} posts / {stored.Unread} unread stored "
                                                + $"(shown before closing: {counts.Count} / {counts.Unread}).");
        }

        _form.SelectBottomTab(0);
        await OpenGroupAsync(DemoContent.TextGroup);
        var group = _form.CurrentGroup!;
        if (ReferenceEquals(group, before)) throw new InvalidOperationException("gleaner.test.text was not closed meanwhile (still the same instance).");
        var deleted = FindByKey(group, _deletedKey, "deleted");
        var undeleted = FindByKey(group, _undeletedKey, "undeleted");
        if (!deleted.HasFlag(PostFlags.Deleted))
        {
            throw new InvalidOperationException($"\"{deleted.Subject}\" is no longer deleted after the group was closed and opened again.");
        }
        if (undeleted.HasFlag(PostFlags.Deleted)) throw new InvalidOperationException($"\"{undeleted.Subject}\" is deleted again after reopening.");
        if (IndexOfVisible(deleted) >= 0) throw new InvalidOperationException("The deleted post is listed after reopening.");
        if (IndexOfVisible(undeleted) < 0) throw new InvalidOperationException("The undeleted post is not listed after reopening.");
        if (group.Count != counts.Count || group.UnreadCount != counts.Unread)
        {
            throw new InvalidOperationException($"After reopening: {group.Count} posts / {group.UnreadCount} unread (before closing: {counts.Count} / {counts.Unread}).");
        }
        await WaitUntilAsync(() => TreeUnread(group) == group.UnreadCount, ShortTimeout, "the tree to show the unread count");
    }

    // ---- 44: a big selection survives sorting ------------------------------------------------------------------------

    /// <summary>
    /// The newest 2,500 posts of the bulk group selected (more rows than a rebuild changes at once), then sorted by
    /// subject and back by date. The whole selection is kept (not shrunk to the focused post): at once for its
    /// readers (commands, status bar), and in the list control when the background restore has finished. The focused
    /// post stays focused, and rows Ctrl+clicked while the restore runs keep their new state.
    /// </summary>
    private async Task BigSelectionSortAsync()
    {
        _form.SelectBottomTab(0);
        await OpenGroupAsync(DemoContent.BulkGroup);
        var list = _form.ListControl;
        string column = list.SortColumn;
        bool descending = list.SortDescending;
        var view = list.VisiblePosts.ToArray();
        if (view.Length < 2 * BigSelection) throw new InvalidOperationException($"The bulk group lists only {view.Length} posts.");

        var focus = view[0];
        if (!list.SelectPost(focus)) throw new InvalidOperationException("The first post of the bulk group could not be selected.");
        var select = new NativeMethods.LVITEM { mask = NativeMethods.LVIF_STATE, state = NativeMethods.LVIS_SELECTED, stateMask = NativeMethods.LVIS_SELECTED };
        for (int row = 1; row < BigSelection; row++) NativeMethods.SendMessage(list.Handle, NativeMethods.LVM_SETITEMSTATE, row, ref select);
        var expected = new HashSet<PostItem>(list.GetSelectedPosts(), ReferenceEqualityComparer.Instance);
        if (expected.Count != BigSelection) throw new InvalidOperationException($"{expected.Count} posts are selected (expected {BigSelection}).");
        try
        {
            list.SetSort(PostColumns.Subject, false);
            ExpectWholeSelection(list, expected, focus, "sorted by subject");
            focus = CtrlClickVisibleRows(list, expected, focus);
            ExpectWholeSelection(list, expected, focus, "after the Ctrl+clicks during the restore");
            await ExpectControlSelectionAsync(list, expected, "sorted by subject");

            list.SetSort(column, descending);
            ExpectWholeSelection(list, expected, focus, "sorted back by date");
            await ExpectControlSelectionAsync(list, expected, "sorted back by date");
        }
        finally
        {
            if (list.SortColumn != column || list.SortDescending != descending) list.SetSort(column, descending);
        }
    }

    /// <summary>Right after a rebuild: the selection's readers report all of it while the control catches up.</summary>
    private void ExpectWholeSelection(ArticleList list, HashSet<PostItem> expected, PostItem focus, string when)
    {
        if (!list.IsUpToDate) throw new InvalidOperationException($"The list was not rebuilt at once ({when}).");
        if (!list.IsRestoringSelection)
        {
            throw new InvalidOperationException($"{expected.Count} selected posts were put back at once ({when}): the background restore did not run.");
        }
        int inControl = list.SelectedIndices.Count;
        if (list.SelectedCount != expected.Count || !expected.SetEquals(list.GetSelectedPosts()))
        {
            throw new InvalidOperationException($"{list.SelectedCount} posts are selected {when} (expected {expected.Count}).");
        }
        if (!ReferenceEquals(list.FocusedPost, focus) || !ReferenceEquals(list.PrimaryPost, focus))
        {
            throw new InvalidOperationException($"The focused post changed ({when}): \"{list.FocusedPost?.Subject}\".");
        }
        AppendLine($"# {_journeyStep}: {when}: {expected.Count} posts selected, {inControl} of them in the control so far");
    }

    /// <summary>
    /// Ctrl+clicks a selected row on screen (not the focused one), then a row that is not selected: the first is
    /// deselected, the second selected. Returns the post clicked last, focused now.
    /// </summary>
    private static PostItem CtrlClickVisibleRows(ArticleList list, HashSet<PostItem> expected, PostItem focus)
    {
        var view = list.VisiblePosts;
        int top = list.TopItem?.Index ?? 0;
        int count = (int)NativeMethods.SendMessage(list.Handle, NativeMethods.LVM_GETCOUNTPERPAGE, IntPtr.Zero, IntPtr.Zero);
        int on = -1, off = -1;
        for (int row = top; row < Math.Min(view.Count, top + count); row++)
        {
            bool wanted = expected.Contains(view[row]);
            if (on < 0 && wanted && !ReferenceEquals(view[row], focus) && list.SelectedIndices.Contains(row)) on = row;
            if (off < 0 && !wanted) off = row;
        }
        if (on < 0 || off < 0) throw new InvalidOperationException($"Rows {top}-{top + count} do not show both selected and other posts.");
        ClickListRow(list, on, Keys.Control);
        ClickListRow(list, off, Keys.Control);
        expected.Remove(view[on]);
        expected.Add(view[off]);
        return view[off];
    }

    /// <summary>Once the background restore has finished, the control itself holds exactly the selection.</summary>
    private async Task ExpectControlSelectionAsync(ArticleList list, HashSet<PostItem> expected, string when)
    {
        long started = Environment.TickCount64;
        await WaitUntilAsync(() => !list.IsRestoringSelection, ShortTimeout, $"the selection to be restored ({when})");
        var view = list.VisiblePosts;
        var inControl = list.SelectedIndices.Cast<int>().Select(row => view[row]).ToList();
        if (inControl.Count != expected.Count || !expected.SetEquals(inControl))
        {
            throw new InvalidOperationException($"The list control holds {inControl.Count} selected rows {when} (expected the {expected.Count} posts).");
        }
        AppendLine($"# {_journeyStep}: {when}: the control holds all {expected.Count} posts after about {Environment.TickCount64 - started} ms");
    }

    // ---- 45: Refresh Counts while a group's saved state is held by another program -----------------------------------

    /// <summary>
    /// The saved state of a subscribed group that is not loaded is held open (no sharing) during Group > Refresh All
    /// Counts. That group fails as a local file problem ("cannot be read"), not as a connection failure, and the server's
    /// other groups (checked after it: it sorts first) are still checked instead of being skipped as unreachable.
    /// </summary>
    private async Task RefreshCountsWithLockedStateAsync()
    {
        const string Locked = "aaa.gleaner.autotest.locked";
        var server = DemoServerConfig();
        AddArticles(Locked, 1, "a group whose state file is held open");
        _form.Session.Subscribe(server, Locked);
        await WaitUntilAsync(() => _form.TreeControl.Find(server.Id, Locked) is not null, ShortTimeout, $"{Locked} in the tree");
        int targets = _form.TreeControl.AllGroups.Count(g => g.Server.Enabled);
        string path = _form.Session.Paths.GetGroupStateFile(server.Id, Locked);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        int mark = LogMark();
        try
        {
            using (new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                await AwaitAsync(_form.ExecuteCommandAsync("group.refreshCounts"), GroupTimeout, "Group > Refresh All Counts");
            }
            ExpectStatusStart($"Checked {UiUtil.Count(targets - 1, "group")}: ");
            if (!_form.StatusMessage.EndsWith(", 1 failed (see the log).", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"The status bar says \"{_form.StatusMessage}\" (expected one failed group).");
            }
            var line = await WaitForLogAsync(e => e.Source == "UI" && e.Message.StartsWith(Locked + ": ", StringComparison.Ordinal)
                                                  && !e.Message.Contains("counts not available", StringComparison.Ordinal),
                mark, ShortTimeout, $"the warning about {Locked}");
            AppendLine($"# {_journeyStep}: {line.Message}");
            if (!line.Message.Contains("cannot be read", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"The warning does not say that the state file cannot be read: {line.Message}");
            }
            List<LogEntry> connection;
            lock (_journeyLog) connection = _journeyLog.Skip(mark).Where(e => e.Message.Contains("connection failed", StringComparison.OrdinalIgnoreCase)).ToList();
            if (connection.Count > 0) throw new InvalidOperationException($"A connection failure was reported: {connection[0].Message}");
        }
        finally
        {
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
                // Left for the unsubscribe below.
            }
            _form.Session.Unsubscribe(server, Locked, deleteCache: true);
        }
    }

    // ---- 46: clicks and keys while a big selection is being restored -------------------------------------------------

    /// <summary>
    /// Clicks and keys the list control handles while the background restore of a big selection runs, before the restore
    /// has told the control about the selected rows off screen (input that waited in the queue during the rebuild comes
    /// before the restore's first slice). Each time the selection is sorted the other way round, and the screen then shows
    /// the rows that were on top: none or one of them selected. Input that selects something new replaces the whole
    /// selection, input that adds to it adds to all of it:
    /// <list type="bullet">
    /// <item>a plain click on a post selects only that post, also while the control holds no selected row to clear and
    /// so reports no change;</item>
    /// <item>the Up key selects only the post it moves to;</item>
    /// <item>a plain click on the one selected post on screen selects only that post;</item>
    /// <item>Ctrl+Shift+click adds the range from the selection mark, a selected post off screen, to the whole selection,
    /// also before the control knows that the mark is selected.</item>
    /// </list>
    /// </summary>
    private async Task BigSelectionInputAsync()
    {
        _form.SelectBottomTab(0);
        await OpenGroupAsync(DemoContent.BulkGroup);
        var list = _form.ListControl;
        string column = list.SortColumn;
        bool descending = list.SortDescending;
        int count = list.VisiblePosts.Count;
        if (count < 2 * BigSelection) throw new InvalidOperationException($"The bulk group lists only {count} posts.");
        int first = count - 100 - InputSelection;
        int[] selection = Enumerable.Range(first, InputSelection).ToArray();
        try
        {
            var old = await SelectRowsAsync(list, selection, focus: 0);
            SortTheOtherWay(list, "a plain click", inControl: 0);
            ClickListRow(list, IndexOfVisible(old[5]));
            ExpectOnlySelected(list, old[5], "after a plain click");

            old = await SelectRowsAsync(list, selection, focus: 0);
            SortTheOtherWay(list, "the Up key", inControl: 0);
            var above = list.VisiblePosts[IndexOfVisible(old[0]) - 1];
            SendListKey(list, Keys.Up);
            ExpectOnlySelected(list, above, "after the Up key");

            old = await SelectRowsAsync(list, [3, .. selection], focus: 0);
            SortTheOtherWay(list, "a plain click on the selected post on screen", inControl: 1);
            ClickListRow(list, IndexOfVisible(old[3]));
            ExpectOnlySelected(list, old[3], "after a plain click on the selected post on screen");

            old = await SelectRowsAsync(list, selection, focus: first);
            var expected = new HashSet<PostItem>(list.GetSelectedPosts(), ReferenceEqualityComparer.Instance);
            SortTheOtherWay(list, "Ctrl+Shift+click", inControl: null);
            int mark = IndexOfVisible(old[first]), clicked = IndexOfVisible(old[5]);
            if (IsOnScreen(list, mark)) throw new InvalidOperationException("The selection mark is on screen before Ctrl+Shift+click.");
            for (int row = Math.Min(mark, clicked); row <= Math.Max(mark, clicked); row++) expected.Add(list.VisiblePosts[row]);
            ClickListRow(list, clicked, Keys.Control | Keys.Shift);
            ExpectWholeSelection(list, expected, old[5], "after Ctrl+Shift+click");
            await ExpectControlSelectionAsync(list, expected, "after Ctrl+Shift+click");
        }
        finally
        {
            // One post selected (a restore still running ends), sorted as before.
            if (list.VisiblePosts.Count > 0) list.SelectPost(list.VisiblePosts[0]);
            if (list.SortColumn != column || list.SortDescending != descending) list.SetSort(column, descending);
        }
    }

    /// <summary>
    /// Selects <paramref name="rows"/> of the list in its order now, with the focus and the selection mark on row
    /// <paramref name="focus"/> and the first row on top. Returns that order.
    /// </summary>
    private async Task<PostItem[]> SelectRowsAsync(ArticleList list, int[] rows, int focus)
    {
        await WaitUntilAsync(() => !list.IsRestoringSelection, ShortTimeout, "the last selection to be restored");
        var view = list.VisiblePosts.ToArray();
        list.Focus();
        SetRowState(list, -1, 0, NativeMethods.LVIS_SELECTED);
        foreach (int row in rows) SetRowState(list, row, NativeMethods.LVIS_SELECTED, NativeMethods.LVIS_SELECTED);
        SetRowState(list, focus, NativeMethods.LVIS_FOCUSED, NativeMethods.LVIS_FOCUSED);
        NativeMethods.SendMessage(list.Handle, NativeMethods.LVM_SETSELECTIONMARK, IntPtr.Zero, focus);
        list.EnsureVisible(0);
        if (list.SelectedCount != rows.Length || !ReferenceEquals(list.FocusedPost, view[focus]))
        {
            throw new InvalidOperationException($"{list.SelectedCount} posts are selected (expected {rows.Length}), \"{list.FocusedPost?.Subject}\" is focused.");
        }
        return view;
    }

    /// <summary>
    /// Sorts the list the other way round: the rebuild puts the selection back in the background, and the screen shows the
    /// end of the new order (the rows that were on top). The list control holds <paramref name="inControl"/> selected rows
    /// at that moment (null: not checked).
    /// </summary>
    private void SortTheOtherWay(ArticleList list, string what, int? inControl)
    {
        var focus = list.FocusedPost;
        list.SetSort(list.SortColumn, !list.SortDescending);
        if (!list.IsUpToDate || !list.IsRestoringSelection)
        {
            throw new InvalidOperationException($"Sorting {list.SelectedCount} selected posts the other way round did not start a background restore (before {what}).");
        }
        if (!ReferenceEquals(list.FocusedPost, focus)) throw new InvalidOperationException($"The focused post changed when sorting (before {what}).");
        int held = list.SelectedIndices.Count;
        if (inControl is { } expected && held != expected)
        {
            throw new InvalidOperationException($"The list control holds {held} selected rows before {what} (expected {expected}).");
        }
        AppendLine($"# {_journeyStep}: before {what}: {list.SelectedCount} posts selected, {held} of them in the control");
    }

    /// <summary>The input replaced the whole selection: only <paramref name="post"/> is selected and focused, also in the control.</summary>
    private void ExpectOnlySelected(ArticleList list, PostItem post, string when)
    {
        var view = list.VisiblePosts;
        var selected = list.GetSelectedPosts();
        var inControl = list.SelectedIndices.Cast<int>().Select(row => view[row]).ToArray();
        if (list.IsRestoringSelection || selected.Length != 1 || !ReferenceEquals(selected[0], post)
            || inControl.Length != 1 || !ReferenceEquals(inControl[0], post) || !ReferenceEquals(list.FocusedPost, post))
        {
            throw new InvalidOperationException($"{selected.Length} posts are selected {when}, {inControl.Length} in the list control"
                                                + $"{(list.IsRestoringSelection ? " (the restore goes on)" : "")} (expected only \"{post.Subject}\").");
        }
        AppendLine($"# {_journeyStep}: {when}: only \"{post.Subject}\" is selected");
    }

    private static bool IsOnScreen(ArticleList list, int row)
    {
        int top = (int)NativeMethods.SendMessage(list.Handle, NativeMethods.LVM_GETTOPINDEX, IntPtr.Zero, IntPtr.Zero);
        int count = (int)NativeMethods.SendMessage(list.Handle, NativeMethods.LVM_GETCOUNTPERPAGE, IntPtr.Zero, IntPtr.Zero);
        return row >= top && row <= top + count;
    }

    private static void SetRowState(ArticleList list, int row, uint state, uint mask)
    {
        var item = new NativeMethods.LVITEM { mask = NativeMethods.LVIF_STATE, state = state, stateMask = mask };
        NativeMethods.SendMessage(list.Handle, NativeMethods.LVM_SETITEMSTATE, row, ref item);
    }

    // ---- 47: a click on a selected post while the list is rebuilt -----------------------------------------------------

    /// <summary>
    /// A click and a Ctrl+click on a selected post while the list is rebuilt: the quick filter changes while the button is
    /// down (the list control waits there to tell a click from a drag, running timers and posted work), and the new view
    /// lists three newer posts above the clicked one. The click selects only the clicked post, the Ctrl+click deselects
    /// only it, although another post is at the row it had at the press by then.
    /// </summary>
    private async Task ClickDuringRebuildAsync()
    {
        const string Rows = "click during a rebuild, row", Newer = "click during a rebuild, newer";
        _form.SelectBottomTab(0);
        await OpenGroupAsync(DemoContent.BulkGroup);
        var list = _form.ListControl;
        string column = list.SortColumn;
        bool descending = list.SortDescending;
        AddArticles(DemoContent.BulkGroup, 5, Rows, DateTime.UtcNow.AddHours(-1));
        AddArticles(DemoContent.BulkGroup, 3, Newer);
        await AwaitAsync(_form.ExecuteCommandAsync("group.getNew"), GroupTimeout, "Group > Get New Headers");
        await WaitUntilAsync(() => !_form.IsGroupBusy && list.IsUpToDate, GroupTimeout, "the new headers in the list");
        string narrow = $"\"{Rows}\"", wide = "\"click during a rebuild\"";
        try
        {
            list.SetSort(PostColumns.Date, true);
            var clicked = await ClickWhileFilterWidensAsync(list, narrow, wide, Keys.None, "a click");
            ExpectOnlySelected(list, clicked.Post, "after a click during the rebuild");

            clicked = await ClickWhileFilterWidensAsync(list, narrow, wide, Keys.Control, "a Ctrl+click");
            var expected = new HashSet<PostItem>(clicked.Selected.Where(p => !ReferenceEquals(p, clicked.Post)),
                ReferenceEqualityComparer.Instance);
            if (!expected.SetEquals(list.GetSelectedPosts()) || !ReferenceEquals(list.FocusedPost, clicked.Post))
            {
                throw new InvalidOperationException($"{list.SelectedCount} posts are selected after a Ctrl+click during the rebuild, "
                                                    + $"\"{list.FocusedPost?.Subject}\" is focused (expected the other {expected.Count}, the clicked post focused).");
            }
            await ExpectControlSelectionAsync(list, expected, "after a Ctrl+click during the rebuild");
        }
        finally
        {
            _form.SetFilterText("");
            if (list.SortColumn != column || list.SortDescending != descending) list.SetSort(column, descending);
        }
    }

    /// <summary>
    /// Filters the list to <paramref name="narrow"/>, selects every row and clicks the third with
    /// <paramref name="modifiers"/>; while the button is down the filter widens to <paramref name="wide"/>, which lists newer
    /// posts above it. Returns the clicked post and the posts selected before the click.
    /// </summary>
    private async Task<(PostItem Post, PostItem[] Selected)> ClickWhileFilterWidensAsync(ArticleList list, string narrow, string wide,
        Keys modifiers, string what)
    {
        const int Row = 2;
        _form.SetFilterText(narrow);
        await WaitUntilAsync(() => list.IsUpToDate, ShortTimeout, $"the list filtered to {narrow}");
        if (list.VisibleCount <= Row) throw new InvalidOperationException($"The filter {narrow} lists {list.VisibleCount} posts.");
        var selected = await SelectRowsAsync(list, Enumerable.Range(0, list.VisibleCount).ToArray(), focus: 0);
        var post = selected[Row];
        bool pressing = false, rebuilt = false;
        _form.BeginInvoke(() =>
        {
            if (!pressing) return; // the press did not wait for the button: nothing to check
            rebuilt = true;
            _form.SetFilterText(wide);
        });
        pressing = true;
        try
        {
            ClickListRow(list, Row, modifiers);
        }
        finally
        {
            pressing = false;
        }
        int now = IndexOfVisible(post);
        if (!rebuilt) throw new InvalidOperationException($"The list was not rebuilt while the button was down ({what}).");
        if (!list.IsUpToDate || now <= Row)
        {
            throw new InvalidOperationException($"The list does not show the newer posts above the clicked one after {what} (it is at row {now}).");
        }
        AppendLine($"# {_journeyStep}: {what} on row {Row}, rebuilt during the press: the clicked post is at row {now} now");
        return (post, selected);
    }

    // ---- 48: Shift ranges after a rebuild -----------------------------------------------------------------------------

    /// <summary>
    /// Shift+Down and Shift+click after the list was rebuilt with three newer posts above the selection: the range still
    /// starts at the post clicked first (the selection mark), not at the focused post (a rebuild does not move the mark
    /// there). Once the rebuild comes between two keys, once while the button of a Shift+click is down. When the filter
    /// hides the post clicked first (also the focused one), a Shift+click starts afresh at the clicked post, also after new
    /// headers rebuilt the list meanwhile.
    /// </summary>
    private async Task ShiftRangeAfterRebuildAsync()
    {
        const string Rows = "range after a rebuild, row", Newer = "range after a rebuild, newer";
        _form.SelectBottomTab(0);
        await OpenGroupAsync(DemoContent.BulkGroup);
        var list = _form.ListControl;
        string column = list.SortColumn;
        bool descending = list.SortDescending;
        AddArticles(DemoContent.BulkGroup, 5, Rows, DateTime.UtcNow.AddHours(-1));
        AddArticles(DemoContent.BulkGroup, 3, Newer);
        await AwaitAsync(_form.ExecuteCommandAsync("group.getNew"), GroupTimeout, "Group > Get New Headers");
        await WaitUntilAsync(() => !_form.IsGroupBusy && list.IsUpToDate, GroupTimeout, "the new headers in the list");
        string narrow = $"\"{Rows}\"", wide = "\"range after a rebuild\"";
        try
        {
            list.SetSort(PostColumns.Date, true);
            _form.SetFilterText(narrow);
            await WaitUntilAsync(() => list.IsUpToDate, ShortTimeout, $"the list filtered to {narrow}");
            var rows = list.VisiblePosts.ToArray();
            if (rows.Length != 5) throw new InvalidOperationException($"The filter {narrow} lists {rows.Length} posts (expected 5).");
            ClickListRow(list, 0);
            SendListKey(list, Keys.Down, Keys.Shift);
            SendListKey(list, Keys.Down, Keys.Shift);
            ExpectRange(list, rows[0], rows[2], "after a click and Shift+Down twice");
            _form.SetFilterText(wide);
            await WaitUntilAsync(() => list.IsUpToDate, ShortTimeout, $"the list filtered to {wide}");
            if (IndexOfVisible(rows[0]) <= 0) throw new InvalidOperationException($"The filter {wide} lists no newer post above the selection.");
            ExpectRange(list, rows[0], rows[2], "after the rebuild");
            SendListKey(list, Keys.Down, Keys.Shift);
            ExpectRange(list, rows[0], rows[3], "after one more Shift+Down");

            // A click, then the filter hides the clicked post and new headers come above the rows: a Shift+click selects only
            // the post it is on (the range does not start from the post listed at the clicked post's old row, also after
            // the new headers moved that post down).
            ClickListRow(list, IndexOfVisible(rows[0]));
            string without = $"{wide} -\"{rows[0].Subject}\"";
            _form.SetFilterText(without);
            await WaitUntilAsync(() => list.IsUpToDate, ShortTimeout, $"the list filtered to {without}");
            if (list.VisibleCount != 7 || IndexOfVisible(rows[0]) >= 0)
            {
                throw new InvalidOperationException($"The filter {without} lists {list.VisibleCount} posts (expected 7: all but the clicked one).");
            }
            AddArticles(DemoContent.BulkGroup, 2, "range after a rebuild, newest");
            await AwaitAsync(_form.ExecuteCommandAsync("group.getNew"), GroupTimeout, "Group > Get New Headers");
            await WaitUntilAsync(() => !_form.IsGroupBusy && list.IsUpToDate && list.VisibleCount == 9, GroupTimeout, "the newest headers in the list");
            ClickListRow(list, 1, Keys.Shift);
            ExpectRange(list, list.VisiblePosts[1], list.VisiblePosts[1], "after a Shift+click once the post clicked first is filtered out and new headers came");

            // Every row selected with the mark on the first, a Shift+click on the third while the filter widens during the
            // press, then a Shift+click on the fifth.
            var (clicked, narrowRows) = await ClickWhileFilterWidensAsync(list, narrow, wide, Keys.Shift, "a Shift+click");
            ExpectRange(list, narrowRows[0], clicked, "after a Shift+click during the rebuild");
            ClickListRow(list, IndexOfVisible(narrowRows[4]), Keys.Shift);
            ExpectRange(list, narrowRows[0], narrowRows[4], "after the next Shift+click");
        }
        finally
        {
            _form.SetFilterText("");
            if (list.SortColumn != column || list.SortDescending != descending) list.SetSort(column, descending);
        }

        // The screenshot shows the range.
        await WaitUntilAsync(() => list.IsUpToDate, ShortTimeout, "the whole list");
        if (list.FocusedPost is { } focused) list.EnsureVisible(IndexOfVisible(focused));
    }

    /// <summary>
    /// Exactly the posts listed from <paramref name="from"/> to <paramref name="to"/> are selected, in the list and in the
    /// list control; <paramref name="to"/> has the focus and the selection mark is on <paramref name="from"/>.
    /// </summary>
    private void ExpectRange(ArticleList list, PostItem from, PostItem to, string when)
    {
        var view = list.VisiblePosts;
        int a = IndexOfVisible(from), b = IndexOfVisible(to);
        if (a < 0 || b < 0) throw new InvalidOperationException($"The first or the last post of the range is not listed {when}.");
        int first = Math.Min(a, b), last = Math.Max(a, b);
        var expected = view.Skip(first).Take(last - first + 1).ToArray();
        int[] inControl = list.SelectedIndices.Cast<int>().ToArray();
        int focus = list.FocusedPost is { } focused ? IndexOfVisible(focused) : -1;
        int mark = (int)NativeMethods.SendMessage(list.Handle, NativeMethods.LVM_GETSELECTIONMARK, IntPtr.Zero, IntPtr.Zero);
        if (!list.GetSelectedPosts().SequenceEqual(expected, ReferenceEqualityComparer.Instance)
            || !inControl.SequenceEqual(Enumerable.Range(first, last - first + 1)) || focus != b || mark != a)
        {
            throw new InvalidOperationException($"Rows {string.Join(", ", inControl)} are selected {when}, the focus is on row {focus} and the "
                                                + $"selection mark on row {mark} (expected rows {first}-{last}, the focus on row {b} and the "
                                                + $"mark on row {a}, the post clicked first).");
        }
        AppendLine($"# {_journeyStep}: {when}: rows {first}-{last} are selected, from the post clicked first (row {a})");
    }

    // ---- 49: Esc while an article loads -------------------------------------------------------------------------------

    /// <summary>
    /// Esc while a text post loads from a slow server: the load ends, the Article tab says so and the status bar gives the
    /// result of the cancel (it does not keep saying "Cancelling...").
    /// </summary>
    private async Task CancelArticleLoadAsync()
    {
        _form.SelectBottomTab(0);
        await OpenGroupAsync(DemoContent.TextGroup);
        var server = _server;
        var viewer = _form.ViewerControl;
        var post = _form.ListControl.VisiblePosts.FirstOrDefault(p => !p.IsBinary && !ReferenceEquals(p, viewer.Post))
                   ?? throw new InvalidOperationException("No text post is in the list.");
        server.Options.ResponseDelayMs = 5_000;
        try
        {
            SelectPost(post);
            await WaitUntilAsync(() => ShowsPost(viewer, post, ViewerState.Loading), ShortTimeout, "the article to start loading");
            long pressed = Environment.TickCount64;
            await AwaitAsync(_form.ExecuteCommandAsync("group.stop"), ShortTimeout, "Esc (Group > Stop)");
            await WaitUntilAsync(() => viewer.State != ViewerState.Loading, ShortTimeout, "the article load to end");
            AppendLine($"# {_journeyStep}: the load ended {Environment.TickCount64 - pressed} ms after Esc");
            if (viewer.State != ViewerState.Empty || viewer.Post is not null)
            {
                throw new InvalidOperationException($"The Article tab is in the {viewer.State} state after Esc (expected the empty \"Cancelled.\").");
            }
            ExpectStatus("Loading the article was cancelled.");
        }
        finally
        {
            server.Options.ResponseDelayMs = 0;
        }
    }

    // ---- 50: the shown group unsubscribed -----------------------------------------------------------------------------

    /// <summary>
    /// Group > Unsubscribe on the shown group (the fourth group of step 41): the list empties and the Article tab shows the
    /// start hint again, as after the start. The hint follows every change of the servers and subscriptions (it does not
    /// keep saying that no server is configured after the first server was added).
    /// </summary>
    private async Task UnsubscribeShownGroupAsync()
    {
        _form.SelectBottomTab(0);
        var server = DemoServerConfig();
        await OpenNodeAsync(_form.TreeControl.Find(server.Id, ExtraGroup) ?? throw new InvalidOperationException($"{ExtraGroup} is not in the tree."));
        await AwaitAsync(_form.ExecuteCommandAsync("group.unsubscribe"), ShortTimeout, "Group > Unsubscribe");
        if (_form.CurrentGroup is { } shown) throw new InvalidOperationException($"{shown.Name} is still shown after Unsubscribe.");
        if (_form.TreeControl.Find(server.Id, ExtraGroup) is not null) throw new InvalidOperationException($"{ExtraGroup} is still in the tree.");
        ExpectStatus($"Unsubscribed from {ExtraGroup}.");
        ExpectStartHint();
    }

    // ---- Journey plumbing --------------------------------------------------------------------------------------------

    /// <summary>A step whose body also fails on errors in the session log and on unexpected native dialogs.</summary>
    private Task JourneyStepAsync(string name, Func<Task> body) => StepAsync(name, async () =>
    {
        _journeyStep = name;
        _unexpectedNative.Clear();
        Exception? failure = null;
        try
        {
            await body();
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            _nativeExpect = null;
            _dialogScript = null;
        }
        var problems = new List<string>();
        if (failure is not null) problems.Add(Describe(failure));
        var errors = new List<string>();
        while (_journeyErrors.TryDequeue(out var entry)) errors.Add($"[{entry.Source}] {entry.Message}");
        if (errors.Count > 0) problems.Add("error logged: " + string.Join(" | ", errors.Take(3)));
        if (_unexpectedNative.Count > 0) problems.Add("unexpected native dialog closed: " + string.Join(", ", _unexpectedNative));
        if (problems.Count > 0) throw new InvalidOperationException(string.Join("; ", problems));
    });

    private void StartJourneyWatchers()
    {
        if (!_logAttached)
        {
            _form.Session.Log.EntryAdded += OnJourneyLogEntry;
            _logAttached = true;
        }
        _nativeTimer ??= new System.Windows.Forms.Timer { Interval = NativeIntervalMs };
        _nativeTimer.Tick += OnNativeTimerTick;
        _nativeTimer.Start();
    }

    private void StopJourneyWatchers()
    {
        if (_logAttached)
        {
            _logAttached = false;
            try
            {
                _form.Session.Log.EntryAdded -= OnJourneyLogEntry;
            }
            catch (ObjectDisposedException)
            {
                // The session is gone already.
            }
        }
        if (_nativeTimer is { } timer)
        {
            _nativeTimer = null;
            timer.Stop();
            timer.Dispose();
        }
    }

    // Any thread (the log raises the event on the writing thread).
    private void OnJourneyLogEntry(LogEntry entry)
    {
        lock (_journeyLog) _journeyLog.Add(entry);
        if (entry.Level >= LogLevel.Error) _journeyErrors.Enqueue(entry);
    }

    private int LogMark()
    {
        lock (_journeyLog) return _journeyLog.Count;
    }

    private async Task<LogEntry> WaitForLogAsync(Func<LogEntry, bool> match, int since, TimeSpan timeout, string what)
    {
        LogEntry? found = null;
        await WaitUntilAsync(() =>
        {
            lock (_journeyLog)
            {
                for (int i = since; i < _journeyLog.Count; i++)
                {
                    if (!match(_journeyLog[i])) continue;
                    found = _journeyLog[i];
                    return true;
                }
            }
            return false;
        }, timeout, what);
        return found!;
    }

    private string JourneyFolder() =>
        Path.Combine(Path.GetTempPath(), "Gleaner-Autotest-" + Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private void DeleteJourneyFolder()
    {
        try
        {
            string folder = JourneyFolder();
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppendLine("# the journey temp folder could not be deleted: " + OneLine(ex.Message));
        }
    }

    // ---- WinForms dialogs answered by a script -----------------------------------------------------------------------

    /// <summary>A dialog the next command shows through MainForm.ShowModal, captured and then answered by a script.</summary>
    private sealed class DialogScript(Type dialogType, string capturePath, Func<Form, Action, Task> body)
    {
        public Type DialogType { get; } = dialogType;
        public string CapturePath { get; } = capturePath;
        public Func<Form, Action, Task> Body { get; } = body;
        public bool Started { get; set; }
        public string? Problem { get; set; }
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>
    /// The next <typeparamref name="T"/> shown through MainForm.ShowModal is captured (to &lt;dir&gt;\<paramref name="capture"/>.png)
    /// and handed to <paramref name="body"/> (dialog, capture again), which must close it, e.g. with a button.
    /// </summary>
    private DialogScript ExpectDialog<T>(string capture, Func<T, Action, Task> body) where T : Form
    {
        var script = new DialogScript(typeof(T), Path.Combine(_folder, capture + ".png"), (form, again) => body((T)form, again));
        _dialogScript = script;
        return script;
    }

    private bool TryStartDialogScript(Form dialog)
    {
        var script = _dialogScript;
        if (script is null || script.Started || !script.DialogType.IsInstanceOfType(dialog)) return false;
        script.Started = true;
        _dialogScript = null;
        RunDialogScript(dialog, script);
        return true;
    }

    // Runs inside the dialog's modal loop (its awaits continue there); never leaves the dialog open.
    private async void RunDialogScript(Form dialog, DialogScript script)
    {
        try
        {
            await WaitForFormAsync(dialog);
            void Capture()
            {
                try
                {
                    dialog.Refresh();
                    WindowCapture.SavePng(dialog, script.CapturePath);
                }
                catch (Exception ex)
                {
                    script.Problem = Join(script.Problem, "screenshot failed: " + ex.Message);
                }
            }
            Capture();
            await script.Body(dialog, Capture);
            if (!await WaitFormClosedAsync(dialog))
            {
                script.Problem = Join(script.Problem, $"{dialog.GetType().Name} stayed open");
                await CloseFormAsync(dialog);
            }
        }
        catch (Exception ex)
        {
            script.Problem = Join(script.Problem, Describe(ex));
            await CloseFormAsync(dialog);
        }
        finally
        {
            script.Done.TrySetResult();
        }
    }

    private async Task FinishDialogAsync(DialogScript script)
    {
        if (ReferenceEquals(_dialogScript, script)) _dialogScript = null;
        if (!script.Started) throw new InvalidOperationException($"No {script.DialogType.Name} was shown.");
        await AwaitAsync(script.Done.Task, ShortTimeout, $"the {script.DialogType.Name} script");
        if (script.Problem is { } problem) throw new InvalidOperationException($"{script.DialogType.Name}: {problem}");
    }

    /// <summary>
    /// Answers a dialog that another (scripted) dialog opens with ShowDialog: waits for it in Application.OpenForms,
    /// captures it and runs <paramref name="body"/>, which must close it. Start it before the click that opens it.
    /// </summary>
    private async Task AnswerNestedDialogAsync<T>(string capture, Action<T> body) where T : Form
    {
        T? dialog = null;
        await WaitUntilAsync(() => (dialog = Application.OpenForms.OfType<T>().FirstOrDefault(d => !d.IsDisposed)) is not null,
            ShortTimeout, $"the {typeof(T).Name}");
        try
        {
            await WaitForFormAsync(dialog!);
            dialog!.Refresh();
            WindowCapture.SavePng(dialog, Path.Combine(_folder, capture + ".png"));
            body(dialog);
            if (!await WaitFormClosedAsync(dialog)) throw new InvalidOperationException($"{typeof(T).Name} stayed open");
        }
        catch
        {
            await CloseFormAsync(dialog!);
            throw;
        }
    }

    private async Task WaitForFormAsync(Form dialog)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!dialog.IsDisposed && !(dialog.IsHandleCreated && dialog.Visible))
        {
            if (watch.Elapsed > ShortTimeout) throw new TimeoutException($"{dialog.GetType().Name} did not appear.");
            await Task.Delay(50);
        }
        if (dialog.IsDisposed) throw new InvalidOperationException($"{dialog.GetType().Name} closed before it could be answered.");
        // Layout, first paint, Shown handlers.
        await Task.Delay(500);
    }

    private static async Task<bool> WaitFormClosedAsync(Form dialog)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!dialog.IsDisposed && dialog.Visible)
        {
            if (watch.Elapsed > ShortTimeout) return false;
            await Task.Delay(50);
        }
        return true;
    }

    private static async Task CloseFormAsync(Form dialog)
    {
        if (dialog.IsDisposed || !dialog.Visible) return;
        dialog.DialogResult = DialogResult.Cancel;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!dialog.IsDisposed && dialog.Visible && watch.ElapsedMilliseconds < DialogCloseGraceMs) await Task.Delay(50);
        if (!dialog.IsDisposed && dialog.Visible) dialog.Dispose();
    }

    private static IEnumerable<T> FindControls<T>(Control root) where T : Control
    {
        foreach (Control child in root.Controls)
        {
            if (child is T match) yield return match;
            foreach (var nested in FindControls<T>(child)) yield return nested;
        }
    }

    private static Button FindButton(Control root, string text) =>
        FindControls<Button>(root).FirstOrDefault(b => string.Equals(b.Text, text, StringComparison.Ordinal))
        ?? throw new InvalidOperationException($"{root.GetType().Name} has no \"{text}\" button.");

    private static void ClickButton(Control root, string text)
    {
        var button = FindButton(root, text);
        if (!button.Enabled || !button.CanSelect) throw new InvalidOperationException($"\"{text}\" cannot be clicked in {root.GetType().Name}.");
        button.PerformClick();
    }

    // ---- Native dialogs: message boxes, task dialogs, file dialogs ---------------------------------------------------

    private const int WM_SETTEXT = 0x000C;
    private const int WM_CLOSE = 0x0010;
    private const int WM_COMMAND = 0x0111;
    private const int WM_USER = 0x0400;
    private const int TDM_CLICK_BUTTON = WM_USER + 102;
    private const int TDM_CLICK_VERIFICATION = WM_USER + 113;
    private const int IDOK = 1;
    private const int IDCANCEL = 2;
    private const int IDYES = 6;
    private const int IDNO = 7;
    private const int MessageBoxTextId = 0xFFFF;
    /// <summary>WinForms numbers the custom buttons of a TaskDialogPage from 100 (Prompts.ConfirmWithOption: the confirm button).</summary>
    private const int FirstCustomButtonId = 100;

    /// <summary>A native dialog a step expects: answered by <see cref="Answer"/> (hwnd, attempt) → true once answered.</summary>
    private sealed class NativeExpectation(string title, string capturePath, Func<IntPtr, int, bool> answer)
    {
        public string Title { get; } = title;
        public string CapturePath { get; } = capturePath;
        public Func<IntPtr, int, bool> Answer { get; } = answer;
        public int Ticks { get; set; }
        public int Attempts { get; set; }
        public bool Answered { get; set; }
        public string? Text { get; set; }
        public string? Problem { get; set; }
    }

    /// <summary>A native dialog that was answered (or is unexpected) and should close.</summary>
    private sealed class NativeWindowState(NativeExpectation? expectation)
    {
        public NativeExpectation? Expectation { get; } = expectation;
        public int Ticks { get; set; }
    }

    private NativeExpectation ExpectNative(string title, string capture, Func<IntPtr, int, bool> answer)
    {
        var expectation = new NativeExpectation(title, Path.Combine(_folder, capture + ".png"), answer);
        _nativeExpect = expectation;
        return expectation;
    }

    private async Task WaitForNativeAsync(NativeExpectation expectation, string what) =>
        await WaitUntilAsync(() => expectation.Answered || expectation.Problem is not null, DialogTimeout, what);

    private void EndNative(NativeExpectation expectation)
    {
        if (ReferenceEquals(_nativeExpect, expectation)) _nativeExpect = null;
        if (expectation.Problem is { } problem) throw new InvalidOperationException($"\"{expectation.Title}\": {problem}");
        if (!expectation.Answered) throw new InvalidOperationException($"No \"{expectation.Title}\" dialog was shown.");
    }

    private static void ExpectMessage(NativeExpectation expectation, string expected)
    {
        string seen = (expectation.Text ?? "").ReplaceLineEndings("\n");
        if (!string.Equals(seen, expected.ReplaceLineEndings("\n"), StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"\"{expectation.Title}\" asked \"{OneLine(expectation.Text ?? "")}\" (expected \"{OneLine(expected)}\").");
        }
    }

    private void OnNativeTimerTick(object? sender, EventArgs e)
    {
        // Ticks also arrive inside the modal loops of the dialogs themselves.
        if (_scanning) return;
        _scanning = true;
        try
        {
            ScanNativeDialogs();
        }
        catch (Exception ex)
        {
            _unexpectedNative.Add("native dialog watcher failed: " + ex.Message);
        }
        finally
        {
            _scanning = false;
        }
    }

    private void ScanNativeDialogs()
    {
        var windows = VisibleThreadDialogs();
        foreach (var gone in _nativeWindows.Keys.Where(h => !windows.Contains(h)).ToList()) _nativeWindows.Remove(gone);
        foreach (var hwnd in windows)
        {
            if (_nativeWindows.TryGetValue(hwnd, out var state))
            {
                // Answered or unexpected, and still open: close it, with other means as time goes by.
                state.Ticks++;
                if (state.Ticks % NativeCloseTicks != 0) continue;
                if (state.Expectation is { } answered && state.Ticks == NativeCloseTicks)
                {
                    answered.Problem = Join(answered.Problem, "the dialog stayed open after it was answered");
                }
                ForceCloseNative(hwnd, state.Ticks / NativeCloseTicks - 1);
                continue;
            }

            string title = WindowText(hwnd);
            var expect = _nativeExpect;
            if (expect is not null && !expect.Answered && expect.Problem is null && string.Equals(title, expect.Title, StringComparison.Ordinal))
            {
                if (++expect.Ticks < NativeSettleTicks) continue;
                if (expect.Ticks == NativeSettleTicks)
                {
                    expect.Text = MessageText(hwnd);
                    TryCaptureNative(hwnd, expect.CapturePath);
                }
                bool done;
                try
                {
                    done = expect.Answer(hwnd, expect.Attempts++);
                }
                catch (Exception ex)
                {
                    expect.Problem = "answering failed: " + ex.Message;
                    done = false;
                }
                if (done)
                {
                    expect.Answered = true;
                    _nativeWindows[hwnd] = new NativeWindowState(expect);
                }
                else if (expect.Problem is not null || expect.Attempts > NativeMaxAttempts)
                {
                    expect.Problem ??= "the dialog could not be answered";
                    _nativeWindows[hwnd] = new NativeWindowState(null);
                    ForceCloseNative(hwnd, 0);
                }
                continue;
            }

            string text = MessageText(hwnd);
            _unexpectedNative.Add(text.Length == 0 ? $"\"{title}\"" : $"\"{title}\" ({OneLine(text)})");
            TryCaptureNative(hwnd, Path.Combine(_folder, $"{_journeyStep}-unexpected-{++_unexpectedNativeCount}.png"));
            _nativeWindows[hwnd] = new NativeWindowState(null);
            ForceCloseNative(hwnd, 0);
        }
    }

    /// <summary>Closes a native dialog: Cancel first, then No, OK and WM_CLOSE on later rounds.</summary>
    private static void ForceCloseNative(IntPtr hwnd, int round)
    {
        switch (round % 4)
        {
            case 0:
                if (IsTaskDialog(hwnd)) Win32.PostMessage(hwnd, TDM_CLICK_BUTTON, IDCANCEL, IntPtr.Zero);
                else Win32.PostMessage(hwnd, WM_COMMAND, IDCANCEL, IntPtr.Zero);
                break;
            case 1:
                Win32.PostMessage(hwnd, WM_COMMAND, IDNO, IntPtr.Zero);
                break;
            case 2:
                Win32.PostMessage(hwnd, WM_COMMAND, IDOK, IntPtr.Zero);
                break;
            default:
                Win32.PostMessage(hwnd, WM_CLOSE, 0, IntPtr.Zero);
                break;
        }
    }

    private static bool AnswerMessageBox(IntPtr hwnd, int button)
    {
        Win32.PostMessage(hwnd, WM_COMMAND, button, IntPtr.Zero);
        return true;
    }

    /// <summary>Sets the task dialog's check box and clicks its first custom button (Remove).</summary>
    private static bool AnswerTaskDialog(IntPtr hwnd, bool check)
    {
        if (!IsTaskDialog(hwnd)) throw new InvalidOperationException("the dialog is not a task dialog");
        Win32.PostMessage(hwnd, TDM_CLICK_VERIFICATION, check ? 1 : 0, IntPtr.Zero);
        Win32.PostMessage(hwnd, TDM_CLICK_BUTTON, FirstCustomButtonId, IntPtr.Zero);
        return true;
    }

    /// <summary>Types <paramref name="path"/> into the file name box of a common file dialog, then OK.</summary>
    private static Func<IntPtr, int, bool> FileDialogAnswer(string path, Action<string>? suggested = null) => (hwnd, _) =>
    {
        IntPtr edit = FindFileNameEdit(hwnd);
        if (edit == IntPtr.Zero) return false; // not built yet: next tick
        if (suggested is not null)
        {
            suggested(WindowText(edit));
            suggested = null;
        }
        NativeMethods.SendMessage(edit, WM_SETTEXT, IntPtr.Zero, path);
        if (!string.Equals(WindowText(edit), path, StringComparison.OrdinalIgnoreCase)) return false;
        Win32.PostMessage(hwnd, WM_COMMAND, IDOK, Win32.GetDlgItem(hwnd, IDOK));
        return true;
    };

    /// <summary>
    /// The file name box: an Edit inside the combo box with the classic id cmb13 (0x47C, open dialog) or 0x3E9 (save
    /// dialog); else the first visible Edit inside a combo box.
    /// </summary>
    private static IntPtr FindFileNameEdit(IntPtr dialog)
    {
        IntPtr found = IntPtr.Zero;
        IntPtr fallback = IntPtr.Zero;
        Win32.EnumChildWindows(dialog, (child, _) =>
        {
            if (!string.Equals(ClassName(child), "Edit", StringComparison.Ordinal) || !Win32.IsWindowVisible(child)) return true;
            IntPtr parent = Win32.GetParent(child);
            if (!string.Equals(ClassName(parent), "ComboBox", StringComparison.Ordinal)) return true;
            int id = Win32.GetDlgCtrlID(parent);
            int outer = Win32.GetDlgCtrlID(Win32.GetParent(parent));
            if (id is 0x47C or 0x3E9 || outer is 0x47C or 0x3E9)
            {
                found = child;
                return false;
            }
            if (fallback == IntPtr.Zero) fallback = child;
            return true;
        }, IntPtr.Zero);
        return found != IntPtr.Zero ? found : fallback;
    }

    private static List<IntPtr> VisibleThreadDialogs()
    {
        var result = new List<IntPtr>();
        Win32.EnumThreadWindows(Win32.GetCurrentThreadId(), (hwnd, _) =>
        {
            if (Win32.IsWindowVisible(hwnd) && string.Equals(ClassName(hwnd), "#32770", StringComparison.Ordinal)) result.Add(hwnd);
            return true;
        }, IntPtr.Zero);
        return result;
    }

    private static bool IsTaskDialog(IntPtr hwnd) => Win32.FindWindowEx(hwnd, IntPtr.Zero, "DirectUIHWND", null) != IntPtr.Zero;

    private static string MessageText(IntPtr hwnd)
    {
        IntPtr text = Win32.GetDlgItem(hwnd, MessageBoxTextId);
        return text == IntPtr.Zero ? "" : WindowText(text);
    }

    private static string ClassName(IntPtr hwnd)
    {
        var buffer = new StringBuilder(256);
        return Win32.GetClassName(hwnd, buffer, buffer.Capacity) > 0 ? buffer.ToString() : "";
    }

    private static string WindowText(IntPtr hwnd)
    {
        int length = Win32.GetWindowTextLength(hwnd);
        if (length <= 0) return "";
        var buffer = new StringBuilder(length + 1);
        return Win32.GetWindowText(hwnd, buffer, buffer.Capacity) > 0 ? buffer.ToString() : "";
    }

    private void TryCaptureNative(IntPtr hwnd, string path)
    {
        try
        {
            if (!WindowCapture.Native.GetWindowRect(hwnd, out var rect)) return;
            int width = Math.Max(1, rect.Right - rect.Left);
            int height = Math.Max(1, rect.Bottom - rect.Top);
            using var bitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(bitmap))
            {
                g.Clear(SystemColors.Control);
                IntPtr hdc = g.GetHdc();
                try
                {
                    if (!WindowCapture.Native.PrintWindow(hwnd, hdc, WindowCapture.Native.PW_RENDERFULLCONTENT))
                    {
                        WindowCapture.Native.PrintWindow(hwnd, hdc, 0);
                    }
                }
                finally
                {
                    g.ReleaseHdc(hdc);
                }
            }
            WindowCapture.SavePng(bitmap, path);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppendLine($"# capture of the native dialog for {Path.GetFileName(path)} failed: {OneLine(ex.Message)}");
        }
    }

    private static class Win32
    {
        public delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool EnumThreadWindows(uint threadId, EnumWindowsProc callback, IntPtr lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr lParam);

        [DllImport("kernel32.dll")]
        public static extern uint GetCurrentThreadId();

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetClassName(IntPtr hwnd, StringBuilder className, int maxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int maxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowTextLength(IntPtr hwnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsWindowVisible(IntPtr hwnd);

        [DllImport("user32.dll")]
        public static extern IntPtr GetParent(IntPtr hwnd);

        [DllImport("user32.dll")]
        public static extern int GetDlgCtrlID(IntPtr hwnd);

        [DllImport("user32.dll")]
        public static extern IntPtr GetDlgItem(IntPtr dialog, int id);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? className, string? windowName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool PostMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

        public static bool PostMessage(IntPtr hwnd, int msg, int wParam, IntPtr lParam) => PostMessage(hwnd, msg, (IntPtr)wParam, lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool PeekMessage(out MSG msg, IntPtr hwnd, int filterMin, int filterMax, int remove);

        [DllImport("user32.dll")]
        public static extern IntPtr DispatchMessage(ref MSG msg);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetKeyboardState([Out] byte[] state);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetKeyboardState(byte[] state);

        [StructLayout(LayoutKind.Sequential)]
        public struct MSG
        {
            public IntPtr hwnd;
            public int message;
            public IntPtr wParam;
            public IntPtr lParam;
            public int time;
            public int x;
            public int y;
            public int lPrivate;
        }
    }

    // ---- Lookups and small checks ------------------------------------------------------------------------------------

    private GroupData RequireCurrent(string group)
    {
        RequireShown(group);
        return _form.CurrentGroup!;
    }

    /// <summary>Selects the tree node and presses Enter there (like OpenGroupAsync, for any subscribed group).</summary>
    private async Task OpenNodeAsync(GroupNodeInfo node)
    {
        var tree = _form.TreeControl;
        tree.Focus();
        if (!tree.SelectGroup(node.Server.Id, node.Name, activate: false)) throw new InvalidOperationException($"{node.Name} could not be selected in the tree.");
        await _form.ExecuteCommandAsync("tree.open");
        await WaitUntilAsync(() => IsShown(node.Name) && !_form.IsGroupBusy && _form.ListControl.IsUpToDate, GroupTimeout,
            $"{node.Name} to open and fetch its headers");
    }

    private ServerConfig DemoServerConfig() =>
        _form.Session.Settings.Servers.FirstOrDefault(s => string.Equals(s.Name, DemoMode.ServerName, StringComparison.OrdinalIgnoreCase))
        ?? throw new InvalidOperationException("The demo server is not in the settings.");

    /// <summary>
    /// Posts text articles to <paramref name="group"/> on the demo server (the group is created when missing), dated now or
    /// <paramref name="dateUtc"/>.
    /// </summary>
    private List<DemoArticle> AddArticles(string group, int count, string topic, DateTime? dateUtc = null)
    {
        var server = _server;
        var added = new List<DemoArticle>(count);
        for (int i = 0; i < count; i++)
        {
            int n = ++_articleCounter;
            string number = n.ToString(System.Globalization.CultureInfo.InvariantCulture);
            added.Add(server.AddArticle(group, new DemoArticle
            {
                MessageId = $"autotest.{number}.{Environment.ProcessId}@gleaner.invalid",
                Subject = $"Autotest: {topic} ({number})",
                From = AutotestPoster,
                DateUtc = dateUtc ?? DateTime.UtcNow,
                Body = Utf8.GetBytes($"Posted by the Gleaner autotest: {topic}.\r\n"),
            }));
        }
        return added;
    }

    private void PressListKey(Keys keys, string what)
    {
        var list = _form.ListControl;
        list.Focus();
        if (list.KeyCommandHandler?.Invoke(keys) != true) throw new InvalidOperationException($"{what} did nothing in the article list.");
    }

    private const int WM_KEYUP = 0x0101;
    private const int WM_LBUTTONUP = 0x0202;
    /// <summary>Mouse message wParam: the left button is down.</summary>
    private const int MK_LBUTTON = 0x0001;
    private const int PM_REMOVE = 0x0001;

    /// <summary>
    /// A key typed in the article list (down, then up) with Ctrl / Shift held as given, handled by the list and the list
    /// control.
    /// </summary>
    private static void SendListKey(ArticleList list, Keys key, Keys modifiers = Keys.None)
    {
        list.Focus();
        byte[] saved = HoldModifiers(modifiers);
        try
        {
            NativeMethods.SendMessage(list.Handle, NativeMethods.WM_KEYDOWN, (IntPtr)(int)key, 1);
            NativeMethods.SendMessage(list.Handle, WM_KEYUP, (IntPtr)(int)key, unchecked((int)0xC0000001));
        }
        finally
        {
            Win32.SetKeyboardState(saved);
        }
    }

    /// <summary>
    /// A left click on a row of the article list as the mouse makes it, with Ctrl / Shift held as given: the button goes
    /// down while its button-up already waits in the queue (the list control reads it while it tells a click from a drag).
    /// </summary>
    private static void ClickListRow(ArticleList list, int row, Keys modifiers = Keys.None)
    {
        var bounds = list.GetItemRect(row);
        var point = new Point(bounds.Left + Math.Min(30, bounds.Width / 2), bounds.Top + bounds.Height / 2);
        if (!list.ClientRectangle.Contains(point)) throw new InvalidOperationException($"Row {row} of the article list is not on screen.");
        int keys = ((modifiers & Keys.Control) != 0 ? NativeMethods.MK_CONTROL : 0) | ((modifiers & Keys.Shift) != 0 ? NativeMethods.MK_SHIFT : 0);
        var position = (IntPtr)((point.Y << 16) | (point.X & 0xFFFF));
        list.Focus();
        byte[] saved = HoldModifiers(modifiers);
        try
        {
            if (!Win32.PostMessage(list.Handle, WM_LBUTTONUP, keys, position)) throw new InvalidOperationException("The button-up could not be queued.");
            NativeMethods.SendMessage(list.Handle, NativeMethods.WM_LBUTTONDOWN, keys | MK_LBUTTON, position);
            // Left in the queue when the click could not start a drag: handled now, as the mouse would have sent it.
            if (Win32.PeekMessage(out var up, list.Handle, WM_LBUTTONUP, WM_LBUTTONUP, PM_REMOVE)) Win32.DispatchMessage(ref up);
        }
        finally
        {
            Win32.SetKeyboardState(saved);
        }
    }

    /// <summary>Ctrl and Shift down or up as given, for the UI thread (GetKeyState); returns the keyboard state to put back.</summary>
    private static byte[] HoldModifiers(Keys modifiers)
    {
        const byte Down = 0x80;
        var saved = new byte[256];
        if (!Win32.GetKeyboardState(saved)) throw new InvalidOperationException("The keyboard state could not be read.");
        var state = (byte[])saved.Clone();
        byte ctrl = (modifiers & Keys.Control) != 0 ? Down : (byte)0, shift = (modifiers & Keys.Shift) != 0 ? Down : (byte)0;
        state[(int)Keys.ControlKey] = state[(int)Keys.LControlKey] = ctrl;
        state[(int)Keys.ShiftKey] = state[(int)Keys.LShiftKey] = shift;
        if (!Win32.SetKeyboardState(state)) throw new InvalidOperationException("The keyboard state could not be set.");
        return saved;
    }

    /// <summary>The fetched articles are rows of the list (above the rows shown: the list keeps its top row).</summary>
    private void ExpectListed(IReadOnlyCollection<DemoArticle> articles)
    {
        var subjects = _form.ListControl.VisiblePosts.Select(p => p.Subject).ToHashSet(StringComparer.Ordinal);
        var missing = articles.Where(a => !subjects.Contains(a.Subject)).Select(a => a.Subject).ToList();
        if (missing.Count > 0)
        {
            throw new InvalidOperationException($"{missing.Count} of the {articles.Count} new articles are not listed (\"{missing[0]}\").");
        }
    }

    private void ExpectStatus(string expected)
    {
        if (!string.Equals(_form.StatusMessage, expected, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"The status bar says \"{_form.StatusMessage}\" (expected \"{expected}\").");
        }
    }

    /// <summary>No group is shown: the Article tab says what to do next (the demo server is configured).</summary>
    private void ExpectStartHint()
    {
        const string Hint = "Select a group on the left, then a post.";
        var viewer = _form.ViewerControl;
        if (viewer.State != ViewerState.Empty || viewer.MessageText != Hint)
        {
            throw new InvalidOperationException($"The Article tab is in the {viewer.State} state with \"{viewer.MessageText}\" (expected \"{Hint}\").");
        }
    }

    private void ExpectStatusStart(string expected)
    {
        if (!_form.StatusMessage.StartsWith(expected, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"The status bar says \"{_form.StatusMessage}\" (expected \"{expected}...\").");
        }
    }

    private int IndexOfVisible(PostItem post)
    {
        var view = _form.ListControl.VisiblePosts;
        for (int i = 0; i < view.Count; i++)
        {
            if (ReferenceEquals(view[i], post)) return i;
        }
        return -1;
    }

    private Font RowFont(PostItem post)
    {
        int index = IndexOfVisible(post);
        if (index < 0) throw new InvalidOperationException($"\"{post.Subject}\" is not listed.");
        return _form.ListControl.Items[index].Font;
    }

    private int? TreeUnread(GroupData group) => _form.TreeControl.Find(group.Server.Id, group.Name)?.Unread;

    private PostItem FindFile(string fileName) =>
        _form.ListControl.VisiblePosts.FirstOrDefault(p => p.IsBinary && string.Equals(p.FileName, fileName, StringComparison.OrdinalIgnoreCase))
        ?? _form.ListControl.VisiblePosts.FirstOrDefault(p => p.IsBinary && p.Subject.Contains(fileName, StringComparison.OrdinalIgnoreCase))
        ?? throw new InvalidOperationException($"\"{fileName}\" is not in the list.");

    /// <summary>The visible files of the post's set (same poster and set key), like Select Whole Set picks them.</summary>
    private List<PostItem> SetOf(PostItem post) =>
        _form.ListControl.VisiblePosts.Where(p => p.Kind == PostKind.Binary && p.SetKey is not null
                                                  && string.Equals(p.SetKey, post.SetKey, StringComparison.Ordinal)
                                                  && string.Equals(p.From, post.From, StringComparison.Ordinal)).ToList();

    private static bool SameMembers(IReadOnlyCollection<PostItem> a, IReadOnlyCollection<PostItem> b) =>
        a.Count == b.Count && a.All(x => b.Any(y => ReferenceEquals(x, y)));

    private static string KeyOf(PostItem post) =>
        post.Segments.Count > 0 ? post.Segments[0].MessageId : $"{post.Subject}\n{post.From}\n{post.DateUtc.Ticks}";

    private static PostItem FindByKey(GroupData group, string? key, string what)
    {
        if (key is null) throw new InvalidOperationException($"The {what} post of step 19 is not known.");
        return group.GetPostsSnapshot().FirstOrDefault(p => string.Equals(KeyOf(p), key, StringComparison.Ordinal))
               ?? throw new InvalidOperationException($"The {what} post is no longer in {group.Name}.");
    }

    private string SettingsJson() => JsonSerializer.Serialize(_form.Session.Settings, JsonStore.Options);

    /// <summary>Fonts the main window paints with must still be alive (a disposed font throws "Parameter is not valid").</summary>
    private void CheckFontsAlive(string when)
    {
        var dead = new List<string>();
        void Check(string what, Font? font)
        {
            if (font is null) return;
            try
            {
                _ = font.GetHeight();
            }
            catch (ArgumentException)
            {
                dead.Add(what);
            }
        }
        var list = _form.ListControl;
        Check("article list", list.Font);
        var unread = list.VisiblePosts.FirstOrDefault(p => !p.IsRead);
        if (unread is not null) Check("unread rows", RowFont(unread));
        Check("group tree", _form.TreeControl.Font);
        foreach (TreeNode serverNode in _form.TreeControl.Nodes)
        {
            foreach (TreeNode groupNode in serverNode.Nodes) Check($"tree node {groupNode.Text}", groupNode.NodeFont);
        }
        foreach (var box in FindControls<TextBox>(_form.ViewerControl)) Check("article text", box.Font);
        if (dead.Count > 0) throw new InvalidOperationException($"Disposed fonts in use {when}: {string.Join(", ", dead)}.");
    }

    private static string DescribeJsonDifferences(string before, string after)
    {
        using var a = JsonDocument.Parse(before);
        using var b = JsonDocument.Parse(after);
        var differences = new List<string>();
        CompareJson(a.RootElement, b.RootElement, "", differences);
        return differences.Count == 0 ? "(formatting only)" : string.Join("; ", differences.Take(8));
    }

    private static void CompareJson(JsonElement a, JsonElement b, string path, List<string> differences)
    {
        if (a.ValueKind == JsonValueKind.Object && b.ValueKind == JsonValueKind.Object)
        {
            var names = a.EnumerateObject().Select(p => p.Name).Union(b.EnumerateObject().Select(p => p.Name));
            foreach (string name in names)
            {
                string child = path.Length == 0 ? name : path + "." + name;
                bool inA = a.TryGetProperty(name, out var va);
                bool inB = b.TryGetProperty(name, out var vb);
                if (inA && inB) CompareJson(va, vb, child, differences);
                else differences.Add($"{child}: {(inA ? Short(va) : "(none)")} -> {(inB ? Short(vb) : "(none)")}");
            }
            return;
        }
        if (a.ValueKind == JsonValueKind.Array && b.ValueKind == JsonValueKind.Array && a.GetArrayLength() == b.GetArrayLength())
        {
            int i = 0;
            foreach (var (x, y) in a.EnumerateArray().Zip(b.EnumerateArray())) CompareJson(x, y, $"{path}[{i++}]", differences);
            return;
        }
        if (!string.Equals(a.GetRawText(), b.GetRawText(), StringComparison.Ordinal)) differences.Add($"{path}: {Short(a)} -> {Short(b)}");
    }

    private static string Short(JsonElement element)
    {
        string text = element.GetRawText();
        return text.Length > 60 ? text[..60] + "..." : text;
    }

    private static bool SamePath(string? a, string? b) =>
        a is not null && b is not null
        && string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    private static string[] ExistingOutputs(DownloadJobSnapshot job) =>
        job.Files.Select(f => f.OutputPath).OfType<string>().Where(File.Exists).ToArray();

    // ---- The Downloads tab -------------------------------------------------------------------------------------------

    private DownloadJobSnapshot? Job(Guid id) => _form.Session.Downloads.GetSnapshot().FirstOrDefault(j => j.Id == id);

    private DownloadQueueView QueueView() =>
        FindControls<DownloadQueueView>(_form).FirstOrDefault() ?? throw new InvalidOperationException("The Downloads tab has no queue view.");

    private ListView JobsList() =>
        FindControls<ListView>(QueueView()).FirstOrDefault(l => l.ContextMenuStrip is not null)
        ?? throw new InvalidOperationException("The Downloads tab has no job list.");

    private int JobRow(Guid id)
    {
        var jobs = JobsList();
        int rows = jobs.VirtualMode ? jobs.VirtualListSize : jobs.Items.Count;
        for (int i = 0; i < rows; i++)
        {
            if (jobs.Items[i].Tag is DownloadJobSnapshot job && job.Id == id) return i;
        }
        return -1;
    }

    /// <summary>The job as its row in the Downloads list shows it (the list refreshes every 500 ms), or null.</summary>
    private DownloadJobSnapshot? RowJob(Guid id)
    {
        int row = JobRow(id);
        return row >= 0 ? JobsList().Items[row].Tag as DownloadJobSnapshot : null;
    }

    private Guid[] SelectedJobIds()
    {
        var jobs = JobsList();
        return jobs.SelectedIndices.Cast<int>().Select(i => jobs.Items[i].Tag).OfType<DownloadJobSnapshot>().Select(j => j.Id).ToArray();
    }

    private void SelectJobRow(Guid id) => SelectJobRows(id);

    private void SelectJobRows(params Guid[] ids)
    {
        var jobs = JobsList();
        var rows = ids.Select(JobRow).ToArray();
        if (rows.Any(r => r < 0)) throw new InvalidOperationException("A job is not in the Downloads list.");
        jobs.Focus();
        jobs.SelectedIndices.Clear();
        foreach (int row in rows) jobs.SelectedIndices.Add(row);
        jobs.FocusedItem = jobs.Items[rows[0]];
        if (!SelectedJobIds().ToHashSet().SetEquals(ids)) throw new InvalidOperationException("The jobs could not be selected in the Downloads list.");
    }

    /// <summary>The item of the job list's context menu, enabled for the selection the way a right-click does (Opening).</summary>
    private ToolStripMenuItem QueueMenuItem(string text)
    {
        var jobs = JobsList();
        var menu = jobs.ContextMenuStrip!;
        menu.Show(jobs, new Point(Math.Min(40, Math.Max(0, jobs.Width - 1)), Math.Min(30, Math.Max(0, jobs.Height - 1))));
        try
        {
            return menu.Items.OfType<ToolStripMenuItem>().FirstOrDefault(i => string.Equals(i.Text, text, StringComparison.Ordinal))
                   ?? throw new InvalidOperationException($"The job menu has no \"{text}\" item.");
        }
        finally
        {
            menu.Close();
        }
    }

    private void ClickQueueMenuItem(string text)
    {
        var item = QueueMenuItem(text);
        if (!item.Enabled) throw new InvalidOperationException($"\"{text}\" is disabled in the job menu.");
        item.PerformClick();
    }

    private ToolStripItem QueueToolbarItem(string text) =>
        FindControls<ToolStrip>(QueueView()).SelectMany(s => s.Items.Cast<ToolStripItem>())
            .FirstOrDefault(i => string.Equals(i.Text, text, StringComparison.Ordinal))
        ?? throw new InvalidOperationException($"The Downloads toolbar has no \"{text}\" button.");
}
