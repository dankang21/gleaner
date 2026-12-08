using System.Globalization;
using Gleaner.Core.Common;
using Gleaner.Core.Model;
using Gleaner.Core.Services;
using Gleaner.Core.Storage;
using Gleaner.DemoServer;
using Gleaner.Tests.Services;

namespace Gleaner.Tests.Integration;

/// <summary>
/// Header journey of weeks of ordinary use of a primary and a fill server entry (new posts every week, the group counts
/// refreshed, "New" pressed, the group closed and opened again, the app restarted) with the host of each entry noted in
/// the group states. No cached header is ever compared with the server's, nothing is warned about and the cache is
/// never rebuilt; pointing the primary entry at another name of the same provider compares once and keeps the cache and
/// its marks; a group state written before the host was noted compares nothing. Real AppSession against demo NNTP
/// servers on loopback.
/// </summary>
[Collection(AppSessionCollection.Name)]
public sealed class HeaderOrdinaryUseJourneyTests
{
    private const string Group = DemoContent.BinariesGroup;

    private static readonly string NL = Environment.NewLine;

    /// <summary>One server entry, the demo server behind it and what the user and the test know about its group.</summary>
    private sealed class Entry(string name, DemoNntpServer demo, DemoGroup served)
    {
        public string Name { get; } = name;
        public DemoNntpServer Demo { get; } = demo;

        /// <summary>The group as the server has it (the articles posted since the start included, under their numbers).</summary>
        public DemoGroup Served { get; } = served;

        public Guid Id { get; set; }
        public GroupData? Data { get; set; }
        public long CachedMax { get; set; }
        public string ReadId { get; set; } = "";
        public string DeletedId { get; set; } = "";

        /// <summary>Every XOVER over cached numbers ("what: XOVER a-b"): a cached header compared with the server's.</summary>
        public List<string> Compares { get; } = new();
    }

