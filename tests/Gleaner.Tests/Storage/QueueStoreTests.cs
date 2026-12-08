using Gleaner.Core.Model;
using Gleaner.Core.Storage;

namespace Gleaner.Tests.Storage;

public sealed class QueueStoreTests
{
    [Fact]
    public void Load_Missing_ReturnsEmptyList()
    {
        using var dir = new TestDirectory();
        var jobs = new QueueStore(dir.CreatePaths()).Load();
        Assert.NotNull(jobs);
        Assert.Empty(jobs);
    }

    [Fact]
    public void SaveThenLoad_RoundtripsJobsFilesAndSegmentStates()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        var store = new QueueStore(paths);
        var job = CreateJob("Some.Release.2026", fileCount: 3, segmentsPerFile: 5);
        job.Status = JobStatus.CompletedWithWarnings;
        job.Paused = true;
        job.Message = "PAR2: repaired 3 blocks";
        job.CompletedUtc = new DateTime(2026, 12, 4, 10, 0, 0, DateTimeKind.Utc);
        job.PostProcessed = true;
        var file = job.Files[1];
        file.Status = FileStatus.Damaged;
        file.Paused = true;
        file.FileCrc = 0xDEADBEEF;
        file.FileSize = 123_456_789_012;
        file.OutputPath = @"D:\Downloads\Some.Release\file.part02.rar";
        file.Error = "CRC mismatch";
        var segment = file.Segments[2];
        segment.State = SegmentState.Missing;
        segment.Attempts = 4;
        segment.MissingOn = [Guid.NewGuid(), Guid.NewGuid()];
        segment.DecodedOffset = 0;
        segment.DecodedSize = 768_000;
        segment.DecodedCrc = uint.MaxValue;
        file.Segments[3].State = SegmentState.Done;
        file.Segments[4].State = SegmentState.Failed;
        var second = CreateJob("다운로드 작업", fileCount: 1, segmentsPerFile: 1);

        store.Save([job, second]);
        var loaded = new QueueStore(paths).Load();

