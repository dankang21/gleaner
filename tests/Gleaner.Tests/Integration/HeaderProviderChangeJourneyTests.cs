using Gleaner.Core.Common;
using Gleaner.Core.Model;
using Gleaner.Core.Services;
using Gleaner.DemoServer;
using Gleaner.Tests.Services;

namespace Gleaner.Tests.Integration;

/// <summary>
/// Header journeys in which the user edits the server entry of an open group in the Servers dialog and points it at
/// another provider (another host and port; the entry, its subscriptions and caches stay). The other provider numbers the
/// group wholly above the cache (the marks follow their posts as they are fetched again), wholly below it (one warning,
/// "New" finds nothing, Purge recovers), or over a range that contains the cached one with other articles at the cached
/// numbers (the cache is checked and rebuilt, the marks follow). Real AppSession against demo NNTP servers on loopback.
/// </summary>
[Collection(AppSessionCollection.Name)]
public sealed class HeaderProviderChangeJourneyTests
{
    private const string LaggingWarning = "below every cached one";

    /// <summary>
    /// The other provider has the group's articles under numbers far above every cached one. "New" drops the cache and
    /// fetches the group from the other provider, every article under its number there; the read and delete marks follow
    /// their posts, also after the group is closed and opened again.
    /// </summary>
    [Fact]
    public async Task Server_entry_pointed_at_a_provider_numbering_the_group_wholly_above_the_cache_fetches_it_with_the_marks_following_their_posts()
    {
        await using var world = new E2eWorld();
        await using var first = JourneyKit.StartServer(JourneyKit.DemoGroups(world.Now), DemoContent.CreateOptions());
        var (session, server) = world.StartDemoSession(first);
        var group = await E2eWorld.OpenAndFetchAsync(session, server, DemoContent.BinariesGroup);
        var (readId, deletedId) = Mark(session, group);
        int unread = group.UnreadCount;

        var other = JourneyKit.DemoGroups(world.Now, shift: 5_000_000);
        var served = other.Single(g => g.Name == DemoContent.BinariesGroup);
        await using var provider = JourneyKit.StartServer(other, DemoContent.CreateOptions());
        using var recorder = new LogRecorder(session.Log);
        UnsavedProgressKit.PointAt(session, server, provider.Port);
        await session.ProbeGroupAsync(server, DemoContent.BinariesGroup); // what opening the group again shows first
        var fetched = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        string log = JourneyKit.Describe(recorder.Entries.TakeLast(12));
        Assert.False(fetched.Cancelled, "The fetch from the other provider was cancelled: " + log);
        InPlaceKit.AssertServed(group, served, "after pointing the server entry at the other provider");
        InPlaceKit.AssertMarked(group, readId, deletedId, "after pointing the server entry at the other provider");
        Assert.Equal(unread, group.UnreadCount);

        session.CloseGroup(group);
        var reopened = await session.OpenGroupAsync(server, DemoContent.BinariesGroup);
        InPlaceKit.AssertServed(reopened, served, "after closing and opening the group again");
        InPlaceKit.AssertMarked(reopened, readId, deletedId, "after closing and opening the group again");
        Assert.Equal(unread, reopened.UnreadCount);
        Assert.Equal(0, (await session.FetchHeadersAsync(reopened, HeaderFetchMode.New, 0)).NewHeaders);
    }

    /// <summary>
    /// The other provider numbers the group far below every cached article, and its newest 4,096 articles are other
    /// people's posts: nothing proves a renumbering. The cache and its marks stay, the probe and "New" find nothing (twice),
    /// one warning suggests purging the group's headers; Purge then fetches the group afresh from the other provider.
    /// </summary>
    [Fact]
    public async Task Server_entry_pointed_at_a_provider_numbering_the_group_wholly_below_the_cache_warns_once_and_purge_recovers()
    {
        await using var world = new E2eWorld();
        await using var first = JourneyKit.StartServer(JourneyKit.DemoGroups(world.Now, shift: 5_000_000), DemoContent.CreateOptions());
        var (session, server) = world.StartDemoSession(first);
        var group = await E2eWorld.OpenAndFetchAsync(session, server, DemoContent.BinariesGroup);
        var (readId, deletedId) = Mark(session, group);
        var cachedIds = InPlaceKit.AllIds(group);

        var other = JourneyKit.DemoGroups(world.Now);
        var served = other.Single(g => g.Name == DemoContent.BinariesGroup);
        InPlaceKit.Append(served, InPlaceKit.Chatter(5_000, "below", world.Now.AddMinutes(-30)));
        await using var provider = JourneyKit.StartServer(other, DemoContent.CreateOptions());
        using var recorder = new LogRecorder(session.Log);
        UnsavedProgressKit.PointAt(session, server, provider.Port);
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            var probe = await session.ProbeGroupAsync(server, DemoContent.BinariesGroup);
            var fetched = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
            Assert.True(probe.NewSinceCached == 0 && !fetched.Cancelled && fetched.NewHeaders == 0,
                $"Attempt {attempt} on the other provider: the probe found {probe.NewSinceCached} new, \"New\" {fetched.NewHeaders}."
                + Environment.NewLine + JourneyKit.Describe(recorder.Entries));
        }
        Assert.True(cachedIds.SetEquals(InPlaceKit.AllIds(group)), "The cache changed: " + JourneyKit.Describe(recorder.Entries));
        InPlaceKit.AssertMarked(group, readId, deletedId, "on the other provider");
        var warnings = recorder.Entries.Where(e => e.Level == LogLevel.Warning && e.Message.Contains(LaggingWarning, StringComparison.Ordinal)).ToList();
        Assert.True(warnings.Count == 1 && warnings[0].Message.Contains("Purge", StringComparison.Ordinal),
            $"{warnings.Count} warning(s) suggesting a purge:" + Environment.NewLine + JourneyKit.Describe(recorder.Entries));

