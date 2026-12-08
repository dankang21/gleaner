using Gleaner.Core.Storage;

namespace Gleaner.Tests.Storage;

/// <summary>Unique temporary folder under %TEMP%, deleted (with retries) on dispose.</summary>
internal sealed class TestDirectory : IDisposable
{
    public TestDirectory()
    {
        Root = Path.Combine(Path.GetTempPath(), "gleaner-storage-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }

    /// <summary>AppPaths with DataDir = &lt;Root&gt;\data (not created).</summary>
    public AppPaths CreatePaths() => new(Path.Combine(Root, "data"));

    public void Dispose()
    {
        for (int attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(50);
            }
        }
    }
}

/// <summary>Tests that measure time run alone so parallel test classes do not distort the numbers.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class StoragePerformanceCollection
{
    public const string Name = "Storage performance";
}
