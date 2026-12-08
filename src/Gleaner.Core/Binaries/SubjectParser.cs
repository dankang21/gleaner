using System.Buffers;
using System.Globalization;

namespace Gleaner.Core.Binaries;

/// <summary>What a subject line says about a (possibly multi-part) binary post.</summary>
/// <param name="Key">Grouping key: the subject with the PART counter replaced by a placeholder, identical for every
/// part of the same file (e.g. 'Title [01/15] - "f.rar" yEnc (*/137)'). For non-binaries: the subject itself.</param>
/// <param name="Part">Part number from the part counter, 0 when absent (1 for a yEnc post without a counter).</param>
/// <param name="TotalParts">Total parts from the part counter, 0 when absent (1 for a yEnc post without a counter).</param>
/// <param name="FileName">Best-effort file name (quoted name preferred, else a token with a known extension), or null.</param>
/// <param name="FileIndex">File position in the set from a FILE counter like [01/15], (01/15) or "01 of 15" (normally
/// preceding the file name), 0 when absent. Only reported for binaries.</param>
/// <param name="FileCount">Files in the set from the file counter, 0 when absent. Only reported for binaries.</param>
/// <param name="SetKey">Key shared by all files of the same post set, or null when no set structure is detectable (no file
/// counter, or not a binary): the subject up to the part counter (a per-file tail such as a size is dropped) with the file
/// name replaced by "*" and the file counter by "[*/y]"; a file counter after the part counter is appended as " [*/y]".
/// E.g. 'Title [*/15] - "*" yEnc' or '"*" yEnc [*/3]'.</param>
/// <param name="IsYEnc">The subject contains the word "yEnc" (case-insensitive, outside the quoted file name).</param>
public readonly record struct SubjectInfo(
    string Key,
    int Part,
    int TotalParts,
    string? FileName,
    int FileIndex,
    int FileCount,
    string? SetKey,
    bool IsYEnc)
{
    /// <summary>True when this looks like a part of a binary post (part counter present, or yEnc marker).</summary>
    public bool LooksBinary => TotalParts > 0 || IsYEnc;

    /// <summary>
    /// The binary rule used by <see cref="BinaryCollector"/>: a part counter (or a yEnc single part) AND
    /// (a yEnc marker OR a file name). "Re: question about (1/2) things" looks binary but is not.
    /// </summary>
    public bool IsBinary => TotalParts > 0 && (IsYEnc || FileName is not null);
}

/// <summary>
/// Parses binary subject conventions, e.g.
///   'Some Title [01/15] - "file.part01.rar" yEnc (1/137)'
///   '"file.part01.rar" yEnc (001/137)'
///   'file.rar (1/10)'
///   '[123]-[FULL]-[#a.b.x@ExampleNet]-[ file.mkv ]-[01/50] - "file.mkv" yEnc (1/80)'
///   'Re: question about (1/2) things'   (text — must not be mistaken for a binary when no file name/yEnc)
/// The PART counter is the LAST "(x/y)" in the subject (yEnc convention); if absent, the last "[x/y]" after the file name.
/// Counters may be zero-padded. Must be fast (source-generated regexes or hand-written scanning): called for every header.
/// </summary>
/// <remarks>
/// Rules (hand-written scanner, no allocations except the returned strings):
/// <list type="bullet">
/// <item>Counters are "(x/y)", "[x/y]", "(x of y)", "[x of y]" and a bare "x of y" (up to 3 blanks around the separator,
/// zero padding allowed). A counter needs 1 &lt;= y and x &lt;= y; anything else (dates like "(2024/12)") is ignored.
/// Counters inside the quoted file name are ignored.</item>
/// <item>Quotes are paired from the end: with an odd number of '"' the first one is treated as a literal.</item>
/// <item>File name: the last non-empty quoted string before the part counter (after it when there is none before),
/// else the last token with a known extension. Replies ("Re: ...") without a yEnc marker never get a file name.</item>
/// <item>"yEnc" without a counter is a single-part binary (Part 1, TotalParts 1).</item>
/// <item>A part counter of 0 ("(00/12)") is reported as Part 0; <see cref="BinaryCollector"/> decides what to do with it.</item>
/// </list>
/// </remarks>
public static class SubjectParser
{
    private const int MaxCounterDigits = 10;
    private const int MaxCounterValue = 999_999_999;
    private const int MaxCounterBlanks = 3;
    private const int StackBufferChars = 512;

