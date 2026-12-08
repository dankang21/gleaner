using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Gleaner.Core.Filtering;
using Gleaner.Core.Model;

namespace Gleaner.Shell;

/// <summary>
/// Patterns for "Hide Posts Like This…" and the checks behind its match count. Filter rules match anchored,
/// case-insensitive wildcards against the raw Subject / From (<see cref="FilterRuleEngine"/>), so a suggestion is built
/// from the subject itself and verified with a real engine on a copy of the post (the engine sets flags on what it
/// matches, so shared posts are never passed to it).
/// </summary>
internal static partial class HidePatterns
{
    // Letters/digits (besides "yEnc") a generalized subject must keep; fewer would hide unrelated posts.
    private const int MinSpecificChars = 3;

    private enum NameMode
    {
        /// <summary>The file name becomes "*": every file of the set (used when the rest of the subject is specific).</summary>
        Wildcard,
        /// <summary>"name.part01.rar" becomes "name*": the set of a post without a description (obfuscated names).</summary>
        Stem,
        /// <summary>The file name stays: this file only.</summary>
        Literal,
    }

    /// <summary>The piece [Start, End) of the subject is written as <c>Text</c>, followed by "*" when <c>Star</c> is set.</summary>
    private readonly record struct Cut(int Start, int End, string Text, bool Star);

