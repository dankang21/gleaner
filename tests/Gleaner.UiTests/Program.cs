namespace Gleaner.UiTests;

/// <summary>
/// The UI autotest, a developer-only program: it starts Gleaner the way "Gleaner.exe --demo" does, with the error
/// dialogs and message boxes off (errors are only logged), and works through the main window and the dialogs
/// (<see cref="AutotestRunner"/>). Usage: "Gleaner.UiTests.exe &lt;folder&gt;"; a screenshot of every step and of every
/// dialog, and autotest.log, go to that folder. Exit code: 0 = every step passed; 1 = a step failed, the tour did not
/// finish, Gleaner did not start or the command line is wrong; 2 = the tour did not finish within 6 minutes (its
/// watchdog ended the process).
/// </summary>
internal static class Program
{
    private const string Usage =
        "Usage: Gleaner.UiTests.exe <folder>\n\nStarts Gleaner in demo mode, works through the main window and the "
        + "dialogs, and saves a screenshot of every step and of every dialog, and autotest.log, to the folder.";

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length != 1 || FullPath(args[0]) is not { } folder)
        {
            MessageBox.Show(Usage, "Gleaner UI autotest", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 1;
        }

        // No window before this call: Gleaner sets up WinForms for the process first.
        AutotestRunner? runner = null;
        int started = global::Gleaner.Program.RunDemoForUiTests((form, server) =>
        {
            form.SuppressPrompts = true;
            // Form.OnShown raises Shown, and MainForm.OnShown calls it before it lays out the splitters: they are laid
            // out for the test size.
            form.Shown += (_, _) =>
            {
                form.WindowState = FormWindowState.Normal;
                form.Bounds = new Rectangle(40, 40, 1400, 900);
                // The tour starts once MainForm.OnShown has finished.
                form.BeginInvoke(new Action(() => runner = AutotestRunner.Start(form, server, folder)));
            };
        });
        // Gleaner did not start, else the tour's result (1 while it has not finished).
        return started != 0 ? started : runner?.ExitCode ?? 1;
    }

    /// <summary>
    /// The full path of <paramref name="path"/> without surrounding spaces and quotes, as Gleaner reads "--data": a
    /// quoted folder that ends in a backslash arrives with a trailing quote. Null when it is empty or not valid.
    /// </summary>
    private static string? FullPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            return Path.GetFullPath(path.Trim().Trim('"'));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            return null;
        }
    }
}
