using Gleaner.Core.Model;
using Gleaner.Core.Storage;

namespace Gleaner.Tests.Storage;

public sealed class GroupStateStoreTests
{
    private static readonly Guid ServerA = Guid.NewGuid();
    private static readonly Guid ServerB = Guid.NewGuid();

    [Fact]
    public void Load_Missing_ReturnsEmptyStateForThatGroup()
    {
        using var dir = new TestDirectory();
        var store = new GroupStateStore(dir.CreatePaths());

        var state = store.Load(ServerA, "alt.binaries.test");

        Assert.Equal(ServerA, state.ServerId);
        Assert.Equal("alt.binaries.test", state.Group);
        Assert.True(state.Fetched.IsEmpty);
        Assert.True(state.Read.IsEmpty);
        Assert.Equal(0, state.ServerHigh);
        Assert.Null(state.LastCheckedUtc);
    }

    [Fact]
    public void SaveThenLoad_Roundtrips()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        var store = new GroupStateStore(paths);
        var checkedAt = new DateTime(2026, 12, 4, 13, 14, 15, DateTimeKind.Utc);
        var state = new GroupState
        {
            ServerId = ServerA,
            Group = "alt.binaries.test",
            Fetched = ArticleRangeSet.Parse("1-100000,100002,200000-300000"),
            Read = ArticleRangeSet.Parse("5,7,9-12"),
            ServerLow = 1,
            ServerHigh = 300_000,
            ServerCount = 299_999,
            LastCheckedUtc = checkedAt,
            TotalPosts = 1234,
            UnreadPosts = 1000,
        };

        store.Save(state);
        var loaded = new GroupStateStore(paths).Load(ServerA, "alt.binaries.test");

        Assert.Equal(state.Fetched.ToString(), loaded.Fetched.ToString());
        Assert.Equal(state.Read.ToString(), loaded.Read.ToString());
        Assert.Equal((1L, 300_000L, 299_999L), (loaded.ServerLow, loaded.ServerHigh, loaded.ServerCount));
        Assert.Equal(checkedAt, loaded.LastCheckedUtc);
        Assert.Equal((1234, 1000), (loaded.TotalPosts, loaded.UnreadPosts));

        string json = File.ReadAllText(paths.GetGroupStateFile(ServerA, "alt.binaries.test"));
        Assert.Contains("\"Fetched\": \"1-100000,100002,200000-300000\"", json);
    }

    [Fact]
    public void GroupsAndServersAreIndependent()
    {
        using var dir = new TestDirectory();
        var store = new GroupStateStore(dir.CreatePaths());
        store.Save(new GroupState { ServerId = ServerA, Group = "a.b", Read = ArticleRangeSet.Parse("1") });
        store.Save(new GroupState { ServerId = ServerA, Group = "A.B", Read = ArticleRangeSet.Parse("2") });
        store.Save(new GroupState { ServerId = ServerB, Group = "a.b", Read = ArticleRangeSet.Parse("3") });

        Assert.Equal("1", store.Load(ServerA, "a.b").Read.ToString());
        Assert.Equal("2", store.Load(ServerA, "A.B").Read.ToString());
        Assert.Equal("3", store.Load(ServerB, "a.b").Read.ToString());
        Assert.True(store.Load(ServerB, "A.B").Read.IsEmpty);
    }

    [Fact]
    public void Delete_RemovesStateAndToleratesMissingState()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        var store = new GroupStateStore(paths);
        store.Save(new GroupState { ServerId = ServerA, Group = "a.b", Read = ArticleRangeSet.Parse("1-9") });

        store.Delete(ServerA, "a.b");

        Assert.False(File.Exists(paths.GetGroupStateFile(ServerA, "a.b")));
        Assert.True(store.Load(ServerA, "a.b").Read.IsEmpty);
        store.Delete(ServerA, "a.b");
        store.Delete(ServerB, "never.saved");
    }

    [Fact]
    public void Load_CorruptState_ReturnsEmptyStateAndQuarantinesFile()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        string file = paths.GetGroupStateFile(ServerA, "a.b");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "{ \"Fetched\": \"1-5\", ");

        var state = new GroupStateStore(paths).Load(ServerA, "a.b");

        Assert.True(state.Fetched.IsEmpty);
        Assert.Equal("a.b", state.Group);
        Assert.False(File.Exists(file));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(file)!, "*.corrupt-*"));
    }

    [Fact]
    public void Load_RepairsNullRangesNegativeNumbersAndForeignIds()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        string file = paths.GetGroupStateFile(ServerA, "a.b");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, $$"""
            { "ServerId": "{{ServerB}}", "Group": "a.b", "Fetched": null, "Read": null,
              "ServerLow": -5, "ServerHigh": -1, "ServerCount": -9, "TotalPosts": -3, "UnreadPosts": 7 }
            """);

        var state = new GroupStateStore(paths).Load(ServerA, "a.b");

        Assert.Equal(ServerA, state.ServerId);
        Assert.NotNull(state.Fetched);
        Assert.NotNull(state.Read);
        Assert.Equal((0L, 0L, 0L), (state.ServerLow, state.ServerHigh, state.ServerCount));
        Assert.Equal((0, 0), (state.TotalPosts, state.UnreadPosts));
    }

    [Fact]
    public void Load_StateOfAnotherGroup_IsNotReturned()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        string file = paths.GetGroupStateFile(ServerA, "a.b");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, """{ "Group": "x.y", "Read": "1-10" }""");

        var state = new GroupStateStore(paths).Load(ServerA, "a.b");

        Assert.Equal("a.b", state.Group);
        Assert.True(state.Read.IsEmpty);
    }

    [Fact]
    public void ConcurrentSavesOfManyGroups_AreAllPersisted()
    {
        using var dir = new TestDirectory();
        var store = new GroupStateStore(dir.CreatePaths());

        Parallel.For(0, 200, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
        {
            var state = new GroupState { ServerId = ServerA, Group = "group." + (i % 50) };
            state.Read.AddRange(i % 50, (i % 50) + 10);
            store.Save(state);
            _ = store.Load(ServerA, "group." + ((i + 7) % 50));
        });

        for (int g = 0; g < 50; g++)
        {
            Assert.Equal($"{g}-{g + 10}", store.Load(ServerA, "group." + g).Read.ToString());
        }
    }

    [Fact]
    public void Arguments_AreValidated()
    {
        using var dir = new TestDirectory();
        var store = new GroupStateStore(dir.CreatePaths());
        Assert.Throws<ArgumentNullException>(() => new GroupStateStore(null!));
        Assert.Throws<ArgumentNullException>(() => store.Load(ServerA, null!));
        Assert.Throws<ArgumentNullException>(() => store.Save(null!));
        Assert.Throws<ArgumentNullException>(() => store.Save(new GroupState { Group = null! }));
    }
}
