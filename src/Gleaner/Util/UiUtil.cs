using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;

namespace Gleaner.Util;

/// <summary>Small WinForms helpers shared by the main window, views and dialogs.</summary>
internal static class UiUtil
{
    public const string AppName = "Gleaner";

    public static string Version =>
        Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0]
        ?? Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.1.0";

    /// <summary>Parses "Segoe UI, 9pt" style strings (invariant); returns <paramref name="fallback"/> on failure.</summary>
    public static Font ParseFont(string? spec, Font fallback)
    {
        if (string.IsNullOrWhiteSpace(spec)) return fallback;
        try
        {
            var converter = TypeDescriptor.GetConverter(typeof(Font));
            return converter.ConvertFromInvariantString(spec) as Font ?? fallback;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or NotSupportedException)
        {
            return fallback;
        }
    }

    public static string FormatFont(Font font) =>
        TypeDescriptor.GetConverter(typeof(Font)).ConvertToInvariantString(font) ?? "Segoe UI, 9pt";

    /// <summary>Runs <paramref name="action"/> on the control's UI thread (async when called from another thread). No-op when disposed.</summary>
    public static void InvokeIfNeeded(this Control control, Action action)
    {
        if (control.IsDisposed || control.Disposing) return;
        if (control.InvokeRequired)
        {
            try
            {
                control.BeginInvoke(action);
            }
            catch (InvalidOperationException)
            {
                // Handle not created yet or already destroyed.
            }
        }
        else
        {
            action();
        }
    }

    /// <summary>Enables double buffering on controls that do not expose it (ListView, TreeView, Panel).</summary>
    public static void EnableDoubleBuffering(Control control)
    {
        typeof(Control).GetProperty("DoubleBuffered", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(control, true);
    }

    public static string Unwrap(Exception ex)
    {
        while (ex is AggregateException { InnerExceptions.Count: 1 } agg) ex = agg.InnerExceptions[0];
        if (ex is TargetInvocationException { InnerException: { } inner }) ex = inner;
        return ex.Message;
    }

    public static void ShowError(IWin32Window? owner, string title, Exception ex) =>
        MessageBox.Show(owner, Unwrap(ex), $"{AppName} - {title}", MessageBoxButtons.OK, MessageBoxIcon.Error);

    public static void ShowError(IWin32Window? owner, string title, string message) =>
        MessageBox.Show(owner, message, $"{AppName} - {title}", MessageBoxButtons.OK, MessageBoxIcon.Error);

    public static void ShowInfo(IWin32Window? owner, string message, string? title = null) =>
        MessageBox.Show(owner, message, title is null ? AppName : $"{AppName} - {title}", MessageBoxButtons.OK, MessageBoxIcon.Information);

    public static bool Confirm(IWin32Window? owner, string message, string? title = null) =>
        MessageBox.Show(owner, message, title is null ? AppName : $"{AppName} - {title}", MessageBoxButtons.YesNo,
            MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

    /// <summary>
    /// Shows a folder dialog and then puts the current folder back as it was: the dialog can leave it at the folder picked
    /// (a download folder), where a planted program or DLL would be found before the system's.
    /// </summary>
    public static DialogResult ShowKeepingCurrentFolder(this FolderBrowserDialog dialog, IWin32Window owner)
    {
        string before = Environment.CurrentDirectory;
        try
        {
            return dialog.ShowDialog(owner);
        }
        finally
        {
            try
            {
                Environment.CurrentDirectory = before;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The folder is gone: nothing to put back.
            }
        }
    }

    /// <summary>
    /// Why a folder that is Gleaner's program folder or holds it (<c>ProgramFolder.IsOrContains</c>) is not downloaded to:
    /// the Options dialog and Download To say it.
    /// </summary>
    public static string ProgramFolderRefusal() =>
        $"Gleaner runs from {Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)}, which is this folder or a folder inside it: "
        + "a file downloaded here could be loaded as part of Gleaner. Use another folder.";

    /// <summary>The Windows folder, where Explorer is (a bare "explorer.exe" is looked for in other folders first).</summary>
    private static string WindowsFolder => Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    /// <summary>
    /// Starts Explorer by its full path with <paramref name="arguments"/>, in the Windows folder (a part of the command line
    /// it takes for a relative path is never looked for in the current folder).
    /// </summary>
    private static void StartExplorer(string arguments)
    {
        var psi = new ProcessStartInfo(Path.Combine(WindowsFolder, "explorer.exe"), arguments)
        {
            UseShellExecute = false,
            WorkingDirectory = WindowsFolder,
        };
        Process.Start(psi)?.Dispose();
    }

    /// <summary>
    /// A path for Explorer's command line, in quotes: Explorer splits its command line at commas, which file and folder
    /// names may hold. A Windows path cannot hold a quote.
    /// </summary>
    private static string Quoted(string path) => "\"" + path + "\"";

    /// <summary>
    /// Opens a folder in Explorer (created first if missing). Explorer gets the full path: a relative folder is resolved
    /// against Gleaner's current folder, as downloads resolve it, not against the Windows folder Explorer runs in. A failure
    /// is shown titled with <paramref name="command"/>, the name of the menu item or button that opened it.
    /// </summary>
    public static void OpenFolder(string folder, string command)
    {
        try
        {
            string full = Path.GetFullPath(folder.Trim());
            Directory.CreateDirectory(full);
            StartExplorer(Quoted(full));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
            or Win32Exception)
        {
            ShowError(null, command, ex);
        }
    }

    /// <summary>Opens Explorer with the file selected (by its full path, like <see cref="OpenFolder"/>).</summary>
    public static void ShowInExplorer(string file)
    {
        try
        {
            StartExplorer("/select," + Quoted(Path.GetFullPath(file)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
            or Win32Exception)
        {
            ShowError(null, "Show in Explorer", ex);
        }
    }

    public static Color ParseHtmlColor(string? html, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(html)) return fallback;
        try
        {
            return ColorTranslator.FromHtml(html);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            return fallback;
        }
    }

    public static string N(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>A count with its noun, singular for 1: "1 file", "2 files" (<paramref name="plural"/>: not the noun + "s").</summary>
    public static string Count(long count, string noun, string? plural = null) =>
        $"{N(count)} {(count == 1 ? noun : plural ?? noun + "s")}";
}

/// <summary>Colors used for list states (kept in one place so the list, queue and legend agree).</summary>
internal static class StateColors
{
    public static readonly Color Incomplete = Color.FromArgb(176, 48, 48);
    public static readonly Color Queued = Color.FromArgb(31, 95, 191);
    public static readonly Color Downloaded = Color.FromArgb(46, 125, 50);
    public static readonly Color Failed = Color.FromArgb(200, 0, 0);
    public static readonly Color HighlightBack = Color.FromArgb(255, 246, 196);
    public static readonly Color TextPostFore = Color.FromArgb(90, 90, 90);
}
