using Gleaner.Core.Common;
using Gleaner.Core.Model;

namespace Gleaner.Core.Filtering;

/// <summary>
/// The quick filter above the article list.
/// Text syntax: words are AND-ed and matched case-insensitively against Subject, From and FileName;
/// "-word" excludes; "quoted phrase" matches literally; "/regex/" (whole text) is a case-insensitive regex
/// (invalid regex → matches nothing, <see cref="Error"/> set). Empty text matches everything.
/// </summary>
/// <remarks>
/// Immutable text part (parse once, match many); the option properties are plain settings. Safe to call
/// <see cref="Matches"/> from several threads. A regex that times out repeatedly is disabled and reported through
/// <see cref="Error"/>. Items with an unknown date (default) are never removed by <see cref="MaxAgeDays"/>.
/// The text is matched in Unicode NFC, the form <see cref="PostItem"/> keeps its text in, so Hangul typed with the IME
/// (or pasted from a Mac, decomposed) finds posts whatever form their poster wrote.
/// </remarks>
public sealed class QuickFilter
{
    private readonly string[] _include = [];
    private readonly string[] _exclude = [];
    private readonly SafeRegex? _regex;
    private readonly string? _parseError;

    public QuickFilter(string? text = null)
    {
        Text = text ?? "";
        var trimmed = UnicodeText.ToNfc(Text.Trim());
        if (trimmed.Length >= 2 && trimmed[0] == '/' && trimmed[^1] == '/')
        {
            var pattern = trimmed[1..^1];
            if (pattern.Length > 0) _regex = SafeRegex.TryCreate(pattern, singleLine: false, out _parseError);
            return;
        }

        var include = new List<string>();
        var exclude = new List<string>();
        ParseTerms(trimmed, include, exclude);
        _include = include.ToArray();
        _exclude = exclude.ToArray();
    }

    public string Text { get; }

    /// <summary>Parse error message (e.g. invalid regex), or null.</summary>
    public string? Error => _parseError
        ?? (_regex is { IsDisabled: true } ? "Regular expression is too slow (timed out) and was disabled." : null);

    public bool HideRead { get; set; }
    public bool HideIncomplete { get; set; }
    public bool BinariesOnly { get; set; }
    /// <summary>Minimum total size in bytes (0 = none).</summary>
    public long MinBytes { get; set; }
    /// <summary>Maximum age in days (0 = none).</summary>
    public int MaxAgeDays { get; set; }
    /// <summary>Show items hidden by filter rules too.</summary>
    public bool ShowHidden { get; set; }

    /// <summary>True when the filter accepts everything (fast path).</summary>
    public bool IsEmpty =>
        _parseError is null && _regex is null && _include.Length == 0 && _exclude.Length == 0
        && !HideRead && !HideIncomplete && !BinariesOnly && MinBytes <= 0 && MaxAgeDays <= 0 && ShowHidden;

    public bool Matches(PostItem item, DateTime nowUtc)
    {
        if (item is null || _parseError is not null) return false;
        if (!ShowHidden && item.HasFlag(PostFlags.Hidden)) return false;
        if (HideRead && item.IsRead) return false;
        if (BinariesOnly && item.Kind != PostKind.Binary) return false;
        if (HideIncomplete && !item.IsComplete) return false;
        if (MinBytes > 0 && item.TotalBytes < MinBytes) return false;
        if (MaxAgeDays > 0 && item.DateUtc != default && (nowUtc - item.DateUtc).TotalDays > MaxAgeDays) return false;

        if (_regex is not null)
            return _regex.IsMatch(item.Subject) || _regex.IsMatch(item.From) || _regex.IsMatch(item.FileName);

        foreach (var term in _include)
        {
            if (!ContainsTerm(item, term)) return false;
        }
        foreach (var term in _exclude)
        {
            if (ContainsTerm(item, term)) return false;
        }
        return true;
    }

    private static bool ContainsTerm(PostItem item, string term) =>
        (item.Subject?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)
        || (item.From?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)
        || (item.FileName?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false);