    public static SubjectInfo Parse(string subject)
    {
        subject ??= string.Empty;
        var scan = Scan(subject);
        string? fileName = scan.HasName ? subject.Substring(scan.NameStart, scan.NameEnd - scan.NameStart) : null;
        if (!scan.IsBinary)
            return new SubjectInfo(subject, scan.Part, scan.TotalParts, fileName, 0, 0, null, scan.IsYEnc);

        string key = scan.PartStart >= 0 ? BuildKey(subject, in scan) : subject;
        var fileCounter = FindFileCounter(subject, in scan);
        string? setKey = fileCounter.IsValid ? BuildSetKey(subject, in scan, in fileCounter) : null;
        return new SubjectInfo(key, scan.Part, scan.TotalParts, fileName, fileCounter.X, fileCounter.Y, setKey, scan.IsYEnc);
    }

    // ---- Internal API used by BinaryCollector / NzbMapper --------------------------------------------------

    /// <summary>Locates counters, the file name and the yEnc marker without allocating.</summary>
    internal static SubjectScan Scan(ReadOnlySpan<char> s)
    {
        var r = new SubjectScan { PartStart = -1, NameStart = -1 };
        int skipQuote = FindUnpairedQuote(s);

        var scanner = new CounterScanner(s, skipQuote);
        Counter lastParen = default, lastAny = default;
        while (scanner.Next(out var c))
        {
            lastAny = c;
            if (c.Kind == CounterKind.Paren && c.Slash) lastParen = c;
        }
        r.IsYEnc = scanner.SawYEnc;

        if (lastParen.IsValid)
        {
            r.PartStart = lastParen.Start;
            r.PartEnd = lastParen.End;
            r.Part = lastParen.X;
            r.TotalParts = lastParen.Y;
        }

        if (r.IsYEnc || !IsReply(s))
        {
            if (r.PartStart >= 0)
            {
                if (!FindName(s, 0, r.PartStart, skipQuote, ref r))
                    FindName(s, r.PartEnd, s.Length, skipQuote, ref r);
            }
            else
            {
                FindName(s, 0, s.Length, skipQuote, ref r);
            }
        }

        // "file.rar [1/10]": a square-bracket part counter only when there is no "(x/y)", it is the last counter
        // and it follows the file name.
        if (r.PartStart < 0 && lastAny.Kind == CounterKind.Bracket && lastAny.Slash
            && r.NameStart >= 0 && lastAny.Start >= r.NameOuterEnd)
        {
            r.PartStart = lastAny.Start;
            r.PartEnd = lastAny.End;
            r.Part = lastAny.X;
            r.TotalParts = lastAny.Y;
        }

        if (r.PartStart < 0 && r.IsYEnc)
        {
            r.Part = 1;
            r.TotalParts = 1;
        }
        return r;
    }

    /// <summary>Length of <see cref="SubjectInfo.Key"/> for a binary subject.</summary>
    internal static int GetKeyLength(int subjectLength, in SubjectScan scan) =>
        scan.PartStart < 0 ? subjectLength : scan.PartStart + 4 + CountDigits(scan.TotalParts) + (subjectLength - scan.PartEnd);

    /// <summary>Writes <see cref="SubjectInfo.Key"/> of a binary subject; <paramref name="dest"/> has <see cref="GetKeyLength"/> chars.</summary>
    internal static void WriteKey(Span<char> dest, ReadOnlySpan<char> subject, in SubjectScan scan)
    {
        if (scan.PartStart < 0)
        {
            subject.CopyTo(dest);
            return;
        }
        subject[..scan.PartStart].CopyTo(dest);
        int p = scan.PartStart;
        dest[p++] = '(';
        dest[p++] = '*';
        dest[p++] = '/';
        scan.TotalParts.TryFormat(dest[p..], out int written, default, CultureInfo.InvariantCulture);
        p += written;
        dest[p++] = ')';
        subject[scan.PartEnd..].CopyTo(dest[p..]);
    }

