using Gleaner.Core.Model;
using Gleaner.Core.PostProcess;

namespace Gleaner.Tests.Download;

public sealed class DownloadPar2Tests
{
    private sealed class Par2Set
    {
        public required PostedFile Data1 { get; init; }
        public required PostedFile Data2 { get; init; }
        public required PostedFile Index { get; init; }
        public required PostedFile Vol1 { get; init; }
        public required PostedFile Vol2 { get; init; }
        public required PostedFile Vol4 { get; init; }
        public required PostedFile Vol8 { get; init; }

        public PostedFile[] All => new[] { Data1, Data2, Index, Vol1, Vol2, Vol4, Vol8 };
    }

    private static Par2Set MakeSet(string id, int seed)
    {
        PostedFile Make(string name, int size, int parts, int s) =>
            Posts.YEncFile($"{id}-{name}", name, name, Posts.RandomData(seed + s, size), parts);
        return new Par2Set
        {
            Data1 = Make("set.part1.rar", 60_000, 6, 1),
            Data2 = Make("set.part2.rar", 45_000, 5, 2),
            Index = Make("set.par2", 3_000, 1, 3),
            // Volume sizes grow with their block counts, as real ones do.
            Vol1 = Make("set.vol00+01.par2", 4_000, 1, 4),
            Vol2 = Make("set.vol01+02.par2", 8_000, 1, 5),
            Vol4 = Make("set.vol03+04.par2", 16_000, 2, 6),
            Vol8 = Make("set.vol07+08.par2", 32_000, 4, 7),
        };
    }