    /// <summary>Splits on blanks; "quoted phrase" (closing quote optional) is one term; a leading '-' excludes.</summary>
    private static void ParseTerms(string text, List<string> include, List<string> exclude)
    {
        int i = 0;
        while (i < text.Length)
        {
            while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
            if (i >= text.Length) break;

            bool negate = false;
            if (text[i] == '-' && i + 1 < text.Length && !char.IsWhiteSpace(text[i + 1]))
            {
                negate = true;
                i++;
            }

            string term;
            if (text[i] == '"')
            {
                int close = text.IndexOf('"', i + 1);
                term = close < 0 ? text[(i + 1)..] : text[(i + 1)..close];
                i = close < 0 ? text.Length : close + 1;
                if (string.IsNullOrWhiteSpace(term)) continue;
            }
            else
            {
                int start = i;
                while (i < text.Length && !char.IsWhiteSpace(text[i])) i++;
                term = text[start..i];
                if (term == "-") continue;   // a lone dash while the user is still typing "-word"
            }
            (negate ? exclude : include).Add(term);
        }
    }
}

/// <summary>
/// Applies persistent <see cref="FilterRule"/>s (from AppSettings) to items of one group: sets or clears
/// <see cref="PostFlags.Hidden"/> and <see cref="PostFlags.Highlighted"/>. Rules whose GroupPattern does not match
/// the group are ignored. Text patterns: case-insensitive wildcard (* ?) or /regex/. Numeric patterns: "&gt;100",
/// "&gt;=5", "&lt;10", "&lt;=3", "=0", "10-20". Invalid rules are skipped (never throw).
/// </summary>
/// <remarks>
/// Rules are compiled when the engine is built (later edits of the <see cref="FilterRule"/> objects need a new engine).
/// Wildcards are anchored: "*x264*" matches any subject containing x264, "x264" only that exact text. A FileName rule
/// never matches items without a file name; an AgeDays rule never matches items with an unknown date. AgeDays compares
/// whole days (as shown in the list), SizeMB uses MiB (1024²) and accepts unit suffixes ("&gt;1.5GB"),
/// CompletePercent accepts "%" and AgeDays "d". Empty or invalid patterns make the rule invalid (skipped).
/// Text patterns are matched in Unicode NFC, the form <see cref="PostItem"/> keeps its text in, so a pattern typed with
/// the Korean IME matches names posted decomposed (NFD) from a Mac. The engine keeps no state per post (it may be applied
/// to millions of them). Thread-safe: <see cref="Apply"/> and <see cref="GetHighlightColor(PostItem, DateTime)"/> may run
/// concurrently.
/// </remarks>
public sealed class FilterRuleEngine
{
    private readonly CompiledRule[] _rules;

    public FilterRuleEngine(IEnumerable<FilterRule> rules, string groupName)
    {
        var compiled = new List<CompiledRule>();
        if (rules is not null)
        {
            string group = UnicodeText.ToNfc(groupName ?? "");
            foreach (var rule in rules)
            {
                if (rule is null || !rule.Enabled || !GroupMatches(rule.GroupPattern, group)) continue;
                if (CompiledRule.TryCreate(rule) is { } c) compiled.Add(c);
            }
        }
        _rules = compiled.ToArray();
    }

    /// <summary>True when at least one enabled rule applies to this group.</summary>
    public bool HasRules => _rules.Length > 0;

    /// <summary>
    /// Highlight color (HTML string) of the first highlight rule that matches <paramref name="item"/> at
    /// <paramref name="nowUtc"/> (the rule whose highlight <see cref="Apply"/> sets), or null: no highlight rule matches,
    /// or the first matching one uses the default highlight color. Evaluated on demand; the item's flags are not changed.
    /// </summary>
    public string? GetHighlightColor(PostItem item, DateTime nowUtc)
    {
        if (item is null) return null;
        foreach (var rule in _rules)
        {
            if (rule.Action == FilterAction.Highlight && rule.Matches(item, nowUtc)) return rule.Color;
        }
        return null;
    }

