using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Unicode;

namespace Gleaner.Core.Decoding;

/// <summary>Charset handling and RFC 2047 encoded-word decoding for headers.</summary>
public static class HeaderDecoder
{
    private const int MaxCachedCharsets = 512;
    private const int MaxCharsetLength = 75;

    private static readonly ConcurrentDictionary<string, Encoding?> CharsetCache = new(StringComparer.Ordinal);
    private static Encoding s_fallback = CreateDefaultFallback();

    /// <summary>Encoding for 8-bit text that is not valid UTF-8 (set from AppSettings.FallbackCharset). Default Windows-1252.</summary>
    public static Encoding FallbackEncoding
    {
        get => Volatile.Read(ref s_fallback);
        set => Volatile.Write(ref s_fallback, value ?? throw new ArgumentNullException(nameof(value)));
    }

    /// <summary>
    /// Decodes RFC 2047 encoded-words (=?charset?B|Q?text?=, case-insensitive, optional RFC 2231 *language suffix).
    /// Whitespace between adjacent encoded-words is removed; unknown charsets fall back to <see cref="FallbackEncoding"/>;
    /// malformed words are left as-is. Fast path: returns the input when it contains no "=?".
    /// </summary>
    public static string DecodeEncodedWords(string value)
    {
        if (string.IsNullOrEmpty(value)) return value ?? "";
        int start = value.IndexOf("=?", StringComparison.Ordinal);
        if (start < 0) return value;

        var sb = new StringBuilder(value.Length);
        using var pending = new PooledBufferWriter(256);
        string? pendingCharset = null; // adjacent words of one charset are decoded together (split multi-byte chars)
        bool lastWasWord = false;
        int pos = 0;

        while (start >= 0)
        {
            if (!TryParseWord(value, start, out var word))
            {
                start = value.IndexOf("=?", start + 1, StringComparison.Ordinal);
                continue;
            }

            var gap = value.AsSpan(pos, start - pos);
            if (!(lastWasWord && IsLinearWhitespace(gap)))
            {
                Flush();
                sb.Append(gap);
            }
            if (pendingCharset is not null && !string.Equals(pendingCharset, word.Charset, StringComparison.OrdinalIgnoreCase))
                Flush();
            pendingCharset = word.Charset;
            AppendPayload(value.AsSpan(word.TextStart, word.TextLength), word.IsBase64, pending);
            lastWasWord = true;
            pos = word.End;
            start = value.IndexOf("=?", pos, StringComparison.Ordinal);
        }
        Flush();
        sb.Append(value.AsSpan(pos));
        return sb.ToString();

        void Flush()
        {
            if (pendingCharset is null) return;
            sb.Append(DecodeText(pending.WrittenSpan, pendingCharset));
            pending.Clear();
            pendingCharset = null;
        }
    }

    /// <summary>Decodes raw header bytes: UTF-8 when valid, otherwise <see cref="FallbackEncoding"/>.</summary>
    public static string DecodeRaw(ReadOnlySpan<byte> raw)
    {
        if (raw.IsEmpty) return "";
        return Utf8.IsValid(raw) ? Encoding.UTF8.GetString(raw) : FallbackEncoding.GetString(raw);
    }

    /// <summary>
    /// Resolves a MIME charset name (aliases like "ks_c_5601-1987", "x-sjis", "utf8", "iso-8859-1", "euc-kr", "cp949")
    /// using CodePagesEncodingProvider (registered once); returns <paramref name="fallback"/> when unknown.
    /// "us-ascii" and similar labels (very often put on 8-bit text) resolve to an encoding that decodes UTF-8 up to the
    /// first byte sequence that is not valid UTF-8 and uses the fallback from there on: valid UTF-8 decodes as UTF-8,
    /// legacy 8-bit text with the fallback. Its decoder is stateful, so streamed decoding (StreamReader, GetDecoder)
    /// gives the same text as GetString for any chunking. It encodes as UTF-8.
    /// </summary>
    public static Encoding GetEncoding(string? charset, Encoding? fallback = null)
    {
        fallback ??= FallbackEncoding;
        return TryGetEncoding(charset, fallback) ?? fallback;
    }