    /// <summary>File name, file counter and set key of a binary subject (what a new collector item needs).</summary>
    internal static void GetDetails(string subject, in SubjectScan scan, out string? fileName, out int fileIndex,
        out int fileCount, out string? setKey)
    {
        fileName = scan.HasName ? subject.Substring(scan.NameStart, scan.NameEnd - scan.NameStart) : null;
        var fileCounter = FindFileCounter(subject, in scan);
        fileIndex = fileCounter.X;
        fileCount = fileCounter.Y;
        setKey = fileCounter.IsValid ? BuildSetKey(subject, in scan, in fileCounter) : null;
    }

    /// <summary>
    /// A readable title: the subject without part counter (and anything after it), file counter, file name and yEnc
    /// marker, with leftover separators and empty brackets removed. Empty when nothing is left (obfuscated posts).
    /// Used for set names and job names; not performance critical.
    /// </summary>
    internal static string GetTitle(string? subject)
    {
        if (string.IsNullOrWhiteSpace(subject)) return "";
        ReadOnlySpan<char> s = subject;
        var scan = Scan(s);
        var fileCounter = FindFileCounter(s, in scan);
        int end = scan.PartStart >= 0 ? scan.PartStart : s.Length;

        var sb = new System.Text.StringBuilder(end);
        int pos = 0;
        Span<(int Start, int End)> cuts = stackalloc (int, int)[2];
        int n = 0;
        if (scan.HasName && scan.NameOuterStart < end) cuts[n++] = (scan.NameOuterStart, Math.Min(scan.NameOuterEnd, end));
        if (fileCounter.IsValid && fileCounter.Start < end) cuts[n++] = (fileCounter.Start, Math.Min(fileCounter.End, end));
        if (n == 2 && cuts[1].Start < cuts[0].Start) (cuts[0], cuts[1]) = (cuts[1], cuts[0]);
        for (int i = 0; i < n; i++)
        {
            if (cuts[i].Start < pos) continue;
            AppendWithoutCounterWord(sb, s[pos..cuts[i].Start], cutIsCounter: fileCounter.IsValid && cuts[i].Start == fileCounter.Start);
            sb.Append(' ');
            pos = cuts[i].End;
        }
        if (pos < end) sb.Append(s[pos..end]);
        return CleanTitle(sb.ToString());
    }

    /// <summary>
    /// "My.Release.part01.rar" → "My.Release", "x.vol00+01.par2" → "x", "a.7z.001" → "a", "movie.mkv" → "movie".
    /// Names without a known extension are returned trimmed.
    /// </summary>
    internal static string StripExtensions(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return "";
        ReadOnlySpan<char> s = fileName.AsSpan().Trim();
        int dot = s.LastIndexOf('.');
        if (dot <= 0 || ClassifyExtension(s[(dot + 1)..]) == ExtensionKind.None) return s.ToString();
        s = s[..dot];
        for (int k = 0; k < 3; k++)
        {
            dot = s.LastIndexOf('.');
            if (dot <= 0) break;
            var ext = s[(dot + 1)..];
            if (!IsVolumeMarker(ext) && !IsContainerExtension(ext)) break;
            s = s[..dot];
        }
        return s.TrimEnd(" .-_").ToString();
    }

    /// <summary>True when <paramref name="name"/> ends with an extension from the known list (rar, r00, 001, par2, mkv, ...).</summary>
    internal static bool HasKnownExtension(ReadOnlySpan<char> name)
    {
        int dot = name.LastIndexOf('.');
        if (dot <= 0 || dot >= name.Length - 1) return false;
        var stem = name[..dot];
        var kind = ClassifyExtension(name[(dot + 1)..]);
        if (kind == ExtensionKind.None) return false;
        if (kind == ExtensionKind.Numeric) return stem.IndexOfAnyInRange('A', 'Z') >= 0 || stem.IndexOfAnyInRange('a', 'z') >= 0 || ContainsNonAsciiLetter(stem);
        foreach (char c in stem)
        {
            if (char.IsLetterOrDigit(c)) return true;
        }
        return false;
    }

    // ---- Scanning ------------------------------------------------------------------------------------------

    /// <summary>Index of the quote that is treated as a literal (the first one when the count is odd), or -1.</summary>
    private static int FindUnpairedQuote(ReadOnlySpan<char> s) => (s.Count('"') & 1) != 0 ? s.IndexOf('"') : -1;

