namespace Gleaner.Core.Nntp;

/// <summary>
/// RFC 3977 section 4 wildmat matching: a comma-separated list of patterns using "*" (any sequence) and "?" (any
/// single character); a pattern prefixed with "!" excludes. The right-most pattern that matches decides; when no
/// pattern matches the result is false. Matching is case-sensitive unless <c>ignoreCase</c> is set.
/// </summary>
public static class Wildmat
{
    public static bool IsMatch(string wildmat, string text, bool ignoreCase = false)
    {
        ArgumentNullException.ThrowIfNull(wildmat);
        ArgumentNullException.ThrowIfNull(text);
        return IsMatch(wildmat.AsSpan(), text.AsSpan(), ignoreCase);
    }

    public static bool IsMatch(ReadOnlySpan<char> wildmat, ReadOnlySpan<char> text, bool ignoreCase = false)
    {
        int end = wildmat.Length;
        while (true)
        {
            int comma = wildmat[..end].LastIndexOf(',');
            var pattern = wildmat[(comma + 1)..end];
            bool negate = pattern.Length > 0 && pattern[0] == '!';
            if (negate) pattern = pattern[1..];
            if (GlobMatch(pattern, text, ignoreCase)) return !negate;
            if (comma < 0) return false;
            end = comma;
        }
    }

    /// <summary>Single pattern with * and ? (iterative, linear backtracking; no recursion).</summary>
    private static bool GlobMatch(ReadOnlySpan<char> p, ReadOnlySpan<char> s, bool ignoreCase)
    {
        int pi = 0, si = 0, starP = -1, starS = 0;
        while (si < s.Length)
        {
            if (pi < p.Length && p[pi] == '*')
            {
                starP = pi++;
                starS = si;
            }
            else if (pi < p.Length && (p[pi] == '?' || CharEquals(p[pi], s[si], ignoreCase)))
            {
                pi++;
                si++;
            }
            else if (starP >= 0)
            {
                pi = starP + 1;
                si = ++starS;
            }
            else
            {
                return false;
            }
        }
        while (pi < p.Length && p[pi] == '*') pi++;
        return pi == p.Length;
    }

    private static bool CharEquals(char a, char b, bool ignoreCase) =>
        a == b || (ignoreCase && char.ToUpperInvariant(a) == char.ToUpperInvariant(b));
}
