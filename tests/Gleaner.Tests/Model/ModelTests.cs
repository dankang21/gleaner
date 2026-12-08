using System.Text.Json;
using Gleaner.Core.Common;
using Gleaner.Core.Model;

namespace Gleaner.Tests.Model;

public sealed class ModelTests
{
    [Theory]
    [InlineData(1, 10, 10)]
    [InlineData(5, 5, 1)]
    [InlineData(1, 0, 0)]
    [InlineData(0, 0, 0)]
    [InlineData(10, 9, 0)]
    [InlineData(0, 4, 5)]
    public void NewsGroupInfo_EstimatedCount(long low, long high, long expected)
    {
        var group = new NewsGroupInfo("a.b", low, high);
        Assert.Equal(expected, group.EstimatedCount);
        Assert.Equal('y', group.Status);
        Assert.Equal($"a.b {low}-{high}", group.ToString());
    }

    [Fact]
    public void PostItem_FlagsAndCompleteness()
    {
        var post = new PostItem { Kind = PostKind.Binary, TotalParts = 4 };
        Assert.False(post.IsRead);
        post.IsRead = true;
        post.SetFlag(PostFlags.Queued, true);
        Assert.True(post.IsRead);
        Assert.True(post.HasFlag(PostFlags.Queued));
        Assert.Equal(PostFlags.Read | PostFlags.Queued, post.Flags);
        post.IsRead = false;
        post.SetFlag(PostFlags.Queued, false);
        Assert.Equal(PostFlags.None, post.Flags);

        Assert.Equal(0, post.FirstArticleNumber);
        Assert.Equal(0, post.CompletePercent);
        Assert.False(post.IsComplete);
        post.Segments.Add(new BinarySegment(1, 100, "a@b", 10));
        post.Segments.Add(new BinarySegment(2, 101, "c@d", 10));
        post.Segments.Add(new BinarySegment(3, 102, "e@f", 10));
        Assert.Equal(75, post.CompletePercent);
        Assert.Equal(100, post.FirstArticleNumber);
        post.Segments.Add(new BinarySegment(4, 103, "g@h", 10));
        Assert.True(post.IsComplete);
        Assert.Equal(100, post.CompletePercent);
        post.Segments.Add(new BinarySegment(5, 104, "i@j", 10));
        Assert.Equal(100, post.CompletePercent);
        Assert.Equal(5, post.PresentParts);

        var unknownTotal = new PostItem { Kind = PostKind.Binary };
        Assert.True(unknownTotal.IsComplete);
        Assert.Equal(100, unknownTotal.CompletePercent);
        Assert.True(new PostItem { Kind = PostKind.Text, TotalParts = 9 }.IsComplete);
    }

    [Fact]
    public void ServerConfig_PasswordIsStoredProtected()
    {
        var server = new ServerConfig();
        Assert.Equal("", server.GetPassword());
        server.SetPassword("s3cr3t ü 비밀");
        Assert.StartsWith("dpapi:", server.ProtectedPassword);
        Assert.DoesNotContain("s3cr3t", server.ProtectedPassword);
        Assert.Equal("s3cr3t ü 비밀", server.GetPassword());
        server.SetPassword("");
        Assert.Null(server.ProtectedPassword);
        server.SetPassword("x");
        server.SetPassword(null);
        Assert.Null(server.ProtectedPassword);
        Assert.Equal("", server.GetPassword());
    }

    [Fact]
    public void ServerConfig_DisplayNameCredentialsAndClone()
    {
        var server = new ServerConfig { Host = "news.example.com", SubscribedGroups = { "a.b" } };
        Assert.Equal("news.example.com", server.DisplayName);
        Assert.False(server.HasCredentials);
        server.Name = "My server";
        server.Username = "me";
        Assert.Equal("My server", server.DisplayName);
        Assert.True(server.HasCredentials);
        Assert.Equal("My server (news.example.com:563, SSL)", server.ToString());

        var clone = server.Clone();
        clone.SubscribedGroups.Add("c.d");
        clone.Name = "Other";
        Assert.Equal(new[] { "a.b" }, server.SubscribedGroups);
        Assert.Equal("My server", server.Name);
        Assert.Equal(server.Id, clone.Id);
        Assert.NotEqual(Guid.Empty, new ServerConfig().Id);
        Assert.NotEqual(new ServerConfig().Id, new ServerConfig().Id);
    }

