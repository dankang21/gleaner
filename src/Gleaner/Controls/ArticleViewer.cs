using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Gleaner.Core.Binaries;
using Gleaner.Core.Common;
using Gleaner.Core.Decoding;
using Gleaner.Core.Model;
using Gleaner.Core.Services;
using Gleaner.Util;

namespace Gleaner.Controls;

internal enum ViewerState
{
    Empty,
    Loading,
    /// <summary>A text shown in the body box (binary details from GetPostDetails, a decoded text file).</summary>
    Details,
    Article,
    Image,
    Error,
}

/// <summary>
/// The Article tab: header block (summary or all headers), read-only body (BodyFont, word-wrap toggle), image view
/// (fit / 100%), and a list of attachments / decoded files with Save. Space pages down (<see cref="PageDown"/>);
/// at the end <see cref="EndReached"/> lets the main window move to the next unread text post.
/// </summary>
internal sealed class ArticleViewer : UserControl
{
    private const int SummaryHeaderLines = 5;
    private const int MaxHeaderLines = 12;
    private const int MaxTextPreviewBytes = 2 * 1024 * 1024;

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".nfo", ".diz", ".sfv", ".md5", ".sha1", ".log", ".md", ".srt", ".ini", ".csv", ".json", ".xml", ".nzb",
    };

    private readonly ToolStrip _toolStrip;
    private readonly ToolStripButton _allHeadersButton;
    private readonly ToolStripButton _wrapButton;
    private readonly ToolStripButton _fitButton;
    private readonly ToolStripLabel _infoLabel;
    private readonly TextBox _headerBox;
    private readonly Panel _contentHost;
    private readonly TextBox _body;
    private readonly Panel _imagePanel;
    private readonly PictureBox _picture;
    private readonly TableLayoutPanel _messagePanel;
    private readonly Label _messageLabel;
    private readonly LinkLabel _cancelLink;
    private readonly TableLayoutPanel _filesPanel;
    private readonly ListView _fileList;
    private readonly Button _saveButton;
    private readonly List<SavableFile> _files = new();

    private ParsedArticle? _article;
    private Image? _image;

    public ArticleViewer()
    {
        SuspendLayout();

        _allHeadersButton = new ToolStripButton("All headers") { CheckOnClick = true, ToolTipText = "Show every header line" };
        _allHeadersButton.CheckedChanged += (_, _) => UpdateHeaderBox();
        _wrapButton = new ToolStripButton("Wrap") { CheckOnClick = true, Checked = true, ToolTipText = "Word wrap" };
        _wrapButton.CheckedChanged += (_, _) => ApplyWrap();
        _fitButton = new ToolStripButton("Fit") { CheckOnClick = true, Checked = true, ToolTipText = "Fit the image into the window (off = 100%)" };
        _fitButton.CheckedChanged += (_, _) => LayoutImage(resetScroll: true);
        _infoLabel = new ToolStripLabel { Alignment = ToolStripItemAlignment.Right, ForeColor = SystemColors.GrayText };
        _toolStrip = new ToolStrip
        {
            Dock = DockStyle.Top,
            GripStyle = ToolStripGripStyle.Hidden,
            RenderMode = ToolStripRenderMode.System,
            CanOverflow = true,
            TabStop = false,
        };
        _toolStrip.Items.AddRange([_allHeadersButton, _wrapButton, _fitButton, _infoLabel]);

        _headerBox = new TextBox
        {
            Dock = DockStyle.Top,
            Multiline = true,
            ReadOnly = true,
            WordWrap = false,
            BorderStyle = BorderStyle.None,
            BackColor = SystemColors.Control,
            ScrollBars = ScrollBars.None,
            TabStop = false,
            ImeMode = ImeMode.Disable,
        };

        _body = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            WordWrap = true,
            ScrollBars = ScrollBars.Vertical,
            BackColor = SystemColors.Window,
            HideSelection = false,
            MaxLength = 0,
            ImeMode = ImeMode.Disable,
        };
        _body.KeyDown += OnContentKeyDown;

        _picture = new PictureBox { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, TabStop = false };
        _imagePanel = new Panel { Dock = DockStyle.Fill, BackColor = SystemColors.AppWorkspace, Visible = false };
        _imagePanel.Controls.Add(_picture);
        _imagePanel.Resize += (_, _) => LayoutImage(resetScroll: false);
        UiUtil.EnableDoubleBuffering(_imagePanel);

        _messageLabel = new Label { AutoSize = true, Margin = new Padding(8, 12, 8, 4), ForeColor = SystemColors.GrayText };
        _cancelLink = new LinkLabel { Text = "Cancel", AutoSize = true, Margin = new Padding(8, 0, 8, 4), Visible = false };
        _cancelLink.LinkClicked += (_, _) => CancelRequested?.Invoke(this, EventArgs.Empty);
        _messagePanel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, BackColor = SystemColors.Window, Visible = false };
        _messagePanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _messagePanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _messagePanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        _messagePanel.Controls.Add(_messageLabel, 0, 0);
        _messagePanel.Controls.Add(_cancelLink, 0, 1);

        _contentHost = new Panel { Dock = DockStyle.Fill };
        _contentHost.Controls.Add(_body);
        _contentHost.Controls.Add(_imagePanel);
        _contentHost.Controls.Add(_messagePanel);

        _fileList = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            MultiSelect = false,
            HideSelection = false,
            HeaderStyle = ColumnHeaderStyle.Nonclickable,
            ImeMode = ImeMode.Disable,
        };
        _fileList.Columns.Add("Attachment", 320);
        _fileList.Columns.Add("Type", 190);
        _fileList.Columns.Add("Size", 90, HorizontalAlignment.Right);
        _fileList.ItemActivate += OnSaveClicked;
        _fileList.KeyDown += OnContentKeyDown;
        _saveButton = new Button { Text = "Save...", AutoSize = true, MinimumSize = new Size(88, 0), Anchor = AnchorStyles.Top | AnchorStyles.Right };
        _saveButton.Click += OnSaveClicked;
        _filesPanel = new TableLayoutPanel { Dock = DockStyle.Bottom, Height = 96, ColumnCount = 2, RowCount = 1, Visible = false, Padding = new Padding(0, 4, 0, 0) };
        _filesPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _filesPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _filesPanel.Controls.Add(_fileList, 0, 0);
        _filesPanel.Controls.Add(_saveButton, 1, 0);

        // Docking runs in reverse z-order: the tool strip ends up on top, then the header block, the files at the bottom.
        Controls.Add(_contentHost);
        Controls.Add(_filesPanel);
        Controls.Add(_headerBox);
        Controls.Add(_toolStrip);
        ResumeLayout(false);
        PerformLayout();

        ShowEmpty();
    }

    /// <summary>The Cancel link of the loading state was clicked.</summary>
    public event EventHandler? CancelRequested;

    /// <summary>Space at the end of the body (or with nothing to page): the main window moves to the next unread text post.</summary>
    public event EventHandler? EndReached;

    /// <summary>A short message for the status bar (e.g. "Saved x").</summary>
    public event EventHandler<string>? StatusMessage;

    /// <summary>Receives the (IME-resolved) key data of KeyDown in the body; returns true when the key was handled.</summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Func<Keys, bool>? KeyCommandHandler { get; set; }

    public ViewerState State { get; private set; }

    /// <summary>The post whose content (or details) is shown, or null.</summary>
    public PostItem? Post { get; private set; }

    /// <summary>The body text currently shown (article body or details), for tests and copy.</summary>
    public string BodyText => _body.Visible ? _body.Text : "";

    /// <summary>The message of the Empty, Loading and Error states ("" in the others).</summary>
    public string MessageText => State is ViewerState.Empty or ViewerState.Loading or ViewerState.Error ? _messageLabel.Text : "";

    public bool HasImage => _image is not null && State == ViewerState.Image;

    // ---- States ---------------------------------------------------------------------------------------------------

    public void ShowEmpty(string? message = null)
    {
        Reset(ViewerState.Empty, null);
        ShowMessage(message ?? "", cancel: false, error: false);
        UpdateChrome();
    }

    public void ShowLoading(PostItem? post, string text)
    {
        Reset(ViewerState.Loading, post);
        ShowMessage(text, cancel: true, error: false);
        UpdateChrome();
    }

    public void ShowError(PostItem? post, string message)
    {
        Reset(ViewerState.Error, post);
        ShowMessage(message, cancel: false, error: true);
        UpdateChrome();
    }

    /// <summary>Shows a plain text (binary details) in the body box.</summary>
    public void ShowDetails(PostItem? post, string text)
    {
        Reset(ViewerState.Details, post);
        ShowBody(text);
        UpdateChrome();
    }

    public void ShowContent(PostItem? post, ArticleContent content)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (content.Article is { } article)
        {
            Reset(ViewerState.Article, post);
            _article = article;
            foreach (var attachment in article.Attachments)
            {
                _files.Add(new SavableFile(attachment.FileName,
                    attachment.ContentType ?? MimeTypes.FromFileName(attachment.FileName),
                    InlineEncoding(article.BodyText, attachment.FileName), attachment.Data));
            }
            if (content.BinaryData is { } extra && content.BinaryFileName is not null)
            {
                _files.Add(new SavableFile(content.BinaryFileName, MimeTypes.FromFileName(content.BinaryFileName), null, extra));
            }
            ShowBody(article.BodyText);
            UpdateHeaderBox();
            UpdateChrome();
            return;
        }

        if (content.BinaryData is { } data)
        {
            string name = content.BinaryFileName ?? post?.FileName ?? "file.bin";
            var file = new SavableFile(name, MimeTypes.FromFileName(name), GuessBinaryEncoding(post, data.LongLength), data);
            if (content.IsImage && TryDecodeImage(data, out var image))
            {
                Reset(ViewerState.Image, post);
                _files.Add(file);
                SetImage(image);
                _infoLabel.Text = $"{name} - {image.Width} x {image.Height}, {Fmt.Bytes(data.LongLength)}";
                UpdateChrome();
                return;
            }

            Reset(ViewerState.Details, post);
            _files.Add(file);
            string extension = Path.GetExtension(name);
            if (TextExtensions.Contains(extension) && data.Length <= MaxTextPreviewBytes)
            {
                ShowBody(DecodeText(data));
                _infoLabel.Text = $"{name} - {Fmt.Bytes(data.LongLength)}";
            }
            else
            {
                var sb = new StringBuilder();
                if (!string.IsNullOrWhiteSpace(content.Info)) sb.AppendLine(content.Info).AppendLine();
                sb.Append(content.IsImage
                    ? $"Decoded \"{name}\" ({Fmt.Bytes(data.LongLength)}), but the image format cannot be displayed."
                    : $"Decoded \"{name}\" ({Fmt.Bytes(data.LongLength)}).");
                sb.AppendLine().Append("Use Save... to store the file.");
                ShowBody(sb.ToString());
            }
            UpdateChrome();
            return;
        }

        Reset(ViewerState.Details, post);
        ShowBody(string.IsNullOrWhiteSpace(content.Info) ? "No content." : content.Info);
        UpdateChrome();
    }

    // ---- Paging / focus -------------------------------------------------------------------------------------------

    /// <summary>Scrolls the body one page down; false when it already shows the end (or there is no body).</summary>
    public bool PageDown()
    {
        if (!_body.Visible || !_body.IsHandleCreated || IsBodyAtEnd()) return false;
        NativeMethods.SendMessage(_body.Handle, NativeMethods.WM_VSCROLL, NativeMethods.SB_PAGEDOWN, IntPtr.Zero);
        return true;
    }

    public void PageUp()
    {
        if (!_body.Visible || !_body.IsHandleCreated) return;
        NativeMethods.SendMessage(_body.Handle, NativeMethods.WM_VSCROLL, NativeMethods.SB_PAGEUP, IntPtr.Zero);
    }

    /// <summary>Space: pages down, or raises <see cref="EndReached"/> at the end.</summary>
    public void PageDownOrNotifyEnd()
    {
        if (!PageDown()) EndReached?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Moves the keyboard focus to the visible content (body, else the file list).</summary>
    public void FocusContent()
    {
        if (_body.Visible)
        {
            _body.Focus();
        }
        else if (_filesPanel.Visible)
        {
            _fileList.Focus();
        }
        else
        {
            Focus();
        }
    }

    /// <summary>True when the keyboard focus is inside the viewer.</summary>
    public bool ContainsKeyboardFocus => ContainsFocus;

    public void SetBodyFont(Font font)
    {
        ArgumentNullException.ThrowIfNull(font);
        _body.Font = font;
        _headerBox.Font = font;
        UpdateHeaderBox();
    }

    private bool IsBodyAtEnd()
    {
        var info = new NativeMethods.SCROLLINFO
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.SCROLLINFO>(),
            fMask = NativeMethods.SIF_ALL,
        };
        if (!NativeMethods.GetScrollInfo(_body.Handle, NativeMethods.SB_VERT, ref info)) return true;
        if (info.nPage == 0) return info.nMax <= info.nMin;
        return info.nPos + (int)info.nPage > info.nMax;
    }

    private void OnContentKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not Control control) return;
        var keys = ImeKeys.Resolve(control, e);
        if (KeyCommandHandler?.Invoke(keys) == true)
        {
            e.Handled = true;
            e.SuppressKeyPress = true;
        }
    }

    // ---- Layout helpers -------------------------------------------------------------------------------------------

    private void Reset(ViewerState state, PostItem? post)
    {
        State = state;
        Post = post;
        _article = null;
        _files.Clear();
        _infoLabel.Text = "";
        SetImage(null);
        _body.Visible = false;
        _imagePanel.Visible = false;
        _messagePanel.Visible = false;
        _headerBox.Visible = false;
    }

    private void ShowMessage(string text, bool cancel, bool error)
    {
        _messageLabel.Text = text;
        _messageLabel.ForeColor = error ? StateColors.Failed : SystemColors.GrayText;
        _messageLabel.MaximumSize = new Size(Math.Max(LogicalToDeviceUnits(200), _contentHost.ClientSize.Width - LogicalToDeviceUnits(16)), 0);
        _cancelLink.Visible = cancel;
        _messagePanel.Visible = true;
        _messagePanel.BringToFront();
    }

    private void ShowBody(string text)
    {
        _body.Text = text.ReplaceLineEndings("\r\n");
        _body.SelectionStart = 0;
        _body.SelectionLength = 0;
        _body.Visible = true;
        _body.BringToFront();
        if (_body.IsHandleCreated) _body.ScrollToCaret();
    }

    private void UpdateChrome()
    {
        bool article = State == ViewerState.Article;
        _allHeadersButton.Visible = article;
        _wrapButton.Visible = _body.Visible;
        _fitButton.Visible = State == ViewerState.Image;
        _toolStrip.Visible = article || _body.Visible || State == ViewerState.Image || !string.IsNullOrEmpty(_infoLabel.Text);
        _headerBox.Visible = article;
        if (article) UpdateHeaderBox();
        FillFileList();
    }

    private void UpdateHeaderBox()
    {
        var article = _article;
        if (article is null) return;
        var sb = new StringBuilder();
        int lines;
        if (_allHeadersButton.Checked && article.Headers.Count > 0)
        {
            foreach (var (name, value) in article.Headers)
            {
                sb.Append(name).Append(": ").Append(OneLine(value)).Append("\r\n");
            }
            lines = Math.Min(MaxHeaderLines, article.Headers.Count);
            _headerBox.ScrollBars = article.Headers.Count > MaxHeaderLines ? ScrollBars.Vertical : ScrollBars.None;
        }
        else
        {
            string id = article.MessageId ?? "";
            if (id.Length > 0 && !id.StartsWith('<')) id = "<" + id + ">";
            AppendField(sb, "From", article.From);
            AppendField(sb, "Date", article.Date);
            AppendField(sb, "Subject", article.Subject);
            AppendField(sb, "Newsgroups", article.Newsgroups);
            AppendField(sb, "Message-ID", id);
            lines = SummaryHeaderLines;
            _headerBox.ScrollBars = ScrollBars.None;
        }
        _headerBox.Text = sb.ToString().TrimEnd('\r', '\n');
        _headerBox.Height = lines * _headerBox.Font.Height + LogicalToDeviceUnits(8);
        _headerBox.SelectionStart = 0;
        _headerBox.SelectionLength = 0;
    }

    private static void AppendField(StringBuilder sb, string name, string? value) =>
        sb.Append((name + ":").PadRight(12)).Append(OneLine(value)).Append("\r\n");

    private static string OneLine(string? value) =>
        string.IsNullOrEmpty(value) ? "" : value.Replace("\r", " ").Replace("\n", " ").Replace("\t", " ");

    private void ApplyWrap()
    {
        bool wrap = _wrapButton.Checked;
        _body.WordWrap = wrap;
        _body.ScrollBars = wrap ? ScrollBars.Vertical : ScrollBars.Both;
    }

    private void FillFileList()
    {
        _fileList.BeginUpdate();
        try
        {
            _fileList.Items.Clear();
            foreach (var file in _files)
            {
                _fileList.Items.Add(new ListViewItem([file.Name, file.TypeText, Fmt.Bytes(file.Data.LongLength)]) { Tag = file });
            }
            if (_fileList.Items.Count > 0) _fileList.Items[0].Selected = true;
        }
        finally
        {
            _fileList.EndUpdate();
        }
        _filesPanel.Visible = _files.Count > 0;
    }

    // ---- Images ---------------------------------------------------------------------------------------------------

    private static bool TryDecodeImage(byte[] data, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Image? image)
    {
        image = null;
        try
        {
            using var stream = new MemoryStream(data, writable: false);
            using var decoded = Image.FromStream(stream, useEmbeddedColorManagement: false, validateImageData: true);
            // A copy, so the image no longer depends on the stream.
            image = new Bitmap(decoded);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or OutOfMemoryException or ExternalException or IOException)
        {
            image?.Dispose();
            image = null;
            return false;
        }
    }

    private void SetImage(Image? image)
    {
        var old = _image;
        _image = image;
        _picture.Image = image;
        old?.Dispose();
        if (image is null) return;
        _imagePanel.Visible = true;
        _imagePanel.BringToFront();
        LayoutImage(resetScroll: true);
    }

    private void LayoutImage(bool resetScroll)
    {
        var image = _image;
        if (image is null) return;
        if (_fitButton.Checked)
        {
            _imagePanel.AutoScroll = false;
            _picture.Dock = DockStyle.Fill;
            var client = _imagePanel.ClientSize;
            _picture.SizeMode = image.Width > client.Width || image.Height > client.Height
                ? PictureBoxSizeMode.Zoom
                : PictureBoxSizeMode.CenterImage;
        }
        else
        {
            if (resetScroll) _imagePanel.AutoScrollPosition = Point.Empty;
            _picture.Dock = DockStyle.None;
            _picture.SizeMode = PictureBoxSizeMode.AutoSize;
            if (resetScroll) _picture.Location = Point.Empty;
            _imagePanel.AutoScroll = true;
        }
    }

    // ---- Saving ---------------------------------------------------------------------------------------------------

    private async void OnSaveClicked(object? sender, EventArgs e)
    {
        try
        {
            var file = _fileList.SelectedItems.Count > 0 ? _fileList.SelectedItems[0].Tag as SavableFile : _files.FirstOrDefault();
            if (file is null) return;
            using var dialog = new SaveFileDialog
            {
                Title = "Save Attachment",
                FileName = FileNames.Sanitize(file.Name),
                Filter = "All files (*.*)|*.*",
                OverwritePrompt = true,
                AddExtension = false,
                RestoreDirectory = true,
            };
            if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;
            string path = dialog.FileName;
            await File.WriteAllBytesAsync(path, file.Data);
            StatusMessage?.Invoke(this, $"Saved {Path.GetFileName(path)} ({Fmt.Bytes(file.Data.LongLength)})");
        }
        catch (Exception ex)
        {
            UiUtil.ShowError(FindForm(), "Save Attachment", ex);
        }
    }

    /// <summary>
    /// A decoded text file for the preview. A byte order mark decides (UTF-8, UTF-32 LE/BE, UTF-16 LE/BE; the mark itself
    /// is not shown); without one the text is decoded like article text: UTF-8 when it is valid, otherwise the fallback
    /// charset of the settings (HeaderDecoder.DecodeRaw), whatever the Windows locale is.
    /// </summary>
    internal static string DecodeText(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var span = data.AsSpan();
        if (HasPrefix(span, 0xEF, 0xBB, 0xBF)) return Encoding.UTF8.GetString(span[3..]);
        // FF FE 00 00 before FF FE: the UTF-32 LE mark starts with the UTF-16 LE one.
        if (HasPrefix(span, 0xFF, 0xFE, 0x00, 0x00)) return new UTF32Encoding(bigEndian: false, byteOrderMark: false).GetString(span[4..]);
        if (HasPrefix(span, 0x00, 0x00, 0xFE, 0xFF)) return new UTF32Encoding(bigEndian: true, byteOrderMark: false).GetString(span[4..]);
        if (HasPrefix(span, 0xFF, 0xFE)) return Encoding.Unicode.GetString(span[2..]);
        if (HasPrefix(span, 0xFE, 0xFF)) return Encoding.BigEndianUnicode.GetString(span[2..]);
        return HeaderDecoder.DecodeRaw(span);
    }

    private static bool HasPrefix(ReadOnlySpan<byte> data, params byte[] prefix) => data.StartsWith(prefix);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _picture.Image = null;
            _image?.Dispose();
            _image = null;
        }
        base.Dispose(disposing);
    }

    /// <summary>
    /// "yEnc" or "UU" when the article text holds the parser's placeholder for the inline attachment
    /// <paramref name="fileName"/> ("[yEnc attachment: name, ...]"), else null (a MIME part).
    /// </summary>
    private static string? InlineEncoding(string bodyText, string fileName)
    {
        if (bodyText.Contains("[yEnc attachment: " + fileName + ", ", StringComparison.Ordinal)) return "yEnc";
        if (bodyText.Contains("[UU attachment: " + fileName + ", ", StringComparison.Ordinal)) return "UU";
        return null;
    }

    /// <summary>
    /// The encoding of a decoded binary post. The session decodes only yEnc and UU but does not say which one it was:
    /// yEnc when the subject carries the yEnc marker (yEnc posters add it) or when the articles are too small for UU,
    /// which takes about 1.4 bytes per decoded byte (yEnc about 1.02 plus a few header lines); otherwise UU.
    /// </summary>
    private static string? GuessBinaryEncoding(PostItem? post, long decodedBytes)
    {
        if (post is null || !post.IsBinary) return null;
        if (SubjectParser.Parse(post.Subject).IsYEnc) return "yEnc";
        long articleBytes = post.TotalBytes; // overview sizes of the articles, headers included
        return articleBytes > 0 && decodedBytes > 0 && articleBytes * 10 < decodedBytes * 13 ? "yEnc" : "UU";
    }

    /// <summary>
    /// An attachment or decoded file: MIME type from the article's MIME headers or guessed from the file name, and the
    /// encoding of the file in the post ("yEnc", "UU") when known.
    /// </summary>
    private sealed record SavableFile(string Name, string ContentType, string? TransferEncoding, byte[] Data)
    {
        /// <summary>Text of the Type column, e.g. "image/bmp (yEnc)".</summary>
        public string TypeText => TransferEncoding is null ? ContentType : $"{ContentType} ({TransferEncoding})";
    }
}
