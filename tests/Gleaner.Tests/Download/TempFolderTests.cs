using System.Collections.Concurrent;

namespace Gleaner.Tests.Download;

/// <summary>
/// <see cref="TempFolder"/>'s Dispose deletes the shared parent folder once it is empty; a TempFolder made at that
/// moment by a test running in parallel is still created, as the parent cannot be deleted between
/// Directory.CreateDirectory finding it and creating the new folder in it.
/// </summary>
public sealed class TempFolderTests
{
    [Fact]
    public void FoldersMadeWhileOthersAreDisposed_AreAlwaysCreated()
    {
        const int Threads = 4, Folders = 250;
        var errors = new ConcurrentQueue<Exception>();
        Parallel.For(0, Threads, new ParallelOptions { MaxDegreeOfParallelism = Threads }, _ =>
        {
            for (int i = 0; i < Folders; i++)
            {
                try
                {
                    using var folder = new TempFolder();
                    if (!Directory.Exists(folder.Root)) throw new DirectoryNotFoundException(folder.Root);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    errors.Enqueue(ex);
                }
            }
        });

        Assert.True(errors.IsEmpty, $"{errors.Count} of {Threads * Folders} folders failed, the first: {errors.FirstOrDefault()}");
    }
}
