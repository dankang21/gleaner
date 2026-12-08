using System.Buffers;
using System.Text;
using System.Text.Unicode;
using Gleaner.Core.Decoding;

namespace Gleaner.Core.Nzb;

/// <summary>
/// Charset decisions per value for NZB documents that name no reliable charset (no XML declaration, a declaration without
/// an encoding, "UTF-8", "us-ascii" and similar labels, a UTF-8 byte order mark). Each value (subject, poster, meta type
/// and text, group, message-id) is decoded like a header field (<see cref="HeaderDecoder.DecodeRaw"/>): as UTF-8 when its
/// bytes are valid UTF-8, otherwise all of its bytes with the fallback charset. A character reference keeps its meaning
/// whatever bytes are next to it (&amp;#233; is "é").
/// </summary>
/// <remarks>
/// <para>One decision for the whole document, or a switch to the fallback at the first byte that is not UTF-8, gets such
/// files wrong: generators that copy raw header bytes put a CP949 subject next to a UTF-8 one, and CP949 text often
/// starts with byte pairs that happen to be valid UTF-8 (캡 = C4 B8 = "ĸ", 회 = C8 B8 = "ȸ").</para>
/// <para><see cref="Reader"/> decodes the document for XmlReader: valid UTF-8 as UTF-8, and every byte that is not part of
/// a valid UTF-8 sequence as a byte marker, the private-use character U+10FE00 + byte (U+10FE80-U+10FEFF, a surrogate pair
/// that XmlReader accepts in text, attribute values, CDATA, comments and the DTD). Before every "&amp;#" it puts the
/// reference marker U+10FE26, so that the character XmlReader makes of a character reference can be told from the
/// characters of the text; not before a reference to an ASCII character, which is the same byte in UTF-8 and in the
/// fallback (XmlReader then also sees it as it is where it reads a value itself: xml:space, namespace declarations). A
/// character of the text that looks like a marker (U+10FE26, U+10FE80-U+10FEFF) is given as the byte markers of its four
/// bytes.</para>
/// <para>Markup is ASCII and UTF-8 sequences never contain ASCII bytes, so the markers of a value stand for bytes of that
/// value, and <see cref="Decode"/> sees the whole value at once. Without markers it is valid UTF-8 and stays as it is.
/// With markers, the character after each reference marker (the referenced character, or in CDATA the '&amp;' itself)
/// stays as it is, and the rest is turned back into its bytes (a byte marker → its byte, any other character → its UTF-8
/// bytes; a referenced ASCII character is one of these bytes), which are decoded like header bytes: as UTF-8 when they
/// are valid UTF-8 (markers that only stood for characters that look like markers), else with the fallback. A marked
/// reference is ASCII in the file, so no character of the text spans it: the bytes on either side of it are decoded on
/// their own. Trail bytes of double-byte charsets that are ASCII letters stay in the same value, so they are joined
/// again.</para>
/// <para>Limits: an XML name (element or attribute) has to be valid UTF-8, as a marker is not a name character (NZB names
/// are ASCII; XmlReader rejects such a document). A reference to an ASCII character padded with more zeros than the
/// reader looks at is marked like any other (in xml:space or a declaration of the prefix xml, XmlReader rejects it).</para>
/// </remarks>
internal static class NzbRawText
{
    private const char MarkerHigh = '\uDBFF';
    private const char ReferenceLow = '\uDE26'; // U+10FE26, the reference marker
    private const char ByteLowFirst = '\uDE80'; // U+10FE80-U+10FEFF, the byte markers of 0x80-0xFF
    private const char ByteLowLast = '\uDEFF';
    private const int ReferenceMarker = 0x10FE26;
    private const int ByteMarkerFirst = 0x10FE80;
    private const int ByteMarkerLast = 0x10FEFF;

    /// <summary>The first UTF-8 byte of every character that looks like a marker (F4 8F B8 A6, F4 8F BA/BB xx).</summary>
    private const byte MarkerLookalikeLead = 0xF4;

