using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Gleaner.Core.Filtering;

/// <summary>
/// A user-supplied regular expression that can never hang or throw while matching.
/// Built once per filter instance, case-insensitive (invariant culture). Patterns the linear-time engine supports
/// (<see cref="RegexOptions.NonBacktracking"/>: everything except backreferences, lookarounds, atomic groups and
/// conditionals) run there; the rest fall back to the compiled backtracking engine. Every match has a 100 ms timeout
/// that counts as "no match"; after <see cref="MaxTimeouts"/> timeouts the pattern is disabled
/// (<see cref="IsDisabled"/>) so a pathological expression cannot stall a list of a million posts.
/// </summary>
internal sealed class SafeRegex
{
    internal const int MaxPatternLength = 4096;
    internal const int MaxTimeouts = 3;
    internal static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(100);

    private readonly Regex _regex;
    private int _timeouts;
    private volatile bool _disabled;

    private SafeRegex(Regex regex) => _regex = regex;

    public string Pattern => _regex.ToString();

    /// <summary>True once the pattern timed out too often; it then matches nothing.</summary>
    public bool IsDisabled => _disabled;

    /// <summary>Creates the regex, or returns null with a readable <paramref name="error"/>. Never throws.</summary>
    public static SafeRegex? TryCreate(string pattern, bool singleLine, out string? error)
    {
        error = null;
        if (pattern.Length > MaxPatternLength)
        {
            error = $"Regular expression is too long (max {MaxPatternLength} characters).";
            return null;
        }
        var options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        if (singleLine) options |= RegexOptions.Singleline;
        try
        {
            return new SafeRegex(new Regex(pattern, options | RegexOptions.NonBacktracking, MatchTimeout));
        }
        catch (NotSupportedException)
        {
            // Backreferences, lookarounds etc.: use the backtracking engine (timeouts protect it).
        }
        catch (ArgumentException ex)
        {
            error = "Invalid regular expression: " + ex.Message;
            return null;
        }
        catch (Exception ex) when (ex is OutOfMemoryException or InsufficientExecutionStackException)
        {
            error = "Regular expression is too complex.";
            return null;
        }

        try
        {
            return new SafeRegex(new Regex(pattern, options | RegexOptions.Compiled, MatchTimeout));
        }
        catch (ArgumentException ex)
        {
            error = "Invalid regular expression: " + ex.Message;
            return null;
        }
        catch (Exception ex) when (ex is NotSupportedException or OutOfMemoryException or InsufficientExecutionStackException)
        {
            error = "Regular expression is too complex.";
            return null;
        }
    }

    /// <summary>Anchored, case-insensitive regex for a wildcard pattern: '*' = any run, '?' = one character.</summary>
    public static SafeRegex? FromWildcard(string pattern, out string? error) =>
        TryCreate(WildcardToRegex(pattern), singleLine: true, out error);

    internal static string WildcardToRegex(string wildcard)
    {
        var sb = new StringBuilder(wildcard.Length + 8);
        sb.Append('^');
        bool lastWasStar = false;
        foreach (char c in wildcard)
        {
            if (c == '*')
            {
                if (!lastWasStar) sb.Append(".*");
                lastWasStar = true;
                continue;
            }
            lastWasStar = false;
            if (c == '?') sb.Append('.');
            else sb.Append(Regex.Escape(c.ToString()));
        }
        sb.Append('$');
        return sb.ToString();
    }

    /// <summary>Matches; a timeout means "no match" (and counts towards disabling the pattern).</summary>
    public bool IsMatch(string? input)
    {
        if (_disabled || input is null) return false;
        try
        {
            return _regex.IsMatch(input);
        }
        catch (RegexMatchTimeoutException)
        {
            if (Interlocked.Increment(ref _timeouts) >= MaxTimeouts) _disabled = true;
            return false;
        }
    }
}

internal enum NumericOperator : byte
{
    Equal,
    NotEqual,
    Greater,
    GreaterOrEqual,
    Less,
    LessOrEqual,
    /// <summary>Inclusive range "a-b".</summary>
    Between,
}

/// <summary>Unit family of a numeric rule field; decides which suffixes a pattern may use.</summary>
internal enum NumericUnit : byte
{
    /// <summary>Megabytes: optional suffix "kb"/"k" (÷1024), "mb"/"m", "gb"/"g" (×1024), "tb"/"t" (×1024²).</summary>
    Megabytes,
    /// <summary>Percent: optional "%".</summary>
    Percent,
    /// <summary>Days: optional "d", "day", "days".</summary>
    Days,
}