    private static bool IsReply(ReadOnlySpan<char> s)
    {
        s = s.TrimStart();
        return s.Length >= 3 && (s[0] | 0x20) == 'r' && (s[1] | 0x20) == 'e' && s[2] == ':';
    }

    private static bool FindName(ReadOnlySpan<char> s, int start, int end, int skipQuote, ref SubjectScan r)
    {
        // 1) Quoted name: the last non-empty quoted string inside [start, end).
        int bestOpen = -1, bestClose = -1, bestA = 0, bestB = 0;
        int pos = 0;
        while (pos < s.Length)
        {
            int open = s[pos..].IndexOf('"');
            if (open < 0) break;
            open += pos;
            if (open == skipQuote)
            {
                pos = open + 1;
                continue;
            }
            if (open >= end) break;
            int close = s[(open + 1)..].IndexOf('"');
            if (close < 0) break;
            close += open + 1;
            if (open >= start && close < end)
            {
                int a = open + 1, b = close;
                while (a < b && char.IsWhiteSpace(s[a])) a++;
                while (b > a && char.IsWhiteSpace(s[b - 1])) b--;
                if (b > a)
                {
                    bestOpen = open;
                    bestClose = close;
                    bestA = a;
                    bestB = b;
                }
            }
            pos = close + 1;
        }
        if (bestOpen >= 0)
        {
            r.NameStart = bestA;
            r.NameEnd = bestB;
            r.NameOuterStart = bestOpen;
            r.NameOuterEnd = bestClose + 1;
            return true;
        }

        // 2) The last token with a known extension.
        int tokA = -1, tokB = -1;
        int i = start;
        while (i < end)
        {
            while (i < end && IsTokenDelimiter(s[i])) i++;
            int a = i;
            while (i < end && !IsTokenDelimiter(s[i])) i++;
            int b = i;
            while (a < b && IsTokenLeadJunk(s[a])) a++;
            while (b > a && IsTokenTrailJunk(s[b - 1])) b--;
            if (b - a >= 3 && HasKnownExtension(s[a..b]))
            {
                tokA = a;
                tokB = b;
            }
        }
        if (tokA < 0) return false;
        r.NameStart = r.NameOuterStart = tokA;
        r.NameEnd = r.NameOuterEnd = tokB;
        return true;
    }

    private static Counter FindFileCounter(ReadOnlySpan<char> s, in SubjectScan scan)
    {
        var scanner = new CounterScanner(s, FindUnpairedQuote(s));
        Counter before = default, after = default;
        bool hasName = scan.HasName;
        while (scanner.Next(out var c))
        {
            if (c.Start == scan.PartStart) continue;
            if (hasName)
            {
                if (c.End <= scan.NameOuterStart) before = c;
                else if (c.Start >= scan.NameOuterEnd && !after.IsValid) after = c;
            }
            else if (scan.PartStart < 0 || c.End <= scan.PartStart)
            {
                before = c;
            }
            else if (!after.IsValid)
            {
                after = c;
            }
        }
        return before.IsValid ? before : after;
    }

    private static string BuildKey(string subject, in SubjectScan scan) =>
        string.Create(GetKeyLength(subject.Length, in scan), (subject, scan.PartStart, scan.PartEnd, scan.TotalParts),
            static (span, st) =>
            {
                var sc = new SubjectScan { PartStart = st.PartStart, PartEnd = st.PartEnd, TotalParts = st.TotalParts };
                WriteKey(span, st.subject, in sc);
            });

