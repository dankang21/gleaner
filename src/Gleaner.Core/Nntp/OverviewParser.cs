using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Unicode;
using Gleaner.Core.Model;

namespace Gleaner.Core.Nntp;

/// <summary>
/// Parses overview (XOVER/OVER) lines: TAB-separated
/// "number, Subject, From, Date, Message-ID, References, :bytes, :lines[, extra fields...]".
/// Raw header bytes are decoded as UTF-8 when valid, otherwise with <see cref="FallbackEncoding"/>.
/// RFC 2047 encoded-words are NOT decoded here (the services layer does that).
/// Message-ID angle brackets are stripped. Unparseable dates give DateTime.MinValue (never throw).
/// Missing trailing fields and empty fields are tolerated; bytes/lines that are empty or not numeric give 0 and
/// values beyond int.MaxValue are clamped. C0 control characters in text fields are replaced by spaces.
/// Overview lines may be up to <see cref="NntpClient.MaxDataLineLength"/> long, so fields are bounded here, before
/// anything keeps them: Subject and From are cut to <see cref="MaxFieldChars"/> characters (never between the two
/// halves of a surrogate pair), and a Message-ID longer than <see cref="MaxMessageIdLength"/> octets is read as missing
/// (""), as it could never be requested.
/// </summary>
public static class OverviewParser
{
    private const int MaxDateChars = 256;

    /// <summary>
    /// Longest Subject or From kept, in characters: the same 16 KiB the header cache stores, so a hostile overview line
    /// cannot make every later stage (binary grouping, filters, the article list) hold megabytes per article.
    /// </summary>
    internal const int MaxFieldChars = 16 * 1024;

    /// <summary>
    /// Longest message-id, in octets without the angle brackets (RFC 3977 3.6 / RFC 5536 3.1.3: 250 with them).
    /// <see cref="NntpClient.TryFormatMessageId"/> refuses longer ones, so they are never sent to a server.
    /// </summary>
    internal const int MaxMessageIdLength = 248;

