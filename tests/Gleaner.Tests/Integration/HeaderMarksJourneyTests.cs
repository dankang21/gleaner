using Gleaner.Core.Common;
using Gleaner.Core.Model;
using Gleaner.Core.Services;
using Gleaner.DemoServer;
using Gleaner.Tests.Services;

namespace Gleaner.Tests.Integration;

/// <summary>
/// Header journeys around read and delete marks: a group renumbered lower whose read and delete marks follow their
/// posts into the new numbering and stay after the group is closed and opened again; a backend lagging behind a small
/// cache (the cache and its marks kept, "New" turning up nothing until it catches up, one warning); and a server entry
/// switched to another provider with far lower numbers (what the user sees, and Purge recovering). Real AppSession
/// against demo NNTP servers on loopback.
/// </summary>
[Collection(AppSessionCollection.Name)]
public sealed class HeaderMarksJourneyTests
{
    private const string LaggingWarning = "below every cached one";

    /// <summary>
    /// The user marked a post read and deleted another; then the provider renumbers the group lower (the same articles
    /// under lower numbers, three posted since). "New" notices it and fetches the group afresh, and the marks follow their
    /// posts to the new numbers. Closed and opened again, and after a restart, the posts still have them.
    /// </summary>
    [Fact]
    public async Task Group_renumbered_lower_is_fetched_afresh_with_the_marks_following_their_posts_also_after_closing_and_opening_it_again()
    {
        await using var world = new E2eWorld();
        var before = JourneyKit.DemoGroups(world.Now, shift: 100_000, dropNewest: 3);
        await using var old = JourneyKit.StartServer(before, DemoContent.CreateOptions());
        var paths = world.Paths();
        var (session, server) = world.StartDemoSession(old);
        var group = await E2eWorld.OpenAndFetchAsync(session, server, DemoContent.BinariesGroup);
        var korean = E2e.File(group, DemoAssets.KoreanName);
        var clip = E2e.File(group, DemoAssets.Shared.Video.Name);
        string readId = E2e.MessageIds(group, korean)[0];
        string deletedId = E2e.MessageIds(group, clip)[0];
        session.MarkRead(group, [korean], read: true);
        session.DeletePosts(group, [clip], deleted: true);
        int unread = group.UnreadCount;

        var after = JourneyKit.DemoGroups(world.Now);
        var served = after.Single(g => g.Name == DemoContent.BinariesGroup);
        await using var renumbered = JourneyKit.StartServer(after, DemoContent.CreateOptions());
        server.Port = renumbered.Port;
        session.ApplySettings();
        using (var recorder = new LogRecorder(session.Log))
        {
            Assert.False((await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).Cancelled);
            Assert.True(recorder.Entries.Any(e => e.Message.Contains("renumbered the group", StringComparison.Ordinal)),
                "The renumbering was not noticed:" + Environment.NewLine + JourneyKit.Describe(recorder.Entries));
        }
        InPlaceKit.AssertServed(group, served, "after the renumbering");
        InPlaceKit.AssertMarked(group, readId, deletedId, "after the renumbering");
        Assert.Equal(unread, group.UnreadCount);

        // The user closes the group and opens it again: the marks were stored with the new numbers.
        session.CloseGroup(group);
        var reopened = await session.OpenGroupAsync(server, DemoContent.BinariesGroup);
        InPlaceKit.AssertServed(reopened, served, "after closing and opening the group again");
        InPlaceKit.AssertMarked(reopened, readId, deletedId, "after closing and opening the group again");
        Assert.Equal(unread, reopened.UnreadCount);
        Assert.Equal(0, (await session.FetchHeadersAsync(reopened, HeaderFetchMode.New, 0)).NewHeaders);
        InPlaceKit.AssertMarked(reopened, readId, deletedId, "after fetching new headers again");

        await world.CloseSessionAsync(session);
        var restarted = world.OpenSession(paths);
        restarted.Start();
        var again = await restarted.OpenGroupAsync(Assert.Single(restarted.Settings.Servers), DemoContent.BinariesGroup);
        InPlaceKit.AssertServed(again, served, "after a restart");
        InPlaceKit.AssertMarked(again, readId, deletedId, "after a restart");
        Assert.Equal(unread, again.UnreadCount);
    }