    /// <summary>
    /// Subject up to the part counter (the tail after it — often a per-file size — is dropped), the file name replaced
    /// by "*" and the file counter by "[*/y]", trailing blanks trimmed. A file counter that follows the part counter
    /// ('"x.pdf" yEnc (1/2) [01/03]') is appended as " [*/y]", so sets of different sizes never share a key.
    /// </summary>
    private static string BuildSetKey(string subject, in SubjectScan scan, in Counter fileCounter)
    {
        ReadOnlySpan<char> s = subject;
        int end = scan.PartStart >= 0 ? scan.PartStart : s.Length;
        // In-place placeholders are never longer than what they replace; the appended " [*/y]" needs at most 15 chars.
        int maxLength = end + 32;

        char[]? rented = null;
        Span<char> buffer = maxLength <= StackBufferChars
            ? stackalloc char[StackBufferChars]
            : (rented = ArrayPool<char>.Shared.Rent(maxLength));
        try
        {
            // At most two replacements, applied in position order.
            int r1s = -1, r1e = 0, r2s = -1, r2e = 0;
            bool r1IsCounter = false;
            if (fileCounter.Start < end)
            {
                r1s = fileCounter.Start;
                r1e = fileCounter.End;
                r1IsCounter = true;
            }
            if (scan.HasName && scan.NameEnd <= end)
            {
                if (r1s < 0 || scan.NameStart < r1s)
                {
                    (r2s, r2e) = (r1s, r1e);
                    r1s = scan.NameStart;
                    r1e = scan.NameEnd;
                    r1IsCounter = false;
                }
                else
                {
                    r2s = scan.NameStart;
                    r2e = scan.NameEnd;
                }
            }

            int w = 0, pos = 0;
            if (r1s >= 0)
            {
                s[pos..r1s].CopyTo(buffer[w..]);
                w += r1s - pos;
                w += WritePlaceholder(buffer[w..], r1IsCounter, fileCounter.Y);
                pos = r1e;
            }
            if (r2s >= 0 && r2s >= pos)
            {
                s[pos..r2s].CopyTo(buffer[w..]);
                w += r2s - pos;
                w += WritePlaceholder(buffer[w..], !r1IsCounter, fileCounter.Y);
                pos = r2e;
            }
            if (pos < end)
            {
                s[pos..end].CopyTo(buffer[w..]);
                w += end - pos;
            }
            w = buffer[..w].TrimEnd().Length;
            if (fileCounter.Start >= end)
            {
                if (w > 0) buffer[w++] = ' ';
                w += WritePlaceholder(buffer[w..], counter: true, fileCounter.Y);
            }
            return new string(buffer[..w]);
        }
        finally
        {
            if (rented is not null) ArrayPool<char>.Shared.Return(rented);
        }
    }

    private static int WritePlaceholder(Span<char> dest, bool counter, int count)
    {
        if (!counter)
        {
            dest[0] = '*';
            return 1;
        }
        dest[0] = '[';
        dest[1] = '*';
        dest[2] = '/';
        count.TryFormat(dest[3..], out int written, default, CultureInfo.InvariantCulture);
        dest[3 + written] = ']';
        return 4 + written;
    }

    private static int CountDigits(int value)
    {
        int digits = 1;
        while (value >= 10)
        {
            value /= 10;
            digits++;
        }
        return digits;
    }

    // ---- Counters ------------------------------------------------------------------------------------------

    private enum CounterKind : byte
    {
        None,
        Paren,
        Bracket,
        /// <summary>A bare "x of y".</summary>
        Of,
    }

    private readonly record struct Counter(int Start, int End, int X, int Y, CounterKind Kind, bool Slash)
    {
        public bool IsValid => Kind != CounterKind.None;
    }