/// <summary>
/// A numeric comparison such as "&gt;100", "&gt;=5", "&lt;10", "&lt;=3", "=0", "!=0", "10-20" (inclusive) or a plain
/// number (equality). Numbers use the invariant culture ('.' decimal point) and may carry a unit suffix of the field
/// ("&gt;1.5GB" for sizes, "&lt;100%", "&gt;30d").
/// </summary>
internal readonly record struct NumericCondition(NumericOperator Operator, double A, double B)
{
    public bool Matches(double value) => Operator switch
    {
        NumericOperator.Equal => value == A,
        NumericOperator.NotEqual => value != A,
        NumericOperator.Greater => value > A,
        NumericOperator.GreaterOrEqual => value >= A,
        NumericOperator.Less => value < A,
        NumericOperator.LessOrEqual => value <= A,
        NumericOperator.Between => value >= A && value <= B,
        _ => false,
    };

    public static bool TryParse(string? text, NumericUnit unit, out NumericCondition condition)
    {
        condition = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        ReadOnlySpan<char> s = text.AsSpan().Trim();

        NumericOperator op;
        if (s.StartsWith(">=")) { op = NumericOperator.GreaterOrEqual; s = s[2..]; }
        else if (s.StartsWith("<=")) { op = NumericOperator.LessOrEqual; s = s[2..]; }
        else if (s.StartsWith("!=") || s.StartsWith("<>")) { op = NumericOperator.NotEqual; s = s[2..]; }
        else if (s.StartsWith("==")) { op = NumericOperator.Equal; s = s[2..]; }
        else if (s.StartsWith(">")) { op = NumericOperator.Greater; s = s[1..]; }
        else if (s.StartsWith("<")) { op = NumericOperator.Less; s = s[1..]; }
        else if (s.StartsWith("=")) { op = NumericOperator.Equal; s = s[1..]; }
        else
        {
            int dash = s.Length > 1 ? s[1..].IndexOf('-') : -1;
            if (dash >= 0)
            {
                dash++;
                if (!TryParseValue(s[..dash], unit, out double a, out bool aHasUnit, out double aScale)
                    || !TryParseValue(s[(dash + 1)..], unit, out double b, out bool bHasUnit, out double bScale))
                {
                    return false;
                }
                // "1-2GB": a unit on only one bound applies to both.
                if (aHasUnit && !bHasUnit) b *= aScale;
                else if (bHasUnit && !aHasUnit) a *= bScale;
                condition = new NumericCondition(NumericOperator.Between, Math.Min(a, b), Math.Max(a, b));
                return true;
            }
            op = NumericOperator.Equal;
        }

        if (!TryParseValue(s, unit, out double value, out _, out _)) return false;
        condition = new NumericCondition(op, value, value);
        return true;
    }

    /// <summary>Parses "12.5", "12.5 GB", "90%", "30d"; <paramref name="value"/> is in the field's base unit.</summary>
    private static bool TryParseValue(ReadOnlySpan<char> s, NumericUnit unit, out double value, out bool hasUnit, out double scale)
    {
        value = 0;
        hasUnit = false;
        scale = 1;
        s = s.Trim();
        int end = 0;
        while (end < s.Length && (char.IsAsciiDigit(s[end]) || s[end] == '.')) end++;
        if (end == 0) return false;
        if (!double.TryParse(s[..end], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value)
            || !double.IsFinite(value))
        {
            return false;
        }

        var suffix = s[end..].Trim();
        if (suffix.Length == 0) return true;
        hasUnit = true;
        scale = UnitScale(suffix, unit);
        if (scale <= 0) return false;
        value *= scale;
        return true;
    }

    private static double UnitScale(ReadOnlySpan<char> suffix, NumericUnit unit)
    {
        static bool Is(ReadOnlySpan<char> s, string word) => s.Equals(word, StringComparison.OrdinalIgnoreCase);
        return unit switch
        {
            NumericUnit.Megabytes when Is(suffix, "kb") || Is(suffix, "k") => 1.0 / 1024,
            NumericUnit.Megabytes when Is(suffix, "mb") || Is(suffix, "m") => 1,
            NumericUnit.Megabytes when Is(suffix, "gb") || Is(suffix, "g") => 1024,
            NumericUnit.Megabytes when Is(suffix, "tb") || Is(suffix, "t") => 1024.0 * 1024,
            NumericUnit.Percent when Is(suffix, "%") => 1,
            NumericUnit.Days when Is(suffix, "d") || Is(suffix, "day") || Is(suffix, "days") => 1,
            _ => 0,
        };
    }
}