        Assert.Equal(2, loaded.Count);
        AssertJobEqual(job, loaded[0]);
        AssertJobEqual(second, loaded[1]);
        Assert.False(File.Exists(paths.QueueFile + ".tmp"));
    }

    [Fact]
    public void Save_WritesCompactVersionedJson()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        new QueueStore(paths).Save([CreateJob("x", 2, 3)]);
        string json = File.ReadAllText(paths.QueueFile);
        Assert.StartsWith("{\"Version\":1,\"Jobs\":[", json);
        Assert.DoesNotContain("\n", json);
        Assert.Contains("\"State\":\"Pending\"", json);
        Assert.DoesNotContain("MissingOn", json);
    }

    [Fact]
    public void SaveEmptyQueue_LoadsEmpty()
    {
        using var dir = new TestDirectory();
        var store = new QueueStore(dir.CreatePaths());
        store.Save([CreateJob("a", 1, 1)]);
        store.Save([]);
        Assert.Empty(store.Load());
    }

    [Theory]
    [InlineData("{\"Version\":1,\"Jobs\":[{\"Name\":\"x\",")]
    [InlineData("[]")]
    [InlineData("\u0000\u0001garbage")]
    [InlineData("{\"Jobs\":[{\"Status\":\"Exploded\"}]}")]
    public void Load_CorruptQueue_ReturnsEmptyAndKeepsCopy(string content)
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        Directory.CreateDirectory(paths.DataDir);
        File.WriteAllText(paths.QueueFile, content);

        Assert.Empty(new QueueStore(paths).Load());
        Assert.Single(Directory.GetFiles(paths.DataDir, "queue.json.corrupt-*"));
    }

    [Fact]
    public void Load_RepairsNullsDuplicatesUndefinedEnumsAndNegativeNumbers()
    {
        using var dir = new TestDirectory();
        var paths = dir.CreatePaths();
        Directory.CreateDirectory(paths.DataDir);
        var id = Guid.NewGuid();
        var fileId = Guid.NewGuid();
        File.WriteAllText(paths.QueueFile, $$"""
            {"Jobs":[
              null,
              {"Id":"{{id}}","Name":null,"Folder":null,"Status":77,"Files":null},
              {"Id":"{{id}}","Name":"dup","Files":[
                 null,
                 {"Id":"{{fileId}}","Subject":null,"Poster":null,"FileName":null,"Groups":["a",null],"FileSize":-5,"Status":99,"Segments":[
                    null,
                    {"Number":1,"MessageId":null,"Bytes":-1,"Attempts":-2,"DecodedOffset":-7,"DecodedSize":-3,"State":9}]},
                 {"Id":"{{fileId}}","Segments":null,"Groups":null}]},
              {"Id":"00000000-0000-0000-0000-000000000000","Files":[{"Id":"00000000-0000-0000-0000-000000000000"}]}
            ]}
            """);

        var jobs = new QueueStore(paths).Load();

        Assert.Equal(3, jobs.Count);
        Assert.Equal(3, jobs.Select(j => j.Id).Distinct().Count());
        Assert.All(jobs, j => Assert.NotEqual(Guid.Empty, j.Id));
        Assert.Equal(id, jobs[0].Id);
        Assert.Equal(("", "", JobStatus.Queued), (jobs[0].Name, jobs[0].Folder, jobs[0].Status));
        Assert.Empty(jobs[0].Files);

        var files = jobs.SelectMany(j => j.Files).ToList();
        Assert.Equal(3, files.Count);
        Assert.Equal(3, files.Select(f => f.Id).Distinct().Count());
        Assert.All(files, f => Assert.NotEqual(Guid.Empty, f.Id));
        var repaired = jobs[1].Files[0];
        Assert.Equal(fileId, repaired.Id);
        Assert.Equal(("", "", "", 0L, FileStatus.Queued), (repaired.Subject, repaired.Poster, repaired.FileName, repaired.FileSize, repaired.Status));
        Assert.Equal(new[] { "a" }, repaired.Groups);
        var segment = Assert.Single(repaired.Segments);
        Assert.Equal(("", 0L, 0, -1L, 0, SegmentState.Pending), (segment.MessageId, segment.Bytes, segment.Attempts, segment.DecodedOffset, segment.DecodedSize, segment.State));
        Assert.NotNull(jobs[1].Files[1].Segments);
        Assert.NotNull(jobs[1].Files[1].Groups);
    }

    [Fact]
    public void LoneSurrogatesInNames_DoNotBreakSaving()
    {
        // A lone surrogate in a job name, file name or subject must not make every queue save throw; the file name is
        // stored with U+FFFD in its place.
        using var dir = new TestDirectory();
        var store = new QueueStore(dir.CreatePaths());
        var job = new DownloadJob { Name = "job\uD83D", Folder = @"C:\x" };
        job.Files.Add(new DownloadFile { FileName = "file\uD83D.rar", Subject = "s\uDC00" });

        var ex = Record.Exception(() => store.Save([job]));

        Assert.Null(ex);
        Assert.Equal("file\uFFFD.rar", Assert.Single(Assert.Single(store.Load()).Files).FileName);
    }

    [Fact]
    [Trait("Category", TestTiming.Category)]
    public void LargeQueue_RoundtripsQuickly()
    {
        using var dir = new TestDirectory();
        var store = new QueueStore(dir.CreatePaths());
        var jobs = Enumerable.Range(0, 20).Select(i => CreateJob("job " + i, fileCount: 50, segmentsPerFile: 100)).ToList();

        var sw = System.Diagnostics.Stopwatch.StartNew();
        store.Save(jobs);
        var loaded = store.Load();
        sw.Stop();

        Assert.Equal(100_000, loaded.Sum(j => j.Files.Sum(f => f.Segments.Count)));
        Assert.Equal(jobs[19].Files[49].Segments[99].MessageId, loaded[19].Files[49].Segments[99].MessageId);
        Assert.True(sw.Elapsed < TestTiming.Limit(10_000), sw.Elapsed.ToString());
    }

    [Fact]
    public void Arguments_AreValidated()
    {
        using var dir = new TestDirectory();
        Assert.Throws<ArgumentNullException>(() => new QueueStore(null!));
        Assert.Throws<ArgumentNullException>(() => new QueueStore(dir.CreatePaths()).Save(null!));
    }

    private static DownloadJob CreateJob(string name, int fileCount, int segmentsPerFile)
    {
        var job = new DownloadJob
        {
            Name = name,
            Folder = @"C:\Downloads\" + name,
            AddedUtc = new DateTime(2026, 12, 1, 8, 30, 0, DateTimeKind.Utc),
        };
        for (int f = 0; f < fileCount; f++)
        {
            var file = new DownloadFile
            {
                Subject = $"{name} [{f + 1}/{fileCount}] - \"file.part{f + 1:00}.rar\" yEnc (1/{segmentsPerFile})",
                Poster = "poster <poster@example.com>",
                PostedUtc = new DateTime(2026, 11, 30, 1, 2, 3, DateTimeKind.Utc),
                Groups = ["alt.binaries.test", "alt.binaries.misc"],
                FileName = $"file.part{f + 1:00}.rar",
            };
            for (int s = 0; s < segmentsPerFile; s++)
            {
                file.Segments.Add(new DownloadSegment
                {
                    Number = s + 1,
                    Bytes = 768_000 + s,
                    MessageId = $"part{s + 1}of{segmentsPerFile}.{Guid.NewGuid():N}@example.com",
                });
            }
            job.Files.Add(file);
        }
        return job;
    }

    private static void AssertJobEqual(DownloadJob expected, DownloadJob actual)
    {
        Assert.Equal((expected.Id, expected.Name, expected.Folder, expected.AddedUtc, expected.CompletedUtc), (actual.Id, actual.Name, actual.Folder, actual.AddedUtc, actual.CompletedUtc));
        Assert.Equal((expected.Status, expected.Paused, expected.Message, expected.PostProcessed), (actual.Status, actual.Paused, actual.Message, actual.PostProcessed));
        Assert.Equal(expected.Files.Count, actual.Files.Count);
        for (int i = 0; i < expected.Files.Count; i++)
        {
            var e = expected.Files[i];
            var a = actual.Files[i];
            Assert.Equal((e.Id, e.Subject, e.Poster, e.PostedUtc, e.FileName, e.FileSize, e.FileCrc), (a.Id, a.Subject, a.Poster, a.PostedUtc, a.FileName, a.FileSize, a.FileCrc));
            Assert.Equal((e.Status, e.Paused, e.OutputPath, e.Error), (a.Status, a.Paused, a.OutputPath, a.Error));
            Assert.Equal(e.Groups, a.Groups);
            Assert.Equal(e.Segments.Count, a.Segments.Count);
            for (int s = 0; s < e.Segments.Count; s++)
            {
                var es = e.Segments[s];
                var @as = a.Segments[s];
                Assert.Equal((es.Number, es.Bytes, es.MessageId, es.State, es.Attempts), (@as.Number, @as.Bytes, @as.MessageId, @as.State, @as.Attempts));
                Assert.Equal((es.DecodedOffset, es.DecodedSize, es.DecodedCrc), (@as.DecodedOffset, @as.DecodedSize, @as.DecodedCrc));
                Assert.Equal(es.MissingOn, @as.MissingOn);
            }
        }
    }
}