    /// <summary>Yields counters outside quoted strings, left to right, and notices the yEnc marker on the way.</summary>
    private ref struct CounterScanner
    {
        private readonly ReadOnlySpan<char> _s;
        private readonly int _skipQuote;
        private int _pos;
        private bool _inQuote;

        public bool SawYEnc;

        public CounterScanner(ReadOnlySpan<char> s, int skipQuote)
        {
            _s = s;
            _skipQuote = skipQuote;
        }

        public bool Next(out Counter counter)
        {
            var s = _s;
            for (int i = _pos; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '"')
                {
                    if (i != _skipQuote) _inQuote = !_inQuote;
                    continue;
                }
                if (_inQuote) continue;
                if (c == '(' || c == '[')
                {
                    if (TryParseBracketed(s, i, out counter))
                    {
                        _pos = counter.End;
                        return true;
                    }
                }
                else if (char.IsAsciiDigit(c))
                {
                    if ((i == 0 || !char.IsLetterOrDigit(s[i - 1])) && TryParseBareOf(s, i, out counter))
                    {
                        _pos = counter.End;
                        return true;
                    }
                }
                else if ((c | 0x20) == 'y' && !SawYEnc && IsYEncAt(s, i))
                {
                    SawYEnc = true;
                    i += 3;
                }
            }
            _pos = s.Length;
            counter = default;
            return false;
        }
    }

    private static bool TryParseBracketed(ReadOnlySpan<char> s, int start, out Counter counter)
    {
        counter = default;
        char close = s[start] == '(' ? ')' : ']';
        int p = SkipBlanks(s, start + 1);
        if (!TryParseNumber(s, ref p, out int x)) return false;
        int afterX = p;
        p = SkipBlanks(s, p);
        bool slash;
        if (p < s.Length && s[p] == '/')
        {
            slash = true;
            p++;
        }
        else if (p > afterX && IsOfAt(s, p) && p + 2 < s.Length && IsBlank(s[p + 2]))
        {
            slash = false;
            p += 2;
        }
        else
        {
            return false;
        }
        p = SkipBlanks(s, p);
        if (!TryParseNumber(s, ref p, out int y)) return false;
        p = SkipBlanks(s, p);
        if (p >= s.Length || s[p] != close || y < 1 || x > y) return false;
        counter = new Counter(start, p + 1, x, y, close == ')' ? CounterKind.Paren : CounterKind.Bracket, slash);
        return true;
    }

    private static bool TryParseBareOf(ReadOnlySpan<char> s, int start, out Counter counter)
    {
        counter = default;
        int p = start;
        if (!TryParseNumber(s, ref p, out int x)) return false;
        int q = SkipBlanks(s, p);
        if (q == p || !IsOfAt(s, q)) return false;
        p = q + 2;
        q = SkipBlanks(s, p);
        if (q == p) return false;
        p = q;
        if (!TryParseNumber(s, ref p, out int y)) return false;
        if (p < s.Length && char.IsLetterOrDigit(s[p])) return false;
        if (y < 1 || x > y) return false;
        counter = new Counter(start, p, x, y, CounterKind.Of, false);
        return true;
    }

    private static bool TryParseNumber(ReadOnlySpan<char> s, ref int p, out int value)
    {
        value = 0;
        int start = p;
        long v = 0;
        while (p < s.Length && char.IsAsciiDigit(s[p]))
        {
            if (p - start >= MaxCounterDigits) return false;
            v = (v * 10) + (s[p] - '0');
            p++;
        }
        if (p == start || v > MaxCounterValue) return false;
        value = (int)v;
        return true;
    }

    private static int SkipBlanks(ReadOnlySpan<char> s, int p)
    {
        int limit = Math.Min(s.Length, p + MaxCounterBlanks);
        while (p < limit && IsBlank(s[p])) p++;
        return p;
    }

    private static bool IsBlank(char c) => c == ' ' || c == '\t';

    private static bool IsOfAt(ReadOnlySpan<char> s, int p) =>
        p + 1 < s.Length && (s[p] | 0x20) == 'o' && (s[p + 1] | 0x20) == 'f';

    private static bool IsYEncAt(ReadOnlySpan<char> s, int i) =>
        i + 4 <= s.Length
        && (s[i + 1] | 0x20) == 'e' && (s[i + 2] | 0x20) == 'n' && (s[i + 3] | 0x20) == 'c'
        && (i == 0 || !char.IsLetterOrDigit(s[i - 1]))
        && (i + 4 == s.Length || !char.IsLetterOrDigit(s[i + 4]));

    // ---- Tokens and extensions -----------------------------------------------------------------------------

    private static bool IsTokenDelimiter(char c) => c switch
    {
        '"' or '[' or ']' or '(' or ')' or '{' or '}' or '<' or '>' or '|' or ',' or ';' or ':' or '*' or '?'
            or '/' or '\\' or '“' or '”' or '«' or '»' => true,
        _ => c < ' ' || char.IsWhiteSpace(c),
    };

    private static bool IsTokenLeadJunk(char c) => c is '\'' or '`' or '-' or '~' or '‘' or '’';

    private static bool IsTokenTrailJunk(char c) => c is '.' or '\'' or '`' or '-' or '!' or '~' or '‘' or '’';

    private static bool ContainsNonAsciiLetter(ReadOnlySpan<char> s)
    {
        foreach (char c in s)
        {
            if (c > 127 && char.IsLetter(c)) return true;
        }
        return false;
    }

    private enum ExtensionKind : byte
    {
        None,
        Known,
        /// <summary>Split-file numbering ".001"; the stem must contain a letter ("2.001" is a number, not a file).</summary>
        Numeric,
    }

    private static ExtensionKind ClassifyExtension(ReadOnlySpan<char> ext)
    {
        if (ext.Length is < 1 or > 5) return ExtensionKind.None;
        Span<char> e = stackalloc char[5];
        for (int i = 0; i < ext.Length; i++)
        {
            char c = ext[i];
            if (c > 127) return ExtensionKind.None;
            e[i] = char.ToLowerInvariant(c);
        }
        e = e[..ext.Length];

        if (e.Length == 3 && char.IsAsciiDigit(e[1]) && char.IsAsciiDigit(e[2]))
        {
            if (char.IsAsciiDigit(e[0])) return ExtensionKind.Numeric;            // 000-999
            if (e[0] is 'r' or 's' or 'z') return ExtensionKind.Known;             // r00, s00 (old rar), z01 (split zip)
        }

        return e switch
        {
            // archives
            "rar" or "zip" or "7z" or "tar" or "gz" or "tgz" or "bz2" or "tbz" or "tbz2" or "xz" or "txz" or "lz"
                or "lzma" or "zst" or "zipx" or "cab" or "arj" or "lzh" or "ace" => ExtensionKind.Known,
            // recovery / info
            "par2" or "par" or "nfo" or "sfv" or "nzb" or "md5" or "sha1" or "srr" or "srs" => ExtensionKind.Known,
            // video
            "mkv" or "mp4" or "m4v" or "avi" or "mpg" or "mpeg" or "mov" or "wmv" or "ts" or "m2ts" or "mts"
                or "webm" or "flv" or "vob" or "ogm" or "divx" or "3gp" or "asf" or "rmvb" => ExtensionKind.Known,
            // audio
            "mp3" or "flac" or "ogg" or "oga" or "opus" or "m4a" or "m4b" or "aac" or "wav" or "wma" or "ape"
                or "ac3" or "dts" or "mka" or "aiff" or "mid" or "midi" => ExtensionKind.Known,
            // disc images
            "iso" or "img" or "bin" or "cue" or "nrg" or "mdf" or "mds" or "ccd" or "dmg" => ExtensionKind.Known,
            // pictures
            "jpg" or "jpeg" or "png" or "gif" or "bmp" or "tif" or "tiff" or "webp" or "heic" or "psd" => ExtensionKind.Known,
            // documents
            "pdf" or "epub" or "mobi" or "azw" or "azw3" or "cbr" or "cbz" or "cb7" or "djvu" or "txt" or "doc"
                or "docx" or "rtf" or "xls" or "xlsx" or "chm" or "lit" => ExtensionKind.Known,
            // programs
            "exe" or "msi" or "apk" or "deb" or "rpm" or "jar" => ExtensionKind.Known,
            // subtitles
            "srt" or "sub" or "idx" or "ass" or "ssa" or "vtt" => ExtensionKind.Known,
            _ => ExtensionKind.None,
        };
    }

    private static bool IsContainerExtension(ReadOnlySpan<char> ext) =>
        ext.Equals("rar", StringComparison.OrdinalIgnoreCase) || ext.Equals("7z", StringComparison.OrdinalIgnoreCase)
        || ext.Equals("zip", StringComparison.OrdinalIgnoreCase) || ext.Equals("tar", StringComparison.OrdinalIgnoreCase)
        || ext.Equals("iso", StringComparison.OrdinalIgnoreCase) || ext.Equals("img", StringComparison.OrdinalIgnoreCase)
        || ext.Equals("bin", StringComparison.OrdinalIgnoreCase);

    /// <summary>"part01", "vol00+01", "vol7-12", "vol03".</summary>
    private static bool IsVolumeMarker(ReadOnlySpan<char> ext)
    {
        ReadOnlySpan<char> rest;
        if (ext.StartsWith("part", StringComparison.OrdinalIgnoreCase)) rest = ext[4..];
        else if (ext.StartsWith("vol", StringComparison.OrdinalIgnoreCase)) rest = ext[3..];
        else return false;
        if (rest.Length == 0 || !char.IsAsciiDigit(rest[0])) return false;
        foreach (char c in rest)
        {
            if (!char.IsAsciiDigit(c) && c != '+' && c != '-') return false;
        }
        return true;
    }

    // ---- Titles --------------------------------------------------------------------------------------------

    /// <summary>Appends text, dropping a dangling "File"/"Files" word right before a removed "File 01 of 15" counter.</summary>
    private static void AppendWithoutCounterWord(System.Text.StringBuilder sb, ReadOnlySpan<char> text, bool cutIsCounter)
    {
        if (cutIsCounter)
        {
            var trimmed = text.TrimEnd();
            foreach (var word in (ReadOnlySpan<string>)["files", "file"])
            {
                if (trimmed.EndsWith(word, StringComparison.OrdinalIgnoreCase)
                    && (trimmed.Length == word.Length || !char.IsLetterOrDigit(trimmed[trimmed.Length - word.Length - 1])))
                {
                    text = trimmed[..^word.Length];
                    break;
                }
            }
        }
        sb.Append(text);
    }

    private static string CleanTitle(string text)
    {
        // Drop yEnc markers.
        var sb = new System.Text.StringBuilder(text.Length);
        ReadOnlySpan<char> s = text;
        for (int i = 0; i < s.Length; i++)
        {
            if ((s[i] | 0x20) == 'y' && IsYEncAt(s, i))
            {
                sb.Append(' ');
                i += 3;
                continue;
            }
            sb.Append(s[i] < ' ' ? ' ' : s[i]);
        }

        // Remove empty bracket pairs left behind ("[]", "( )"), repeatedly ("[ () ]").
        string t = sb.ToString();
        for (int round = 0; round < 4; round++)
        {
            string before = t;
            t = RemoveEmptyBrackets(t);
            if (ReferenceEquals(before, t) || before == t) break;
        }

        // Collapse blanks and runs of separator-only words; trim separators at both ends.
        var words = t.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var outWords = new List<string>(words.Length);
        bool lastWasSeparator = true;
        foreach (var w in words)
        {
            bool sep = IsSeparatorWord(w);
            if (sep && lastWasSeparator) continue;
            outWords.Add(w);
            lastWasSeparator = sep;
        }
        while (outWords.Count > 0 && IsSeparatorWord(outWords[^1])) outWords.RemoveAt(outWords.Count - 1);
        return string.Join(' ', outWords).Trim(TitleTrimChars);
    }

    private static readonly char[] TitleTrimChars = [' ', '-', '_', '|', '~', ':', ';', ',', '.', '+', '='];

    private static bool IsSeparatorWord(string w)
    {
        foreach (char c in w)
        {
            if (Array.IndexOf(TitleTrimChars, c) < 0) return false;
        }
        return true;
    }

    private static string RemoveEmptyBrackets(string t)
    {
        System.Text.StringBuilder? sb = null;
        int copied = 0;
        for (int i = 0; i < t.Length; i++)
        {
            char open = t[i];
            char close = open switch { '[' => ']', '(' => ')', '{' => '}', _ => '\0' };
            if (close == '\0') continue;
            int j = i + 1;
            while (j < t.Length && (t[j] == ' ' || t[j] == '\t')) j++;
            if (j < t.Length && t[j] == close)
            {
                sb ??= new System.Text.StringBuilder(t.Length);
                sb.Append(t, copied, i - copied).Append(' ');
                copied = j + 1;
                i = j;
            }
        }
        if (sb is null) return t;
        sb.Append(t, copied, t.Length - copied);
        return sb.ToString();
    }
}

/// <summary>Positions found by <see cref="SubjectParser.Scan"/> (all indexes into the subject).</summary>
internal struct SubjectScan
{
    /// <summary>Part counter span, -1 when there is none.</summary>
    public int PartStart;
    public int PartEnd;
    public int Part;
    public int TotalParts;
    public bool IsYEnc;

    /// <summary>File name span (without quotes), -1 when there is none.</summary>
    public int NameStart;
    public int NameEnd;

    /// <summary>File name span including its quotes.</summary>
    public int NameOuterStart;
    public int NameOuterEnd;

    public readonly bool HasName => NameStart >= 0;

    public readonly bool IsBinary => TotalParts > 0 && (IsYEnc || NameStart >= 0);
}