    [Fact]
    public void ServerConfig_ConnectionSettingsDiffer()
    {
        var a = new ServerConfig { Host = "news.example.com", Username = "u", ProtectedPassword = "dpapi:x" };
        Assert.False(a.ConnectionSettingsDiffer(a.Clone()));

        var b = a.Clone();
        b.Host = "NEWS.EXAMPLE.COM";
        b.Name = "renamed";
        b.Connections = 50;
        b.Priority = 3;
        b.SubscribedGroups.Add("x.y");
        Assert.False(a.ConnectionSettingsDiffer(b));

        foreach (Action<ServerConfig> change in new Action<ServerConfig>[]
                 {
                     s => s.Host = "other.example.com",
                     s => s.Port = 119,
                     s => s.UseSsl = false,
                     s => s.AllowInvalidCertificate = true,
                     s => s.Username = "v",
                     s => s.Username = null,
                     s => s.ProtectedPassword = "dpapi:y",
                     s => s.TimeoutSeconds = 5,
                 })
        {
            var changed = a.Clone();
            change(changed);
            Assert.True(a.ConnectionSettingsDiffer(changed));
        }
    }

    [Fact]
    public void ConnectionSettingsDiffer_IgnoresReProtectedSamePassword()
    {
        var a = new ServerConfig { Host = "news.example", Username = "u" };
        a.SetPassword("secret");
        var b = a.Clone();
        b.SetPassword("secret");                            // DPAPI output differs every time
        Assert.NotEqual(a.ProtectedPassword, b.ProtectedPassword);
        Assert.False(a.ConnectionSettingsDiffer(b));

        b.SetPassword("other");
        Assert.True(a.ConnectionSettingsDiffer(b));
    }

    [Fact]
    public void ConnectionSettingsDiffer_SeesHeaderCompression()
    {
        var a = new ServerConfig { Host = "news.example" };
        var b = a.Clone();
        b.UseHeaderCompression = !a.UseHeaderCompression;
        Assert.True(a.ConnectionSettingsDiffer(b));
    }

    [Fact]
    public void DownloadFile_SizesAndPar2Detection()
    {
        var file = new DownloadFile { FileName = "Some.Release.vol07+08.PAR2" };
        file.Segments.Add(new DownloadSegment { Bytes = 100 });
        file.Segments.Add(new DownloadSegment { Bytes = 250 });
        Assert.Equal(350, file.TotalBytes);
        Assert.True(file.IsPar2);
        Assert.True(file.IsPar2Volume);

        file.FileName = "Some.Release.par2";
        Assert.True(file.IsPar2);
        Assert.False(file.IsPar2Volume);
        file.FileName = "Some.Release.part01.rar";
        Assert.False(file.IsPar2);
        Assert.False(file.IsPar2Volume);
        file.FileName = "";
        Assert.False(file.IsPar2);

        Assert.Equal(-1, new DownloadSegment().DecodedOffset);
        Assert.Equal(SegmentState.Pending, new DownloadSegment().State);
        Assert.NotEqual(new DownloadFile().Id, new DownloadFile().Id);
    }

    [Theory]
    [InlineData("Anthology.Vol.2.par2")]
    [InlineData("Iceland.Volcanoes.par2")]
    public void DownloadFile_IndexFilesWhoseNameContainsVol_AreNotVolumes(string name)
    {
        Assert.False(new DownloadFile { FileName = name }.IsPar2Volume);
    }

    [Theory]
    [InlineData("name.vol00+01.par2", true)]
    [InlineData("name.VOL03+04.PAR2", true)]
    [InlineData("file.vol20-29.par2", true)]                // PAR 2.0 spec notation
    [InlineData("file.vol07_08.par2", true)]
    [InlineData("name.par2", false)]
    [InlineData("Anthology.Vol.2.par2", false)]
    [InlineData("Iceland.Volcanoes.par2", false)]
    [InlineData("name.vol00+01.par2.txt", false)]
    [InlineData(null, false)]
    public void IsPar2VolumeName_MatchesOnlyRecoveryVolumes(string? name, bool expected)
    {
        Assert.Equal(expected, DownloadFile.IsPar2VolumeName(name));
        if (name is not null) Assert.Equal(expected, new DownloadFile { FileName = name }.IsPar2Volume);
    }

