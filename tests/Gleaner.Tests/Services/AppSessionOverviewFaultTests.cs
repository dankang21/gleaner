using Gleaner.Core.Model;
using Gleaner.Core.Nntp;
using Gleaner.Core.Services;
using Gleaner.DemoServer;

namespace Gleaner.Tests.Services;

/// <summary>
/// The numbering check AppSession makes before it drops articles below a risen low watermark (a group renumbered higher
/// would lose posts the server still has), against a demo server whose overview fails: an error code, or the connection
/// closed without an answer.
/// </summary>
[Collection(AppSessionCollection.Name)]
public sealed class AppSessionOverviewFaultTests
{
    [Theory]
    [InlineData(503)]
    [InlineData(DemoServerOptions.CloseWithoutAnswer)]
    public async Task NumberingCheckWhoseOverviewFailsKeepsTheCacheAndTheMarksUntilTheServerAnswersAgain(int fault)
    {
        await using var env = new SessionTestEnv();
        DateTime now = DateTime.UtcNow;
        var full = env.StartServer(DemoContent.CreateOptions(), Binaries(now));
        var session = env.CreateSession();
        var server = SessionTestEnv.AddServer(session, full.Port);
        session.Subscribe(server, DemoContent.BinariesGroup);
        session.ApplySettings();
        var group = await session.OpenGroupAsync(server, DemoContent.BinariesGroup);
        Assert.False((await session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)).Cancelled);

        // The oldest third of the articles expires on the server: its low watermark passes cached articles.
        var expired = Binaries(now);
        long low = expired.Articles[expired.Articles.Count / 3].Number;
        expired.Articles.RemoveAll(a => a.Number < low);
        var posts = group.GetPostsSnapshot();
        var gone = posts.First(p => Numbers(group, p).Max() < low);
        var kept = posts.Where(p => Numbers(group, p).Min() >= low).ToList();
        session.MarkRead(group, [gone, kept[0]], read: true);
        session.DeletePosts(group, [kept[1]], deleted: true);
        var cached = Snapshot(group);
        string goneId = FirstId(group, gone);
        Assert.Contains(goneId, cached.Read);
        var served = new GroupSnapshot(
            expired.Articles.ToDictionary(a => a.MessageId, a => a.Number, StringComparer.Ordinal),
            [.. cached.Read.Where(id => id != goneId)],
            cached.Deleted);

        var later = env.StartServer(DemoContent.CreateOptions(), expired);
        int asked = 0;
        later.Options.OverviewFault = (_, _, _) =>
        {
            Interlocked.Increment(ref asked);
            return fault;
        };
        server.Port = later.Port;
        session.ApplySettings();
        int mark = session.Log.GetRecent().Count;

        AssertFault(fault, await Assert.ThrowsAnyAsync<NntpException>(() => session.FetchHeadersAsync(group, HeaderFetchMode.New, 0)));
        int checks = Volatile.Read(ref asked);
        Assert.True(checks > 0, "The fetch did not check the numbering.");
        AssertFault(fault, await Assert.ThrowsAnyAsync<NntpException>(
            () => session.ProbeGroupAsync(server, DemoContent.BinariesGroup)));
        Assert.True(Volatile.Read(ref asked) > checks, "The probe did not check the numbering.");
        AssertSame(cached, Snapshot(group), "after the failed numbering checks");
        var log = session.Log.GetRecent().Skip(mark).ToList();
        Assert.DoesNotContain(log, e => e.Message.Contains("renumbered", StringComparison.Ordinal) || e.Message.Contains("expired", StringComparison.Ordinal));

        // Nothing was dropped on disk either.
        session.CloseGroup(group);
        await env.CloseSessionAsync(session);
        var restarted = env.CreateSession();
        var reopened = await restarted.OpenGroupAsync(Assert.Single(restarted.Settings.Servers), DemoContent.BinariesGroup);
        AssertSame(cached, Snapshot(reopened), "after a restart");

        // The server answers again: the check finds the same articles, so only the expired ones are dropped.
        later.Options.OverviewFault = null;
        mark = restarted.Log.GetRecent().Count;
        var result = await restarted.FetchHeadersAsync(reopened, HeaderFetchMode.New, 0);
        Assert.False(result.Cancelled);
        Assert.Equal(0, result.NewHeaders);
        log = restarted.Log.GetRecent().Skip(mark).ToList();
        Assert.DoesNotContain(log, e => e.Message.Contains("renumbered", StringComparison.Ordinal));
        Assert.Contains(log, e => e.Message.Contains("expired", StringComparison.Ordinal));
        AssertSame(served, Snapshot(reopened), "after the numbering check succeeded");
    }

    private static DemoGroup Binaries(DateTime now) =>
        DemoContent.CreateGroups(now, 0).Single(g => g.Name == DemoContent.BinariesGroup);

    private static void AssertFault(int fault, NntpException failure)
    {
        if (fault == DemoServerOptions.CloseWithoutAnswer) Assert.IsType<NntpConnectionException>(failure);
        else Assert.Equal(fault, failure.Code);
    }

    private static List<long> Numbers(GroupData group, PostItem post)
    {
        lock (group.SyncRoot) return post.Segments.Select(s => s.ArticleNumber).ToList();
    }

    private static string FirstId(GroupData group, PostItem post)
    {
        lock (group.SyncRoot) return post.Segments[0].MessageId;
    }

    /// <summary>Every listed article (message-id → number) and the first message-ids of the read and of the deleted posts.</summary>
    private sealed record GroupSnapshot(Dictionary<string, long> Articles, List<string> Read, List<string> Deleted);

    private static GroupSnapshot Snapshot(GroupData group)
    {
        var posts = group.GetPostsSnapshot();
        var snapshot = new GroupSnapshot(new Dictionary<string, long>(StringComparer.Ordinal), [], []);
        lock (group.SyncRoot)
        {
            foreach (var post in posts)
            {
                foreach (var segment in post.Segments) snapshot.Articles.Add(segment.MessageId, segment.ArticleNumber);
                if (post.HasFlag(PostFlags.Read)) snapshot.Read.Add(post.Segments[0].MessageId);
                if (post.HasFlag(PostFlags.Deleted)) snapshot.Deleted.Add(post.Segments[0].MessageId);
            }
        }
        return snapshot;
    }

    private static void AssertSame(GroupSnapshot expected, GroupSnapshot actual, string when)
    {
        var problems = new List<string>();
        foreach (var (id, number) in expected.Articles)
        {
            if (!actual.Articles.TryGetValue(id, out long listed)) problems.Add($"<{id}> ({number}) is gone");
            else if (listed != number) problems.Add($"<{id}> is {listed}, not {number}");
        }
        problems.AddRange(actual.Articles.Keys.Where(id => !expected.Articles.ContainsKey(id)).Select(id => $"<{id}> was added"));
        if (!expected.Read.Order(StringComparer.Ordinal).SequenceEqual(actual.Read.Order(StringComparer.Ordinal)))
        {
            problems.Add($"read: {string.Join(", ", actual.Read)} instead of {string.Join(", ", expected.Read)}");
        }
        if (!expected.Deleted.Order(StringComparer.Ordinal).SequenceEqual(actual.Deleted.Order(StringComparer.Ordinal)))
        {
            problems.Add($"deleted: {string.Join(", ", actual.Deleted)} instead of {string.Join(", ", expected.Deleted)}");
        }
        Assert.True(problems.Count == 0, $"The group changed {when}:{Environment.NewLine}{string.Join(Environment.NewLine, problems.Take(12))}");
    }
}