    /// <summary>
    /// <see cref="GetEncoding"/> without the fallback for names it does not know: null for a missing, empty or unknown
    /// charset. Aliases resolve the same way (euc-kr, ks_c_5601-1987, cp949, uhc → CP949), and "us-ascii" and similar
    /// labels give the UTF-8-then-<paramref name="fallback"/> encoding (<see cref="FallbackEncoding"/> when null).
    /// </summary>
    internal static Encoding? TryGetEncoding(string? charset, Encoding? fallback = null)
    {
        if (string.IsNullOrWhiteSpace(charset)) return null;
        string key = NormalizeCharset(charset);
        if (key.Length == 0) return null;
        if (IsAutoCharset(key)) return Utf8OrFallbackEncoding.Get(fallback ?? FallbackEncoding);
        return Resolve(key);
    }

    /// <summary>
    /// Decodes text in the given charset. No charset, or a label that says nothing reliable ("us-ascii", ...), means
    /// <see cref="DecodeRaw"/>: the whole text as UTF-8 when it is valid UTF-8, else with <see cref="FallbackEncoding"/>.
    /// </summary>
    internal static string DecodeText(ReadOnlySpan<byte> bytes, string? charset)
    {
        if (bytes.IsEmpty) return "";
        if (string.IsNullOrWhiteSpace(charset)) return DecodeRaw(bytes);
        var encoding = GetEncoding(charset);
        return encoding is Utf8OrFallbackEncoding ? DecodeRaw(bytes) : encoding.GetString(bytes);
    }

    private static Encoding CreateDefaultFallback()
    {
        CodePages.EnsureRegistered();
        try
        {
            return Encoding.GetEncoding(1252);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return Encoding.Latin1;
        }
    }

    // ---- Encoded words ---------------------------------------------------------------------------------------

    private readonly record struct EncodedWord(string Charset, bool IsBase64, int TextStart, int TextLength, int End);

    private static bool TryParseWord(string value, int start, out EncodedWord word)
    {
        word = default;
        int i = start + 2;
        int csStart = i;
        int limit = Math.Min(value.Length, csStart + MaxCharsetLength);
        while (i < limit && value[i] != '?')
        {
            char c = value[i];
            if (c <= ' ' || c >= 0x7F || c == '=') return false;
            i++;
        }
        if (i >= value.Length || value[i] != '?' || i == csStart) return false;
        var charset = value.AsSpan(csStart, i - csStart);
        int star = charset.IndexOf('*'); // RFC 2231 language suffix: =?utf-8*en?Q?...?=
        if (star >= 0) charset = charset.Slice(0, star);
        if (charset.IsEmpty) return false;

        i++;
        if (i + 1 >= value.Length || value[i + 1] != '?') return false;
        char enc = (char)(value[i] | 0x20);
        if (enc != 'b' && enc != 'q') return false;
        i += 2;

        int textStart = i;
        while (i < value.Length && value[i] != '?')
        {
            char c = value[i];
            if (c < ' ' || c >= 0x7F) return false; // spaces are illegal but common in Q words; tolerated
            i++;
        }
        if (i + 1 >= value.Length || value[i + 1] != '=') return false;
        word = new EncodedWord(charset.ToString(), enc == 'b', textStart, i - textStart, i + 2);
        return true;
    }

