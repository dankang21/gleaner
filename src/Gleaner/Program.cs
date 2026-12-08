using System.Globalization;
using System.Text;
using Gleaner.Core.Common;
using Gleaner.Core.Services;
using Gleaner.Core.Storage;
using Gleaner.Demo;
using Gleaner.DemoServer;
using Gleaner.Shell;
using Gleaner.Util;

namespace Gleaner;

/// <summary>
/// Entry point. Arguments: "--demo", "--data &lt;dir&gt;" (not together with --demo), any number of *.nzb / *.nzb.gz
/// files to import. Unknown arguments are logged and ignored. One instance per data folder: a second launch in the same
/// Windows session hands its NZB files to the running instance and exits (SingleInstance); any other second user of the
/// folder (another session or computer, another path to it) is refused (DataFolderLock). The UI autotest starts
/// Gleaner through <see cref="RunDemoForUiTests"/>.
/// </summary>
internal static class Program
{
    /// <summary>Set for the UI autotest: errors are only logged (no error dialog, no message box).</summary>
    private static bool s_unattended;
    private static int s_errorDialogOpen;

    [STAThread]
    private static int Main(string[] args)
    {
        SetUpProcess();
        return RunGuarded(CommandLine.Parse(args), attach: null);
    }

    /// <summary>
    /// For the UI autotest (tests/Gleaner.UiTests): starts exactly like "Gleaner.exe --demo", but errors are only
    /// logged (no error dialog, no message box), and <paramref name="attach"/> gets the main window and the demo server
    /// after the window is created and before it is shown. Returns what Main would: 0 once the main window has closed,
    /// 1 when Gleaner could not start. Call it once, from the [STAThread] Main of the test program.
    /// </summary>
    internal static int RunDemoForUiTests(Action<MainForm, DemoNntpServer> attach)
    {
        ArgumentNullException.ThrowIfNull(attach);
        s_unattended = true;
        SetUpProcess();
        return RunGuarded(CommandLine.Parse(["--demo"]), attach);
    }

    /// <summary>
    /// Process-wide setup, before any window exists: the DLL search order, the code pages, the handlers of unhandled
    /// exceptions and the WinForms defaults.
    /// </summary>
    private static void SetUpProcess()
    {
        // First: no DLL loaded from here on is looked for in the current folder (a failure leaves the default order).
        NativeMethods.SetDllDirectory("");
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += OnThreadException;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        ApplicationConfiguration.Initialize();
    }

    /// <summary><see cref="Run"/>; a failed start goes to the crash file, is reported and returns 1.</summary>
    private static int RunGuarded(CommandLine commandLine, Action<MainForm, DemoNntpServer>? attach)
    {
        try
        {
            return Run(commandLine, attach);
        }
        catch (Exception ex)
        {
            string? file = CrashLog.Report("App", $"Startup failed: {ex}", alsoToFile: true);
            ShowFatalMessage($"{UiUtil.AppName} could not start:\n\n{UiUtil.Unwrap(ex)}" + (file is null ? "" : $"\n\nDetails: {file}"));
            return 1;
        }
    }