        session.PurgeGroup(group);
        Assert.Equal(0, group.Count);
        var result = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        Assert.True(!result.Cancelled && result.NewHeaders == served.Articles.Count,
            $"After the purge \"New\" fetched {result.NewHeaders} of {served.Articles.Count} articles." + Environment.NewLine
            + JourneyKit.Describe(recorder.Entries.TakeLast(10)));
        InPlaceKit.AssertServed(group, served, "after the purge");
        Assert.DoesNotContain(group.GetPostsSnapshot(), p => p.HasFlag(PostFlags.Read) || p.HasFlag(PostFlags.Deleted));
    }

    /// <summary>
    /// The other provider's numbers for the group run from below to above the cached ones, with other people's posts at
    /// every cached number and the posts the user saw after them. The watermarks fit the cache, yet the cache does not fit
    /// the server: "New" checks it, drops it and fetches the group afresh, every article under its number there, once;
    /// the marks follow their posts, also after the group is closed and opened again.
    /// </summary>
    [Fact]
    public async Task Server_entry_pointed_at_a_provider_whose_numbers_contain_the_cached_ones_checks_and_rebuilds_the_cache_with_the_marks_following()
    {
        await using var world = new E2eWorld();
        await using var first = JourneyKit.StartServer(JourneyKit.DemoGroups(world.Now), DemoContent.CreateOptions());
        var (session, server) = world.StartDemoSession(first);
        var group = await E2eWorld.OpenAndFetchAsync(session, server, DemoContent.BinariesGroup);
        var (readId, deletedId) = Mark(session, group);
        long cachedMax;
        lock (group.SyncRoot) cachedMax = group.State.Fetched.Max;

        // The other provider: other people's posts from 1 to beyond the newest cached number, then the posts the user saw.
        var other = JourneyKit.DemoGroups(world.Now);
        var served = other.Single(g => g.Name == DemoContent.BinariesGroup);
        var seen = served.Articles.ToList();
        served.Articles.Clear();
        InPlaceKit.Append(served, InPlaceKit.Chatter((int)cachedMax + 500, "contains", world.Now.AddHours(-30)));
        InPlaceKit.Append(served, seen);
        await using var provider = JourneyKit.StartServer(other, DemoContent.CreateOptions());
        using var recorder = new LogRecorder(session.Log);
        UnsavedProgressKit.PointAt(session, server, provider.Port);
        await session.ProbeGroupAsync(server, DemoContent.BinariesGroup); // what opening the group again shows first
        var fetched = await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0);
        string log = JourneyKit.Describe(recorder.Entries.TakeLast(12));
        Assert.False(fetched.Cancelled, "The fetch from the other provider was cancelled: " + log);
        InPlaceKit.AssertServed(group, served, "after pointing the server entry at the other provider" + Environment.NewLine + log);
        InPlaceKit.AssertMarked(group, readId, deletedId, "after pointing the server entry at the other provider");

        session.CloseGroup(group);
        var reopened = await session.OpenGroupAsync(server, DemoContent.BinariesGroup);
        InPlaceKit.AssertServed(reopened, served, "after closing and opening the group again");
        InPlaceKit.AssertMarked(reopened, readId, deletedId, "after closing and opening the group again");
        Assert.Equal(0, (await session.FetchHeadersAsync(reopened, HeaderFetchMode.New, 0)).NewHeaders);
    }

    /// <summary>The user reads one post and deletes another; returns their first message-ids.</summary>
    private static (string ReadId, string DeletedId) Mark(AppSession session, GroupData group)
    {
        var korean = E2e.File(group, DemoAssets.KoreanName);
        var random = E2e.File(group, DemoAssets.RandomName);
        session.MarkRead(group, [korean], read: true);
        session.DeletePosts(group, [random], deleted: true);
        return (E2e.MessageIds(group, korean)[0], E2e.MessageIds(group, random)[0]);
    }
}
