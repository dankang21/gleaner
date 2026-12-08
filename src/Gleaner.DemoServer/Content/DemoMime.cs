using System.Text;

namespace Gleaner.DemoServer;

/// <summary>Builders for text bodies and MIME encodings (RFC 2045 quoted-printable/base64, RFC 2047 encoded-words).</summary>
internal static class DemoMime
{
    /// <summary>RFC 2047: an encoded-word is at most 75 characters long.</summary>
    private const int MaxEncodedWord = 75;

    /// <summary>RFC 2045: encoded lines are at most 76 characters long.</summary>
    private const int MaxQpLine = 76;

    private const string Hex = "0123456789ABCDEF";

    /// <summary>Lines joined with CRLF (a CRLF after the last one too), encoded as UTF-8.</summary>
    public static byte[] Body(params string[] lines) => Body(Encoding.UTF8, lines);

    /// <summary>Lines joined with CRLF (a CRLF after the last one too) in <paramref name="encoding"/>.</summary>
    public static byte[] Body(Encoding encoding, params string[] lines) => encoding.GetBytes(Join(lines));

    public static string Join(params string[] lines)
    {
        var sb = new StringBuilder(lines.Sum(l => l.Length + 2));
        foreach (string line in lines) sb.Append(line).Append("\r\n");
        return sb.ToString();
    }

    /// <summary>
    /// "B" encoded-words for <paramref name="text"/> (several, separated by a space, when one would exceed 75 characters).
    /// Characters are never split across words.
    /// </summary>
    public static string EncodeWordsB(string text, Encoding encoding, string charset)
    {
        int maxBytes = (MaxEncodedWord - charset.Length - 7) / 4 * 3; // "=?" charset "?B?" ... "?="
        var words = new List<string>();
        var chunk = new List<byte>(maxBytes);
        foreach (string piece in Runes(text))
        {
            byte[] bytes = encoding.GetBytes(piece);
            if (chunk.Count + bytes.Length > maxBytes && chunk.Count > 0)
            {
                words.Add("=?" + charset + "?B?" + Convert.ToBase64String(chunk.ToArray()) + "?=");
                chunk.Clear();
            }
            chunk.AddRange(bytes);
        }
        if (chunk.Count > 0) words.Add("=?" + charset + "?B?" + Convert.ToBase64String(chunk.ToArray()) + "?=");
        return string.Join(' ', words);
    }

    /// <summary>
    /// "Q" encoded-words: letters, digits and "!*+-/" stay as they are, a space becomes '_', every other byte "=XX"
    /// (the strict set of RFC 2047 section 5, valid anywhere).
    /// </summary>
    public static string EncodeWordsQ(string text, Encoding encoding, string charset)
    {
        int maxText = MaxEncodedWord - charset.Length - 7;
        var words = new List<string>();
        var chunk = new StringBuilder();
        var piece = new StringBuilder();
        foreach (string rune in Runes(text))
        {
            piece.Clear();
            foreach (byte b in encoding.GetBytes(rune))
            {
                if (char.IsAsciiLetterOrDigit((char)b) || b is (byte)'!' or (byte)'*' or (byte)'+' or (byte)'-' or (byte)'/') piece.Append((char)b);
                else if (b == (byte)' ') piece.Append('_');
                else piece.Append('=').Append(Hex[b >> 4]).Append(Hex[b & 15]);
            }
            if (chunk.Length + piece.Length > maxText && chunk.Length > 0)
            {
                words.Add("=?" + charset + "?Q?" + chunk + "?=");
                chunk.Clear();
            }
            chunk.Append(piece);
        }
        if (chunk.Length > 0) words.Add("=?" + charset + "?Q?" + chunk + "?=");
        return string.Join(' ', words);
    }

    /// <summary>
    /// Quoted-printable body for CRLF-separated <paramref name="text"/>: hard line breaks kept, soft breaks ("=") so no
    /// line exceeds 76 characters, '=' and bytes outside printable ASCII escaped, whitespace at a line end escaped.
    /// </summary>
    public static byte[] QuotedPrintable(string text, Encoding encoding)
    {
        var output = new StringBuilder(text.Length * 2);
        string[] lines = text.Split("\r\n");
        int count = lines.Length > 0 && lines[^1].Length == 0 ? lines.Length - 1 : lines.Length;
        for (int i = 0; i < count; i++)
        {
            byte[] bytes = encoding.GetBytes(lines[i]);
            int column = 0;
            for (int j = 0; j < bytes.Length; j++)
            {
                byte b = bytes[j];
                bool last = j == bytes.Length - 1;
                bool literal = (b is >= 33 and <= 126 && b != (byte)'=') || (b is (byte)' ' or (byte)'\t' && !last);
                int width = literal ? 1 : 3;
                // Keep room for the soft break "=" unless this token ends the line.
                if (column + width > (last ? MaxQpLine : MaxQpLine - 1))
                {
                    output.Append("=\r\n");
                    column = 0;
                }
                if (literal) output.Append((char)b);
                else output.Append('=').Append(Hex[b >> 4]).Append(Hex[b & 15]);
                column += width;
            }
            output.Append("\r\n");
        }
        return Encoding.ASCII.GetBytes(output.ToString());
    }

    /// <summary>Base64 in 76-character CRLF lines (the last line ends with CRLF too).</summary>
    public static string Base64Lines(byte[] data) =>
        Convert.ToBase64String(data, Base64FormattingOptions.InsertLineBreaks) + "\r\n";

    /// <summary>The text as single Unicode scalar values (surrogate pairs kept together).</summary>
    private static IEnumerable<string> Runes(string text)
    {
        foreach (Rune rune in text.EnumerateRunes()) yield return rune.ToString();
    }
}