    [Fact]
    public void DownloadJob_Defaults()
    {
        var before = DateTime.UtcNow;
        var job = new DownloadJob();
        Assert.NotEqual(Guid.Empty, job.Id);
        Assert.InRange(job.AddedUtc, before, DateTime.UtcNow);
        Assert.Equal(JobStatus.Queued, job.Status);
        Assert.Empty(job.Files);
        Assert.False(job.PostProcessed);
    }

    [Fact]
    public void AppSettings_ServerLookupAndDefaults()
    {
        var enabled = new ServerConfig { Host = "a" };
        var disabled = new ServerConfig { Host = "b", Enabled = false };
        var blank = new ServerConfig { Host = "  " };
        var settings = new AppSettings { Servers = { enabled, disabled, blank } };

        Assert.Equal(new[] { enabled }, settings.EnabledServers);
        Assert.Same(disabled, settings.FindServer(disabled.Id));
        Assert.Null(settings.FindServer(Guid.NewGuid()));
        // "Gleaner Downloads" when the tests run from inside Downloads\Gleaner (a clone there).
        string downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        bool runFromThere = ProgramFolder.IsOrContains(Path.Combine(downloads, "Gleaner"));
        Assert.Equal(Path.Combine(downloads, runFromThere ? "Gleaner Downloads" : "Gleaner"), AppSettings.DefaultDownloadFolder());
        Assert.True(Path.IsPathFullyQualified(settings.DownloadFolder));
    }

    [Fact]
    public void AppSettings_JsonOmitsComputedProperties()
    {
        var settings = new AppSettings { Servers = { new ServerConfig { Host = "a", Name = "" } } };
        string json = JsonSerializer.Serialize(settings);
        Assert.DoesNotContain("EnabledServers", json);
        Assert.DoesNotContain("DisplayName", json);
        Assert.DoesNotContain("HasCredentials", json);
        Assert.DoesNotContain("TotalBytes", JsonSerializer.Serialize(new DownloadFile()));
        Assert.DoesNotContain("IsPar2", JsonSerializer.Serialize(new DownloadFile()));
    }

    [Fact]
    public void FilterRule_CloneIsIndependent()
    {
        var rule = new FilterRule { Pattern = "*x*", Field = FilterField.From, Action = FilterAction.Highlight, Color = "#FF0000" };
        var clone = rule.Clone();
        clone.Pattern = "changed";
        clone.Enabled = false;
        Assert.Equal("*x*", rule.Pattern);
        Assert.True(rule.Enabled);
        Assert.Equal((FilterField.From, FilterAction.Highlight, "#FF0000", "*"), (clone.Field, clone.Action, clone.Color, clone.GroupPattern));
    }

    [Fact]
    public void GroupStateAndHeader_Defaults()
    {
        var state = new GroupState();
        Assert.NotNull(state.Fetched);
        Assert.NotNull(state.Read);
        Assert.NotSame(state.Fetched, state.Read);
        Assert.Equal("", state.Group);

        var header = new ArticleHeader { Number = 42, Subject = "Hello" };
        Assert.Equal("42 Hello", header.ToString());
        Assert.Equal("", header.MessageId);
    }

    [Fact]
    public void GroupState_CloneIsDeep()
    {
        var state = new GroupState { Group = "a.b", ServerHigh = 9, TotalPosts = 3 };
        state.Fetched.AddRange(1, 5);
        state.Read.Add(2);
        var copy = state.Clone();
        state.Fetched.AddRange(6, 9);
        state.Read.Add(3);
        Assert.Equal("a.b", copy.Group);
        Assert.Equal(9, copy.ServerHigh);
        Assert.Equal(3, copy.TotalPosts);
        Assert.Equal(5, copy.Fetched.Count);
        Assert.Equal(1, copy.Read.Count);
    }
}