    /// <summary>
    /// Decodes a value read through <see cref="Reader"/>: unchanged when it holds no marker (valid UTF-8, or ASCII with
    /// entity references); else its referenced characters as they are, and the bytes around them like
    /// <see cref="HeaderDecoder.DecodeRaw"/> decodes header bytes: as UTF-8 when they are valid UTF-8, otherwise all of
    /// them with <paramref name="fallback"/>.
    /// </summary>
    public static string Decode(string value, Encoding fallback)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(fallback);
        int at = IndexOfMarker(value);
        if (at < 0) return value;

        // At most 3 UTF-8 bytes per UTF-16 code unit; a byte marker (2 code units) is 1 byte, a reference marker none.
        int max = checked(value.Length * 3);
        byte[]? rented = null;
        Span<byte> bytes = max <= 1024 ? stackalloc byte[max] : (rented = ArrayPool<byte>.Shared.Rent(max));
        try
        {
            // The bytes of the value without its referenced characters, which are noted with the byte offset they stood at.
            List<(int Offset, int Start, int Length)>? references = null;
            int length = 0, from = 0;
            while (at >= 0)
            {
                length += Encoding.UTF8.GetBytes(value.AsSpan(from, at - from), bytes[length..]);
                char low = value[at + 1];
                from = at + 2;
                if (low == ReferenceLow)
                {
                    int size = from + 1 < value.Length && char.IsSurrogatePair(value[from], value[from + 1]) ? 2
                        : Math.Min(1, value.Length - from);
                    (references ??= []).Add((length, from, size));
                    from += size;
                }
                else
                {
                    bytes[length++] = (byte)low; // U+DE80-U+DEFF → 0x80-0xFF
                }
                int next = IndexOfMarker(value.AsSpan(from));
                at = next < 0 ? -1 : from + next;
            }
            length += Encoding.UTF8.GetBytes(value.AsSpan(from), bytes[length..]);
            var raw = bytes[..length];
            if (references is null) return Utf8.IsValid(raw) ? Encoding.UTF8.GetString(raw) : fallback.GetString(raw);

            bool utf8 = true;
            int start = 0;
            foreach (var (offset, _, _) in references)
            {
                utf8 &= Utf8.IsValid(raw[start..offset]);
                start = offset;
            }
            var encoding = utf8 && Utf8.IsValid(raw[start..]) ? Encoding.UTF8 : fallback;
            var text = new StringBuilder(value.Length);
            start = 0;
            foreach (var (offset, first, size) in references)
            {
                text.Append(encoding.GetString(raw[start..offset])).Append(value, first, size);
                start = offset;
            }
            return text.Append(encoding.GetString(raw[start..])).ToString();
        }
        finally
        {
            if (rented is not null) ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>Position of the first marker (byte or reference marker) in <paramref name="text"/>, or -1.</summary>
    private static int IndexOfMarker(ReadOnlySpan<char> text)
    {
        int from = 0;
        while (true)
        {
            int at = text[from..].IndexOf(MarkerHigh);
            if (at < 0) return -1;
            at += from;
            if (at + 1 >= text.Length) return -1;
            if (text[at + 1] == ReferenceLow || text[at + 1] is >= ByteLowFirst and <= ByteLowLast) return at;
            from = at + 1;
        }
    }

    private static bool LooksLikeMarker(Rune rune) =>
        rune.Value == ReferenceMarker || rune.Value is >= ByteMarkerFirst and <= ByteMarkerLast;

    /// <summary>
    /// Decodes a byte stream for XmlReader: valid UTF-8 as UTF-8; every other byte, and the bytes of characters that look
    /// like markers, as byte markers; the reference marker before every "&amp;#" that is not a reference to an ASCII
    /// character. The result does not depend on how the stream splits its reads or how much the caller asks for at once.
    /// Does not own the stream.
    /// </summary>
    internal sealed class Reader : TextReader
    {
        private const int Unknown = int.MinValue;

        /// <summary>
        /// How many bytes of an "&amp;#...;" are looked at to tell a reference to an ASCII character ("&amp;#x0000007F;"
        /// fits; one padded with more zeros is marked). Less than the smallest buffer, so there is room to read more.
        /// </summary>
        private const int MaxAsciiReference = 12;

        private readonly Stream _stream;
        private readonly byte[] _bytes;
        private int _start;          // first byte not decoded yet
        private int _end;            // end of the bytes read so far
        private bool _eof;
        private int _stop = Unknown; // the next '&' or 0xF4 at or after _start; -1: none before _end
        private readonly char[] _pending = new char[2]; // the rest of a unit that a one-character read had no room for
        private int _pendingStart;
        private int _pendingEnd;

        private enum Step
        {
            Progress,
            Full,
            NeedMore,
        }

        public Reader(Stream stream, int bufferSize = 64 * 1024)
        {
            ArgumentNullException.ThrowIfNull(stream);
            _stream = stream;
            _bytes = new byte[Math.Max(bufferSize, 16)];
        }

        public override int Read()
        {
            Span<char> one = stackalloc char[1];
            return Read(one) == 0 ? -1 : one[0];
        }

        public override int Read(char[] buffer, int index, int count)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            return Read(buffer.AsSpan(index, count));
        }

        public override int Read(Span<char> buffer)
        {
            if (buffer.IsEmpty) return 0;
            int written = Math.Min(buffer.Length, _pendingEnd - _pendingStart);
            _pending.AsSpan(_pendingStart, written).CopyTo(buffer);
            _pendingStart += written;
            while (written < buffer.Length)
            {
                var step = _start < _end ? DecodeNext(buffer, ref written) : Step.NeedMore;
                if (step == Step.Progress) continue;
                if (step == Step.Full || _eof) break;
                if (written > 0 && _start == _end) break; // return what there is rather than wait for more input
                Fill();
            }
            return written;
        }

        /// <summary>
        /// Decodes the text up to the next '&amp;' or 0xF4 (each byte is searched for once, so hostile input stays linear),
        /// or that byte.
        /// </summary>
        private Step DecodeNext(Span<char> buffer, ref int written)
        {
            if (_stop == Unknown || (_stop >= 0 && _stop < _start))
            {
                int next = _bytes.AsSpan(_start, _end - _start).IndexOfAny((byte)'&', MarkerLookalikeLead);
                _stop = next < 0 ? -1 : _start + next;
            }
            if (_stop == _start)
                return _bytes[_start] == (byte)'&' ? Ampersand(buffer, ref written) : LookalikeLead(buffer, ref written);

            // Nothing in this span looks like a marker; a sequence cut by the stop byte is not UTF-8.
            int end = _stop < 0 ? _end : _stop;
            var status = Utf8.ToUtf16(_bytes.AsSpan(_start, end - _start), buffer[written..], out int read, out int chars,
                replaceInvalidSequences: false, isFinalBlock: _eof || _stop >= 0);
            _start += read;
            written += chars;
            switch (status)
            {
                case OperationStatus.Done:
                    return Step.Progress;
                case OperationStatus.InvalidData:
                    // This byte is not part of a valid UTF-8 sequence (the next one is looked at again).
                    return PutByteMarker(buffer, ref written);
                case OperationStatus.DestinationTooSmall:
                    // A supplementary character with room for one char: the next call, or its halves one by one when the
                    // caller reads a single char.
                    if (written > 0) return Step.Full;
                    Rune.DecodeFromUtf8(_bytes.AsSpan(_start, end - _start), out Rune rune, out int consumed);
                    PutPair(buffer, ref written, rune);
                    _start += consumed;
                    return Step.Progress;
                default:
                    return Step.NeedMore; // a sequence that continues in bytes not read yet
            }
        }

        private Step Ampersand(Span<char> buffer, ref int written)
        {
            bool? marked = NeedsReferenceMarker();
            if (marked is null) return Step.NeedMore;
            if (marked.Value)
            {
                if (!Put(buffer, ref written, [MarkerHigh, ReferenceLow, '&'])) return Step.Full;
            }
            else
            {
                buffer[written++] = '&';
            }
            _start++;
            return Step.Progress;
        }

        /// <summary>
        /// Whether the '&amp;' at the start gets the reference marker: when it starts "&amp;#", unless that is a reference
        /// to an ASCII character (decimal or hexadecimal). Null when that is not known before more bytes are read.
        /// </summary>
        private bool? NeedsReferenceMarker()
        {
            int value = 0, digits = 0;
            bool hex = false;
            for (int i = _start + 1; i < _start + MaxAsciiReference; i++)
            {
                if (i == _end) return _eof ? i > _start + 1 : null; // at the end of the input: marked once it has "&#"
                char c = (char)_bytes[i];
                if (i == _start + 1)
                {
                    if (c != '#') return false;
                }
                else if (i == _start + 2 && c == 'x')
                {
                    hex = true;
                }
                else if (c == ';')
                {
                    return digits == 0; // "&#;" and "&#x;" are no references, marked like any other "&#"
                }
                else
                {
                    int digit = char.IsAsciiDigit(c) ? c - '0' : hex && char.IsAsciiHexDigit(c) ? (c | 0x20) - 'a' + 10 : -1;
                    if (digit < 0) return true;
                    value = value * (hex ? 16 : 10) + digit;
                    if (value >= 0x80) return true;
                    digits++;
                }
            }
            return true;
        }

        /// <summary>0xF4, the first byte of U+100000-U+10FFFF, among them the characters that look like markers.</summary>
        private Step LookalikeLead(Span<char> buffer, ref int written)
        {
            var status = Rune.DecodeFromUtf8(_bytes.AsSpan(_start, _end - _start), out Rune rune, out int consumed);
            if (status == OperationStatus.NeedMoreData && !_eof) return Step.NeedMore;
            if (status != OperationStatus.Done || LooksLikeMarker(rune))
            {
                // Not UTF-8, or a character of the text that looks like a marker: its first byte here, the others
                // follow as stray continuation bytes.
                return PutByteMarker(buffer, ref written);
            }
            if (!PutPair(buffer, ref written, rune)) return Step.Full;
            _start += consumed;
            return Step.Progress;
        }

        private Step PutByteMarker(Span<char> buffer, ref int written)
        {
            char low = (char)(0xDE00 | _bytes[_start]);
            if (buffer.Length - written >= 2) // the usual case, kept short: every byte of legacy text comes here
            {
                buffer[written++] = MarkerHigh;
                buffer[written++] = low;
            }
            else if (!Put(buffer, ref written, [MarkerHigh, low]))
            {
                return Step.Full;
            }
            _start++;
            return Step.Progress;
        }

        private bool PutPair(Span<char> buffer, ref int written, Rune rune)
        {
            int v = rune.Value - 0x10000;
            return Put(buffer, ref written, [(char)(0xD800 + (v >> 10)), (char)(0xDC00 + (v & 0x3FF))]);
        }

        /// <summary>
        /// Writes a unit (a surrogate pair, or the reference marker with its '&amp;') whole when it fits. With less room it
        /// waits for the next call (false), unless nothing was written yet: then the rest is kept for the next call, so a
        /// one-character read still makes progress.
        /// </summary>
        private bool Put(Span<char> buffer, ref int written, ReadOnlySpan<char> unit)
        {
            int room = buffer.Length - written;
            if (unit.Length <= room)
            {
                unit.CopyTo(buffer[written..]);
                written += unit.Length;
                return true;
            }
            if (written > 0) return false;
            unit[..room].CopyTo(buffer);
            written = room;
            unit[room..].CopyTo(_pending);
            _pendingStart = 0;
            _pendingEnd = unit.Length - room;
            return true;
        }

        /// <summary>
        /// Keeps the bytes not decoded yet (an unfinished UTF-8 sequence, or the start of a reference: fewer than
        /// <see cref="MaxAsciiReference"/>) and reads more after them.
        /// </summary>
        private void Fill()
        {
            int left = _end - _start;
            if (left > 0) _bytes.AsSpan(_start, left).CopyTo(_bytes);
            _start = 0;
            _end = left;
            _stop = Unknown;
            int n = _stream.Read(_bytes, _end, _bytes.Length - _end);
            if (n <= 0) _eof = true;
            else _end += n;
        }
    }
}