    /// <summary>
    /// Six weeks with a primary and a fill entry (both subscribed to the demo groups, the binaries group read on both):
    /// every week new posts, the counts refreshed (a probe of every subscribed group), "New" pressed, and in some weeks the
    /// groups closed and opened again or the app restarted. In week four the user points the primary entry at another name
    /// of the same provider. Afterwards the group states lose the noted host (as written before it was noted) and the app
    /// starts again. Expected: no compare at all but one on the primary after the new name (cache and marks kept), none on
    /// the fill entry, no warning, no cache dropped or rebuilt, every article listed once under its number.
    /// </summary>
    [Fact]
    public async Task Headers_read_for_weeks_from_a_primary_and_a_fill_entry_are_never_compared_and_another_name_of_the_host_compares_once()
    {
        await using var world = new E2eWorld();
        var primaryGroups = JourneyKit.DemoGroups(world.Now);
        var fillGroups = JourneyKit.DemoGroups(world.Now, shift: 700_000);
        await using var primaryDemo = JourneyKit.StartServer(primaryGroups, DemoContent.CreateOptions());
        await using var fillDemo = JourneyKit.StartServer(fillGroups, DemoContent.CreateOptions());
        var primary = new Entry("primary", primaryDemo, primaryGroups.Single(g => g.Name == Group));
        var fill = new Entry("fill", fillDemo, fillGroups.Single(g => g.Name == Group));
        Entry[] entries = [primary, fill];
        var paths = world.Paths();
        var recorders = new List<LogRecorder>();
        var timeline = new List<string>();
        try
        {
            var session = world.OpenSession(paths);
            primary.Id = E2eWorld.AddDemoServer(session, primaryDemo.Port, "Primary").Id;
            fill.Id = E2eWorld.AddDemoServer(session, fillDemo.Port, "Fill", priority: 1).Id;
            session.Start();
            recorders.Add(new LogRecorder(session.Log));

            // One thing the user does; every XOVER it sends over cached numbers is a compare.
            async Task Step(string what, Func<Task> action)
            {
                timeline.Add(what);
                int[] marks = entries.Select(e => E2e.LogCount(e.Demo)).ToArray();
                await action();
                for (int i = 0; i < entries.Length; i++)
                {
                    var entry = entries[i];
                    foreach (var (from, to) in ReleaseKit.Overviews(entry.Demo, marks[i]).Where(r => r.From <= entry.CachedMax))
                    {
                        entry.Compares.Add(string.Create(CultureInfo.InvariantCulture, $"{what}: XOVER {from}-{(to == long.MaxValue ? "" : to.ToString(CultureInfo.InvariantCulture))} (cached up to {entry.CachedMax})"));
                    }
                    if (entry.Data is { } data) entry.CachedMax = Math.Max(entry.CachedMax, CachedMax(data));
                }
            }

            ServerConfig ServerOf(Entry entry) => session.Settings.FindServer(entry.Id) ?? throw new InvalidOperationException("The entry is gone.");

            Task RefreshCounts(string when) => Step($"{when}: counts refreshed", async () =>
            {
                foreach (var entry in entries)
                {
                    foreach (string name in E2eWorld.DemoGroups) await session.ProbeGroupAsync(ServerOf(entry), name);
                }
            });

            Task PressNew(string when) => Step($"{when}: \"New\"", async () =>
            {
                foreach (var entry in entries)
                {
                    var result = await session.FetchHeadersAsync(entry.Data!, HeaderFetchMode.New, 0);
                    Assert.False(result.Cancelled, $"{when}: \"New\" on the {entry.Name} entry was cancelled.");
                }
            });

            Task Open(string when) => Step($"{when}: groups opened", async () =>
            {
                foreach (var entry in entries)
                {
                    entry.Data = await session.OpenGroupAsync(ServerOf(entry), Group);
                    await session.ProbeGroupAsync(ServerOf(entry), Group); // what opening the group shows first
                }
            });

            Task Close(string when) => Step($"{when}: groups closed", () =>
            {
                foreach (var entry in entries)
                {
                    session.CloseGroup(entry.Data!);
                    entry.Data = null;
                }
                return Task.CompletedTask;
            });

            Task Restart(string when) => Step($"{when}: app restarted", async () =>
            {
                foreach (var entry in entries) entry.Data = null;
                await world.CloseSessionAsync(session);
                session = world.OpenSession(paths);
                session.Start();
                recorders.Add(new LogRecorder(session.Log));
            });

            void Post(int week)
            {
                var date = world.Now.AddDays(week * 7 - 60); // a week apart, the last ones days ago
                foreach (var entry in entries)
                {
                    var articles = InPlaceKit.Chatter(3, $"week{week}", date).ToList();
                    articles.AddRange(JourneyKit.FileArticles($"week{week}.bin", RecoveryKit.RandomBytes(4_000, 900 + week), 2_000,
                        ReleaseKit.Poster, $"week{week}", "", date.AddMinutes(1)));
                    foreach (var article in articles)
                    {
                        entry.Demo.AddArticle(Group, article);
                        entry.Served.Articles.Add(article);
                    }
                }
                timeline.Add($"week {week}: 5 articles posted");
            }

            void Check(string when)
            {
                foreach (var entry in entries.Where(e => e.Data is not null))
                {
                    InPlaceKit.AssertServed(entry.Data!, entry.Served, $"{when} ({entry.Name} entry)");
                    InPlaceKit.AssertMarked(entry.Data!, entry.ReadId, entry.DeletedId, $"{when} ({entry.Name} entry)");
                }
            }

            // Week 0: the groups are read for the first time; the user reads a post and deletes another on each entry.
            await RefreshCounts("week 0");
            await Open("week 0");
            await PressNew("week 0");
            foreach (var entry in entries)
            {
                (entry.ReadId, entry.DeletedId) = Mark(session, entry.Data!);
                entry.CachedMax = CachedMax(entry.Data!);
            }
            Check("after the first fetch");

            Post(1);
            await RefreshCounts("week 1");
            await PressNew("week 1");
            await PressNew("week 1, again");
            Check("in week 1");

            Post(2);
            await RefreshCounts("week 2");
            await PressNew("week 2");
            await Close("week 2");
            await RefreshCounts("week 2, groups closed");
            await Open("week 2");
            await PressNew("week 2, opened again");
            Check("in week 2");

            Post(3);
            await RefreshCounts("week 3");
            await PressNew("week 3");
            await Restart("week 3");
            await RefreshCounts("week 3, restarted");
            await Open("week 3, restarted");
            await PressNew("week 3, restarted");
            Check("after the restart in week 3");
            int beforeNewName = primary.Compares.Count + fill.Compares.Count;

            // Week 4: the user points the primary entry at another name of the same provider (the Servers dialog).
            timeline.Add("week 4: the primary entry renamed to another name of its host");
            UnsavedProgressKit.PointAt(session, ServerOf(primary), primaryDemo.Port);
            string newHost = ServerOf(primary).Host;
            Post(4);
            await RefreshCounts("week 4, new host name");
            await PressNew("week 4, new host name");
            await PressNew("week 4, again");
            Check("after the new host name in week 4");
            await Close("week 4");
            await RefreshCounts("week 4, groups closed");
            await Open("week 4");
            await PressNew("week 4, opened again");
            Check("in week 4, opened again");

            Post(5);
            await Restart("week 5");
            await RefreshCounts("week 5, restarted");
            await Open("week 5, restarted");
            await PressNew("week 5, restarted");
            Check("after the restart in week 5");

            Post(6);
            await RefreshCounts("week 6");
            await PressNew("week 6");
            Check("in week 6");
            await world.CloseSessionAsync(session);

            // The group states lose the noted host, as written before it was noted; the app starts again.
            var states = new GroupStateStore(paths);
            var noted = new List<string>();
            foreach (var entry in entries)
            {
                var state = states.Load(entry.Id, Group);
                noted.Add($"{entry.Name}: {state.ServerHost ?? "(none)"}");
                state.ServerHost = null;
                states.Save(state);
                Assert.DoesNotContain("ServerHost", File.ReadAllText(paths.GetGroupStateFile(entry.Id, Group)), StringComparison.OrdinalIgnoreCase);
            }
            timeline.Add("the noted hosts removed from the group states (" + string.Join(", ", noted) + ")");
            foreach (var entry in entries) entry.Data = null;
            session = world.OpenSession(paths);
            session.Start();
            recorders.Add(new LogRecorder(session.Log));
            Post(7);
            await RefreshCounts("week 7, states without a host");
            await Open("week 7, states without a host");
            await PressNew("week 7, states without a host");
            await PressNew("week 7, again");
            Check("with group states written before the host was noted");
            await world.CloseSessionAsync(session);
            string[] notedAgain = entries.Select(e => $"{e.Name}: {states.Load(e.Id, Group).ServerHost ?? "(none)"}").ToArray();

            var log = recorders.SelectMany(r => r.Entries).ToList();
            string context = "Timeline:" + NL + string.Join(NL, timeline.Select(t => "  " + t)) + NL
                             + $"Compares on the primary: [{string.Join("; ", primary.Compares)}]" + NL
                             + $"Compares on the fill entry: [{string.Join("; ", fill.Compares)}]" + NL
                             + "Hosts noted before they were removed: " + string.Join(", ", noted) + "; after the last start: "
                             + string.Join(", ", notedAgain) + NL
                             + "Log (headers):" + NL + JourneyKit.Describe(log.Where(e => e.Source == "Headers" || e.Level >= LogLevel.Warning));
            Assert.True(beforeNewName == 0, "Cached headers were compared in ordinary use (before the host name changed). " + context);
            Assert.True(fill.Compares.Count == 0, "The fill entry's cached headers were compared. " + context);
            Assert.True(primary.Compares.Count == 1 && primary.Compares[0].StartsWith("week 4", StringComparison.Ordinal),
                "Another name of the primary's host did not compare its cached headers exactly once, right after the change. " + context);
            var warnings = log.Where(e => e.Level >= LogLevel.Warning).ToList();
            Assert.True(warnings.Count == 0, "Warnings in ordinary use: " + context);
            var rebuilt = log.Where(e => e.Message.Contains("renumbered", StringComparison.OrdinalIgnoreCase)
                                         || e.Message.Contains("were reset", StringComparison.Ordinal)
                                         || e.Message.Contains("rewritten", StringComparison.Ordinal)
                                         || e.Message.Contains("expired on the server", StringComparison.Ordinal)).ToList();
            Assert.True(rebuilt.Count == 0, "The cache was dropped, reset or rebuilt: " + context);
            Assert.True(notedAgain.All(n => n.EndsWith(n.StartsWith("primary", StringComparison.Ordinal) ? newHost : "127.0.0.1", StringComparison.Ordinal)),
                "The hosts were not noted again: " + context);
        }
        finally
        {
            foreach (var recorder in recorders) recorder.Dispose();
        }
    }

    private static long CachedMax(GroupData group)
    {
        lock (group.SyncRoot) return group.State.Fetched.Max;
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
