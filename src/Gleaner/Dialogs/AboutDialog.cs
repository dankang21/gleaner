using System.ComponentModel;
using System.Runtime.InteropServices;
using Gleaner.Util;

namespace Gleaner.Dialogs;

/// <summary>Program name, version, short description, license, runtime and a link to the data folder.</summary>
public sealed class AboutDialog : Form
{
    private readonly Font _titleFont;
    private readonly Label _dataLabel;
    private readonly LinkLabel _dataLink;
    private string _dataFolder = "";

    public AboutDialog()
    {
        SuspendLayout();
        DialogLayout.Init(this, $"About {UiUtil.AppName}", sizable: false);
        _titleFont = new Font(Font.FontFamily, Font.SizeInPoints * 1.6F, FontStyle.Bold, GraphicsUnit.Point);

        var table = DialogLayout.Table(1);
        table.Dock = DockStyle.Fill;
        table.MinimumSize = new Size(320, 0);
        DialogLayout.AddColumns(table, DialogLayout.AutoColumn());

        var title = DialogLayout.Paragraph(UiUtil.AppName);
        title.Font = _titleFont;
        title.Margin = new Padding(3, 0, 3, 2);
        DialogLayout.Place(table, title, 0, DialogLayout.AddRow(table));
        AddLine(table, $"Version {UiUtil.Version}");
        AddLine(table, "Usenet newsreader for binary downloads").Margin = new Padding(3, 8, 3, 2);
        AddLine(table, "Released under the MIT License.");

        var runtime = DialogLayout.Hint($"{RuntimeInformation.FrameworkDescription} ({RuntimeInformation.ProcessArchitecture})"
            + $"\r\n{RuntimeInformation.OSDescription}", maxWidth: 460);
        runtime.Margin = new Padding(3, 12, 3, 2);
        DialogLayout.Place(table, runtime, 0, DialogLayout.AddRow(table));

        // Both stay hidden until DataFolder is set.
        _dataLabel = DialogLayout.Paragraph("Data folder:");
        _dataLabel.Margin = new Padding(3, 12, 3, 0);
        _dataLabel.Visible = false;
        DialogLayout.Place(table, _dataLabel, 0, DialogLayout.AddRow(table));
        _dataLink = new LinkLabel
        {
            AutoSize = true,
            MaximumSize = new Size(460, 0),
            UseMnemonic = false,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(3, 2, 3, 2),
            Visible = false,
        };
        _dataLink.LinkClicked += (_, _) => OpenDataFolder();
        DialogLayout.Place(table, _dataLink, 0, DialogLayout.AddRow(table));

        var ok = DialogLayout.Button("OK");
        ok.DialogResult = DialogResult.OK;
        var buttons = DialogLayout.ButtonBar([], ok);
        buttons.Margin = new Padding(0, 14, 0, 0);
        DialogLayout.Place(table, buttons, 0, DialogLayout.AddRow(table));

        Controls.Add(table);
        AcceptButton = ok;
        CancelButton = ok;
        ResumeLayout(false);
        PerformLayout();
    }

    /// <summary>
    /// The data folder shown and opened by the link (AppSession.Paths.DataDir); set it before showing the dialog.
    /// While it is blank ("" by default), the dialog has no data folder line.
    /// </summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string DataFolder
    {
        get => _dataFolder;
        set
        {
            _dataFolder = string.IsNullOrWhiteSpace(value) ? "" : value;
            _dataLink.Text = _dataFolder;
            bool shown = _dataFolder.Length > 0;
            _dataLabel.Visible = shown;
            _dataLink.Visible = shown;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _titleFont.Dispose();
        base.Dispose(disposing);
    }

    private static Label AddLine(TableLayoutPanel table, string text)
    {
        var label = DialogLayout.Paragraph(text, maxWidth: 460);
        label.Margin = new Padding(3, 2, 3, 2);
        DialogLayout.Place(table, label, 0, DialogLayout.AddRow(table));
        return label;
    }

    private void OpenDataFolder()
    {
        try
        {
            if (Directory.Exists(_dataFolder))
            {
                UiUtil.OpenFolder(_dataFolder, "Open Data Folder");
                _dataLink.LinkVisited = true;
            }
            else
            {
                UiUtil.ShowInfo(this, $"The data folder does not exist yet:\r\n{_dataFolder}", "Open Data Folder");
            }
        }
        catch (Exception ex)
        {
            UiUtil.ShowError(this, "Open Data Folder", ex);
        }
    }
}