    /// <summary>
    /// A Subject pattern for the post and its siblings. Binaries: file name, counters, sizes and the per-file tail after the
    /// part counter become "*" (the file name stem, then the file name, are kept when the rest is too generic). Text posts:
    /// counters become "*" and a leading "*" takes in the replies of the thread. The result always matches the post itself
    /// (else the literal subject is returned); empty when the subject has nothing to match on.
    /// </summary>
    public static string ForSubject(PostItem post)
    {
        ArgumentNullException.ThrowIfNull(post);
        string subject = post.Subject ?? "";
        string literal = Build(subject, []);
        if (!HasLiteral(literal)) return "";

        var candidates = new List<string>(6);
        try
        {
            if (post.IsBinary)
            {
                string? name = string.IsNullOrEmpty(post.FileName) ? null : post.FileName;
                AddCandidate(candidates, GeneralizeBinary(subject, name, NameMode.Wildcard), requireSpecific: true);
                if (name is not null)
                {
                    AddCandidate(candidates, GeneralizeBinary(subject, name, NameMode.Stem), requireSpecific: true);
                    AddCandidate(candidates, GeneralizeBinary(subject, name, NameMode.Literal), requireSpecific: false);
                }
            }
            else
            {
                AddCandidate(candidates, GeneralizeText(subject), requireSpecific: true);
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // A pathological subject: only the literal candidates below.
        }
        AddCandidate(candidates, literal, requireSpecific: false);
        AddCandidate(candidates, literal + "*", requireSpecific: false);

        foreach (var candidate in candidates)
        {
            if (Matches(candidate, FilterField.Subject, post)) return candidate;
        }
        return literal;
    }

    /// <summary>A From pattern for the post: the literal From (blank ends as "*"), verified like the subject.</summary>
    public static string ForFrom(PostItem post)
    {
        ArgumentNullException.ThrowIfNull(post);
        string literal = Build(post.From ?? "", []);
        if (!HasLiteral(literal)) return "";
        if (Matches(literal, FilterField.From, post)) return literal;
        string loose = literal + "*";
        return Matches(loose, FilterField.From, post) ? loose : literal;
    }

    /// <summary>Why <paramref name="pattern"/> cannot be the pattern of a rule, or null when it can.</summary>
    public static string? Validate(string pattern, FilterField field)
    {
        pattern = pattern.Trim();
        if (pattern.Length == 0) return "Enter a pattern.";
        if (new FilterRuleEngine([NewRule(pattern, field)], "").HasRules) return null;
        // A wildcard always compiles unless it is absurdly long. QuickFilter compiles a /regex/ exactly like the rule
        // engine does and tells why it failed.
        if (pattern.Length >= 3 && pattern[0] == '/' && pattern[^1] == '/')
        {
            return new QuickFilter(pattern).Error ?? "The regular expression is not valid.";
        }
        return "The pattern is too long.";
    }

    /// <summary>True when a Hide rule with this pattern would hide <paramref name="post"/>.</summary>
    public static bool Matches(string pattern, FilterField field, PostItem post)
    {
        ArgumentNullException.ThrowIfNull(post);
        if (string.IsNullOrWhiteSpace(pattern)) return false;
        var engine = new FilterRuleEngine([NewRule(pattern, field)], "");
        return engine.HasRules && ProbeMatches(engine, post, new PostItem(), DateTime.UtcNow);
    }

    /// <summary>How many of <paramref name="posts"/> a Hide rule with this pattern would hide (meant for a worker).</summary>
    public static int CountMatches(string pattern, FilterField field, IReadOnlyList<PostItem> posts, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(posts);
        var engine = new FilterRuleEngine([NewRule(pattern, field)], "");
        if (!engine.HasRules) return 0;
        var probe = new PostItem();
        var now = DateTime.UtcNow;
        int count = 0;
        for (int i = 0; i < posts.Count; i++)
        {
            if ((i & 1023) == 0) ct.ThrowIfCancellationRequested();
            if (ProbeMatches(engine, posts[i], probe, now)) count++;
        }
        return count;
    }

    private static bool ProbeMatches(FilterRuleEngine engine, PostItem post, PostItem probe, DateTime nowUtc)
    {
        probe.Kind = post.Kind;
        probe.Subject = post.Subject;
        probe.From = post.From;
        probe.FileName = post.FileName;
        engine.Apply(probe, nowUtc);
        return probe.HasFlag(PostFlags.Hidden);
    }

    private static FilterRule NewRule(string pattern, FilterField field) => new()
    {
        Enabled = true,
        GroupPattern = "*",
        Field = field,
        Pattern = pattern,
        Action = FilterAction.Hide,
    };

    private static void AddCandidate(List<string> candidates, string? pattern, bool requireSpecific)
    {
        if (pattern is null || !HasLiteral(pattern) || (requireSpecific && !IsSpecific(pattern))) return;
        if (!candidates.Contains(pattern)) candidates.Add(pattern);
    }

    private static string? GeneralizeBinary(string subject, string? name, NameMode mode)
    {
        var cuts = new List<Cut>();
        int nameEnd = -1;
        if (name is not null)
        {
            string stem = "";
            if (mode == NameMode.Stem)
            {
                int length = StemLength(name);
                if (length <= 0) return null;
                stem = name[..length];
            }
            // Every occurrence: some posters repeat the file name in the description ("[ f.mkv ]-[01/50] - "f.mkv"").
            for (int i = subject.IndexOf(name, StringComparison.OrdinalIgnoreCase); i >= 0;
                 i = subject.IndexOf(name, i + name.Length, StringComparison.OrdinalIgnoreCase))
            {
                int end = i + name.Length;
                cuts.Add(mode switch
                {
                    NameMode.Wildcard => new Cut(i, end, "", Star: true),
                    NameMode.Stem => new Cut(i, end, stem, Star: true),
                    _ => new Cut(i, end, subject[i..end], Star: false),
                });
                nameEnd = end;
            }
            if (nameEnd < 0 && mode != NameMode.Wildcard) return null;
        }

        int partStart = -1;
        foreach (Match match in VariablePart().Matches(subject))
        {
            int start = match.Index;
            int end = match.Index + match.Length;
            if (Overlaps(cuts, start, end)) continue;
            if (match.Groups["counter"].Success)
            {
                if (!IsCounter(match)) continue;
                // The part counter is the last "(x/y)" (yEnc convention).
                if (subject[start] == '(' && match.Groups["sep"].ValueSpan is "/") partStart = start;
            }
            cuts.Add(new Cut(start, end, "", Star: true));
        }

        // What follows the part counter (a size, a poster tag, a file counter) differs from file to file.
        if (partStart >= 0 && partStart >= nameEnd)
        {
            cuts.RemoveAll(c => c.Start >= partStart);
            cuts.Add(new Cut(partStart, subject.Length, "", Star: true));
        }
        return Build(subject, cuts);
    }

    private static string GeneralizeText(string subject)
    {
        var cuts = new List<Cut>();
        int restStart = ReplyPrefix().Match(subject) is { Success: true } reply ? reply.Length : 0;
        foreach (Match match in VariablePart().Matches(subject, restStart))
        {
            if (match.Groups["counter"].Success && IsCounter(match))
            {
                cuts.Add(new Cut(match.Index, match.Index + match.Length, "", Star: true));
            }
        }
        // The thread: the post and the replies to it, when what is left after "Re:" is specific enough.
        if (IsSpecific(subject.AsSpan(restStart))) cuts.Add(new Cut(0, restStart, "", Star: true));
        return Build(subject, cuts);
    }

    // SubjectParser's rule: a counter needs 1 <= y and x <= y ("(2024/12)" is a date).
    private static bool IsCounter(Match match) =>
        int.TryParse(match.Groups["x"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int x)
        && int.TryParse(match.Groups["y"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int y)
        && y >= 1 && x <= y;

    /// <summary>
    /// Length of the part of a file name that the files of a set share: "x.part01.rar", "x.vol00+01.par2", "x.7z.001",
    /// "x.r00" and "x.nfo" all give "x". -1 without an extension.
    /// </summary>
    private static int StemLength(string name)
    {
        int dot = name.LastIndexOf('.');
        if (dot <= 0) return -1;
        int previous = name.LastIndexOf('.', dot - 1);
        if (previous > 0)
        {
            var inner = name.AsSpan(previous + 1, dot - previous - 1);
            bool numbered = !name.AsSpan(dot + 1).ContainsAnyExceptInRange('0', '9');
            if (VolumeToken().IsMatch(inner) || (numbered && inner.Length is > 0 and <= 4 && IsAsciiAlphanumeric(inner)))
            {
                return previous;
            }
        }
        return dot;
    }

    private static bool IsAsciiAlphanumeric(ReadOnlySpan<char> text)
    {
        foreach (char c in text)
        {
            if (!char.IsAsciiLetterOrDigit(c)) return false;
        }
        return true;
    }

    /// <summary>At least <see cref="MinSpecificChars"/> letters or digits outside wildcards, not counting "yEnc".</summary>
    private static bool IsSpecific(ReadOnlySpan<char> text)
    {
        int count = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i..].StartsWith("yEnc", StringComparison.OrdinalIgnoreCase))
            {
                i += 3;
                continue;
            }
            if (char.IsLetterOrDigit(text[i]) && ++count >= MinSpecificChars) return true;
        }
        return false;
    }