    private static int Run(CommandLine commandLine, Action<MainForm, DemoNntpServer>? attach)
    {
        if (commandLine.Demo && commandLine.DataGiven)
        {
            ShowFatalMessage("--demo cannot be used together with --data: demo mode always starts in a new temporary "
                             + "data folder, so it never changes the settings in another one.");
            return 1;
        }

        var notes = new List<string>(commandLine.Notes);
        DataFolderLock? folderLock = null;
        SingleInstance? instance = null;
        DemoNntpServer? demoServer = null;
        AppSession? session = null;
        MainForm? form = null;
        try
        {
            AppPaths paths = commandLine.Demo ? new AppPaths(DemoMode.PrepareDataFolder(notes.Add, out folderLock))
                : commandLine.DataDir is { } dataDir ? new AppPaths(dataDir)
                : AppPaths.Default();
            paths.EnsureCreated();

            if (!commandLine.Demo)
            {
                // The instance of this session (same data folder) gets the NZB files and comes to the front.
                instance = SingleInstance.Acquire(paths.DataDir);
                if (!instance.IsFirst)
                {
                    bool forwarded = instance.Forward(commandLine.NzbFiles);
                    instance.Dispose();
                    instance = null;
                    if (forwarded) return 0;
                    ShowFatalMessage($"{UiUtil.AppName} is already running with the data folder\n{paths.DataDir}\nbut does not respond. "
                                     + "Wait until it has finished closing, or end it, and try again.");
                    return 1;
                }
            }

            // Every mode: one process per data folder, whatever session, computer or path spelling the other one uses.
            // The demo folder is locked already (DemoMode.PrepareDataFolder).
            if (folderLock is null)
            {
                switch (DataFolderLock.TryAcquire(paths.DataDir, out folderLock, out string? lockError))
                {
                    case FolderLockStatus.InUse:
                        instance?.Dispose();
                        instance = null;
                        ShowFatalMessage($"{UiUtil.AppName} is already running with the data folder\n{paths.DataDir}\n"
                                         + "in another Windows session, on another computer, or through another path to the same folder. "
                                         + $"Close that {UiUtil.AppName} first, or start this one with another data folder (--data).");
                        return 1;
                    case FolderLockStatus.Unavailable:
                        notes.Add($"The data folder could not be locked ({lockError}); a second {UiUtil.AppName} using it at the same "
                                  + "time would not be noticed.");
                        break;
                }
            }

            if (commandLine.Demo) demoServer = DemoMode.StartServer();
            session = new AppSession(paths);
            CrashLog.SessionLog = session.Log;
            session.Log.Info("App", $"{UiUtil.AppName} {UiUtil.Version} starting, data folder \"{paths.DataDir}\""
                                    + (demoServer is null ? "." : $", demo server on 127.0.0.1:{demoServer.Port}."));
            foreach (string note in notes) session.Log.Warn("App", note);
            if (demoServer is not null) DemoMode.Configure(session, demoServer.Port);
            session.Start();

            var options = new StartupOptions
            {
                NzbFiles = commandLine.NzbFiles,
                DemoServer = demoServer,
                Instance = instance,
            };
            form = new MainForm(session, options);
            // Only RunDemoForUiTests passes one, always with --demo: the demo server runs.
            attach?.Invoke(form, demoServer!);
            Application.Run(form);
            return 0;
        }
        finally
        {
            // The main window closes the session itself; this covers a failed start and Windows shutdown.
            if (form is null || !form.ShutdownCompleted)
            {
                CrashLog.SessionLog = null;
                CloseBounded(session, demoServer, TimeSpan.FromSeconds(5));
            }
            form?.Dispose();
            // After the session has written its files. Before the mutex: a launch in this session in between is told that
            // the running Gleaner does not respond (it is closing), not that another session uses the folder.
            folderLock?.Dispose();
            instance?.Dispose();
        }
    }

    /// <summary>
    /// Disposes the session and the demo server on the thread pool and waits at most <paramref name="timeout"/>. Only
    /// used when no window is left (the message loop has ended or never started).
    /// </summary>
    private static void CloseBounded(AppSession? session, DemoNntpServer? demoServer, TimeSpan timeout)
    {
        if (session is null && demoServer is null) return;
        var task = Task.Run(async () =>
        {
            try
            {
                if (session is not null) await session.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                if (demoServer is not null) await demoServer.DisposeAsync().ConfigureAwait(false);
            }
        });
        try
        {
            if (!task.Wait(timeout)) CrashLog.Write("App", "Closing the session did not finish in time.");
        }
        catch (AggregateException ex)
        {
            CrashLog.Write("App", $"Closing the session failed: {ex.InnerException ?? ex}");
        }
    }

    // ---- Unhandled exceptions -----------------------------------------------------------------------------------------

    private static void OnThreadException(object? sender, ThreadExceptionEventArgs e)
    {
        var ex = e.Exception;
        string? file = CrashLog.Report("App", $"Unhandled exception on the UI thread: {ex}");
        if (s_unattended) return;
        if (Interlocked.Exchange(ref s_errorDialogOpen, 1) == 1) return;
        try
        {
            if (!AskContinue(ex, file)) Quit();
        }
#pragma warning disable CA1031 // The error dialog itself must not fail.
        catch (Exception dialogEx)
#pragma warning restore CA1031
        {
            CrashLog.Write("App", $"The error dialog failed: {dialogEx}");
        }
        finally
        {
            Volatile.Write(ref s_errorDialogOpen, 0);
        }
    }

