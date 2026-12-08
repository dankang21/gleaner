using Gleaner.DemoServer;

namespace Gleaner.Shell;

/// <summary>What the command line asked for, plus the process-wide objects the main window owns from then on.</summary>
public sealed class StartupOptions
{
    /// <summary>Full paths of .nzb / .nzb.gz files to import once the window is shown.</summary>
    public IReadOnlyList<string> NzbFiles { get; init; } = [];

    /// <summary>The running demo server (demo mode); the main window disposes it when the application exits.</summary>
    internal DemoNntpServer? DemoServer { get; init; }

    /// <summary>The single-instance owner whose pipe server the main window runs (null in demo mode).</summary>
    internal SingleInstance? Instance { get; init; }
}