    /// <summary>
    /// Encoding for raw 8-bit header bytes that are not valid UTF-8. Default Windows-1252 (Latin-1 superset: also maps
    /// 0x80-0x9F to printable characters such as € and curly quotes); ISO-8859-1 when code page 1252 is unavailable.
    /// </summary>
    public static Encoding FallbackEncoding
    {
        get => Volatile.Read(ref s_fallbackEncoding);
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            Volatile.Write(ref s_fallbackEncoding, value);
        }
    }

    private static Encoding s_fallbackEncoding = CodePagesEncodingProvider.Instance.GetEncoding(1252) ?? Encoding.Latin1;

    /// <summary>Parses one overview line (without CRLF). Returns false for malformed lines (e.g. non-numeric number).</summary>
    public static bool TryParse(ReadOnlySpan<byte> line, [MaybeNullWhen(false)] out ArticleHeader header)
    {
        header = null;
        var fields = new FieldReader(line);
        if (!TryParseArticleNumber(Trim(fields.Next()), out long number)) return false;

        var subject = fields.Next();
        var from = fields.Next();
        var date = fields.Next();
        var messageId = fields.Next();
        fields.Next(); // References
        var bytes = fields.Next();
        var lines = fields.Next();

        header = new ArticleHeader
        {
            Number = number,
            Subject = DecodeText(subject, MaxFieldChars),
            From = DecodeText(from, MaxFieldChars),
            DateUtc = ParseDate(date),
            MessageId = DecodeMessageId(messageId),
            Bytes = ParseCount(bytes),
            Lines = ParseCount(lines),
        };
        return true;
    }

    /// <summary>Decodes raw header bytes: UTF-8 when valid, else <see cref="FallbackEncoding"/>; trimmed, controls → space.</summary>
    internal static string DecodeText(ReadOnlySpan<byte> raw)
    {
        raw = Trim(raw);
        if (raw.IsEmpty) return "";
        string text = Utf8.IsValid(raw) ? Encoding.UTF8.GetString(raw) : FallbackEncoding.GetString(raw);
        // Checked on the decoded text so that any configured fallback encoding is covered.
        return text.AsSpan().IndexOfAnyInRange((char)0, (char)0x1F) >= 0 ? ReplaceControls(text) : text;
    }

    /// <summary>
    /// <see cref="DecodeText(ReadOnlySpan{byte})"/>, keeping at most <paramref name="maxChars"/> characters (a surrogate
    /// pair is never split). Only about the first 4 × <paramref name="maxChars"/> bytes are decoded (a character takes
    /// at most 4 bytes in UTF-8 and in the usual fallback code pages), cut before a UTF-8 sequence starts so that valid
    /// UTF-8 stays valid and is not decoded with the fallback encoding.
    /// </summary>
    internal static string DecodeText(ReadOnlySpan<byte> raw, int maxChars)
    {
        raw = Trim(raw);
        int maxBytes = 4 * maxChars;
        if (raw.Length > maxBytes)
        {
            int cut = maxBytes;
            for (int back = 0; back < 3 && cut > 0 && (raw[cut] & 0xC0) == 0x80; back++) cut--;
            raw = raw[..cut];
        }
        return Truncate(DecodeText(raw), maxChars);
    }

    /// <summary>Cuts <paramref name="text"/> to <paramref name="maxChars"/>, never between the halves of a surrogate pair.</summary>
    internal static string Truncate(string text, int maxChars)
    {
        if (text.Length <= maxChars) return text;
        int cut = maxChars;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1])) cut--;
        return text[..cut];
    }

    internal static ReadOnlySpan<byte> Trim(ReadOnlySpan<byte> raw) => raw[Ascii.Trim(raw)];

    private static string DecodeMessageId(ReadOnlySpan<byte> raw)
    {
        raw = Trim(raw);
        if (raw.Length > 0 && raw[0] == (byte)'<') raw = raw[1..];
        if (raw.Length > 0 && raw[^1] == (byte)'>') raw = raw[..^1];
        return raw.Length > MaxMessageIdLength ? "" : DecodeText(raw);
    }

    private static bool TryParseArticleNumber(ReadOnlySpan<byte> raw, out long value)
    {
        value = 0;
        if (raw.IsEmpty) return false;
        foreach (byte b in raw)
        {
            uint digit = (uint)(b - '0');
            if (digit > 9) return false;
            if (value > (long.MaxValue - digit) / 10) return false;
            value = value * 10 + digit;
        }
        return true;
    }

    private static int ParseCount(ReadOnlySpan<byte> raw)
    {
        // Some servers include the header name ("Bytes: 1234"); take what follows the colon.
        int colon = raw.IndexOf((byte)':');
        if (colon >= 0) raw = raw[(colon + 1)..];
        raw = Trim(raw);
        long value = 0;
        foreach (byte b in raw)
        {
            uint digit = (uint)(b - '0');
            if (digit > 9) break;
            value = value * 10 + digit;
            if (value > int.MaxValue) return int.MaxValue;
        }
        return (int)value;
    }

    private static DateTime ParseDate(ReadOnlySpan<byte> raw)
    {
        raw = Trim(raw);
        if (raw.IsEmpty) return DateTime.MinValue;
        if (raw.Length > MaxDateChars) raw = raw[..MaxDateChars];
        Span<char> chars = stackalloc char[raw.Length];
        Encoding.Latin1.GetChars(raw, chars);
        return NntpDate.TryParse(chars, out var utc) ? utc : DateTime.MinValue;
    }

    private static string ReplaceControls(string text) =>
        string.Create(text.Length, text, static (dst, src) =>
        {
            for (int i = 0; i < src.Length; i++)
            {
                char c = src[i];
                dst[i] = c < ' ' ? ' ' : c;
            }
        });

    private ref struct FieldReader
    {
        private ReadOnlySpan<byte> _rest;
        private bool _done;

        public FieldReader(ReadOnlySpan<byte> line)
        {
            _rest = line;
            _done = false;
        }

        public ReadOnlySpan<byte> Next()
        {
            if (_done) return default;
            int tab = _rest.IndexOf((byte)'\t');
            if (tab < 0)
            {
                var last = _rest;
                _rest = default;
                _done = true;
                return last;
            }
            var field = _rest[..tab];
            _rest = _rest[(tab + 1)..];
            return field;
        }
    }
}

/// <summary>Lenient RFC 5322 / RFC 850 / asctime date parsing for article headers.</summary>
public static class NntpDate
{
    private const int MaxInputLength = 256;

