using System.Diagnostics;
using Gleaner.Core.Model;
using Gleaner.Core.PostProcess;

namespace Gleaner.Tests.PostProcess;

public class ExternalToolsTests
{
    private static string Cmd => Path.Combine(Environment.SystemDirectory, "cmd.exe");

    [Fact]
    public async Task RunAsync_CapturesOutputAndExitCode()
    {
        using var dir = new TempDir();
        (int exitCode, string output) = await ExternalTools.RunAsync(Cmd, ["/d", "/c", "echo hello&& echo oops 1>&2&& exit 3"], dir.Root);
        Assert.Equal(3, exitCode);
        Assert.Contains("hello", output, StringComparison.Ordinal);
        Assert.Contains("oops", output, StringComparison.Ordinal);

        (int cdExit, string cdOutput) = await ExternalTools.RunAsync(Cmd, ["/d", "/c", "cd"], dir.Root);
        Assert.Equal(0, cdExit);
        Assert.Contains(dir.Root, cdOutput, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Category", TestTiming.Category)]
    public async Task RunAsync_ClosesStandardInput_SoPromptsDoNotHang()
    {
        using var timeout = new CancellationTokenSource(TestTiming.Limit(20_000));
        var watch = Stopwatch.StartNew();
        var (exitCode, _) = await ExternalTools.RunAsync(Cmd, ["/d", "/c", "set /p answer=Password: "], Path.GetTempPath(), timeout.Token);
        Assert.NotEqual(0, exitCode); // end of input
        Assert.True(watch.Elapsed < TestTiming.Limit(15_000), $"took {watch.Elapsed}");
    }

    [Fact]
    [Trait("Category", TestTiming.Category)]
    public async Task RunAsync_KillsTheProcessOnCancellation()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var watch = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ExternalTools.RunAsync(Cmd, ["/d", "/c", "ping -n 30 127.0.0.1"], Path.GetTempPath(), cts.Token));
        Assert.True(watch.Elapsed < TestTiming.Limit(10_000), $"took {watch.Elapsed}");
    }

    [Fact]
    public async Task RunAsync_RefusesBatchFiles_AndReportsMissingPrograms()
    {
        using var dir = new TempDir();
        string batch = dir.Write("fake7z.cmd", "@echo off\r\necho hi\r\n"u8.ToArray());
        await Assert.ThrowsAsync<InvalidOperationException>(() => ExternalTools.RunAsync(batch, ["x"], dir.Root));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ExternalTools.RunAsync(dir.PathOf("tool.BAT"), ["x"], dir.Root));
        await Assert.ThrowsAnyAsync<Exception>(() => ExternalTools.RunAsync(dir.PathOf("missing.exe"), ["x"], dir.Root));
    }

    [Fact]
    public void ConfiguredPaths_WinOverAutoDetection()
    {
        using var dir = new TempDir();
        string sevenZip = dir.Write("7z.exe", [0]);
        string unrar = dir.Write("UnRAR.exe", [0]);

        Assert.Equal(sevenZip, ExternalTools.FindSevenZip(new AppSettings { SevenZipPath = sevenZip }));
        Assert.Equal(sevenZip, ExternalTools.FindSevenZip(new AppSettings { SevenZipPath = "\"" + sevenZip + "\"" }));
        Assert.Equal(sevenZip, ExternalTools.FindSevenZip(new AppSettings { SevenZipPath = dir.Root }));
        Assert.Equal(unrar, ExternalTools.FindUnrar(new AppSettings { UnrarPath = unrar }));
        Assert.Equal(unrar, ExternalTools.FindUnrar(new AppSettings { UnrarPath = dir.Root }));

        // Unusable settings fall back to auto-detection (whatever this machine has) without throwing.
        string? detected = ExternalTools.FindSevenZip(new AppSettings { SevenZipPath = dir.PathOf("missing\\7z.exe") });
        Assert.True(detected is null || File.Exists(detected));
        Assert.True(ExternalTools.FindUnrar(new AppSettings { UnrarPath = "bad\0path" }) is null or { Length: > 0 });
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("  ", null)]
    [InlineData("\"\"", null)]
    [InlineData(@"C:\Tools\7z.exe", null)]
    [InlineData(@"""C:\Tools\7-Zip""", null)]
    [InlineData(@"\\server\tools\7z.exe", null)]
    [InlineData(@"%SystemRoot%\7z.exe", null)]
    [InlineData("7z.exe", "7z.exe")]
    [InlineData(@" tools\7z.exe ", @"tools\7z.exe")]
    [InlineData(@"""tools""", @"""tools""")]
    [InlineData(@"\Tools\7z.exe", @"\Tools\7z.exe")]
    [InlineData(@"C:7z.exe", @"C:7z.exe")]
    [InlineData(@"%GLEANER_NOT_SET%\7z.exe", @"%GLEANER_NOT_SET%\7z.exe")]
    public void IgnoredPath_IsTheConfiguredValue_WhenItIsNotAFullPath(string? configured, string? expected)
    {
        Assert.Equal(expected, ExternalTools.IgnoredPath(configured));
    }

    [Fact]
    public void ExtractorTools_FromSettings_NameTheToolPathsThatAreIgnored()
    {
        using var dir = new TempDir();
        string sevenZip = dir.Write("7z.exe", [0]);

        ExtractorTools tools = ExtractorTools.From(new AppSettings { SevenZipPath = sevenZip, UnrarPath = @"tools\UnRAR.exe" });

        Assert.Equal(sevenZip, tools.SevenZip);
        Assert.Null(tools.IgnoredSevenZipPath);
        Assert.Equal(@"tools\UnRAR.exe", tools.IgnoredUnrarPath);
        Assert.True(tools.Unrar is null || Path.IsPathFullyQualified(tools.Unrar)); // found automatically, if at all

        ExtractorTools relative = ExtractorTools.From(new AppSettings { SevenZipPath = "7z.exe" });
        Assert.Equal("7z.exe", relative.IgnoredSevenZipPath);
        Assert.Null(relative.IgnoredUnrarPath);
    }
}