    private static void AppendPayload(ReadOnlySpan<char> text, bool base64, PooledBufferWriter output)
    {
        byte[]? rented = null;
        Span<byte> ascii = text.Length <= 512 ? stackalloc byte[text.Length] : (rented = ArrayPool<byte>.Shared.Rent(text.Length));
        try
        {
            ascii = ascii.Slice(0, text.Length);
            for (int i = 0; i < text.Length; i++) ascii[i] = (byte)text[i]; // validated ASCII
            if (base64) TransferDecoding.DecodeBase64(ascii, output);
            else TransferDecoding.DecodeQuotedPrintable(ascii, output, qEncoding: true);
        }
        finally
        {
            if (rented is not null) ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static bool IsLinearWhitespace(ReadOnlySpan<char> s)
    {
        foreach (char c in s)
        {
            if (c is not (' ' or '\t' or '\r' or '\n')) return false;
        }
        return true;
    }

    // ---- Charset names ---------------------------------------------------------------------------------------

    private static string NormalizeCharset(string charset)
    {
        var s = charset.AsSpan().Trim().Trim("\"'").Trim();
        int star = s.IndexOf('*');
        if (star >= 0) s = s.Slice(0, star);
        return s.Trim().ToString().ToLowerInvariant();
    }

    /// <summary>Labels that say nothing reliable about the bytes ("us-ascii" on 8-bit text is very common).</summary>
    private static bool IsAutoCharset(string key) => key switch
    {
        "us-ascii" or "ascii" or "us" or "us_ascii" or "x-ascii" or "csascii" or "ansi_x3.4-1968" or "ansi_x3.4-1986"
            or "iso646-us" or "iso_646.irv:1991" or "iso-ir-6" or "cp367" or "ibm367" or "646"
            or "unknown" or "unknown-8bit" or "x-unknown" or "x-user-defined" or "default" or "7bit" or "8bit" => true,
        _ => false,
    };

    private static Encoding? Resolve(string key)
    {
        if (CharsetCache.TryGetValue(key, out var cached)) return cached;
        var encoding = ResolveUncached(key);
        if (CharsetCache.Count < MaxCachedCharsets) CharsetCache.TryAdd(key, encoding);
        return encoding;
    }

    private static Encoding? ResolveUncached(string key)
    {
        CodePages.EnsureRegistered();
        int codePage = key switch
        {
            // Korean: CP949 (UHC) is a superset of EUC-KR, decodes everything EUC-KR does and more.
            "ks_c_5601-1987" or "ks_c_5601-1989" or "ks_c_5601" or "ks_c_5601_1987" or "ksc5601" or "ksc_5601"
                or "csksc56011987" or "iso-ir-149" or "korean" or "euc-kr" or "euckr" or "cseuckr" or "x-euc-kr"
                or "cp949" or "ms949" or "windows-949" or "x-windows-949" or "uhc" => 949,
            "x-sjis" or "shift-jis" or "shift_jis" or "sjis" or "x-shift-jis" or "x-shift_jis" or "ms_kanji" or "csshiftjis"
                or "cp932" or "ms932" or "windows-31j" or "windows-932" or "x-ms-cp932" => 932,
            "utf8" or "utf-8" or "x-utf8" or "x-utf-8" or "unicode-1-1-utf-8" or "unicode-2-0-utf-8" or "x-unicode-1-1-utf-8"
                or "x-unicode-2-0-utf-8" or "x-unicode20utf8" => 65001,
            "latin1" or "latin-1" or "l1" or "iso-8859-1" or "iso8859-1" or "iso_8859-1" or "iso_8859-1:1987" or "iso-ir-100"
                or "csisolatin1" or "cp819" or "ibm819" => 28591,
            "gbk" or "x-gbk" or "cp936" or "ms936" or "windows-936" or "gb2312" or "x-gb2312" or "csgb2312" or "euc-cn"
                or "x-euc-cn" or "gb_2312-80" or "chinese" => 936,
            "big5" or "big-5" or "x-big5" or "cn-big5" or "x-x-big5" or "csbig5" or "cp950" or "big5-hkscs" => 950,
            "euc-jp" or "x-euc-jp" or "x-euc" or "cseucpkdfmtjapanese" => 51932,
            "iso-2022-jp" or "csiso2022jp" => 50220,
            "koi8-r" or "koi8r" or "cskoi8r" => 20866,
            "koi8-u" or "koi8u" => 21866,
            "tis-620" or "iso-8859-11" => 874,
            "utf-16" or "utf16" or "utf-16le" or "ucs-2" or "unicode" or "iso-10646-ucs-2" => 1200,
            "utf-16be" or "unicodefffe" => 1201,
            "utf-32" or "utf32" or "utf-32le" => 12000,
            "utf-32be" => 12001,
            _ => ParseCodePageName(key),
        };
        try
        {
            return codePage switch
            {
                // Built into .NET; the code pages provider answers null for these.
                65001 => Encoding.UTF8,
                28591 => Encoding.Latin1,
                20127 => Encoding.ASCII,
                1200 => Encoding.Unicode,
                1201 => Encoding.BigEndianUnicode,
                12000 => Encoding.UTF32,
                12001 => Encoding.GetEncoding(12001),
                // The provider returns null for unknown names and code pages instead of throwing, which keeps
                // hostile headers with many bogus charsets cheap (the cache stops growing at MaxCachedCharsets).
                0 => CodePagesEncodingProvider.Instance.GetEncoding(key),
                _ => CodePagesEncodingProvider.Instance.GetEncoding(codePage),
            };
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>"cp1252", "x-cp1250", "windows-1251", "ibm850", "ms-874" → code page; 0 when not of that form.</summary>
    private static int ParseCodePageName(string key)
    {
        var s = key.AsSpan();
        if (s.StartsWith("x-")) s = s.Slice(2);
        ReadOnlySpan<string> prefixes = ["windows-", "win-", "cp-", "cp", "ibm-", "ibm", "ms-"];
        foreach (var prefix in prefixes)
        {
            if (s.StartsWith(prefix, StringComparison.Ordinal)
                && int.TryParse(s.Slice(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out int cp)
                && cp is > 0 and < 65536)
                return cp;
        }
        return 0;
    }
}

/// <summary>Registers CodePagesEncodingProvider exactly once (the static constructor is thread-safe).</summary>
internal static class CodePages
{
    static CodePages() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static void EnsureRegistered()
    {
        // Calling any static member runs the static constructor once.
    }
}

/// <summary>
/// Encoding for "us-ascii" and similar labels, which are frequently put on 8-bit text. Bytes are decoded as UTF-8 up
/// to the first sequence that is not valid UTF-8, and with the fallback encoding from there on: text that is valid
/// UTF-8 decodes as UTF-8, legacy 8-bit text (invalid from its first non-ASCII character on) with the fallback.
/// The switch point depends only on the byte stream, so the stateful <see cref="GetDecoder"/> gives the same text for
/// any chunking as GetString on the whole buffer. Encodes as UTF-8.
/// </summary>
internal sealed class Utf8OrFallbackEncoding : Encoding
{
    /// <summary>Longest incomplete UTF-8 sequence a decoder carries to its next call.</summary>
    private const int MaxCarried = 3;

    private static Utf8OrFallbackEncoding? s_last;
    private readonly Encoding _fallback;

    private Utf8OrFallbackEncoding(Encoding fallback) => _fallback = fallback;

    public static Encoding Get(Encoding fallback)
    {
        if (fallback is Utf8OrFallbackEncoding auto) return auto; // already "UTF-8, then its fallback"
        var last = Volatile.Read(ref s_last);
        if (last is not null && ReferenceEquals(last._fallback, fallback)) return last;
        last = new Utf8OrFallbackEncoding(fallback);
        Volatile.Write(ref s_last, last);
        return last;
    }

    public override string WebName => "us-ascii";
    public override string EncodingName => "US-ASCII (UTF-8 or fallback)";
    public override string BodyName => "us-ascii";
    public override string HeaderName => "us-ascii";
    public override bool IsSingleByte => false;

    public override Decoder GetDecoder() => new SwitchingDecoder(_fallback);

    public override Encoder GetEncoder() => UTF8.GetEncoder();

    public override bool Equals(object? value) => value is Utf8OrFallbackEncoding other && other._fallback.Equals(_fallback);

    public override int GetHashCode() => HashCode.Combine(typeof(Utf8OrFallbackEncoding), _fallback);

    // ---- Encoding: UTF-8 ----

    public override int GetByteCount(char[] chars, int index, int count) => UTF8.GetByteCount(chars, index, count);

    public override int GetByteCount(ReadOnlySpan<char> chars) => UTF8.GetByteCount(chars);

    public override int GetBytes(char[] chars, int charIndex, int charCount, byte[] bytes, int byteIndex) =>
        UTF8.GetBytes(chars, charIndex, charCount, bytes, byteIndex);

    public override int GetBytes(ReadOnlySpan<char> chars, Span<byte> bytes) => UTF8.GetBytes(chars, bytes);

    public override int GetMaxByteCount(int charCount) => UTF8.GetMaxByteCount(charCount);

    // ---- Decoding: UTF-8, then the fallback from the first invalid sequence on ----

    public override int GetMaxCharCount(int byteCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(byteCount);
        // A decoder may hand up to MaxCarried bytes from its previous call to the fallback together with this input.
        int carried = (int)Math.Min((long)byteCount + MaxCarried, int.MaxValue);
        return Math.Max(UTF8.GetMaxCharCount(byteCount), _fallback.GetMaxCharCount(carried));
    }

    public override int GetCharCount(byte[] bytes, int index, int count)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        return GetCharCount(bytes.AsSpan(index, count));
    }

    public override int GetCharCount(ReadOnlySpan<byte> bytes)
    {
        if (Utf8.IsValid(bytes)) return UTF8.GetCharCount(bytes);
        int valid = ValidPrefix(bytes, isFinal: true, out int chars, out _);
        return chars + _fallback.GetCharCount(bytes.Slice(valid));
    }

    public override int GetChars(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        ArgumentNullException.ThrowIfNull(chars);
        return GetChars(bytes.AsSpan(byteIndex, byteCount), chars.AsSpan(charIndex));
    }

    public override int GetChars(ReadOnlySpan<byte> bytes, Span<char> chars)
    {
        var status = Utf8.ToUtf16(bytes, chars, out int read, out int written, replaceInvalidSequences: false);
        return status switch
        {
            OperationStatus.Done => written,
            OperationStatus.DestinationTooSmall => throw OutputTooSmall(),
            _ => written + _fallback.GetChars(bytes.Slice(read), chars.Slice(written)),
        };
    }

    public override string GetString(byte[] bytes, int index, int count)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        var span = bytes.AsSpan(index, count);
        if (Utf8.IsValid(span)) return UTF8.GetString(span);
        int valid = ValidPrefix(span, isFinal: true, out _, out _);
        return string.Concat(UTF8.GetString(span.Slice(0, valid)), _fallback.GetString(span.Slice(valid)));
    }

    /// <summary>
    /// Length of the longest prefix that is valid UTF-8 and the number of chars it decodes to. With
    /// <paramref name="isFinal"/> false an incomplete sequence at the end is not invalid (status NeedMoreData).
    /// </summary>
    private static int ValidPrefix(ReadOnlySpan<byte> bytes, bool isFinal, out int chars, out OperationStatus status)
    {
        Span<char> scratch = stackalloc char[256];
        int read = 0;
        chars = 0;
        while (true)
        {
            status = Utf8.ToUtf16(bytes.Slice(read), scratch, out int r, out int w, replaceInvalidSequences: false, isFinalBlock: isFinal);
            read += r;
            chars += w;
            if (status != OperationStatus.DestinationTooSmall) return read;
        }
    }

    private static ArgumentException OutputTooSmall() =>
        new("The output char buffer is too small to contain the decoded characters.", "chars");

    /// <summary>
    /// Stateful decoder: carries an incomplete UTF-8 sequence (at most <see cref="MaxCarried"/> bytes) to the next
    /// call, and from the first sequence that is not valid UTF-8 on hands everything to a decoder of the fallback
    /// encoding. GetCharCount does not change the state; GetChars changes it only when it succeeds.
    /// </summary>
    private sealed class SwitchingDecoder : Decoder
    {
        private readonly Encoding _fallbackEncoding;
        private readonly byte[] _carried = new byte[4];
        private int _carriedCount;
        private Decoder? _fallback;

        public SwitchingDecoder(Encoding fallbackEncoding) => _fallbackEncoding = fallbackEncoding;

        public override void Reset()
        {
            _carriedCount = 0;
            _fallback = null;
        }

        public override int GetCharCount(byte[] bytes, int index, int count) => GetCharCount(bytes, index, count, flush: false);

        public override int GetCharCount(byte[] bytes, int index, int count, bool flush)
        {
            ArgumentNullException.ThrowIfNull(bytes);
            return GetCharCount(bytes.AsSpan(index, count), flush);
        }

        public override int GetCharCount(ReadOnlySpan<byte> bytes, bool flush) => Run(bytes, default, flush, commit: false);

        public override int GetChars(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex) =>
            GetChars(bytes, byteIndex, byteCount, chars, charIndex, flush: false);

        public override int GetChars(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex, bool flush)
        {
            ArgumentNullException.ThrowIfNull(bytes);
            ArgumentNullException.ThrowIfNull(chars);
            return GetChars(bytes.AsSpan(byteIndex, byteCount), chars.AsSpan(charIndex), flush);
        }

        public override int GetChars(ReadOnlySpan<byte> bytes, Span<char> chars, bool flush) => Run(bytes, chars, flush, commit: true);

        public override void Convert(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex, int charCount,
            bool flush, out int bytesUsed, out int charsUsed, out bool completed)
        {
            ArgumentNullException.ThrowIfNull(bytes);
            ArgumentNullException.ThrowIfNull(chars);
            Convert(bytes.AsSpan(byteIndex, byteCount), chars.AsSpan(charIndex, charCount), flush,
                out bytesUsed, out charsUsed, out completed);
        }

        /// <summary>
        /// Decodes the longest prefix (halving, like the base class) whose chars fit. Unlike the base implementation it
        /// accepts an empty input, which flushes the state.
        /// </summary>
        public override void Convert(ReadOnlySpan<byte> bytes, Span<char> chars, bool flush, out int bytesUsed,
            out int charsUsed, out bool completed)
        {
            int count = bytes.Length;
            bool final = flush;
            while (GetCharCount(bytes.Slice(0, count), final) > chars.Length)
            {
                if (count == 0) throw OutputTooSmall();
                count /= 2;
                final = false;
            }
            if (count == 0 && !bytes.IsEmpty) throw OutputTooSmall(); // not even one byte fits: no progress possible
            charsUsed = GetChars(bytes.Slice(0, count), chars, final);
            bytesUsed = count;
            completed = count == bytes.Length && (final || (_carriedCount == 0 && (_fallback is null
                || _fallback.GetCharCount(ReadOnlySpan<byte>.Empty, flush: true) == 0)));
        }

        /// <summary>Decodes (<paramref name="commit"/>) or counts the carried bytes followed by <paramref name="bytes"/>.</summary>
        private int Run(ReadOnlySpan<byte> bytes, Span<char> chars, bool flush, bool commit)
        {
            if (_fallback is not null)
                return commit ? _fallback.GetChars(bytes, chars, flush) : _fallback.GetCharCount(bytes, flush);

            int written = 0;
            if (_carriedCount > 0)
            {
                // Complete the sequence carried over from the previous call with the first bytes of this input.
                Span<byte> sequence = stackalloc byte[4];
                _carried.AsSpan(0, _carriedCount).CopyTo(sequence);
                int take = Math.Min(Math.Max(SequenceLength(sequence[0]) - _carriedCount, 0), bytes.Length);
                bytes.Slice(0, take).CopyTo(sequence.Slice(_carriedCount));
                sequence = sequence.Slice(0, _carriedCount + take);

                Span<char> decoded = stackalloc char[2];
                var status = Utf8.ToUtf16(sequence, decoded, out int read, out int n, replaceInvalidSequences: false,
                    isFinalBlock: flush && take == bytes.Length);
                if (status == OperationStatus.NeedMoreData && sequence.Length <= MaxCarried)
                {
                    if (commit)
                    {
                        sequence.CopyTo(_carried);
                        _carriedCount = sequence.Length;
                    }
                    return 0;
                }
                if (status != OperationStatus.Done || read != sequence.Length)
                    return Switch(_carried.AsSpan(0, _carriedCount), bytes, chars, flush, commit);
                if (commit)
                {
                    if (chars.Length < n) throw OutputTooSmall();
                    decoded.Slice(0, n).CopyTo(chars);
                    chars = chars.Slice(n);
                }
                written = n;
                bytes = bytes.Slice(take);
            }

            int consumed, w;
            OperationStatus rest;
            if (commit)
            {
                rest = Utf8.ToUtf16(bytes, chars, out consumed, out w, replaceInvalidSequences: false, isFinalBlock: flush);
                if (rest == OperationStatus.DestinationTooSmall) throw OutputTooSmall();
            }
            else
            {
                consumed = ValidPrefix(bytes, flush, out w, out rest);
            }
            written += w;
            var tail = bytes.Slice(consumed);
            if (rest == OperationStatus.Done || (rest == OperationStatus.NeedMoreData && tail.Length <= MaxCarried))
            {
                if (commit)
                {
                    tail.CopyTo(_carried);
                    _carriedCount = tail.Length;
                }
                return written;
            }
            return written + Switch(default, tail, commit ? chars.Slice(w) : default, flush, commit);
        }

        /// <summary>The input is not UTF-8 from <paramref name="carried"/> on: decode the rest with the fallback.</summary>
        private int Switch(ReadOnlySpan<byte> carried, ReadOnlySpan<byte> rest, Span<char> chars, bool flush, bool commit)
        {
            var decoder = _fallbackEncoding.GetDecoder();
            int n = 0;
            if (!carried.IsEmpty)
            {
                if (commit)
                {
                    n = decoder.GetChars(carried, chars, flush: false);
                }
                else
                {
                    // Counting must not touch this decoder's state, but the fresh fallback decoder may keep state
                    // (e.g. a DBCS lead byte) from the carried bytes: feed them to it.
                    char[] scratch = ArrayPool<char>.Shared.Rent(_fallbackEncoding.GetMaxCharCount(carried.Length));
                    try
                    {
                        n = decoder.GetChars(carried, scratch, flush: false);
                    }
                    finally
                    {
                        ArrayPool<char>.Shared.Return(scratch);
                    }
                }
            }
            n += commit ? decoder.GetChars(rest, chars.Slice(n), flush) : decoder.GetCharCount(rest, flush);
            if (commit)
            {
                _fallback = decoder;
                _carriedCount = 0;
            }
            return n;
        }

        private static int SequenceLength(byte lead) => lead switch
        {
            >= 0xC2 and <= 0xDF => 2,
            >= 0xE0 and <= 0xEF => 3,
            >= 0xF0 and <= 0xF4 => 4,
            _ => 1,
        };
    }
}