    private static readonly string[] MonthNames =
    {
        "january", "february", "march", "april", "may", "june",
        "july", "august", "september", "october", "november", "december",
    };

    private static readonly string[] DayNames =
    {
        "monday", "tuesday", "wednesday", "thursday", "friday", "saturday", "sunday",
    };

    /// <summary>
    /// Parses dates such as "Sat, 04 Dec 2026 12:34:56 +0000", "4 Dec 2026 12:34:56 GMT", "Sat, 04 Dec 26 12:34 EST",
    /// "Saturday, 04-Dec-26 12:34:56 GMT", with or without weekday/seconds, numeric or named zones
    /// (GMT, UT, UTC, Z, EST/EDT/CST/CDT/MST/MDT/PST/PDT), trailing comments "(UTC)". Result in UTC.
    /// Also accepts asctime ("Sat Dec  4 12:34:56 2026"), ISO 8601 ("2026-12-04T12:34:56Z"), full month names,
    /// AM/PM, common European/Asian zone names and leap seconds. Missing zone = UTC; unknown zone names are treated
    /// as UTC (RFC 5322 4.3). Two-digit years: 00-49 → 20xx, 50-99 → 19xx. Never throws; allocation-free.
    /// On failure <paramref name="utc"/> is <see cref="DateTime.MinValue"/>.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<char> text, out DateTime utc)
    {
        utc = DateTime.MinValue;
        if (text.Length > MaxInputLength) text = text[..MaxInputLength];

        var p = new Parts();
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (char.IsAsciiLetter(c))
            {
                int start = i;
                while (i < text.Length && char.IsAsciiLetter(text[i])) i++;
                ClassifyWord(text[start..i], ref p);
            }
            else if (char.IsAsciiDigit(c))
            {
                if (!ReadNumericToken(text, ref i, ref p)) return false;
            }
            else if ((c == '+' || c == '-') && i + 1 < text.Length && char.IsAsciiDigit(text[i + 1]))
            {
                i++;
                ReadNumericZone(text, ref i, c == '-', ref p);
            }
            else if (c == '(')
            {
                SkipComment(text, ref i);
            }
            else
            {
                i++;
            }
        }