    /// <summary>
    /// A small cache (the newest 40 articles) with a post read and one deleted; then a backend lagging behind answers: its
    /// newest article lies below every cached one. The probe and "New" find nothing, again and again, the cache and its
    /// marks stay, and the warning is logged once. Once the backend has caught up, with three articles posted since, the
    /// probe and "New" find exactly those, and the marks are still there.
    /// </summary>
    [Fact]
    public async Task Backend_lagging_behind_a_small_cache_finds_nothing_new_until_it_catches_up_and_warns_once()
    {
        await using var world = new E2eWorld();
        await using var full = JourneyKit.StartServer(JourneyKit.DemoGroups(world.Now), DemoContent.CreateOptions());
        var (session, server) = world.StartDemoSession(full);
        var group = await session.OpenGroupAsync(server, DemoContent.BinariesGroup);
        Assert.False((await session.FetchHeadersAsync(group, HeaderFetchMode.Last, 40)).Cancelled);
        long cachedMin;
        lock (group.SyncRoot) cachedMin = group.State.Fetched.Min;
        var korean = E2e.File(group, DemoAssets.KoreanName);
        var random = E2e.File(group, DemoAssets.RandomName);
        string readId = E2e.MessageIds(group, korean)[0];
        string deletedId = E2e.MessageIds(group, random)[0];
        session.MarkRead(group, [korean], read: true);
        session.DeletePosts(group, [random], deleted: true);
        var cachedIds = InPlaceKit.AllIds(group);

        var all = JourneyKit.DemoGroups(world.Now).Single(g => g.Name == DemoContent.BinariesGroup);
        int behind = all.Articles.Count(a => a.Number >= cachedMin) + 2;
        await using var lagging = JourneyKit.StartServer(JourneyKit.DemoGroups(world.Now, dropNewest: behind), DemoContent.CreateOptions());
        server.Port = lagging.Port;
        session.ApplySettings();
        using var recorder = new LogRecorder(session.Log);
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            var probe = await session.ProbeGroupAsync(server, DemoContent.BinariesGroup);
            var fetched = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
            Assert.True(probe.NewSinceCached == 0 && !fetched.Cancelled && fetched.NewHeaders == 0,
                $"Attempt {attempt} on the lagging backend: the probe found {probe.NewSinceCached} new, \"New\" {fetched.NewHeaders}."
                + Environment.NewLine + JourneyKit.Describe(recorder.Entries));
        }
        Assert.True(cachedIds.SetEquals(InPlaceKit.AllIds(group)), "The cached headers changed on the lagging backend: " + JourneyKit.Describe(recorder.Entries));
        InPlaceKit.AssertMarked(group, readId, deletedId, "on the lagging backend");
        var warnings = recorder.Entries.Where(e => e.Level == LogLevel.Warning && e.Message.Contains(LaggingWarning, StringComparison.Ordinal)).ToList();
        Assert.True(warnings.Count == 1, $"{warnings.Count} warnings for one episode of a lagging backend:" + Environment.NewLine + JourneyKit.Describe(recorder.Entries));