    /// <summary>Continue / Quit dialog; true = continue.</summary>
    private static bool AskContinue(Exception ex, string? file)
    {
        var continueButton = new TaskDialogButton("&Continue");
        var quitButton = new TaskDialogButton("&Quit");
        var page = new TaskDialogPage
        {
            Caption = UiUtil.AppName,
            Heading = "An unexpected error occurred",
            Text = UiUtil.Unwrap(ex) + "\n\nYou can continue working. If something misbehaves afterwards, restart " + UiUtil.AppName + "."
                   + (file is null ? " The details are in the log." : $"\n\nDetails: {file}"),
            Icon = TaskDialogIcon.Error,
            AllowCancel = true,
            DefaultButton = continueButton,
            Expander = new TaskDialogExpander(ex.ToString())
            {
                CollapsedButtonText = "Show details",
                ExpandedButtonText = "Hide details",
            },
        };
        page.Buttons.Add(continueButton);
        page.Buttons.Add(quitButton);
        var owner = Form.ActiveForm;
        var result = owner is { IsDisposed: false, IsHandleCreated: true } ? TaskDialog.ShowDialog(owner, page) : TaskDialog.ShowDialog(page);
        return !ReferenceEquals(result, quitButton);
    }

    private static void Quit()
    {
        var main = Application.OpenForms.OfType<MainForm>().FirstOrDefault(f => !f.IsDisposed);
        if (main is not null) main.CloseWithoutPrompts();
        else Application.Exit();
    }

    private static void OnUnhandledException(object? sender, UnhandledExceptionEventArgs e)
    {
        string text = e.ExceptionObject is Exception ex ? ex.ToString()
            : Convert.ToString(e.ExceptionObject, CultureInfo.InvariantCulture) ?? "unknown error";
        string? file = CrashLog.Report("App", $"Unhandled exception{(e.IsTerminating ? " (terminating)" : "")}: {text}", alsoToFile: true);
        if (!e.IsTerminating) return;
        string message = e.ExceptionObject is Exception error ? UiUtil.Unwrap(error) : text;
        ShowFatalMessage($"{UiUtil.AppName} has to close because of an unexpected error:\n\n{message}"
                         + (file is null ? "" : $"\n\nDetails: {file}"));
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        CrashLog.Report("App", $"Unobserved task exception: {e.Exception}");
        e.SetObserved();
    }

    /// <summary>A plain message box (none for the UI autotest, where only the log is written).</summary>
    private static void ShowFatalMessage(string message)
    {
        if (s_unattended) return;
        try
        {
            MessageBox.Show(message, UiUtil.AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
#pragma warning disable CA1031 // Nothing is left to report to.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            CrashLog.Write("App", $"The error message could not be shown: {ex.Message}");
        }
    }

    // ---- Command line -------------------------------------------------------------------------------------------------

    private sealed class CommandLine
    {
        public bool Demo { get; private set; }
        public string? DataDir { get; private set; }

        /// <summary>"--data" was given, with or without a usable folder (refused together with --demo).</summary>
        public bool DataGiven { get; private set; }

        public List<string> NzbFiles { get; } = new();

        /// <summary>Problems with the arguments (logged once the session log exists).</summary>
        public List<string> Notes { get; } = new();

        public static CommandLine Parse(IReadOnlyList<string> args)
        {
            var result = new CommandLine();
            for (int i = 0; i < args.Count; i++)
            {
                string arg = args[i].Trim();
                if (arg.Length == 0) continue;
                if (Is(arg, "--demo"))
                {
                    result.Demo = true;
                }
                else if (Is(arg, "--data"))
                {
                    result.DataGiven = true;
                    if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    {
                        result.Notes.Add($"Argument \"{arg}\" needs a folder; ignored.");
                        continue;
                    }
                    string value = args[++i];
                    if (!TryGetFullPath(value, out string full))
                    {
                        result.Notes.Add($"Invalid folder \"{value}\" for {arg}; ignored.");
                        continue;
                    }
                    result.DataDir = full;
                }
                else if (arg.EndsWith(".nzb", StringComparison.OrdinalIgnoreCase) || arg.EndsWith(".nzb.gz", StringComparison.OrdinalIgnoreCase))
                {
                    if (TryGetFullPath(arg, out string full)) result.NzbFiles.Add(full);
                    else result.Notes.Add($"Invalid NZB path ignored: \"{arg}\".");
                }
                else
                {
                    result.Notes.Add($"Unknown argument ignored: \"{arg}\".");
                }
            }
            return result;
        }

        private static bool Is(string arg, string name) => string.Equals(arg, name, StringComparison.OrdinalIgnoreCase);

        private static bool TryGetFullPath(string path, out string full)
        {
            try
            {
                full = Path.GetFullPath(path.Trim().Trim('"'));
                return true;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
            {
                full = "";
                return false;
            }
        }
    }
}