    /// <summary>Something besides wildcards and blanks ("*" alone would hide every post).</summary>
    private static bool HasLiteral(string pattern)
    {
        foreach (char c in pattern)
        {
            if (c is not ('*' or '?') && !char.IsWhiteSpace(c)) return true;
        }
        return false;
    }

    private static bool Overlaps(List<Cut> cuts, int start, int end)
    {
        foreach (var cut in cuts)
        {
            if (start < cut.End && cut.Start < end) return true;
        }
        return false;
    }

    private static string Build(string text, List<Cut> cuts)
    {
        cuts.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        var sb = new StringBuilder(text.Length + 8);
        int pos = 0;
        foreach (var cut in cuts)
        {
            if (cut.Start < pos) continue;
            AppendLiteral(sb, text.AsSpan(pos, cut.Start - pos));
            AppendLiteral(sb, cut.Text);
            if (cut.Star) AppendStar(sb);
            pos = cut.End;
        }
        AppendLiteral(sb, text.AsSpan(pos));
        return Finish(sb.ToString());
    }

    // A literal '*' is a wildcard anyway; a control character (a tab) becomes '?' so the pattern stays one line.
    private static void AppendLiteral(StringBuilder sb, ReadOnlySpan<char> text)
    {
        foreach (char c in text)
        {
            if (c == '*')
            {
                AppendStar(sb);
            }
            else
            {
                sb.Append(char.IsControl(c) ? '?' : c);
            }
        }
    }

    private static void AppendStar(StringBuilder sb)
    {
        if (sb.Length == 0 || sb[sb.Length - 1] != '*') sb.Append('*');
    }

    /// <summary>Rule patterns are trimmed, so blank ends become "*"; a pattern that would read as /regex/ gets a "*".</summary>
    private static string Finish(string pattern)
    {
        string trimmed = pattern.Trim();
        if (trimmed.Length == 0) return "";
        if (char.IsWhiteSpace(pattern[0]) && trimmed[0] != '*') trimmed = "*" + trimmed;
        if (char.IsWhiteSpace(pattern[^1]) && trimmed[^1] != '*') trimmed += "*";
        if (trimmed.Length >= 3 && trimmed[0] == '/' && trimmed[^1] == '/') trimmed += "*";
        return trimmed;
    }

    // Counters "(x/y)", "[x/y]", "(x of y)", "[x of y]" and a bare "x of y" (as SubjectParser reads them), sizes such as
    // "12.5 MB" or "123456 bytes", and long numbers (byte counts, ids).
    [GeneratedRegex(
        @"(?<counter>[(\[]\s{0,3}(?<x>\d{1,10})\s{0,3}(?<sep>/|of)\s{0,3}(?<y>\d{1,10})\s{0,3}[)\]])"
        + @"|(?<counter>(?<![\p{L}\p{N}])(?<x>\d{1,10})\s{1,3}of\s{1,3}(?<y>\d{1,10})(?![\p{L}\p{N}]))"
        + @"|(?<![\p{L}\p{N}.,])\d{1,12}(?:[.,]\d{1,3})?\s{0,2}(?:[kmgt]i?b|bytes?)(?![\p{L}\p{N}])"
        + @"|(?<![\p{L}\p{N}.,])\d{5,20}(?![\p{L}\p{N}])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, 250)]
    private static partial Regex VariablePart();

    [GeneratedRegex(@"^(?:\s*(?:re|aw|sv|fwd?)(?:\[\d{1,4}\]|\(\d{1,4}\))?\s*:)+\s*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 250)]
    private static partial Regex ReplyPrefix();

    [GeneratedRegex(@"^(?:part\d{1,5}|vol\d{1,6}[+-]\d{1,6})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 250)]
    private static partial Regex VolumeToken();
}
