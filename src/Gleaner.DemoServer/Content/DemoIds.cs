using System.Globalization;

namespace Gleaner.DemoServer;

/// <summary>
/// Deterministic message-ids (without angle brackets) for the demo content. A 64-bit key (group number in the top bits,
/// item number below) is scrambled with the SplitMix64 finalizer, which is a bijection, and written as 13 lowercase
/// base-36 digits (injective as well), so distinct keys always give distinct ids - also under case-insensitive
/// comparison.
/// </summary>
internal static class DemoIds
{
    public const string Domain = "gleaner.test";

    /// <summary>Items per group: the item number uses the low 40 bits of a key.</summary>
    public const long MaxItem = (1L << 40) - 1;

    private const string Digits = "0123456789abcdefghijklmnopqrstuvwxyz";

    /// <summary>36^13 &gt; 2^64, so every 64-bit value fits.</summary>
    private const int TokenLength = 13;

    /// <summary>Key of a file or text post: <paramref name="group"/> (1-255) and <paramref name="item"/> (unique within it).</summary>
    public static ulong Key(int group, long item)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(group, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(group, 255);
        ArgumentOutOfRangeException.ThrowIfNegative(item);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(item, MaxItem);
        return ((ulong)group << 40) | (ulong)item;
    }

    /// <summary>Id of one article of a binary file: "token.part@gleaner.test" (the parts of a file share the token).</summary>
    public static string ForPart(ulong fileKey, int part)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(part, 1);
        return string.Create(CultureInfo.InvariantCulture, $"{Token(fileKey)}.{part}@{Domain}");
    }

    /// <summary>Id of a text post: "token@gleaner.test" (never equal to a part id, which has a '.' before the '@').</summary>
    public static string ForPost(ulong key) => Token(key) + "@" + Domain;

    public static string Token(ulong key) =>
        string.Create(TokenLength, Mix(key), static (span, value) =>
        {
            for (int i = span.Length - 1; i >= 0; i--)
            {
                span[i] = Digits[(int)(value % 36)];
                value /= 36;
            }
        });

    /// <summary>SplitMix64 finalizer: every step (add, xor-shift, multiply by an odd constant) is invertible.</summary>
    private static ulong Mix(ulong z)
    {
        z += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }
}