    [Fact]
    public async Task NeededRecoveryBlocksFetchExactlyTheCheapestVolumes()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var set = MakeSet("par2", 130);
        foreach (var file in set.All) server.Add(file);
        var post = new FakePostProcessor((_, call) => call == 1
            ? new PostProcessResult { Outcome = PostProcessOutcome.NeedRecoveryBlocks, AdditionalBlocksNeeded = 3, Summary = "Need 3 more blocks" }
            : new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = "Repaired 3 blocks" });
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 1) }, postProcessor: post);
        h.Manager.Start();

        var job = h.Enqueue("par2", set.All);
        Assert.Equal(new[] { false, false, false, true, true, true, true }, h.Job(job.Id)!.Files.Select(f => f.Paused));
        var done = await h.WaitFinishedAsync(job.Id);

        Assert.Equal(JobStatus.Completed, done.Status);
        Assert.Equal("Repaired 3 blocks", done.Message);
        Assert.Equal(2, post.Requests.Count);
        var first = post.Requests[0];
        Assert.Equal(h.JobFolder("par2"), first.Folder);
        Assert.Equal(15, first.RecoveryBlocksOnServer);
        Assert.Equal(3, first.Files.Count);
        Assert.True(first.Verify && first.Repair && first.Extract);
        var second = post.Requests[1];
        Assert.Equal(12, second.RecoveryBlocksOnServer);
        Assert.Equal(5, second.Files.Count);

        var files = done.Files;
        foreach (int i in new[] { 0, 1, 2, 3, 4 })
        {
            Assert.Equal(FileStatus.Completed, files[i].Status);
            Assert.False(files[i].Paused);
            FileAssert.Content(set.All[i].Data, files[i].OutputPath);
        }
        foreach (int i in new[] { 5, 6 })
        {
            Assert.True(files[i].Paused);
            Assert.Equal(FileStatus.Skipped, files[i].Status);
            Assert.Null(files[i].OutputPath);
        }

        var requests = server.BodyRequests();
        Assert.Equal(set.Index.Parts[0].MessageId, requests[0]); // the index file comes first
        Assert.DoesNotContain(requests, id => set.Vol4.MessageIds.Contains(id) || set.Vol8.MessageIds.Contains(id));
        Assert.Contains(set.Vol1.Parts[0].MessageId, requests);
        Assert.Contains(set.Vol2.Parts[0].MessageId, requests);
        Assert.Equal(0, h.Manager.GetStats().RemainingBytes);
    }

    [Fact]
    public async Task NotEnoughRecoveryBlocksFinishesWithWarnings()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var set = MakeSet("par2-short", 140);
        foreach (var file in set.All) server.Add(file);
        var post = new FakePostProcessor((_, _) =>
            new PostProcessResult { Outcome = PostProcessOutcome.NeedRecoveryBlocks, AdditionalBlocksNeeded = 20 });
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 2) }, postProcessor: post);
        h.Manager.Start();

        var job = h.Enqueue("par2-short", set.All);
        var done = await h.WaitFinishedAsync(job.Id);

        Assert.Equal(JobStatus.CompletedWithWarnings, done.Status);
        Assert.Equal("Not enough recovery blocks: need 20, have 15", done.Message);
        Assert.Single(post.Requests);
        Assert.All(done.Files.Skip(3), f => Assert.True(f.Paused));
        Assert.Equal(12, server.BodyRequests().Count); // data and index only
    }

    [Fact]
    public async Task SuccessfulRepairOfDamagedFilesCompletes()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var set = MakeSet("par2-repair", 150);
        foreach (var file in set.All) server.Add(file, p => p != set.Data1.Parts[2]);
        var post = new FakePostProcessor((_, _) => new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = "Repaired 1 block" });
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 2) }, postProcessor: post);
        h.Manager.Start();

        var job = h.Enqueue("par2-repair", set.All);
        var done = await h.WaitFinishedAsync(job.Id);

        // PAR2 verified and repaired the damage: the file on disk is whole again, so the queue no longer calls it damaged
        // (this post-processor names no verified files, so its success vouches for the job's damaged files).
        Assert.Equal(FileStatus.Completed, done.Files[0].Status);
        Assert.Null(done.Files[0].Error);
        Assert.Equal(FileStatus.Completed, h.Manager.History.GetStatus(set.Data1.Parts[0].MessageId));
        Assert.Equal(JobStatus.Completed, done.Status);
        Assert.Equal("Repaired 1 block", done.Message);
    }

    [Fact]
    public async Task SuccessWithoutRepairLeavesDamagedFilesAsWarnings()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var set = MakeSet("par2-norepair", 160);
        foreach (var file in set.All) server.Add(file, p => p != set.Data1.Parts[2]);
        var post = new FakePostProcessor((_, _) => new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = "Verified" });
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 2) }, postProcessor: post,
            configure: s => s.AutoRepair = false);
        h.Manager.Start();

        var job = h.Enqueue("par2-norepair", set.All);
        var done = await h.WaitFinishedAsync(job.Id);

        Assert.Equal(JobStatus.CompletedWithWarnings, done.Status);
        Assert.Contains("1 damaged file(s)", done.Message);
        Assert.False(post.Requests[0].Repair);
    }

    [Fact]
    public async Task PostProcessingRunsOneJobAtATimeAndReportsProgress()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var a = Posts.YEncFile("pp-a", "a.bin", "a.bin", Posts.RandomData(170, 20_000), 2);
        var b = Posts.YEncFile("pp-b", "b.bin", "b.bin", Posts.RandomData(171, 20_000), 2);
        var c = Posts.YEncFile("pp-c", "c.bin", "c.bin", Posts.RandomData(172, 20_000), 2);
        server.Add(a);
        server.Add(b);
        server.Add(c);
        var post = new FakePostProcessor((_, call) => new PostProcessResult { Outcome = PostProcessOutcome.Success, Summary = $"done {call}" })
        {
            Delay = TimeSpan.FromMilliseconds(400),
        };
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 4) }, postProcessor: post);
        h.Manager.Start();

        var jobA = h.Enqueue("a", a);
        var jobB = h.Enqueue("b", b);
        var verifying = await h.WaitJobAsync(jobA.Id, j => j.Status == JobStatus.Verifying && j.Message == "Verifying PAR2 files",
            what: "the progress report");
        Assert.False(verifying.IsFinished);

        // Downloads go on while a job is post-processed.
        var jobC = h.Enqueue("c", c);
        await h.WaitJobAsync(jobC.Id, j => j.Files[0].Status == FileStatus.Completed, what: "job c to download");
        Assert.True(post.Requests.Count < 3, "job c finished downloading while others were post-processed");

        foreach (var id in new[] { jobA.Id, jobB.Id, jobC.Id }) Assert.Equal(JobStatus.Completed, (await h.WaitFinishedAsync(id)).Status);
        Assert.Equal(1, post.MaxConcurrent);
        Assert.Equal(3, post.Requests.Count);
    }
}
