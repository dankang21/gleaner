using System.Text.Json;
using Gleaner.Core.Model;

namespace Gleaner.Tests.Model;

/// <summary>GroupState.Deleted (posts the user deleted) and PostFlags.Deleted.</summary>
public sealed class GroupStateTests
{
    [Fact]
    public void Deleted_is_an_own_empty_set_by_default()
    {
        var state = new GroupState();
        Assert.NotNull(state.Deleted);
        Assert.True(state.Deleted.IsEmpty);
        Assert.NotSame(state.Deleted, state.Read);
        Assert.NotSame(state.Deleted, state.Fetched);
        Assert.NotSame(state.Deleted, new GroupState().Deleted);
    }

    [Fact]
    public void Clone_copies_the_deleted_marks()
    {
        var state = new GroupState { Group = "alt.test", Deleted = ArticleRangeSet.Parse("1-3,7") };
        var clone = state.Clone();
        Assert.NotSame(state.Deleted, clone.Deleted);
        Assert.Equal("1-3,7", clone.Deleted.ToString());

        clone.Deleted.Add(9);
        state.Deleted.Remove(2);
        Assert.Equal("1,3,7", state.Deleted.ToString());
        Assert.Equal("1-3,7,9", clone.Deleted.ToString());
    }

    [Fact]
    public void Deleted_round_trips_through_json_as_a_range_string()
    {
        var state = new GroupState
        {
            Group = "alt.test",
            Read = ArticleRangeSet.Parse("1-5"),
            Deleted = ArticleRangeSet.Parse("1-3,7"),
            TotalPosts = 4,
            UnreadPosts = 1,
        };
        string json = JsonSerializer.Serialize(state);
        Assert.Contains("\"Deleted\":\"1-3,7\"", json, StringComparison.Ordinal);

        var loaded = JsonSerializer.Deserialize<GroupState>(json)!;
        Assert.Equal("1-3,7", loaded.Deleted.ToString());
        Assert.Equal("1-5", loaded.Read.ToString());
        Assert.Equal((4, 1), (loaded.TotalPosts, loaded.UnreadPosts));
    }

    [Theory]
    [InlineData("""{"Group":"alt.test","Fetched":"1-10","Read":"2-4","TotalPosts":10,"UnreadPosts":7}""")] // before deletions existed
    [InlineData("""{"Group":"alt.test","Fetched":"1-10","Read":"2-4","Deleted":null}""")]
    [InlineData("""{"Group":"alt.test","Fetched":"1-10","Read":"2-4","Deleted":""}""")]
    public void A_state_without_deleted_marks_loads_with_an_empty_set(string json)
    {
        var state = JsonSerializer.Deserialize<GroupState>(json)!;
        Assert.NotNull(state.Deleted);
        Assert.True(state.Deleted.IsEmpty);
        Assert.Equal("2-4", state.Read.ToString());
        Assert.Equal("1-10", state.Fetched.ToString());
    }

    [Fact]
    public void Deleted_flag_is_its_own_bit_and_survives_rule_flag_changes()
    {
        var all = Enum.GetValues<PostFlags>().Where(f => f != PostFlags.None && f != PostFlags.Deleted);
        Assert.All(all, f => Assert.Equal(PostFlags.None, f & PostFlags.Deleted));

        var post = new PostItem { Flags = PostFlags.Deleted | PostFlags.Read };
        post.SetFlag(PostFlags.Hidden, true);
        post.SetFlag(PostFlags.Hidden, false);
        post.SetFlag(PostFlags.Highlighted, false);
        Assert.True(post.HasFlag(PostFlags.Deleted));
        Assert.Equal(PostFlags.Deleted | PostFlags.Read, post.Flags);

        post.IsRead = false; // marking unread leaves the deletion alone
        Assert.Equal(PostFlags.Deleted, post.Flags);
        post.SetFlag(PostFlags.Deleted, false);
        Assert.Equal(PostFlags.None, post.Flags);
    }
}
