using System.Text;
using Gleaner.Core.Decoding;

namespace Gleaner.Core.Nzb;

/// <summary>How the NZB reader decodes a document.</summary>
internal enum NzbTextDecoding
{
    /// <summary>XmlReader decodes the bytes itself and follows the declaration (UTF-16/32, EBCDIC; unknown labels and
    /// wide encodings declared on 8-bit input, which it rejects).</summary>
    XmlReader,

    /// <summary>The declared legacy charset decodes the whole document.</summary>
    Declared,

    /// <summary>Each value is decoded like a header field: as UTF-8 when its bytes are valid UTF-8, else with the
    /// fallback charset (<see cref="NzbRawText"/>).</summary>
    PerValue,
}

/// <summary>
/// Chooses how the NZB reader decodes a byte-oriented document (UTF-8 or a legacy code page; UTF-16/32 input is left
/// to XmlReader), with the same charset decisions as article headers (<see cref="HeaderDecoder"/>):
/// <list type="bullet">
/// <item>no XML declaration, a declaration without an encoding, a UTF-8 declaration, labels such as "us-ascii" or a
/// UTF-8 byte order mark: per value, like a header field, UTF-8 when the value's bytes are valid UTF-8 and the
/// configured fallback charset otherwise (so an undeclared ANSI file saved by a Korean editor reads as CP949 when that
/// is the fallback, and a file that mixes UTF-8 and CP949 subjects reads both right);</item>
/// <item>a declared label is resolved like a MIME charset: euc-kr, ks_c_5601-1987, cp949, uhc and windows-949 all mean
/// CP949 (a superset of EUC-KR), and aliases .NET does not know (cp949, x-sjis, ...) work too;</item>
/// <item>a label nobody knows, and UTF-16/32 declared on 8-bit input, are left to XmlReader, which rejects them.</item>
/// </list>
/// Only the first <see cref="DeclarationWindow"/> bytes are looked at (the declaration has to come first).
/// </summary>
internal static class NzbCharset
{
    /// <summary>Bytes read ahead to find the XML declaration (and replayed to the reader afterwards).</summary>
    internal const int DeclarationWindow = 1024;

    private const int MaxLabelLength = 64;

    /// <summary>
    /// How to decode a byte-oriented document that starts with <paramref name="head"/>. <paramref name="encoding"/> is
    /// the declared charset for <see cref="NzbTextDecoding.Declared"/> (null otherwise); <paramref name="skip"/> is the
    /// length of a UTF-8 byte order mark to drop.
    /// </summary>
    internal static NzbTextDecoding Choose(ReadOnlySpan<byte> head, out Encoding? encoding, out int skip)
    {
        encoding = null;
        skip = 0;
        ReadOnlySpan<byte> utf8Bom = [0xEF, 0xBB, 0xBF];
        if (head.StartsWith(utf8Bom))
        {
            skip = utf8Bom.Length;
            return NzbTextDecoding.PerValue;
        }
        ReadOnlySpan<byte> ebcdicDeclaration = [0x4C, 0x6F, 0xA7, 0x94]; // "<?xm": XmlReader detects EBCDIC itself
        if (head.StartsWith(ebcdicDeclaration)) return NzbTextDecoding.XmlReader;
        if (!TryGetDeclaredLabel(head, out string? label)) return NzbTextDecoding.XmlReader;
        if (label is null) return NzbTextDecoding.PerValue;

        var declared = HeaderDecoder.TryGetEncoding(label);
        if (declared is null) return NzbTextDecoding.XmlReader;                     // unknown: XmlReader reports it
        if (declared is Utf8OrFallbackEncoding) return NzbTextDecoding.PerValue;    // "us-ascii" and similar labels
        switch (declared.CodePage)
        {
            case 65001:
                return NzbTextDecoding.PerValue; // often put on legacy text, like charset labels in headers
            case 1200 or 1201 or 12000 or 12001:
                return NzbTextDecoding.XmlReader; // a wide encoding declared on 8-bit input: XmlReader reports it
            default:
                encoding = declared;
                return NzbTextDecoding.Declared;
        }
    }

    /// <summary>
    /// Reads the encoding label of an XML declaration at the start of <paramref name="head"/>: true with null when there
    /// is no declaration or it names no encoding, true with the label, or false when a declaration starts but cannot be
    /// read within the window (left to XmlReader).
    /// </summary>
    internal static bool TryGetDeclaredLabel(ReadOnlySpan<byte> head, out string? label)
    {
        label = null;
        if (!head.StartsWith("<?xml"u8)) return true;
        if (head.Length < 6) return false;
        if (!IsSpace(head[5])) return true; // "<?xml-stylesheet ...": a processing instruction, not the declaration
        int end = head.IndexOf("?>"u8);
        if (end < 0) return false;
        var declaration = head[5..end];

        int from = 0;
        while (true)
        {
            int at = declaration[from..].IndexOf("encoding"u8);
            if (at < 0) return true;
            at += from;
            from = at + "encoding"u8.Length;
            if (!IsSpace(declaration[at - 1])) continue; // part of another word or value
            int p = SkipSpaces(declaration, from);
            if (p >= declaration.Length || declaration[p] != (byte)'=') continue;
            p = SkipSpaces(declaration, p + 1);
            if (p >= declaration.Length || declaration[p] is not ((byte)'"' or (byte)'\'')) return false;
            byte quote = declaration[p];
            var value = declaration[(p + 1)..];
            int close = value.IndexOf(quote);
            if (close <= 0 || close > MaxLabelLength) return false;
            value = value[..close];
            foreach (byte b in value)
            {
                // EncName: ASCII letters, digits, '.', '_' and '-'.
                if (!char.IsAsciiLetterOrDigit((char)b) && b is not ((byte)'.' or (byte)'_' or (byte)'-')) return false;
            }
            label = Encoding.ASCII.GetString(value);
            return true;
        }
    }

    private static int SkipSpaces(ReadOnlySpan<byte> s, int i)
    {
        while (i < s.Length && IsSpace(s[i])) i++;
        return i;
    }

    private static bool IsSpace(byte b) => b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n';
}