        return p.TryBuild(out utc);
    }

    private struct Parts
    {
        public int Day, Month, Year, YearDigits, Hour, Minute, Second, OffsetMinutes, AmPm;
        public bool HasDay, HasMonth, HasYear, HasTime, HasNamedZone, HasNumericZone;

        public bool TryBuild(out DateTime utc)
        {
            utc = DateTime.MinValue;
            if (!HasDay || !HasMonth || !HasYear) return false;

            int year = Year;
            if (YearDigits <= 2) year += year < 50 ? 2000 : 1900;
            else if (YearDigits == 3) year += 1900;
            if (year is < 1 or > 9999 || Month is < 1 or > 12) return false;
            if (Day < 1 || Day > DateTime.DaysInMonth(year, Month)) return false;

            int hour = HasTime ? Hour : 0, minute = HasTime ? Minute : 0, second = HasTime ? Second : 0;
            if (AmPm != 0 && HasTime && hour is >= 1 and <= 12)
            {
                if (AmPm == 1 && hour == 12) hour = 0;
                else if (AmPm == 2 && hour < 12) hour += 12;
            }
            if (hour > 23 || minute > 59 || second > 60) return false;
            if (second == 60) second = 59;

            long ticks = new DateTime(year, Month, Day, hour, minute, second, DateTimeKind.Unspecified).Ticks
                         - OffsetMinutes * TimeSpan.TicksPerMinute;
            if (ticks < 0 || ticks > DateTime.MaxValue.Ticks) return false;
            utc = new DateTime(ticks, DateTimeKind.Utc);
            return true;
        }
    }

    private static void ClassifyWord(ReadOnlySpan<char> word, ref Parts p)
    {
        if (word.Length >= 3)
        {
            for (int m = 0; m < MonthNames.Length; m++)
            {
                if (MonthNames[m].AsSpan().StartsWith(word, StringComparison.OrdinalIgnoreCase))
                {
                    if (!p.HasMonth)
                    {
                        p.Month = m + 1;
                        p.HasMonth = true;
                    }
                    return;
                }
            }
            foreach (var day in DayNames)
            {
                if (day.AsSpan().StartsWith(word, StringComparison.OrdinalIgnoreCase)) return;
            }
        }

        if (word.Length == 2 && (word[1] == 'M' || word[1] == 'm'))
        {
            if (word[0] is 'A' or 'a') { p.AmPm = 1; return; }
            if (word[0] is 'P' or 'p') { p.AmPm = 2; return; }
        }

        if (!p.HasNamedZone && !p.HasNumericZone && TryGetZoneOffset(word, out int offset))
        {
            p.OffsetMinutes = offset;
            p.HasNamedZone = true;
        }
    }

    private static bool TryGetZoneOffset(ReadOnlySpan<char> word, out int minutes)
    {
        minutes = 0;
        if (word.Length > 4) return false;
        Span<char> upper = stackalloc char[4];
        int n = word.ToUpperInvariant(upper);
        switch (upper[..n])
        {
            case "GMT" or "UT" or "UTC" or "WET" or "Z": minutes = 0; return true;
            case "EST": minutes = -5 * 60; return true;
            case "EDT": minutes = -4 * 60; return true;
            case "CST": minutes = -6 * 60; return true;
            case "CDT": minutes = -5 * 60; return true;
            case "MST": minutes = -7 * 60; return true;
            case "MDT": minutes = -6 * 60; return true;
            case "PST": minutes = -8 * 60; return true;
            case "PDT": minutes = -7 * 60; return true;
            case "AKST": minutes = -9 * 60; return true;
            case "AKDT": minutes = -8 * 60; return true;
            case "HST": minutes = -10 * 60; return true;
            case "AST": minutes = -4 * 60; return true;
            case "ADT": minutes = -3 * 60; return true;
            case "NST": minutes = -3 * 60 - 30; return true;
            case "NDT": minutes = -2 * 60 - 30; return true;
            case "BST" or "CET" or "MET" or "MEZ" or "WEST": minutes = 60; return true;
            case "CEST" or "MEST" or "MESZ" or "EET" or "SAST": minutes = 2 * 60; return true;
            case "EEST" or "MSK": minutes = 3 * 60; return true;
            case "HKT" or "SGT" or "AWST": minutes = 8 * 60; return true;
            case "JST" or "KST": minutes = 9 * 60; return true;
            case "ACST": minutes = 9 * 60 + 30; return true;
            case "AEST": minutes = 10 * 60; return true;
            case "AEDT": minutes = 11 * 60; return true;
            case "NZST": minutes = 12 * 60; return true;
            case "NZDT": minutes = 13 * 60; return true;
        }
        // RFC 5322 4.3: military single-letter zones are unreliable; treat them as UTC.
        return n == 1 && upper[0] != 'T';
    }

    /// <summary>Handles a token starting with a digit: time, RFC 850 / ISO date, or a lone day / year number.</summary>
    private static bool ReadNumericToken(ReadOnlySpan<char> s, ref int i, ref Parts p)
    {
        int value = ReadNumber(s, ref i, out int digits);

        if (i < s.Length && s[i] == ':')
        {
            if (digits > 2 || !TryReadTime(s, ref i, out int minute, out int second)) return false;
            if (!p.HasTime)
            {
                p.Hour = value;
                p.Minute = minute;
                p.Second = second;
                p.HasTime = true;
            }
            return true;
        }

        if (i + 1 < s.Length && s[i] is '-' or '/' or '.')
        {
            char sep = s[i];
            char next = s[i + 1];
            if (char.IsAsciiLetter(next) && sep != '.')
            {
                // RFC 850: 04-Dec-26
                i++;
                int start = i;
                while (i < s.Length && char.IsAsciiLetter(s[i])) i++;
                SetDay(ref p, value, digits);
                ClassifyWord(s[start..i], ref p);
                if (i + 1 < s.Length && s[i] == sep && char.IsAsciiDigit(s[i + 1]))
                {
                    i++;
                    int y = ReadNumber(s, ref i, out int yDigits);
                    SetYear(ref p, y, yDigits);
                }
                return true;
            }
            if (char.IsAsciiDigit(next))
            {
                // Numeric date: yyyy-mm-dd (ISO) or dd-mm-yyyy.
                i++;
                int second = ReadNumber(s, ref i, out int secondDigits);
                if (i + 1 < s.Length && s[i] == sep && char.IsAsciiDigit(s[i + 1]))
                {
                    i++;
                    int third = ReadNumber(s, ref i, out int thirdDigits);
                    if (digits == 4)
                    {
                        SetYear(ref p, value, digits);
                        SetMonth(ref p, second, secondDigits);
                        SetDay(ref p, third, thirdDigits);
                    }
                    else
                    {
                        SetDay(ref p, value, digits);
                        SetMonth(ref p, second, secondDigits);
                        SetYear(ref p, third, thirdDigits);
                    }
                    if (i + 1 < s.Length && s[i] is 'T' or 't' && char.IsAsciiDigit(s[i + 1])) i++;
                }
                return true;
            }
        }

        if (digits > 4) return false;
        if (digits >= 3)
        {
            SetYear(ref p, value, digits);
        }
        else if (!p.HasDay)
        {
            SetDay(ref p, value, digits);
        }
        else if (!p.HasMonth && value is >= 1 and <= 12)
        {
            SetMonth(ref p, value, digits);
        }
        else if (!p.HasYear)
        {
            SetYear(ref p, value, digits);
        }
        return true;
    }

    private static void SetDay(ref Parts p, int value, int digits)
    {
        if (p.HasDay || digits > 2) return;
        p.Day = value;
        p.HasDay = true;
    }

    private static void SetMonth(ref Parts p, int value, int digits)
    {
        if (p.HasMonth || digits > 2) return;
        p.Month = value;
        p.HasMonth = true;
    }

    private static void SetYear(ref Parts p, int value, int digits)
    {
        if (p.HasYear || digits > 4) return;
        p.Year = value;
        p.YearDigits = digits;
        p.HasYear = true;
    }

    /// <summary>Reads ":mm[:ss[.fraction]]"; <paramref name="i"/> points at the first colon.</summary>
    private static bool TryReadTime(ReadOnlySpan<char> s, ref int i, out int minute, out int second)
    {
        second = 0;
        i++;
        minute = ReadNumber(s, ref i, out int minuteDigits);
        if (minuteDigits is 0 or > 2) return false;
        if (i < s.Length && s[i] == ':')
        {
            i++;
            second = ReadNumber(s, ref i, out int secondDigits);
            if (secondDigits is 0 or > 2) return false;
            if (i + 1 < s.Length && s[i] is '.' or ',' && char.IsAsciiDigit(s[i + 1]))
            {
                i++;
                while (i < s.Length && char.IsAsciiDigit(s[i])) i++;
            }
        }
        return true;
    }

    /// <summary>Reads "hhmm", "hh", "hh:mm" or "hmm" after a sign; invalid offsets are ignored.</summary>
    private static void ReadNumericZone(ReadOnlySpan<char> s, ref int i, bool negative, ref Parts p)
    {
        int value = ReadNumber(s, ref i, out int digits);
        int hours, minutes;
        switch (digits)
        {
            case 1 or 2:
                hours = value;
                minutes = 0;
                if (i + 2 < s.Length && s[i] == ':' && char.IsAsciiDigit(s[i + 1]) && char.IsAsciiDigit(s[i + 2]))
                {
                    i++;
                    minutes = ReadNumber(s, ref i, out _);
                }
                break;
            case 3 or 4:
                hours = value / 100;
                minutes = value % 100;
                break;
            default:
                return;
        }
        if (hours > 23 || minutes > 59 || p.HasNumericZone) return;
        p.OffsetMinutes = (negative ? -1 : 1) * (hours * 60 + minutes);
        p.HasNumericZone = true;
    }

    /// <summary>Reads consecutive digits (value saturates, all digits are consumed).</summary>
    private static int ReadNumber(ReadOnlySpan<char> s, ref int i, out int digits)
    {
        int value = 0;
        digits = 0;
        while (i < s.Length && char.IsAsciiDigit(s[i]))
        {
            if (digits < 9) value = value * 10 + (s[i] - '0');
            digits++;
            i++;
        }
        return value;
    }

    private static void SkipComment(ReadOnlySpan<char> s, ref int i)
    {
        int depth = 0;
        while (i < s.Length)
        {
            char c = s[i++];
            if (c == '(') depth++;
            else if (c == ')' && --depth == 0) return;
        }
    }
}
