using System.Text;
using Gleaner.Core.Common;
using Gleaner.Core.Decoding;
using Gleaner.Core.Download;
using Gleaner.Core.Model;
using Gleaner.DemoServer;

namespace Gleaner.Tests.Download;

public sealed class DownloadBasicTests
{
    [Fact]
    public async Task SinglePartYEncFileIsSavedUnderItsEncodedName()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var post = Posts.YEncFile("single", "subject-name.bin", "Real Name.bin", Posts.RandomData(11, 100_000), 1);
        server.Add(post);
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 8) });
        var finished = new List<DownloadJobSnapshot>();
        h.Manager.JobFinished += (_, snapshot) =>
        {
            lock (finished) finished.Add(snapshot);
        };
        h.Manager.Start();

        var job = h.Enqueue("single", post);
        var done = await h.WaitFinishedAsync(job.Id);

        Assert.Equal(JobStatus.Completed, done.Status);
        var file = Assert.Single(done.Files);
        Assert.Equal(FileStatus.Completed, file.Status);
        Assert.Equal("Real Name.bin", file.FileName);
        Assert.Equal(Path.Combine(h.JobFolder("single"), "Real Name.bin"), file.OutputPath);
        FileAssert.Content(post.Data, file.OutputPath);
        Assert.Null(file.Error);
        Assert.Equal(1, file.SegmentsDone);
        Assert.Equal(file.TotalBytes, file.DoneBytes);
        Assert.Equal(done.TotalBytes, done.DoneBytes);
        Assert.Equal(1.0, done.Progress);
        Assert.NotNull(done.CompletedUtc);
        Assert.False(Directory.Exists(Path.Combine(h.JobFolder("single"), DownloadManager.IncompleteFolderName)));

        await h.WaitUntilAsync(() =>
        {
            lock (finished) return finished.Count > 0;
        }, what: "JobFinished");
        await Task.Delay(100);
        lock (finished)
        {
            var raised = Assert.Single(finished);
            Assert.Equal(job.Id, raised.Id);
            Assert.Equal(JobStatus.Completed, raised.Status);
        }
        Assert.Equal(0, h.Manager.GetStats().RemainingBytes);
    }

    [Fact]
    public async Task MultiPartYEncFilesDownloadByteExactWithEightConnections()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer(new DemoServerOptions { MaxConnections = 8, ResponseDelayMs = 2 });
        var big = Posts.YEncFile("multi", "big subject.part01.rar", "movie.part01.rar", Posts.RandomData(21, 600_000), 30);
        var small = Posts.YEncFile("multi2", "small subject.nfo", "movie.nfo", Posts.RandomData(22, 9_000), 5);
        server.Add(big);
        server.Add(small);
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 8) });
        h.Manager.Start();

        var job = h.Enqueue("multi", big, small);
        var done = await h.WaitFinishedAsync(job.Id);

        Assert.Equal(JobStatus.Completed, done.Status);
        Assert.Equal(2, done.FilesDone);
        var bigFile = done.Files[0];
        var smallFile = done.Files[1];
        Assert.Equal("movie.part01.rar", bigFile.FileName);
        Assert.Equal("movie.nfo", smallFile.FileName);
        Assert.Equal(30, bigFile.SegmentsDone);
        Assert.Equal(0, bigFile.SegmentsMissing);
        FileAssert.Content(big.Data, bigFile.OutputPath);
        FileAssert.Content(small.Data, smallFile.OutputPath);
        Assert.Equal(Crc32.Compute(big.Data), Crc32.Compute(File.ReadAllBytes(bigFile.OutputPath!)));

        // Every article was fetched once, over at most the configured number of connections.
        var requests = server.BodyRequests();
        Assert.Equal(35, requests.Count);
        Assert.Equal(35, requests.Distinct().Count());
        Assert.InRange(server.Server.PeakConnections, 2, 8);
        Assert.False(h.Log.Has("refused a connection"), h.Log.ToString());
    }

    [Fact]
    public async Task UUEncodedMultiPartFileIsJoinedInOrder()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var post = Posts.UUFile("uu", "uu subject.jpg", "picture.jpg", Posts.RandomData(31, 40_000), 6);
        server.Add(post);
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 8) });
        h.Manager.Start();

        var job = h.Enqueue("uu", post);
        var done = await h.WaitFinishedAsync(job.Id);

        Assert.Equal(JobStatus.Completed, done.Status);
        var file = Assert.Single(done.Files);
        Assert.Equal(FileStatus.Completed, file.Status);
        Assert.Equal("picture.jpg", file.FileName);
        Assert.Equal(6, file.SegmentsDone);
        FileAssert.Content(post.Data, file.OutputPath);
        Assert.False(Directory.Exists(Path.Combine(h.JobFolder("uu"), DownloadManager.IncompleteFolderName)));
    }

    [Fact]
    public async Task YEncPartsWithoutPartLinesAreSpooledAndJoined()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var post = Posts.YEncFile("noypart", "noypart subject.bin", "noypart.bin", Posts.RandomData(41, 50_000), 5);
        foreach (var part in post.Parts)
        {
            // Old posters: "=ybegin part=" without "=ypart" (no offsets): assembled in part order.
            string text = Encoding.Latin1.GetString(part.Body);
            int start = text.IndexOf("=ypart ", StringComparison.Ordinal);
            int end = text.IndexOf('\n', start) + 1;
            part.Body = Encoding.Latin1.GetBytes(text.Remove(start, end - start));
        }
        server.Add(post);
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 4) });
        h.Manager.Start();

        var job = h.Enqueue("noypart", post);
        var done = await h.WaitFinishedAsync(job.Id);

        var file = Assert.Single(done.Files);
        Assert.Equal(FileStatus.Completed, file.Status);
        Assert.Equal("noypart.bin", file.FileName);
        FileAssert.Content(post.Data, file.OutputPath);
    }

    [Fact]
    public async Task HostileEncodedNamesStayInsideTheJobFolder()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        string[] names =
        {
            "../../../escape1.bin",
            "..\\..\\escape1.bin",
            "C:\\Windows\\System32\\escape3.dll",
            "/etc/escape4.bin",
            "\\\\server\\share\\escape5.bin",
            "CON",
            "nul.txt",
            "COM1.dat",
            "..",
            "x:stream.bin",
            "a/b/../../../../escape6.bin",
            "   ",
            "evil\u202Etxt.exe",
        };
        var posts = names.Select((name, i) => Posts.YEncFile($"hostile{i}", $"hostile-{i}.bin", name, Posts.RandomData(100 + i, 2_000 + i), 1))
            .ToArray();
        foreach (var post in posts) server.Add(post);
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 4) });
        h.Manager.Start();

        string folder = h.JobFolder("hostile");
        var job = h.Enqueue("hostile", posts);
        var done = await h.WaitFinishedAsync(job.Id);
        Assert.Equal(JobStatus.Completed, done.Status);

        var expected = new[]
        {
            "escape1.bin", "escape1 (1).bin", "escape3.dll", "escape4.bin", "escape5.bin", "_CON", "_nul.txt", "_COM1.dat",
            "hostile-8.bin", "x_stream.bin", "escape6.bin", "hostile-11.bin", "evil_txt.exe",
        };
        var outputs = done.Files.Select(f => f.OutputPath!).ToArray();
        Assert.Equal(expected.OrderBy(n => n, StringComparer.Ordinal), outputs.Select(o => Path.GetFileName(o)).OrderBy(n => n, StringComparer.Ordinal));
        for (int i = 0; i < posts.Length; i++)
        {
            Assert.True(FileNames.IsInside(folder, outputs[i]), outputs[i]);
            Assert.Equal(folder, Path.GetDirectoryName(outputs[i]));
            FileAssert.Content(posts[i].Data, outputs[i]);
        }

        // Nothing was written anywhere else.
        foreach (string path in Directory.EnumerateFiles(temp.Root, "*", SearchOption.AllDirectories))
        {
            Assert.True(FileNames.IsInside(folder, path), $"Unexpected file {path}");
        }
        Assert.Equal(new[] { temp.Combine("jobs"), folder }.Order(StringComparer.OrdinalIgnoreCase),
            Directory.EnumerateDirectories(temp.Root, "*", SearchOption.AllDirectories).Order(StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AbsurdDeclaredSizeIsNeverAllocated()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        long hugeSize = 2L << 40; // 2 TiB
        var data = Posts.RandomData(51, 20_000);
        var post = new PostedFile
        {
            SubjectName = "huge.bin",
            EncodedName = "huge.bin",
            Data = data,
            Parts = new List<PostedPart>
            {
                new() { MessageId = $"huge1.{Guid.NewGuid():N}@test.invalid", Body = YEnc.Encode(data.AsSpan(0, 10_000), "huge.bin", hugeSize, 1, 2, 0) },
                new() { MessageId = $"huge2.{Guid.NewGuid():N}@test.invalid", Body = YEnc.Encode(data.AsSpan(10_000), "huge.bin", hugeSize, 2, 2, 10_000) },
            },
        };
        server.Add(post);
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 2) });
        h.Manager.Start();

        var job = h.Enqueue("huge", post);
        var done = await h.WaitFinishedAsync(job.Id);

        var file = Assert.Single(done.Files);
        Assert.Equal(FileStatus.Damaged, file.Status);
        Assert.Contains("declared size", file.Error);
        FileAssert.Content(data, file.OutputPath);
        Assert.Equal(JobStatus.CompletedWithWarnings, done.Status);
        Assert.True(h.Log.Has("more than 1 TiB"), h.Log.ToString());
        Assert.Null(h.Manager.GetStats().AutoPauseReason);
    }

    [Fact]
    public async Task PartsThatDoNotFitTheFileAreRejected()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var post = Posts.YEncFile("misfit", "misfit.bin", "misfit.bin", Posts.RandomData(53, 50_000), 5);
        var misfit = post.Parts[2];
        // Same name and range, but it claims another file size: it belongs to a different file.
        byte[] other = YEnc.Encode(post.Data.AsSpan((int)misfit.Offset, misfit.Length), "misfit.bin", post.Data.Length + 1000, 3, 5,
            misfit.Offset);
        server.Add(post, p => p != misfit);
        server.AddArticle(misfit.MessageId, other);
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 1) });
        h.Manager.Start();

        var job = h.Enqueue("misfit", post);
        var done = await h.WaitFinishedAsync(job.Id);

        var file = Assert.Single(done.Files);
        Assert.Equal(FileStatus.Damaged, file.Status);
        Assert.Equal(1, file.SegmentsMissing);
        var expected = (byte[])post.Data.Clone();
        Array.Clear(expected, (int)misfit.Offset, misfit.Length);
        FileAssert.Content(expected, file.OutputPath);
    }

    [Fact]
    public async Task OversizedArticleIsGivenUpAfterRetries()
    {
        using var temp = new TempFolder();
        await using var server = new TestServer();
        var post = Posts.YEncFile("oversize", "oversize.bin", "oversize.bin", Posts.RandomData(52, 30_000), 3);
        server.Add(post);
        await using var h = new Harness(temp, new[] { server.Config("main", connections: 2) },
            configure: s => s.SegmentRetries = 1,
            tune: t => t.MaxArticleBytes = 4096);
        h.Manager.Start();

        var job = h.Enqueue("oversize", post);
        var done = await h.WaitFinishedAsync(job.Id);

        var file = Assert.Single(done.Files);
        Assert.Equal(FileStatus.Failed, file.Status);
        Assert.Equal(3, file.SegmentsMissing);
        Assert.Null(file.OutputPath);
        Assert.Equal(JobStatus.Failed, done.Status);
        // Every article was tried SegmentRetries + 1 times.
        Assert.Equal(6, server.BodyRequests().Count);
        Assert.Empty(Directory.EnumerateFiles(temp.Root, "*", SearchOption.AllDirectories));
    }
}