        // The backend catches up, with three articles posted since.
        var caughtUp = JourneyKit.DemoGroups(world.Now);
        var fresh = JourneyKit.FileArticles("fresh.bin", RecoveryKit.RandomBytes(3_000, 601), 1_000, InPlaceKit.Poster, "fresh", "",
            world.Now.AddMinutes(-1));
        InPlaceKit.Append(caughtUp.Single(g => g.Name == DemoContent.BinariesGroup), fresh);
        await using var upToDate = JourneyKit.StartServer(caughtUp, DemoContent.CreateOptions());
        server.Port = upToDate.Port;
        session.ApplySettings();
        int mark = recorder.Entries.Count;
        var probeNow = await session.ProbeGroupAsync(server, DemoContent.BinariesGroup);
        var result = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        string log = JourneyKit.Describe(recorder.Entries.Skip(mark));
        Assert.True(probeNow.NewSinceCached == 3 && result.NewHeaders == 3,
            $"Once the backend caught up the probe found {probeNow.NewSinceCached} new and \"New\" {result.NewHeaders}; expected the 3 posted since."
            + Environment.NewLine + log);
        var expected = new HashSet<string>(cachedIds, StringComparer.Ordinal);
        expected.UnionWith(fresh.Select(a => a.MessageId));
        Assert.True(expected.SetEquals(InPlaceKit.AllIds(group)), "The cache after catching up is not the old one plus the new articles: " + log);
        InPlaceKit.AssertMarked(group, readId, deletedId, "after the backend caught up");
        var freshPost = InPlaceKit.PostWith(group, fresh[0].MessageId);
        Assert.False(freshPost.HasFlag(PostFlags.Read) || freshPost.HasFlag(PostFlags.Deleted), $"The new post has a mark: {freshPost.Flags}");
        Assert.DoesNotContain(recorder.Entries.Skip(mark), e => e.Level == LogLevel.Warning && e.Message.Contains(LaggingWarning, StringComparison.Ordinal));
    }

    /// <summary>
    /// The user points the server entry at another provider whose numbers for the group are far lower, and where the
    /// group's newest 4,096 articles are other people's posts: nothing proves a renumbering. What the user sees: the old
    /// cache with its marks, "New" and the probe turning up nothing, and one warning that suggests purging the group's
    /// headers. Purge then recovers: the group is fetched afresh from the new provider, every article under its number there.
    /// </summary>
    [Fact]
    public async Task Server_entry_switched_to_a_provider_with_far_lower_numbers_keeps_the_cache_until_purge_and_purge_recovers()
    {
        await using var world = new E2eWorld();
        await using var first = JourneyKit.StartServer(JourneyKit.DemoGroups(world.Now, shift: 5_000_000), DemoContent.CreateOptions());
        var (session, server) = world.StartDemoSession(first);
        var group = await E2eWorld.OpenAndFetchAsync(session, server, DemoContent.BinariesGroup);
        var korean = E2e.File(group, DemoAssets.KoreanName);
        var random = E2e.File(group, DemoAssets.RandomName);
        string readId = E2e.MessageIds(group, korean)[0];
        string deletedId = E2e.MessageIds(group, random)[0];
        session.MarkRead(group, [korean], read: true);
        session.DeletePosts(group, [random], deleted: true);
        var cachedIds = InPlaceKit.AllIds(group);

        // The other provider: the same posts under low numbers, then 5,000 newer posts of other people.
        var other = JourneyKit.DemoGroups(world.Now);
        var served = other.Single(g => g.Name == DemoContent.BinariesGroup);
        InPlaceKit.Append(served, InPlaceKit.Chatter(5_000, "chatter", world.Now.AddMinutes(-30)));
        await using var provider = JourneyKit.StartServer(other, DemoContent.CreateOptions());
        server.Port = provider.Port;
        session.ApplySettings();
        using var recorder = new LogRecorder(session.Log);
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            var probe = await session.ProbeGroupAsync(server, DemoContent.BinariesGroup);
            var fetched = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
            Assert.True(probe.NewSinceCached == 0 && !fetched.Cancelled && fetched.NewHeaders == 0,
                $"Attempt {attempt} on the other provider: the probe found {probe.NewSinceCached} new, \"New\" {fetched.NewHeaders}."
                + Environment.NewLine + JourneyKit.Describe(recorder.Entries));
        }
        Assert.True(cachedIds.SetEquals(InPlaceKit.AllIds(group)), "The old cache changed: " + JourneyKit.Describe(recorder.Entries));
        InPlaceKit.AssertMarked(group, readId, deletedId, "on the other provider");
        var warnings = recorder.Entries.Where(e => e.Level == LogLevel.Warning && e.Message.Contains(LaggingWarning, StringComparison.Ordinal)).ToList();
        Assert.True(warnings.Count == 1 && warnings[0].Message.Contains("Purge", StringComparison.Ordinal),
            $"{warnings.Count} warning(s) suggesting a purge:" + Environment.NewLine + JourneyKit.Describe(recorder.Entries));

        // The user purges the group's headers and gets new ones.
        session.PurgeGroup(group);
        Assert.Equal(0, group.Count);
        var probeNow = await session.ProbeGroupAsync(server, DemoContent.BinariesGroup);
        Assert.True(probeNow.NewSinceCached > 0, $"After the purge the probe finds {probeNow.NewSinceCached} new articles.");
        var result = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        Assert.True(!result.Cancelled && result.NewHeaders == served.Articles.Count,
            $"After the purge \"New\" fetched {result.NewHeaders} of {served.Articles.Count} articles." + Environment.NewLine + JourneyKit.Describe(recorder.Entries.TakeLast(10)));
        InPlaceKit.AssertServed(group, served, "after the purge");
        Assert.DoesNotContain(group.GetPostsSnapshot(), p => p.HasFlag(PostFlags.Read) || p.HasFlag(PostFlags.Deleted));
        Assert.Equal(0, (await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).NewHeaders);
    }
}