    /// <summary><see cref="GetHighlightColor(PostItem, DateTime)"/> at the current time.</summary>
    public string? GetHighlightColor(PostItem item) => GetHighlightColor(item, DateTime.UtcNow);

    /// <summary>Recomputes Hidden/Highlighted flags of <paramref name="item"/>.</summary>
    public void Apply(PostItem item, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(item);
        bool hide = false;
        bool highlight = false;
        foreach (var rule in _rules)
        {
            bool isHide = rule.Action == FilterAction.Hide;
            if (isHide ? hide : highlight) continue;
            if (!rule.Matches(item, nowUtc)) continue;
            if (isHide) hide = true;
            else highlight = true;
            if (hide && highlight) break;
        }

        item.SetFlag(PostFlags.Hidden, hide);
        item.SetFlag(PostFlags.Highlighted, highlight);
    }

    private static bool GroupMatches(string? pattern, string groupName)
    {
        if (string.IsNullOrWhiteSpace(pattern)) return true;
        pattern = UnicodeText.ToNfc(pattern.Trim());
        if (pattern == "*") return true;
        var regex = IsRegexPattern(pattern)
            ? SafeRegex.TryCreate(pattern[1..^1], singleLine: false, out _)
            : SafeRegex.FromWildcard(pattern, out _);
        return regex is not null && regex.IsMatch(groupName);
    }

    internal static bool IsRegexPattern(string pattern) => pattern.Length >= 3 && pattern[0] == '/' && pattern[^1] == '/';

    private sealed class CompiledRule
    {
        private SafeRegex? _regex;
        private NumericCondition _condition;

        private CompiledRule(FilterField field, FilterAction action, string? color)
        {
            Field = field;
            Action = action;
            Color = color;
        }

        public FilterField Field { get; }
        public FilterAction Action { get; }
        public string? Color { get; }

        public static CompiledRule? TryCreate(FilterRule rule)
        {
            if (!Enum.IsDefined(rule.Action)) return null;
            var pattern = UnicodeText.ToNfc(rule.Pattern?.Trim());
            if (string.IsNullOrEmpty(pattern)) return null;
            var color = string.IsNullOrWhiteSpace(rule.Color) ? null : rule.Color.Trim();
            var compiled = new CompiledRule(rule.Field, rule.Action, color);
            switch (rule.Field)
            {
                case FilterField.Subject:
                case FilterField.From:
                case FilterField.FileName:
                    compiled._regex = IsRegexPattern(pattern)
                        ? SafeRegex.TryCreate(pattern[1..^1], singleLine: false, out _)
                        : SafeRegex.FromWildcard(pattern, out _);
                    return compiled._regex is null ? null : compiled;
                case FilterField.SizeMB:
                    return NumericCondition.TryParse(pattern, NumericUnit.Megabytes, out compiled._condition) ? compiled : null;
                case FilterField.CompletePercent:
                    return NumericCondition.TryParse(pattern, NumericUnit.Percent, out compiled._condition) ? compiled : null;
                case FilterField.AgeDays:
                    return NumericCondition.TryParse(pattern, NumericUnit.Days, out compiled._condition) ? compiled : null;
                default:
                    return null;
            }
        }

        public bool Matches(PostItem item, DateTime nowUtc)
        {
            switch (Field)
            {
                case FilterField.Subject:
                    return _regex!.IsMatch(item.Subject ?? "");
                case FilterField.From:
                    return _regex!.IsMatch(item.From ?? "");
                case FilterField.FileName:
                    return item.FileName is not null && _regex!.IsMatch(item.FileName);
                case FilterField.SizeMB:
                    return _condition.Matches(item.TotalBytes / (1024.0 * 1024.0));
                case FilterField.CompletePercent:
                    return _condition.Matches(item.CompletePercent);
                case FilterField.AgeDays:
                    if (item.DateUtc == default) return false;
                    return _condition.Matches(Math.Max(0, Math.Floor((nowUtc - item.DateUtc).TotalDays)));
                default:
                    return false;
            }
        }
    }
}
