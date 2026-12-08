using System.Net;
using System.Text;

namespace Gleaner.Core.Decoding;

/// <summary>
/// Rough HTML → plain text for articles that only have an HTML body: drops tags, comments, scripts and styles,
/// turns block elements and &lt;br&gt; into line breaks, collapses whitespace and decodes entities. Linear time.
/// </summary>
internal static class HtmlText
{
    private static readonly HashSet<string> BlockTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "div", "tr", "li", "ul", "ol", "dl", "dt", "dd", "table", "tbody", "thead", "tfoot", "section", "article",
        "header", "footer", "nav", "aside", "main", "address", "form", "fieldset", "figure", "figcaption", "center",
        "caption",
    };

    /// <summary>Elements whose content is not text for the reader.</summary>
    private static readonly HashSet<string> SkippedTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "style", "title", "head",
    };

    private static readonly HashSet<string> ParagraphTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "h1", "h2", "h3", "h4", "h5", "h6", "blockquote", "pre", "hr",
    };

    public static string ToPlainText(string html)
    {
        if (string.IsNullOrEmpty(html)) return "";
        var sb = new StringBuilder(html.Length / 2);
        bool space = true; // collapse runs of whitespace; nothing pending at line start
        bool noMoreTags = false; // no '>' left: every further '<' is text (avoids rescanning, O(n^2))
        bool noHeadEnd = false;
        int i = 0, n = html.Length;
        while (i < n)
        {
            char c = html[i];
            char next = i + 1 < n ? html[i + 1] : '\0';
            if (c == '<' && !noMoreTags && (char.IsAsciiLetter(next) || next is '/' or '!' or '?'))
            {
                if (string.CompareOrdinal(html, i, "<!--", 0, 4) == 0)
                {
                    int endComment = html.IndexOf("-->", i + 4, StringComparison.Ordinal);
                    i = endComment < 0 ? n : endComment + 3;
                    continue;
                }
                int close = html.IndexOf('>', i + 1);
                if (close < 0)
                {
                    noMoreTags = true;
                    sb.Append(c);
                    space = false;
                    i++;
                    continue;
                }
                var tag = html.AsSpan(i + 1, close - i - 1);
                bool endTag = tag.Length > 0 && tag[0] == '/';
                if (endTag) tag = tag.Slice(1);
                int len = 0;
                while (len < tag.Length && char.IsAsciiLetterOrDigit(tag[len])) len++;
                string name = tag.Slice(0, len).ToString();
                i = close + 1;

                if (!endTag && SkippedTags.Contains(name) && !tag.EndsWith("/"))
                {
                    bool isHead = name.Equals("head", StringComparison.OrdinalIgnoreCase);
                    if (isHead && noHeadEnd) continue;
                    int endTagAt = html.IndexOf("</" + name, i, StringComparison.OrdinalIgnoreCase);
                    if (endTagAt < 0 && isHead)
                    {
                        noHeadEnd = true; // sloppy HTML: <head> without </head> must not swallow the document
                        continue;
                    }
                    int gt = endTagAt < 0 ? -1 : html.IndexOf('>', endTagAt);
                    i = gt < 0 ? n : gt + 1;
                    continue;
                }
                if (name.Equals("br", StringComparison.OrdinalIgnoreCase))
                {
                    TrimTrailingSpaces(sb);
                    sb.Append('\n');
                    space = true;
                }
                else if (ParagraphTags.Contains(name))
                {
                    NewLine(sb, 2);
                    space = true;
                }
                else if (BlockTags.Contains(name))
                {
                    NewLine(sb, 1);
                    if (!endTag && name.Equals("li", StringComparison.OrdinalIgnoreCase)) sb.Append("- ");
                    space = true;
                }
                else if (name.Equals("td", StringComparison.OrdinalIgnoreCase) || name.Equals("th", StringComparison.OrdinalIgnoreCase))
                {
                    if (!space)
                    {
                        sb.Append(' ');
                        space = true;
                    }
                }
                continue;
            }
            if (char.IsWhiteSpace(c))
            {
                if (!space)
                {
                    sb.Append(' ');
                    space = true;
                }
                i++;
                continue;
            }
            sb.Append(c);
            space = false;
            i++;
        }
        return Tidy(WebUtility.HtmlDecode(sb.ToString()));
    }

    /// <summary>Makes the text end with at least <paramref name="count"/> line breaks (none at the very start).</summary>
    private static void NewLine(StringBuilder sb, int count)
    {
        TrimTrailingSpaces(sb);
        if (sb.Length == 0) return;
        int existing = 0;
        while (existing < sb.Length && existing < count && sb[sb.Length - 1 - existing] == '\n') existing++;
        for (int k = existing; k < count; k++) sb.Append('\n');
    }

    private static void TrimTrailingSpaces(StringBuilder sb)
    {
        while (sb.Length > 0 && sb[^1] == ' ') sb.Length--;
    }

    /// <summary>Trims lines, allows at most one empty line in a row, uses CRLF.</summary>
    private static string Tidy(string text)
    {
        var sb = new StringBuilder(text.Length);
        int empty = 0;
        foreach (var rawLine in text.Replace('\u00A0', ' ').Replace("\r", "").Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                if (sb.Length > 0) empty++;
                continue;
            }
            if (sb.Length > 0) sb.Append(empty > 0 ? "\r\n\r\n" : "\r\n");
            sb.Append(line);
            empty = 0;
        }
        return sb.ToString();
    }
}
